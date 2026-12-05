using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace Preview;

/// <summary>
/// Our own entry point (instead of the XAML-generated one) so the same exe can also run as the
/// small crash watchdog without starting any UI framework.
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == Watchdog.Argument) return Watchdog.Run();
        if (args.Length > 0 && args[0] == "--unregister")
        {
            // Used by the uninstaller: remove file associations without starting any UI.
            try { Shell.FileAssociation.Unregister(); } catch { }
            return 0;
        }

        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(p =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            _ = new App();
        });
        return 0;
    }
}
