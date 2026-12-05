using System.Text;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Readers;

namespace Preview.Archives;

/// <summary>One file or folder inside an archive.</summary>
public sealed record ArchiveItem(string Key, string Name, bool IsDirectory, long Size, DateTime? Modified, bool IsEncrypted);

/// <summary>
/// "C:\photos.zip::2024/a.jpg" names a file inside an archive. The separator can't occur in a
/// Windows path after the drive letter, so these strings flow through the viewer like paths.
/// </summary>
public static class ArchivePath
{
    public const string Separator = "::";

    public static string Make(string archive, string key) => archive + Separator + key;

    public static bool IsVirtual(string path) => path.IndexOf(Separator, 2, StringComparison.Ordinal) > 0;

    public static bool TryParse(string path, out string archive, out string key)
    {
        int i = path.Length > 2 ? path.IndexOf(Separator, 2, StringComparison.Ordinal) : -1;
        if (i < 0)
        {
            archive = key = string.Empty;
            return false;
        }

        archive = path[..i];
        key = path[(i + Separator.Length)..];
        return true;
    }
}

/// <summary>
/// Opens zip, 7z, rar, tar, gz and friends with SharpCompress (MIT). Archives stay open for a
/// while so paging through images inside one doesn't reopen it each time. Thread-safe.
/// </summary>
public static class ArchiveStore
{
    public static readonly string[] Extensions =
    [
        ".zip", ".7z", ".rar", ".tar", ".gz", ".tgz", ".bz2", ".tbz2", ".xz", ".txz", ".zst",
        ".cbz", ".cbr", ".cb7", ".cbt",
    ];

    private static readonly HashSet<string> s_extensions = new(Extensions, StringComparer.OrdinalIgnoreCase);

    /// <summary>Largest single file we'll unpack into memory or temp.</summary>
    public const long MaxEntryBytes = 1L * 1024 * 1024 * 1024;

    public static readonly string TempRoot = Path.Combine(Path.GetTempPath(), "Preview-archive");

    private sealed class Opened(IArchive archive) : IDisposable
    {
        public IArchive Archive { get; } = archive;

        public object Gate { get; } = new();

        public DateTime LastUsed { get; set; } = DateTime.UtcNow;

        public Dictionary<string, IArchiveEntry>? ByKey { get; set; }

        public void Dispose() => Archive.Dispose();
    }

    private static readonly Dictionary<string, Opened> s_open = new(StringComparer.OrdinalIgnoreCase);

    public static bool IsArchive(string path) => s_extensions.Contains(Path.GetExtension(path));

    private static ReaderOptions Options()
    {
        // Zips made on Korean Windows store names in CP949 without saying so.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Encoding legacy;
        try
        {
            legacy = Encoding.GetEncoding(949);
        }
        catch (ArgumentException)
        {
            legacy = Encoding.Latin1;
        }

        return new ReaderOptions { ArchiveEncoding = new ArchiveEncoding { Default = legacy } };
    }

    private static Opened Get(string archivePath)
    {
        lock (s_open)
        {
            if (s_open.TryGetValue(archivePath, out var existing))
            {
                existing.LastUsed = DateTime.UtcNow;
                return existing;
            }

            var opened = new Opened(ArchiveFactory.Open(archivePath, Options()));
            s_open[archivePath] = opened;

            // Keep at most a few archives open.
            foreach (var old in s_open.Where(kv => !ReferenceEquals(kv.Value, opened)).OrderBy(kv => kv.Value.LastUsed).SkipLast(2).ToList())
            {
                s_open.Remove(old.Key);
                lock (old.Value.Gate) old.Value.Dispose();
            }

            return opened;
        }
    }

    /// <summary>Closes an archive so the file can be moved or deleted.</summary>
    public static void Release(string archivePath)
    {
        Opened? opened;
        lock (s_open)
        {
            if (!s_open.Remove(archivePath, out opened)) return;
        }

        lock (opened.Gate) opened.Dispose();
    }

    /// <summary>Every entry, with folders that only exist implicitly (as part of a file's path) added.</summary>
    public static List<ArchiveItem> List(string archivePath)
    {
        var opened = Get(archivePath);
        var items = new Dictionary<string, ArchiveItem>(StringComparer.OrdinalIgnoreCase);
        lock (opened.Gate)
        {
            var byKey = new Dictionary<string, IArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in opened.Archive.Entries)
            {
                if (entry.Key is not { Length: > 0 } rawKey) continue;
                string key = Normalize(rawKey);
                if (key.Length == 0) continue;
                if (!entry.IsDirectory) byKey[key] = entry;
                items[key] = new ArchiveItem(key, NameOf(key), entry.IsDirectory, entry.Size, entry.LastModifiedTime, entry.IsEncrypted);

                // Make sure every parent folder exists as an item.
                for (int slash = key.LastIndexOf('/'); slash > 0; slash = key.LastIndexOf('/', slash - 1))
                {
                    string parent = key[..slash];
                    if (!items.ContainsKey(parent)) items[parent] = new ArchiveItem(parent, NameOf(parent), true, 0, null, false);
                }
            }

            // A single compressed file (.gz, .bz2, .xz) has no name inside: use the archive's.
            if (items.Count == 0 && opened.Archive.Entries.FirstOrDefault() is { } only && !only.IsDirectory)
            {
                string name = Path.GetFileNameWithoutExtension(archivePath);
                byKey[name] = only;
                items[name] = new ArchiveItem(name, name, false, only.Size, only.LastModifiedTime, only.IsEncrypted);
            }

            opened.ByKey = byKey;
        }

