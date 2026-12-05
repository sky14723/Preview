using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace Preview.Documents;

[StructLayout(LayoutKind.Sequential)]
internal struct RECT
{
    public int Left;
    public int Top;
    public int Right;
    public int Bottom;

    public RECT(int left, int top, int right, int bottom)
    {
        Left = left;
        Top = top;
        Right = right;
        Bottom = bottom;
    }
}

/// <summary>Shell preview handler (the component Explorer's preview pane uses).</summary>
[GeneratedComInterface]
[Guid("8895b1c6-b41f-4c1c-a562-0d564250836f")]
internal partial interface IPreviewHandler
{
    void SetWindow(nint hwnd, ref RECT prc);

    void SetRect(ref RECT prc);

    void DoPreview();

    void Unload();

    void SetFocus();

    void QueryFocus(out nint phwnd);

    [PreserveSig]
    int TranslateAccelerator(nint pmsg);
}

[GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
[Guid("b7d14566-0509-4cce-a71f-0a554233bd9b")]
internal partial interface IInitializeWithFile
{
    void Initialize(string pszFilePath, uint grfMode);
}

[GeneratedComInterface]
[Guid("7f73be3f-fb79-493c-a6c7-7ee14e245841")]
internal partial interface IInitializeWithItem
{
    void Initialize(nint psi, uint grfMode);
}

[GeneratedComInterface]
[Guid("b824b49d-22ac-4161-ac8a-9916e8fa3f7f")]
internal partial interface IInitializeWithStream
{
    void Initialize(nint pstm, uint grfMode);
}

internal static unsafe partial class ShellNative
{
    public const uint CLSCTX_LOCAL_SERVER = 0x4;
    public const uint STGM_READ = 0x0;
    public const uint STGM_SHARE_DENY_NONE = 0x40;
    public const uint ASSOCF_INIT_DEFAULTTOSTAR = 0x4;
    public const uint ASSOCF_NOTRUNCATE = 0x20;
    public const int ASSOCSTR_SHELLEXTENSION = 16;

    public const uint WS_CHILD = 0x40000000;
    public const uint WS_POPUP = 0x80000000;
    public const uint WS_EX_TOOLWINDOW = 0x00000080;

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ClientToScreen(nint hWnd, ref POINT lpPoint);
    public const uint WS_VISIBLE = 0x10000000;
    public const uint WS_CLIPCHILDREN = 0x02000000;
    public const uint WS_CLIPSIBLINGS = 0x04000000;
    public const uint SWP_NOZORDER = 0x0004;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const uint SWP_SHOWWINDOW = 0x0040;
    public const nint HWND_TOP = 0;
    public const int SW_HIDE = 0;
    public const int SW_SHOW = 5;

    public static readonly Guid IID_IPreviewHandler = new("8895b1c6-b41f-4c1c-a562-0d564250836f");
    public static readonly Guid IID_IShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");
    public const string PreviewHandlerShellEx = "{8895b1c6-b41f-4c1c-a562-0d564250836f}";

    [LibraryImport("ole32.dll")]
    public static partial int CoCreateInstance(in Guid rclsid, nint pUnkOuter, uint dwClsContext, in Guid riid, out nint ppv);

    [LibraryImport("shlwapi.dll", EntryPoint = "AssocQueryStringW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int AssocQueryString(uint flags, int str, string pszAssoc, string? pszExtra, char* pszOut, ref uint pcchOut);

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int SHCreateItemFromParsingName(string pszPath, nint pbc, in Guid riid, out nint ppv);

    [LibraryImport("shlwapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int SHCreateStreamOnFileEx(string pszFile, uint grfMode, uint dwAttributes, int fCreate, nint pstmTemplate, out nint ppstm);

    [LibraryImport("user32.dll", EntryPoint = "CreateWindowExW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    public static partial nint CreateWindowEx(uint dwExStyle, string lpClassName, string? lpWindowName, uint dwStyle, int x, int y, int nWidth, int nHeight, nint hWndParent, nint hMenu, nint hInstance, nint lpParam);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DestroyWindow(nint hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ShowWindow(nint hWnd, int nCmdShow);

    /// <summary>CLSID of the preview handler registered for an extension, or null.</summary>
    public static Guid? FindPreviewHandler(string extension)
    {
        char* buffer = stackalloc char[64];
        uint length = 64;
        int hr = AssocQueryString(ASSOCF_INIT_DEFAULTTOSTAR | ASSOCF_NOTRUNCATE, ASSOCSTR_SHELLEXTENSION, extension, PreviewHandlerShellEx, buffer, ref length);
        if (hr < 0 || length == 0) return null;
        return Guid.TryParse(new string(buffer), out var clsid) ? clsid : null;
    }
}
