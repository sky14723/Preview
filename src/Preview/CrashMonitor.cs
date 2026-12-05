using System.Diagnostics;
using System.Globalization;

namespace Preview;

/// <summary>
/// Notices when the app went away without closing normally (crash, native error, killed),
/// so the next start can say so. Each running copy leaves a small marker file that a clean
/// exit removes; a marker whose process is gone means that copy didn't exit cleanly.
/// </summary>
internal static class CrashMonitor
{
    private static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Preview", "sessions");

    private static string? s_marker;

    /// <summary>What the previous unclean exit left behind, or null if every earlier run closed normally.</summary>
    public sealed record PreviousCrash(DateTime StartedAt, string? Reason, string? LogExcerpt);

    /// <summary>Call once at startup. Returns details if an earlier run ended unexpectedly.</summary>
    /// <summary>Command line of this run, so the watchdog can reopen the same thing.</summary>
    public static string ArgsFile(int pid) => Path.Combine(Folder, $"{pid}.args");

    public static PreviousCrash? Start(string[] args)
    {
        PreviousCrash? found = null;
        try
        {
            Directory.CreateDirectory(Folder);
            foreach (var file in Directory.EnumerateFiles(Folder, "*.run"))
            {
                var lines = SafeReadLines(file);
                if (lines.Length < 2 || !int.TryParse(lines[0], CultureInfo.InvariantCulture, out int pid)
                    || !long.TryParse(lines[1], CultureInfo.InvariantCulture, out long ticks))
                {
                    TryDelete(file);
                    continue;
                }

                if (IsSameProcessAlive(pid, ticks)) continue;

                var started = new DateTime(ticks, DateTimeKind.Utc).ToLocalTime();
                string? reason = lines.Length > 2 ? string.Join('\n', lines.Skip(2)) : null;
                if (found is null || started > found.StartedAt) found = new PreviousCrash(started, reason, ReadLogSince(started));
                TryDelete(file);
                TryDelete(ArgsFile(pid));
            }

            using var self = Process.GetCurrentProcess();
            s_marker = Path.Combine(Folder, $"{Environment.ProcessId}.run");
            File.WriteAllText(s_marker, $"{Environment.ProcessId}\n{self.StartTime.ToUniversalTime().Ticks}\n");
            File.WriteAllLines(ArgsFile(Environment.ProcessId), args);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => MarkCleanExit();
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"crash monitor: {ex.Message}");
        }

        return found;
    }

    /// <summary>Notes why we're about to die, so the next start can show it.</summary>
    public static void NoteFatal(string reason)
    {
        try
        {
            if (s_marker is not null) File.AppendAllText(s_marker, reason.Replace('\r', ' ') + "\n");
        }
        catch (Exception)
        {
        }
    }

    public static void MarkCleanExit()
    {
        if (s_marker is { } marker) TryDelete(marker);
        TryDelete(ArgsFile(Environment.ProcessId));
        s_marker = null;
    }

    private static bool IsSameProcessAlive(int pid, long startTicks)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited && Math.Abs(p.StartTime.ToUniversalTime().Ticks - startTicks) < TimeSpan.TicksPerSecond;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>The crash.log entries written after <paramref name="since"/>, last 1500 characters.</summary>
    private static string? ReadLogSince(DateTime since)
    {
        try
        {
            if (!File.Exists(CrashLog.FilePath) || File.GetLastWriteTime(CrashLog.FilePath) < since) return null;
            string text = File.ReadAllText(CrashLog.FilePath);
            int start = text.LastIndexOf("\n[", StringComparison.Ordinal);
            string last = (start >= 0 ? text[(start + 1)..] : text).Trim();
            return last.Length > 1500 ? last[..1500] + "…" : last;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string[] SafeReadLines(string file)
    {
        try
        {
            return File.ReadAllLines(file);
        }
        catch (Exception)
        {
            return [];
        }
    }

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception)
        {
        }
    }
}
