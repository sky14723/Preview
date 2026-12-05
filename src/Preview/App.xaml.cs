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
        var previousCrash = CrashMonitor.Start();
        Watchdog.EnsureRunning();
        _window = new MainWindow();

        // "Preview.exe <file>" is how Windows starts us for a file association:
        // go straight to the viewer. Otherwise start in the explorer-style browser.
        var commandLine = Environment.GetCommandLineArgs();
        if (commandLine.Length > 1)
        {
            _ = _window.OpenPathAsync(commandLine[1]);
        }
        else
        {
            _window.ShowBrowser();
        }

        _window.Activate();
        if (previousCrash is not null) _window.ShowPreviousCrash(previousCrash);

        // Keep "Open with" pointing at this copy if the app folder was moved.
        _ = Task.Run(Shell.FileAssociation.RefreshIfRegistered);
    }
}
