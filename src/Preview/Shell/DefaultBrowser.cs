using System.Diagnostics;
using Preview.Documents;

namespace Preview.Shell;

/// <summary>Opens a local web page in the user's default web browser (the "http" handler),
/// not in whatever app is associated with .html files.</summary>
public static unsafe class DefaultBrowser
{
    private const int ASSOCSTR_EXECUTABLE = 2;

    public static void Open(string path)
    {
        try
        {
            var exe = FindBrowser();
            if (exe is not null)
            {
                Process.Start(new ProcessStartInfo(exe, $"\"{path}\"") { UseShellExecute = false });
                return;
            }
        }
        catch
        {
            // Fall through to the shell launcher.
        }

        try
        {
            _ = Windows.System.Launcher.LaunchUriAsync(new Uri(path));
        }
        catch
        {
            try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch { }
        }
    }

    private static string? FindBrowser()
    {
        char* buffer = stackalloc char[1024];
        uint length = 1024;
        int hr = ShellNative.AssocQueryString(ShellNative.ASSOCF_NOTRUNCATE, ASSOCSTR_EXECUTABLE, "http", "open", buffer, ref length);
        if (hr < 0 || length == 0) return null;
        var exe = new string(buffer);
        return File.Exists(exe) ? exe : null;
    }
}
