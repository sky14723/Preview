using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace Preview.Archives;

public enum ArchiveFormat { SevenZip, Zip, Tar, TarGz, TarXz }

public sealed record CompressOptions(
    ArchiveFormat Format,
    int Level,
    string? Password,
    bool EncryptNames,
    long VolumeBytes);

/// <summary>Thrown when 7-Zip needs a password, or the one given was wrong.</summary>
public sealed class ArchivePasswordException(string message) : Exception(message);

/// <summary>
/// Runs the bundled 7-Zip command line (7za.exe, LGPL) to make and unpack archives.
/// Falls back to an installed 7-Zip (7z.exe) when the bundled copy is missing.
/// </summary>
public static partial class SevenZip
{
    /// <summary>Extensions the standalone 7za.exe can unpack. Others (rar, zst) go through SharpCompress.</summary>
    private static readonly HashSet<string> s_extractable = new(StringComparer.OrdinalIgnoreCase)
    {
        ".7z", ".zip", ".tar", ".gz", ".tgz", ".bz2", ".tbz2", ".xz", ".txz", ".cbz", ".cb7", ".cbt", ".001",
    };

    private static string? s_exe;

    public static string? Executable => s_exe ??= Find();

    public static bool IsAvailable => Executable is not null;

    public static bool CanExtract(string archive) => IsAvailable && s_extractable.Contains(Path.GetExtension(archive));

    public static string Extension(ArchiveFormat format) => format switch
    {
        ArchiveFormat.SevenZip => ".7z",
        ArchiveFormat.Zip => ".zip",
        ArchiveFormat.Tar => ".tar",
        ArchiveFormat.TarGz => ".tar.gz",
        ArchiveFormat.TarXz => ".tar.xz",
        _ => ".7z",
    };

    public static bool SupportsPassword(ArchiveFormat format) => format is ArchiveFormat.SevenZip or ArchiveFormat.Zip;

    public static bool SupportsLevel(ArchiveFormat format) => format != ArchiveFormat.Tar;

    private static string? Find()
    {
        string bundled = Path.Combine(AppContext.BaseDirectory, "7za.exe");
        if (File.Exists(bundled)) return bundled;
        foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
        {
            if (string.IsNullOrEmpty(root)) continue;
            string installed = Path.Combine(root, "7-Zip", "7z.exe");
            if (File.Exists(installed)) return installed;
        }

        return null;
    }

    /// <summary>Packs <paramref name="items"/> (files or folders sharing one parent) into <paramref name="archive"/>.</summary>
    public static async Task CompressAsync(IReadOnlyList<string> items, string archive, CompressOptions options, IProgress<double>? progress, CancellationToken token)
    {
        if (items.Count == 0) throw new ArgumentException("압축할 항목이 없어요.");
        string workDir = Path.GetDirectoryName(Path.GetFullPath(items[0]))!;
        var names = items.Select(i => Path.GetRelativePath(workDir, Path.GetFullPath(i))).ToList();

        try
        {
            if (options.Format is ArchiveFormat.TarGz or ArchiveFormat.TarXz)
            {
                await CompressTarStreamAsync(workDir, names, archive, options, progress, token);
                return;
            }

            var args = new List<string> { "a", "-t" + options.Format switch { ArchiveFormat.Zip => "zip", ArchiveFormat.Tar => "tar", _ => "7z" } };
            if (SupportsLevel(options.Format)) args.Add($"-mx={options.Level}");
            if (!string.IsNullOrEmpty(options.Password) && SupportsPassword(options.Format))
            {
                args.Add("-p" + options.Password);
                if (options.Format == ArchiveFormat.Zip) args.Add("-mem=AES256");
                else if (options.EncryptNames) args.Add("-mhe=on");
            }

            if (options.VolumeBytes > 0) args.Add($"-v{options.VolumeBytes}b");
            args.AddRange(["-y", "-ssw", "-bso0", "-bsp1", "-bse2", "-scsUTF-8", "--", archive]);
            args.AddRange(names);

            var (code, error) = await RunAsync(args, workDir, progress, token);
            if (code > 1) throw new InvalidOperationException(Describe(code, error));
        }
        catch
        {
            DeletePartial(archive, options.VolumeBytes > 0);
            throw;
        }
    }

    /// <summary>tar.gz / tar.xz: 7-Zip makes the tar on stdout and a second 7-Zip compresses it.</summary>
    private static async Task CompressTarStreamAsync(string workDir, List<string> names, string archive, CompressOptions options, IProgress<double>? progress, CancellationToken token)
    {
        var tarArgs = new List<string> { "a", "-ttar", "-so", "-bsp2", "-bse2", "-scsUTF-8", "--", "dummy.tar" };
        tarArgs.AddRange(names);
        var packArgs = new List<string> { "a", options.Format == ArchiveFormat.TarGz ? "-tgzip" : "-txz", $"-mx={options.Level}", "-si" + Path.GetFileNameWithoutExtension(archive), "-y", "-bso0", "-bsp0", "-bse2", "--", archive };

        using var tar = Start(tarArgs, workDir, redirectInput: false, redirectOutput: true);
        using var pack = Start(packArgs, workDir, redirectInput: true, redirectOutput: false);
        using var reg = token.Register(() => { Kill(tar); Kill(pack); });

        var tarErr = PumpProgressAsync(tar.StandardError, progress);
        var packErr = pack.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await tar.StandardOutput.BaseStream.CopyToAsync(pack.StandardInput.BaseStream, token);
        }
        finally
        {
            try { pack.StandardInput.Close(); } catch { }
        }

