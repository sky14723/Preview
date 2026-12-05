using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;

namespace Preview.Update;

public sealed record UpdateInfo(Version Version, string Notes, Uri Url, string Sha256, long Size);

/// <summary>
/// Checks updates/latest.json on the main branch of the GitHub repository, downloads the zip for
/// this CPU from GitHub Releases, verifies its SHA-256, and hands it to PreviewUpdater.exe.
/// </summary>
public static class UpdateService
{
    public const string ManifestUrl = "https://raw.githubusercontent.com/sky14723/Preview/main/updates/latest.json";
    private const string SettingsKey = @"Software\Preview\Update";
    private const string UpdaterName = "PreviewUpdater.exe";

    public static Version Current { get; } = ReadVersion();

    private static Version ReadVersion()
    {
        try
        {
            if (Environment.ProcessPath is { } exe && System.Diagnostics.FileVersionInfo.GetVersionInfo(exe) is { } info
                && Version.TryParse($"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}", out var v) && v > new Version(0, 0, 0))
            {
                return v;
            }
        }
        catch
        {
        }

        return new Version(0, 0, 0);
    }

    public static string CurrentText => Current.ToString(3);

    private static string Rid => RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "win-arm64" : "win-x64";

    private static string DownloadFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Preview", "updates");

    /// <summary>Updating needs the updater next to the exe (it isn't there in a dev build).</summary>
    public static bool CanUpdate => File.Exists(Path.Combine(AppContext.BaseDirectory, UpdaterName));

    private static HttpClient CreateClient(TimeSpan timeout)
    {
        var client = new HttpClient { Timeout = timeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"Preview/{CurrentText}");
        return client;
    }

    public sealed record CheckResult(UpdateInfo? Update, Version? Latest, string? Error);

    /// <summary>The newer version, or null if this one is current or the check failed.</summary>
    public static async Task<UpdateInfo?> CheckAsync(CancellationToken token = default) => (await CheckDetailedAsync(token)).Update;

