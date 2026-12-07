using System.Runtime.InteropServices;

namespace Preview;

/// <summary>Writes unexpected errors to %LOCALAPPDATA%\\Preview\\crash.log so problems can be diagnosed.</summary>
internal static class CrashLog
{
    public static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Preview", "crash.log");

    public static void Write(Exception? ex)
    {
        if (ex is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.AppendAllText(FilePath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {Environment.OSVersion} {RuntimeInformation.ProcessArchitecture}\n{ex}\n\n");
        }
        catch (Exception)
        {
        }
    }

    private const int ContinueId = 100, RestartId = 101, CloseId = 102, ReportId = 103;

    /// <summary>Tells the user and keeps the app running. Returns true when the error was handled.</summary>
    public static bool ShowAndContinue(Exception ex)
    {
        try
        {
            int choice;
            bool reported = false;
            do
            {
                choice = ErrorDialog.Show(
                    AppInfo.DisplayName,
                    $"{AppInfo.DisplayName} 앱에 문제가 있어서 프로그램을 종료해야 합니다.",
                    "불편을 끼쳐드려서 죄송합니다.\n\n어떤 작업 중이었다면, 작업 중이던 정보를 잃게 될 수도 있습니다.",
                    [
                        new ErrorDialog.Choice(ContinueId, "계속 사용"),
                        new ErrorDialog.Choice(RestartId, "프로그램 다시 시작"),
                        .. reported ? (ErrorDialog.Choice[])[] : [new ErrorDialog.Choice(ReportId, "오류 보고 보내기", "Windows 버전과 오류 내용을 개발자에게 보내요")],
                    ],
                    cancelId: ContinueId,
                    kind: ErrorDialog.Kind.Warning,
                    details: ex.ToString(),
                    logPath: FilePath);
                if (choice == ReportId)
                {
                    ErrorReport.Offer(ex.ToString());
                    reported = true;
                }
            }
            while (choice == ReportId);

            if (choice == RestartId) Restart();
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>Last words before the process ends: the app can't continue after this.</summary>
    public static void ShowFatal(Exception? ex)
    {
        try
        {
            int choice;
            bool reported = ex is null;
            do
            {
                choice = ErrorDialog.Show(
                    AppInfo.DisplayName,
                    $"{AppInfo.DisplayName} 앱에 문제가 있어서 프로그램을 종료해야 합니다.",
                    "불편을 끼쳐드려서 죄송합니다.\n\n어떤 작업 중이었다면, 작업 중이던 정보를 잃게 될 수도 있습니다.",
                    [
                        new ErrorDialog.Choice(RestartId, "프로그램 다시 시작"),
                        new ErrorDialog.Choice(CloseId, "프로그램 닫기"),
                        .. reported ? (ErrorDialog.Choice[])[] : [new ErrorDialog.Choice(ReportId, "오류 보고 보내기", "Windows 버전과 오류 내용을 개발자에게 보내요")],
                    ],
                    cancelId: CloseId,
                    kind: ErrorDialog.Kind.Error,
                    details: ex?.ToString(),
                    logPath: FilePath);
                if (choice == ReportId && ex is not null)
                {
                    ErrorReport.Offer(ex.ToString());
                    reported = true;
                }
            }
            while (choice == ReportId);

            // Already told the user: the watchdog shouldn't report this exit a second time.
            CrashMonitor.MarkCleanExit();
            if (choice == RestartId) Restart();
        }
        catch (Exception)
        {
        }
    }

    /// <summary>Starts a fresh copy with the same arguments.</summary>
    private static void Restart()
    {
        try
        {
            if (Environment.ProcessPath is not { } exe) return;
            var psi = new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = false };
            foreach (var a in Environment.GetCommandLineArgs().Skip(1)) psi.ArgumentList.Add(a);
            System.Diagnostics.Process.Start(psi)?.Dispose();
            CrashMonitor.MarkCleanExit();
            Environment.Exit(0);
        }
        catch (Exception)
        {
        }
    }
}