        await Task.WhenAll(tar.WaitForExitAsync(CancellationToken.None), pack.WaitForExitAsync(CancellationToken.None));
        token.ThrowIfCancellationRequested();
        string errors = await tarErr + await packErr;
        if (tar.ExitCode > 1) throw new InvalidOperationException(Describe(tar.ExitCode, errors));
        if (pack.ExitCode > 1) throw new InvalidOperationException(Describe(pack.ExitCode, errors));
    }

    /// <summary>Unpacks everything in <paramref name="archive"/> into <paramref name="destination"/>.</summary>
    public static async Task ExtractAsync(string archive, string destination, string? password, IProgress<double>? progress, CancellationToken token)
    {
        Directory.CreateDirectory(destination);
        // Always pass -p so 7-Zip never waits for a password on the console.
        var args = new List<string> { "x", "-p" + (password ?? string.Empty), "-y", "-aou", "-bso0", "-bsp1", "-bse2", "-scsUTF-8", "-o" + destination, "--", archive };
        var (code, error) = await RunAsync(args, Path.GetDirectoryName(archive)!, progress, token);

        // A .tar.gz unpacks to a single .tar first; unpack that too, the way people expect.
        if (code <= 1 && Path.GetExtension(archive).ToLowerInvariant() is ".gz" or ".tgz" or ".xz" or ".txz" or ".bz2" or ".tbz2")
        {
            var files = Directory.GetFiles(destination);
            if (files.Length == 1 && Directory.GetDirectories(destination).Length == 0 && Path.GetExtension(files[0]).Equals(".tar", StringComparison.OrdinalIgnoreCase))
            {
                string inner = files[0];
                var innerArgs = new List<string> { "x", "-y", "-aou", "-bso0", "-bsp1", "-bse2", "-scsUTF-8", "-o" + destination, "--", inner };
                (code, error) = await RunAsync(innerArgs, destination, progress, token);
                if (code <= 1) File.Delete(inner);
            }
        }

        if (code <= 1) return;
        if (error.Contains("Wrong password", StringComparison.OrdinalIgnoreCase) || error.Contains("encrypted", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArchivePasswordException(string.IsNullOrEmpty(password) ? "암호가 걸린 압축 파일이에요." : "암호가 맞지 않아요.");
        }

        throw new InvalidOperationException(Describe(code, error));
    }

    private static async Task<(int Code, string Error)> RunAsync(List<string> args, string workDir, IProgress<double>? progress, CancellationToken token)
    {
        using var process = Start(args, workDir, redirectInput: true, redirectOutput: true);
        try { process.StandardInput.Close(); } catch { }
        using var reg = token.Register(() => Kill(process));
        var outTask = PumpProgressAsync(process.StandardOutput, progress);
        var errTask = process.StandardError.ReadToEndAsync(CancellationToken.None);
        await process.WaitForExitAsync(CancellationToken.None);
        await outTask;
        token.ThrowIfCancellationRequested();
        return (process.ExitCode, await errTask);
    }

    private static Process Start(List<string> args, string workDir, bool redirectInput, bool redirectOutput)
    {
        var exe = Executable ?? throw new FileNotFoundException("7-Zip(7za.exe)을 찾을 수 없어요. Preview를 다시 설치해 주세요.");
        var info = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workDir,
            RedirectStandardInput = redirectInput,
            RedirectStandardOutput = redirectOutput,
            RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (redirectOutput && !args.Contains("-so")) info.StandardOutputEncoding = Encoding.UTF8;
        foreach (var a in args) info.ArgumentList.Add(a);
        return Process.Start(info) ?? throw new InvalidOperationException("7-Zip을 실행할 수 없어요.");
    }

    /// <summary>Reads 7-Zip's "-bsp" progress lines ("  42% 12 + name", rewritten with backspaces).</summary>
    private static async Task<string> PumpProgressAsync(StreamReader reader, IProgress<double>? progress)
    {
        var rest = new StringBuilder();
        var buffer = new char[1024];
        int read;
        while ((read = await reader.ReadAsync(buffer, CancellationToken.None)) > 0)
        {
            var chunk = new string(buffer, 0, read);
            int last = -1;
            foreach (Match m in PercentRegex().Matches(chunk)) last = int.Parse(m.Groups[1].Value);
            if (last >= 0) progress?.Report(last / 100.0);
            else if (rest.Length < 16 * 1024) rest.Append(chunk.Replace("\b", string.Empty));
        }

        return rest.ToString();
    }

    private static void Kill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
    }

    private static void DeletePartial(string archive, bool volumes)
    {
        try
        {
            if (File.Exists(archive)) File.Delete(archive);
            if (!volumes) return;
            string dir = Path.GetDirectoryName(archive)!;
            foreach (var part in Directory.EnumerateFiles(dir, Path.GetFileName(archive) + ".*"))
            {
                if (VolumeRegex().IsMatch(Path.GetExtension(part))) File.Delete(part);
            }
        }
        catch
        {
            // Best effort.
        }
    }

    private static string Describe(int code, string error)
    {
        string detail = error.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(l => l.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase) || l.Contains("error", StringComparison.OrdinalIgnoreCase))
            ?? error.Trim();
        string what = code switch
        {
            2 => "7-Zip에서 오류가 났어요.",
            7 => "7-Zip 명령이 잘못됐어요.",
            8 => "메모리가 모자라요.",
            _ => $"7-Zip이 코드 {code}로 끝났어요.",
        };
        return string.IsNullOrWhiteSpace(detail) ? what : $"{what}\n{detail}";
    }

    [GeneratedRegex(@"(\d{1,3})%")]
    private static partial Regex PercentRegex();

    [GeneratedRegex(@"^\.\d{3}$")]
    private static partial Regex VolumeRegex();
}
