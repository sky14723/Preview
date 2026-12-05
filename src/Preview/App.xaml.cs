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
        _window.Activate();

        // "Preview.exe <file or folder>" opens it directly (used later for file associations).
        var commandLine = Environment.GetCommandLineArgs();
        if (commandLine.Length > 1)
        {
            _ = _window.OpenPathAsync(commandLine[1]);
        }
    }
}
