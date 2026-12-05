using System.Runtime.InteropServices;

namespace Preview;

internal static partial class Native
{
    /// <summary>Explorer-style "natural" ordering (img2 before img10).</summary>
    [LibraryImport("shlwapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial int StrCmpLogicalW(string psz1, string psz2);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool SetForegroundWindow(nint hWnd);

    /// <summary>Lets a process we just started take the foreground (Windows blocks it otherwise).</summary>
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool AllowSetForegroundWindow(int processId);

    [LibraryImport("user32.dll")]
    internal static partial uint GetDpiForWindow(nint hwnd);

    internal const int SHCNE_ASSOCCHANGED = 0x08000000;

    [LibraryImport("shell32.dll")]
    internal static partial void SHChangeNotify(int wEventId, uint uFlags, nint dwItem1, nint dwItem2);
}

internal sealed class NaturalFileNameComparer : IComparer<string>
{
    public static readonly NaturalFileNameComparer Instance = new();

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is null) return -1;
        if (y is null) return 1;
        return Native.StrCmpLogicalW(Path.GetFileName(x), Path.GetFileName(y));
    }
}
