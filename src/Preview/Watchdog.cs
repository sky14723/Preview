using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace Preview;

/// <summary>
/// A tiny companion process (Preview.exe --watchdog, no UI framework loaded, a few MB of memory)
/// that watches every running Preview window process. If one disappears without a clean exit,
/// it tells the user right away and offers to restart. One watchdog serves all instances and
/// quits on its own a few seconds after the last one closes.
/// </summary>
internal static partial class Watchdog
{
    public const string Argument = "--watchdog";
    private const string MutexName = @"Local\Preview.Watchdog";

    private static readonly string SessionFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Preview", "sessions");

    /// <summary>Starts the watchdog if one isn't running yet. Called by the app at startup.</summary>
    public static void EnsureRunning()
    {
        try
        {
            if (Mutex.TryOpenExisting(MutexName, out var existing))
            {
                existing.Dispose();
                return;
            }

            if (Environment.ProcessPath is not { } exe) return;
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
            psi.ArgumentList.Add(Argument);
            Process.Start(psi)?.Dispose();
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"watchdog start: {ex.Message}");
        }
    }

    public static int Run()
    {
        using var mutex = new Mutex(true, MutexName, out bool created);
        if (!created) return 0; // another watchdog is already on duty

        var watched = new Dictionary<int, Process>();
        DateTime idleSince = DateTime.UtcNow;
        while (true)
        {
            // Pick up new instances from their session markers.
            foreach (var (pid, marker) in ReadMarkers())
            {
                if (watched.ContainsKey(pid)) continue;
                try
                {
                    var p = Process.GetProcessById(pid);
                    _ = p.Handle; // keep a handle so the exit code survives the process
                    watched[pid] = p;
                }
                catch (Exception)
                {
                    // Already gone before we saw it: the marker tells us it didn't exit cleanly.
                    Report(pid, marker, exitCode: null);
                }
            }

            foreach (var (pid, p) in watched.ToList())
            {
                bool exited;
                try
                {
                    exited = p.HasExited;
                }
                catch (Exception)
                {
                    exited = true;
                }

                if (!exited) continue;
                watched.Remove(pid);
                int? code = null;
                try { code = p.ExitCode; } catch (Exception) { }
                p.Dispose();

                // A clean exit removes the marker first; a marker left behind means a crash.
                string marker = Path.Combine(SessionFolder, $"{pid}.run");
                if (File.Exists(marker)) Report(pid, marker, code);
            }

            if (watched.Count > 0) idleSince = DateTime.UtcNow;
            else if (DateTime.UtcNow - idleSince > TimeSpan.FromSeconds(10)) return 0;

            Thread.Sleep(500);
        }
    }

    private static IEnumerable<(int Pid, string Marker)> ReadMarkers()
    {
        string[] files;
        try
        {
            files = Directory.Exists(SessionFolder) ? Directory.GetFiles(SessionFolder, "*.run") : [];
        }
        catch (Exception)
        {
            yield break;
        }

        foreach (var file in files)
        {
            if (int.TryParse(Path.GetFileNameWithoutExtension(file), NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid)) yield return (pid, file);
        }
    }

    private static void Report(int pid, string marker, int? exitCode)
    {
        string[] args = [];
        try
        {
            string argsFile = CrashMonitor.ArgsFile(pid);
            if (File.Exists(argsFile)) args = File.ReadAllLines(argsFile);
            File.Delete(argsFile);
        }
        catch (Exception)
        {
        }

        // Which window was it?
        string? file = args.Length >= 2 && args[0] == App.ViewerArgument ? args[1] : args.Length == 1 ? args[0] : null;
        string which = file is null ? "파일 목록 창" : $"\"{Path.GetFileName(file)}\" 창";
        string reason = string.Empty;
        try
        {
            var lines = File.ReadAllLines(marker);
            if (lines.Length > 2) reason = string.Join('\n', lines.Skip(2)).Trim();
            File.Delete(marker); // handled here, so the next start doesn't ask again
        }
        catch (Exception)
        {
        }

        string what = exitCode switch
        {
            null => "예기치 않게 종료되었습니다.",
            unchecked((int)0xC0000005) => "메모리 접근 오류(0xC0000005)로 종료되었습니다.",
            unchecked((int)0xC0000409) => "더 진행할 수 없는 오류(0xC0000409)로 종료되었습니다.",
            unchecked((int)0xC00000FD) => "스택 넘침(0xC00000FD)으로 종료되었습니다.",
            unchecked((int)0xE0434352) => "처리하지 못한 .NET 오류로 종료되었습니다.",
            1 => "작업 관리자 등에서 강제로 종료되었거나 오류로 종료되었습니다.",
            _ => $"오류 코드 0x{exitCode.Value:X8}로 종료되었습니다.",
        };

        Diagnostics.Write($"watchdog: pid {pid} ended without clean exit, code {exitCode?.ToString("X8") ?? "?"} {reason}");
        string details = $"종료 코드: {(exitCode is { } c ? $"0x{c:X8}" : "알 수 없음")}\n프로세스: {pid}"
            + (file is null ? string.Empty : $"\n파일: {file}")
            + (reason.Length > 0 ? $"\n\n마지막 오류:\n{reason}" : string.Empty);
        // Put what we know into crash.log, so "오류 내용 보기" shows it.
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CrashLog.FilePath)!);
            File.AppendAllText(CrashLog.FilePath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] 감시 프로그램: {which} 종료\n{what}\n{details}\n\n");
        }
        catch (Exception)
        {
        }

        const int ReopenId = 100, CloseId = 101, ReportId = 102;
        int choice;
        bool reported = false;
        do
        {
            choice = ErrorDialog.Show(
                $"{AppInfo.DisplayName} 오류 알림",
                $"{AppInfo.DisplayName} 앱에 문제가 있어서 {which}이 종료되었습니다.",
                $"{what} 불편을 끼쳐드려서 죄송합니다.\n\n어떤 작업 중이었다면, 작업 중이던 정보를 잃게 될 수도 있습니다.",
                [
                    new ErrorDialog.Choice(ReopenId, file is null ? "프로그램 다시 시작" : "이 파일 다시 열기"),
                    new ErrorDialog.Choice(CloseId, "닫기"),
                    .. reported ? (ErrorDialog.Choice[])[] : [new ErrorDialog.Choice(ReportId, "오류 보고 보내기", "Windows 버전과 오류 내용을 개발자에게 보내요")],
                ],
                cancelId: CloseId,
                kind: ErrorDialog.Kind.Error,
                details: details,
                logPath: File.Exists(CrashLog.FilePath) ? CrashLog.FilePath : null,
                topmost: true);
            if (choice == ReportId)
            {
                ErrorReport.Offer($"{what}\n{details}", topmost: true);
                reported = true;
            }
        }
        while (choice == ReportId);
        int answer = choice == ReopenId ? 6 : 7;
        if (answer == 6 && Environment.ProcessPath is { } exe)
        {
            try
            {
                var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
                foreach (var a in args) psi.ArgumentList.Add(a);
                Process.Start(psi)?.Dispose();
            }
            catch (Exception)
            {
            }
        }
    }
}
