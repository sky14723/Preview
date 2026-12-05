using Microsoft.UI.Xaml;

namespace Preview;

public partial class App : Application
{
    private static readonly List<Window> s_windows = [];
    private MainWindow? _window;

    /// <summary>Keeps extra windows alive until they close. The app exits when the last window closes.</summary>
    public static void Track(Window window)
    {
        s_windows.Add(window);
        window.Closed += (_, _) => s_windows.Remove(window);
    }

    /// <summary>"Preview.exe --viewer &lt;file&gt;": a viewer window in its own process.</summary>
    public const string ViewerArgument = "--viewer";

    /// <summary>Starts a viewer window for <paramref name="path"/> as a new process. False if that failed.</summary>
    public const string EditArgument = "--edit";

    public static bool LaunchViewerProcess(string path, bool edit = false)
    {
        try
        {
            if (Environment.ProcessPath is not { } exe) return false;
            var psi = new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = false };
            psi.ArgumentList.Add(ViewerArgument);
            psi.ArgumentList.Add(path);
            if (edit) psi.ArgumentList.Add(EditArgument);
            using var process = System.Diagnostics.Process.Start(psi);
            if (process is null) return false;
            Native.AllowSetForegroundWindow(process.Id);
            return true;
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"viewer process start failed: {ex.Message}");
            return false;
        }
    }

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            CrashLog.Write(e.Exception);
            e.Handled = CrashLog.ShowAndContinue(e.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            var ex = e.ExceptionObject as Exception;
            CrashLog.Write(ex);
            CrashMonitor.NoteFatal(ex?.GetType().Name + ": " + ex?.Message);
            if (e.IsTerminating) CrashLog.ShowFatal(ex);
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            CrashLog.Write(e.Exception);
            e.SetObserved();
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var commandLine = Environment.GetCommandLineArgs();

        // "Preview.exe --update" (시작 메뉴의 "미리보기 업데이트"): just the update window.
        if (commandLine.Length > 1 && commandLine[1] == Update.UpdateWindow.Argument)
        {
            CrashMonitor.Start(commandLine.Skip(1).ToArray());
            Watchdog.EnsureRunning();
            Update.UpdateWindow.Open();
            return;
        }

        bool viewerProcess = commandLine.Length > 2 && commandLine[1] == ViewerArgument;

        // Songs play in the music player window. If one is already running, hand the song to it.
        string? song = viewerProcess
            ? (commandLine.Length > 3 && commandLine[3] == EditArgument ? null : commandLine[2])
            : commandLine.Length > 1 ? commandLine[1] : null;
        if (song is not null && Music.MusicPlayerWindow.IsAudio(song) && File.Exists(song))
        {
            if (Music.MusicPipe.TrySend(song))
            {
                Exit();
                return;
            }

            CrashMonitor.Start(commandLine.Skip(1).ToArray());
            Watchdog.EnsureRunning();
            Music.MusicPlayerWindow.Open(song);
            return;
        }

        // Viewer windows started from the list don't repeat the "last run crashed" notice:
        // the watchdog already reported it, and the list window owns that message.
        var previousCrash = CrashMonitor.Start(commandLine.Skip(1).ToArray());
        if (viewerProcess) previousCrash = null;
        Watchdog.EnsureRunning();
        _window = new MainWindow(viewerWindow: viewerProcess);

        // "Preview.exe <file>" is how Windows starts us for a file association:
        // go straight to the viewer. Otherwise start in the explorer-style browser.
        if (viewerProcess)
        {
            if (commandLine.Length > 3 && commandLine[3] == EditArgument) _ = _window.OpenForEditAsync(commandLine[2]);
            else _ = _window.OpenPathAsync(commandLine[2]);
        }
        else if (commandLine.Length > 1)
        {
            _ = _window.OpenPathAsync(commandLine[1]);
        }
        else
        {
            _window.ShowBrowser();
        }

        _window.Activate();
        if (viewerProcess) _window.BringToFront();
        if (previousCrash is not null) _window.ShowPreviousCrash(previousCrash);
        else if (!viewerProcess) _window.CheckForUpdateLater();

        // Keep "Open with" pointing at this copy if the app folder was moved.
        _ = Task.Run(Shell.FileAssociation.RefreshIfRegistered);
    }
}
