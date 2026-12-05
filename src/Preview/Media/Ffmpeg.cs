using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Preview.Media;

/// <summary>
/// Turns files Windows can't play into an H.264/AAC MP4 that Media Foundation can. Uses an ffmpeg
/// already on the PC, or downloads a pinned LGPL build into %LOCALAPPDATA%\Preview\ffmpeg the first
/// time one is needed (it isn't in the installer). Results are cached per file.
/// </summary>
public static class Ffmpeg
{
    // BtbN/FFmpeg-Builds month-end autobuilds are kept long term. Shared LGPL build (ffmpeg.exe + DLLs).
    // To update: pick a newer month-end release, change the tag/file names and both SHA-256 values.
    public const string PinnedVersion = "n9.1-7-gb19b76de55";
    private const string ReleaseBase = "https://github.com/BtbN/FFmpeg-Builds/releases/download/autobuild-2026-11-30-12-45/";

    private static readonly (string File, string Sha256) X64 =
        ("ffmpeg-n9.1-7-gb19b76de55-win64-lgpl-shared-9.1.zip", "6a8af335105d39a89a4314b03d913e5e2d37a54301ba3c88e9d4a02b04fdced7");

    private static readonly (string File, string Sha256) Arm64 =
        ("ffmpeg-n9.1-7-gb19b76de55-winarm64-lgpl-shared-9.1.zip", "91171f33f07b04caa67289f8b84f95f67f33ced6a508def30188d635eb081a8e");

    public const string SourceUrl = "https://github.com/BtbN/FFmpeg-Builds/releases/tag/autobuild-2026-11-30-12-45";

    private static readonly string LocalDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Preview", "ffmpeg");

    private static readonly string CacheDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Preview", "media-cache");

    private const long CacheLimitBytes = 4L * 1024 * 1024 * 1024;

    private static readonly SemaphoreSlim s_download = new(1, 1);