    /// <summary>Like <see cref="CheckAsync"/>, but also says what the latest version is and why a check failed.</summary>
    public static async Task<CheckResult> CheckDetailedAsync(CancellationToken token = default)
    {
        try
        {
            using var client = CreateClient(TimeSpan.FromSeconds(8));
            using var response = await client.GetAsync($"{ManifestUrl}?t={DateTime.UtcNow.Ticks / TimeSpan.TicksPerMinute}", token);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return new CheckResult(null, null, null); // nothing released yet
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: token);
            var root = doc.RootElement;
            if (!Version.TryParse(root.GetProperty("version").GetString(), out var version)) return new CheckResult(null, null, "버전 정보가 올바르지 않아요");
            version = Normalize(version);
            if (version <= Current) return new CheckResult(null, version, null);
            if (!root.TryGetProperty("files", out var files) || !files.TryGetProperty(Rid, out var file)) return new CheckResult(null, version, null);
            string? url = file.GetProperty("url").GetString();
            string? sha = file.GetProperty("sha256").GetString();
            long size = file.TryGetProperty("size", out var s) ? s.GetInt64() : 0;
            if (url is null || sha is null || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return new CheckResult(null, version, "업데이트 주소가 올바르지 않아요");
            string notes = root.TryGetProperty("notes", out var n) ? n.GetString() ?? string.Empty : string.Empty;
            return new CheckResult(new UpdateInfo(version, notes, uri, sha.Trim().ToLowerInvariant(), size), version, null);
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"update check: {ex.Message}");
            return new CheckResult(null, null, ex is TaskCanceledException ? "응답 시간 초과" : ex.Message);
        }
    }

    /// <summary>"실행할 때 자동으로 확인" in the update window. On by default.</summary>
    public static bool AutoCheck
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(SettingsKey);
                return key?.GetValue("AutoCheck") is not int v || v != 0;
            }
            catch
            {
                return true;
            }
        }
        set
        {
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(SettingsKey);
                key.SetValue("AutoCheck", value ? 1 : 0, RegistryValueKind.DWord);
            }
            catch
            {
            }
        }
    }

    /// <summary>Downloads the update zip and checks its SHA-256. Returns the local path.</summary>
    public static async Task<string> DownloadAsync(UpdateInfo info, IProgress<double>? progress, CancellationToken token)
    {
        Directory.CreateDirectory(DownloadFolder);
        string target = Path.Combine(DownloadFolder, $"Preview-{info.Version.ToString(3)}-{Rid}.zip");
        string partial = target + ".part";

        using var client = CreateClient(TimeSpan.FromMinutes(30));
        using var response = await client.GetAsync(info.Url, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        long total = response.Content.Headers.ContentLength ?? info.Size;

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var input = await response.Content.ReadAsStreamAsync(token))
        await using (var output = File.Create(partial))
        {
            var buffer = new byte[81920];
            long done = 0;
            int read;
            while ((read = await input.ReadAsync(buffer, token)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), token);
                hash.AppendData(buffer, 0, read);
                done += read;
                if (total > 0) progress?.Report((double)done / total);
            }
        }

        string actual = Convert.ToHexStringLower(hash.GetHashAndReset());
        if (actual != info.Sha256)
        {
            File.Delete(partial);
            throw new InvalidDataException("받은 파일이 손상됐어요. 잠시 뒤 다시 해 주세요.");
        }

        File.Move(partial, target, overwrite: true);
        return target;
    }

    /// <summary>Starts the updater from a temp copy (so it can replace its own file) and exits this process.</summary>
    public static void LaunchUpdaterAndExit(string zip)
    {
        string source = Path.Combine(AppContext.BaseDirectory, UpdaterName);
        string temp = Path.Combine(Path.GetTempPath(), $"PreviewUpdater-{Guid.NewGuid():N}.exe");
        File.Copy(source, temp, overwrite: true);

        var psi = new ProcessStartInfo(temp) { UseShellExecute = false };
        psi.ArgumentList.Add("--zip");
        psi.ArgumentList.Add(zip);
        psi.ArgumentList.Add("--dir");
        psi.ArgumentList.Add(AppContext.BaseDirectory.TrimEnd('\\', '/'));
        psi.ArgumentList.Add("--wait");
        psi.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        psi.ArgumentList.Add("--restart");
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("업데이트 프로그램을 실행하지 못했어요.");
        Native.AllowSetForegroundWindow(process.Id);

        CrashMonitor.MarkCleanExit();
        Environment.Exit(0);
    }

    /// <summary>Removes leftovers: old updater copies in %TEMP% and downloaded zips.</summary>
    public static void CleanUp()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(Path.GetTempPath(), "PreviewUpdater-*.exe"))
            {
                try { if (File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddHours(-1)) File.Delete(f); } catch { }
            }

            if (Directory.Exists(DownloadFolder))
            {
                foreach (var f in Directory.EnumerateFiles(DownloadFolder))
                {
                    try { if (File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddHours(-1)) File.Delete(f); } catch { }
                }
            }
        }
        catch
        {
        }
    }

    // ---- "나중에" --------------------------------------------------------

    /// <summary>True if the user said "later" to this version within the last day.</summary>
    public static bool IsSnoozed(Version version)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(SettingsKey);
            if (key?.GetValue("SnoozedVersion") is not string v || v != version.ToString(3)) return false;
            return key.GetValue("SnoozedAt") is string at && DateTime.TryParse(at, null, System.Globalization.DateTimeStyles.RoundtripKind, out var when)
                && DateTime.UtcNow - when < TimeSpan.FromDays(1);
        }
        catch
        {
            return false;
        }
    }

    public static void Snooze(Version version)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(SettingsKey);
            key.SetValue("SnoozedVersion", version.ToString(3));
            key.SetValue("SnoozedAt", DateTime.UtcNow.ToString("o"));
        }
        catch
        {
        }
    }

    private static Version Normalize(Version v) => new(v.Major, Math.Max(0, v.Minor), Math.Max(0, v.Build));
}
