using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Preview.Shell;

/// <summary>The app Windows opens a file type with (e.g. 메모장), and opening a file there.</summary>
public static unsafe partial class DefaultApp
{
    public sealed record Info(string? Executable, string? Name, bool IsPreview);

    [StructLayout(LayoutKind.Sequential)]
    private struct OPENASINFO
    {
        public char* pcszFile;
        public char* pcszClass;
        public int oaifInFlags;
    }

    [LibraryImport("shell32.dll")]
    private static partial int SHOpenWithDialog(nint hwnd, OPENASINFO* info);

    public static Info For(string path)
    {
        string ext = Path.GetExtension(path);
        if (string.IsNullOrEmpty(ext)) return new Info(null, null, false);
        string? exe = Query(ext, 2);   // ASSOCSTR_EXECUTABLE
        string? name = Query(ext, 4);  // ASSOCSTR_FRIENDLYAPPNAME
        bool self = exe is not null && (string.Equals(Path.GetFileName(exe), "Preview.exe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(exe, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase));
        return new Info(exe, name, self);
    }

    private static string? Query(string ext, int what)
    {
        try
        {
            char* buffer = stackalloc char[1024];
            uint length = 1024;
            // ASSOCF_NOTRUNCATE | ASSOCF_INIT_IGNOREUNKNOWN
            int hr = Documents.ShellNative.AssocQueryString(0x20 | 0x400, what, ext, "open", buffer, ref length);
            if (hr < 0 || length == 0) return null;
            string value = new(buffer);
            return value.Length > 0 ? value : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Opens <paramref name="path"/> in its default app; if that is Preview itself (or there is none),
    /// shows Windows' "open with" picker instead.</summary>
    public static void Open(string path, nint owner)
    {
        var info = For(path);
        try
        {
            if (info.Executable is not null && !info.IsPreview)
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
                return;
            }
        }
        catch
        {
        }

        PickAndOpen(path, owner);
    }

    /// <summary>Windows' "다른 앱 선택" window for this file.</summary>
    public static void PickAndOpen(string path, nint owner)
    {
        try
        {
            fixed (char* file = path)
            {
                var info = new OPENASINFO { pcszFile = file, oaifInFlags = 0x1 | 0x4 }; // OAIF_ALLOW_REGISTRATION | OAIF_EXEC
                if (SHOpenWithDialog(owner, &info) >= 0) return;
            }
        }
        catch
        {
        }

        try
        {
            Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "notepad.exe"), $"\"{path}\"") { UseShellExecute = false })?.Dispose();
        }
        catch
        {
        }
    }
}
