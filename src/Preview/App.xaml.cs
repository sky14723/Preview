using Microsoft.UI.Xaml;

namespace Preview;

public partial class App : Application
{
    private MainWindow? _window;

    public App()
    {
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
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

        // Keep "Open with" pointing at this copy if the app folder was moved.
        _ = Task.Run(Shell.FileAssociation.RefreshIfRegistered);
    }
}