        return [.. items.Values];
    }

    /// <summary>Reads one file into memory.</summary>
    public static byte[] Read(string archivePath, string key, CancellationToken token = default)
    {
        var opened = Get(archivePath);
        lock (opened.Gate)
        {
            token.ThrowIfCancellationRequested();
            var entry = Find(opened, archivePath, key);
            if (entry.IsEncrypted) throw new NotSupportedException("암호가 걸린 파일은 열 수 없어요.");
            if (entry.Size > MaxEntryBytes) throw new NotSupportedException("파일이 너무 커서 압축을 풀지 않고는 열 수 없어요.");
            using var s = entry.OpenEntryStream();
            using var ms = entry.Size > 0 ? new MemoryStream((int)Math.Min(entry.Size, int.MaxValue)) : new MemoryStream();
            CopyLimited(s, ms, MaxEntryBytes, token);
            return ms.ToArray();
        }
    }

    /// <summary>Unpacks one file to a private temp folder (for viewers that need a real file).</summary>
    public static string ExtractToTemp(string archivePath, string key, CancellationToken token = default)
    {
        string folder = Path.Combine(TempRoot, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(archivePath.ToUpperInvariant())))[..16]);
        string target = Path.Combine(folder, SafeRelative(key));
        if (File.Exists(target)) return target;

        var opened = Get(archivePath);
        lock (opened.Gate)
        {
            var entry = Find(opened, archivePath, key);
            if (entry.IsEncrypted) throw new NotSupportedException("암호가 걸린 파일은 열 수 없어요.");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            string partial = target + ".part";
            using (var s = entry.OpenEntryStream())
            using (var f = File.Create(partial))
            {
                CopyLimited(s, f, MaxEntryBytes, token);
            }

            File.Move(partial, target, overwrite: true);
        }

        return target;
    }

    /// <summary>True for files we unpacked to temp, so "back" can return to the archive.</summary>
    public static bool IsTempFile(string path) =>
        path.StartsWith(TempRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    /// <summary>Unpacks everything (or one folder) into <paramref name="destination"/>.</summary>
    public static int ExtractAll(string archivePath, string? folderKey, string destination, IProgress<double>? progress, CancellationToken token)
    {
        var opened = Get(archivePath);
        lock (opened.Gate)
        {
            if (opened.ByKey is null) List(archivePath);
            var entries = opened.ByKey!.Where(kv => folderKey is null || kv.Key.StartsWith(folderKey + "/", StringComparison.OrdinalIgnoreCase)).ToList();
            long total = Math.Max(1, entries.Sum(e => e.Value.Size)), done = 0;
            int count = 0;
            string root = Path.GetFullPath(destination) + Path.DirectorySeparatorChar;
            foreach (var (key, entry) in entries.OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                if (entry.IsEncrypted) continue;
                string relative = folderKey is null ? key : key[(folderKey.Length + 1)..];
                string target = Path.GetFullPath(Path.Combine(destination, SafeRelative(relative)));
                if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue; // "../" tricks
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using (var s = entry.OpenEntryStream())
                using (var f = File.Create(target))
                {
                    CopyLimited(s, f, MaxEntryBytes, token);
                }

                if (entry.LastModifiedTime is { } t) File.SetLastWriteTime(target, t);
                done += entry.Size;
                count++;
                progress?.Report((double)done / total);
            }

            return count;
        }
    }

    private static IArchiveEntry Find(Opened opened, string archivePath, string key)
    {
        // Locks are re-entrant, so listing from inside the archive's lock is fine.
        if (opened.ByKey is null) List(archivePath);

        return opened.ByKey!.TryGetValue(key, out var e) ? e : throw new FileNotFoundException("압축 파일 안에서 찾을 수 없어요.", key);
    }

    private static void CopyLimited(Stream from, Stream to, long limit, CancellationToken token)
    {
        var buffer = new byte[81920];
        long total = 0;
        int n;
        while ((n = from.Read(buffer, 0, buffer.Length)) > 0)
        {
            token.ThrowIfCancellationRequested();
            total += n;
            if (total > limit) throw new NotSupportedException("압축을 풀면 너무 커지는 파일이에요.");
            to.Write(buffer, 0, n);
        }
    }

    private static string Normalize(string key) => key.Replace('\\', '/').Trim('/');

    private static string NameOf(string key) => key[(key.LastIndexOf('/') + 1)..];

    private static string SafeRelative(string key)
    {
        var parts = key.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => p is not ("." or ".."))
            .Select(p => string.Concat(p.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)));
        return Path.Combine([.. parts]);
    }
}