    /// <summary>
    /// Finds ffmpeg.exe: next to the app, the copy we downloaded, PATH (including changes made after
    /// we started), winget, scoop, choco, C:\ffmpeg.
    /// </summary>
    public static string? Find()
    {
        var dirs = new List<string> { AppContext.BaseDirectory };
        if (File.Exists(Path.Combine(LocalDir, "version.txt"))) dirs.Add(LocalDir);

        foreach (var scope in new[] { EnvironmentVariableTarget.Process, EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
        {
            string? path = null;
            try { path = Environment.GetEnvironmentVariable("PATH", scope); } catch { }
            if (path is not null) dirs.AddRange(path.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        dirs.Add(Path.Combine(local, "Microsoft", "WinGet", "Links"));
        dirs.Add(Path.Combine(home, "scoop", "shims"));
        dirs.Add(@"C:\ProgramData\chocolatey\bin");
        dirs.Add(@"C:\ffmpeg\bin");

        foreach (var dir in dirs)
        {
            try
            {
                string exe = Path.Combine(Environment.ExpandEnvironmentVariables(dir), "ffmpeg.exe");
                if (File.Exists(exe)) return exe;
            }
            catch (ArgumentException)
            {
            }
        }

        // winget's own package folder, in case the Links shim wasn't created.
        try
        {
            string packages = Path.Combine(local, "Microsoft", "WinGet", "Packages");
            if (Directory.Exists(packages))
            {
                foreach (var pkg in Directory.EnumerateDirectories(packages, "Gyan.FFmpeg*"))
                {
                    var exe = Directory.EnumerateFiles(pkg, "ffmpeg.exe", SearchOption.AllDirectories).FirstOrDefault();
                    if (exe is not null) return exe;
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return null;
    }

    /// <summary>Returns an ffmpeg.exe, downloading the pinned LGPL build first if there is none.</summary>
    public static async Task<string> EnsureAsync(IProgress<double>? progress, CancellationToken token)
    {
        if (Find() is { } found) return found;

        await s_download.WaitAsync(token);
        try
        {
            if (Find() is { } again) return again;
            await DownloadAsync(progress, token);
            return Find() ?? throw new InvalidOperationException("ffmpeg를 내려받았지만 찾을 수 없어요.");
        }
        finally
        {
            s_download.Release();
        }
    }

    private static async Task DownloadAsync(IProgress<double>? progress, CancellationToken token)
    {
        var (file, sha256) = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64 ? Arm64 : X64;
        string parent = Path.GetDirectoryName(LocalDir)!;
        Directory.CreateDirectory(parent);
        string zipPath = Path.Combine(parent, "ffmpeg-download.zip");
        string staging = Path.Combine(parent, "ffmpeg-new-" + Guid.NewGuid().ToString("N")[..8]);

        try
        {
            using (var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan })
            {
                client.DefaultRequestHeaders.UserAgent.ParseAdd("Preview");
                using var response = await client.GetAsync(ReleaseBase + file, HttpCompletionOption.ResponseHeadersRead, token);
                response.EnsureSuccessStatusCode();
                long? total = response.Content.Headers.ContentLength;

                await using var source = await response.Content.ReadAsStreamAsync(token);
                await using var target = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[1 << 16];
                long done = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, token)) > 0)
                {
                    hash.AppendData(buffer, 0, read);
                    await target.WriteAsync(buffer.AsMemory(0, read), token);
                    done += read;
                    if (total > 0) progress?.Report((double)done / total.Value);
                }

                string actual = Convert.ToHexString(hash.GetHashAndReset());
                if (!actual.Equals(sha256, StringComparison.OrdinalIgnoreCase))
                {
                    Diagnostics.Write($"ffmpeg download hash mismatch: {actual} (expected {sha256})");
                    throw new InvalidOperationException("내려받은 ffmpeg 파일이 올바르지 않아요 (SHA-256 불일치).");
                }
            }

            // Keep only bin\*.exe/*.dll and the license; the zip also has headers and import libraries.
            Directory.CreateDirectory(staging);
            using (var zip = ZipFile.OpenRead(zipPath))
            {
                foreach (var entry in zip.Entries)
                {
                    token.ThrowIfCancellationRequested();
                    string name = entry.FullName.Replace('\\', '/');
                    bool keep = (name.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
                                 && (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)))
                                || name.EndsWith("/LICENSE.txt", StringComparison.OrdinalIgnoreCase);
                    if (!keep || string.IsNullOrEmpty(entry.Name)) continue;
                    entry.ExtractToFile(Path.Combine(staging, entry.Name), overwrite: true);
                }
            }

            if (!File.Exists(Path.Combine(staging, "ffmpeg.exe")))
                throw new InvalidOperationException("내려받은 파일에 ffmpeg.exe가 없어요.");
            await File.WriteAllTextAsync(Path.Combine(staging, "version.txt"), $"{PinnedVersion}\n{file}\n", token);

            if (Directory.Exists(LocalDir)) Directory.Delete(LocalDir, recursive: true);
            Directory.Move(staging, LocalDir);
            Diagnostics.Write($"ffmpeg {PinnedVersion} installed to {LocalDir}");
        }
        finally
        {
            TryDelete(zipPath);
            try
            {
                if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    /// Converts <paramref name="input"/> to a playable MP4 (or M4A for audio) and returns its path.
    /// Video that is already H.264 is copied, not re-encoded, so that case is fast.
    /// </summary>
    public static async Task<string> ConvertAsync(string ffmpeg, string input, bool audioOnly, IProgress<double>? progress, CancellationToken token)
    {
        Directory.CreateDirectory(CacheDir);
        var info = new FileInfo(input);
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}")))[..24];
        string output = Path.Combine(CacheDir, key + (audioOnly ? ".m4a" : ".mp4"));
        if (File.Exists(output))
        {
            File.SetLastAccessTimeUtc(output, DateTime.UtcNow);
            return output;
        }

        var probe = await ProbeAsync(ffmpeg, input, token);
        string partial = output + ".part" + (audioOnly ? ".m4a" : ".mp4");

        var args = new List<string> { "-hide_banner", "-nostdin", "-y", "-i", input, "-map", "0:v:0?", "-map", "0:a:0?" };
        if (audioOnly || probe.VideoCodec is null)
        {
            args.AddRange(["-vn"]);
        }
        else if (probe.VideoCodec == "h264" && probe.PixelFormat is null or "yuv420p" or "yuvj420p")
        {
            args.AddRange(["-c:v", "copy"]);
        }
        else
        {
            // h264_mf is Windows' own H.264 encoder (Media Foundation); LGPL builds have no libx264.
            args.AddRange(["-c:v", "h264_mf", "-pix_fmt", "nv12", "-b:v", VideoBitrate(probe.Width, probe.Height)]);
        }

        if (probe.AudioCodec is "aac" or "mp3") args.AddRange(["-c:a", "copy"]);
        else if (probe.AudioCodec is not null) args.AddRange(["-c:a", "aac", "-b:a", "192k", "-ac", "2"]);

        args.AddRange(["-movflags", "+faststart", "-sn", "-dn", "-progress", "pipe:1", "-nostats", partial]);

        var psi = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var p = Process.Start(psi) ?? throw new InvalidOperationException("ffmpeg을 실행할 수 없어요.");
        var errTail = new StringBuilder();
        var errTask = Task.Run(async () =>
        {
            while (await p.StandardError.ReadLineAsync(token) is { } line)
            {
                errTail.AppendLine(line);
                if (errTail.Length > 4000) errTail.Remove(0, errTail.Length - 4000);
            }
        }, token);

        try
        {
            while (await p.StandardOutput.ReadLineAsync(token) is { } line)
            {
                if (probe.Duration > 0 && line.StartsWith("out_time_us=", StringComparison.Ordinal)
                    && long.TryParse(line.AsSpan(12), NumberStyles.Integer, CultureInfo.InvariantCulture, out var us))
                {
                    progress?.Report(Math.Clamp(us / 1_000_000.0 / probe.Duration, 0, 1));
                }
            }

            await p.WaitForExitAsync(token);
            await errTask;
        }
        catch (OperationCanceledException)
        {
            TryKill(p);
            TryDelete(partial);
            throw;
        }

        if (p.ExitCode != 0 || !File.Exists(partial))
        {
            TryDelete(partial);
            string tail = errTail.ToString().Trim();
            Diagnostics.Write($"ffmpeg failed ({p.ExitCode}) for {input}:\n{tail}");
            throw new InvalidOperationException("ffmpeg 변환에 실패했어요. " + LastLine(tail));
        }

        File.Move(partial, output, overwrite: true);
        TrimCache();
        return output;
    }

    private sealed record Probe(string? VideoCodec, string? PixelFormat, string? AudioCodec, double Duration, int Width, int Height);

    /// <summary>Bit rate for h264_mf (it has no CRF), scaled with the picture size.</summary>
    private static string VideoBitrate(int width, int height)
    {
        long pixels = (long)width * height;
        if (pixels <= 0) return "6M";
        if (pixels <= 640 * 480) return "2M";
        if (pixels <= 1280 * 720) return "4M";
        if (pixels <= 1920 * 1080) return "8M";
        if (pixels <= 2560 * 1440) return "14M";
        return "25M";
    }

    /// <summary>Reads codecs and duration from ffmpeg's own banner (ffprobe isn't always there).</summary>
    private static async Task<Probe> ProbeAsync(string ffmpeg, string input, CancellationToken token)
    {
        var psi = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        foreach (var a in new[] { "-hide_banner", "-nostdin", "-i", input }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("ffmpeg을 실행할 수 없어요.");
        string text = await p.StandardError.ReadToEndAsync(token);
        await p.WaitForExitAsync(token);

        string? video = null, pix = null, audio = null;
        double duration = 0;
        int width = 0, height = 0;
        foreach (var raw in text.Split('\n'))
        {
            string line = raw.Trim();
            if (line.StartsWith("Duration:", StringComparison.Ordinal))
            {
                var t = line["Duration:".Length..].Split(',')[0].Trim();
                if (TimeSpan.TryParse(t, CultureInfo.InvariantCulture, out var ts)) duration = ts.TotalSeconds;
            }
            else if (video is null && line.Contains(": Video: ", StringComparison.Ordinal))
            {
                var rest = line[(line.IndexOf(": Video: ", StringComparison.Ordinal) + 9)..];
                video = rest.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                var parts = rest.Split(", ");
                if (parts.Length > 1) pix = parts[1].Split(['(', ' '], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                if (line.Contains("(attached pic)", StringComparison.Ordinal))
                {
                    video = null; // album art
                }
                else if (System.Text.RegularExpressions.Regex.Match(rest, @"\b(\d{2,5})x(\d{2,5})\b") is { Success: true } size)
                {
                    width = int.Parse(size.Groups[1].Value, CultureInfo.InvariantCulture);
                    height = int.Parse(size.Groups[2].Value, CultureInfo.InvariantCulture);
                }
            }
            else if (audio is null && line.Contains(": Audio: ", StringComparison.Ordinal))
            {
                var rest = line[(line.IndexOf(": Audio: ", StringComparison.Ordinal) + 9)..];
                audio = rest.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            }
        }

        return new Probe(video, pix, audio, duration, width, height);
    }

    private static string LastLine(string text)
    {
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return lines.Length == 0 ? string.Empty : lines[^1];
    }

    private static void TrimCache()
    {
        try
        {
            var files = new DirectoryInfo(CacheDir).GetFiles().Where(f => !f.Name.Contains(".part", StringComparison.Ordinal)).OrderBy(f => f.LastAccessTimeUtc).ToList();
            long total = files.Sum(f => f.Length);
            foreach (var f in files)
            {
                if (total <= CacheLimitBytes) break;
                total -= f.Length;
                TryDelete(f.FullName);
            }
        }
        catch (IOException)
        {
        }
    }

    private static void TryKill(Process p)
    {
        try
        {
            if (!p.HasExited) p.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
