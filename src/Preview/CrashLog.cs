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

    private const int ContinueId = 100, RestartId = 101, CloseId = 102;

    /// <summary>Tells the user and keeps the app running. Returns true when the error was handled.</summary>
    public static bool ShowAndContinue(Exception ex)
    {
        try
        {
            int choice = ErrorDialog.Show(
                AppInfo.DisplayName,
                "오류가 발생했어요",
                $"{AppInfo.DisplayName}은(는) 계속 쓸 수 있지만, 하던 작업이 있으면 저장해 두는 게 좋아요.\n\n{ex.Message}",
                [
                    new ErrorDialog.Choice(ContinueId, "계속 사용"),
                    new ErrorDialog.Choice(RestartId, "다시 시작"),
                ],
                cancelId: ContinueId,
                kind: ErrorDialog.Kind.Warning,
                details: ex.ToString(),
                logPath: FilePath);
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
            int choice = ErrorDialog.Show(
                AppInfo.DisplayName,
                $"{AppInfo.DisplayName}이(가) 작동을 멈췄어요",
                "문제가 생겨서 프로그램을 닫아야 해요. 같은 문제가 계속되면 아래 오류 기록을 알려 주세요." + (ex is null ? string.Empty : $"\n\n{ex.Message}"),
                [
                    new ErrorDialog.Choice(RestartId, "프로그램 다시 시작"),
                    new ErrorDialog.Choice(CloseId, "프로그램 닫기"),
                ],
                cancelId: CloseId,
                kind: ErrorDialog.Kind.Error,
                details: ex?.ToString(),
                logPath: FilePath);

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
