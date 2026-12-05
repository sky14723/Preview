using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Preview.Media;

/// <summary>
/// Uses an ffmpeg the user installed (we don't ship it) to turn files Windows can't play
/// into an H.264/AAC MP4 that Media Foundation can. Results are cached per file.
/// </summary>
public static class Ffmpeg
{
    public const string WingetId = "Gyan.FFmpeg";

    private static readonly string CacheDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Preview", "media-cache");

    private const long CacheLimitBytes = 4L * 1024 * 1024 * 1024;

    /// <summary>Finds ffmpeg.exe: PATH (including changes made after we started), winget, scoop, choco, C:\ffmpeg.</summary>
    public static string? Find()
    {
        var dirs = new List<string>();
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

    public static bool IsWingetAvailable()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return File.Exists(Path.Combine(local, "Microsoft", "WindowsApps", "winget.exe"));
    }

    /// <summary>Installs ffmpeg for the current user with winget. Returns winget's exit code.</summary>
    public static async Task<int> InstallWithWingetAsync(CancellationToken token)
    {
        var psi = new ProcessStartInfo("winget.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in new[] { "install", "--id", WingetId, "-e", "--scope", "user", "--silent", "--accept-source-agreements", "--accept-package-agreements", "--disable-interactivity" })
        {
            psi.ArgumentList.Add(a);
        }

        using var p = Process.Start(psi) ?? throw new InvalidOperationException("winget을 실행할 수 없어요.");
        var stdout = p.StandardOutput.ReadToEndAsync(token);
        var stderr = p.StandardError.ReadToEndAsync(token);
        try
        {
            await p.WaitForExitAsync(token);
        }
        catch (OperationCanceledException)
        {
            TryKill(p);
            throw;
        }

        Diagnostics.Write($"winget install ffmpeg exit {p.ExitCode}: {await stdout}\n{await stderr}");
        return p.ExitCode;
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
            args.AddRange(["-c:v", "libx264", "-preset", "veryfast", "-crf", "20", "-pix_fmt", "yuv420p"]);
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

    private sealed record Probe(string? VideoCodec, string? PixelFormat, string? AudioCodec, double Duration);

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
                if (line.Contains("(attached pic)", StringComparison.Ordinal)) video = null; // album art
            }
            else if (audio is null && line.Contains(": Audio: ", StringComparison.Ordinal))
            {
                var rest = line[(line.IndexOf(": Audio: ", StringComparison.Ordinal) + 9)..];
                audio = rest.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            }
        }

        return new Probe(video, pix, audio, duration);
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
