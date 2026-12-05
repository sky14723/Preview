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

        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(_ =>
        {
            var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(context);
            _ = new App();
        });
        return 0;
    }
}
