using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Preview.Music;

/// <summary>
/// A notification-area (tray) icon with its own hidden message window. Left click raises
/// <see cref="Activated"/>; right click shows a small menu built from <see cref="MenuItems"/>.
/// </summary>
internal sealed unsafe partial class TrayIcon : IDisposable
{
    private const uint WM_APP_TRAY = 0x8000 + 1;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_CONTEXTMENU = 0x007B;
    private const uint NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2;
    private const uint NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4;
    private const uint MF_STRING = 0, MF_SEPARATOR = 0x800, MF_GRAYED = 1;
    private const uint TPM_RETURNCMD = 0x100, TPM_RIGHTBUTTON = 2, TPM_BOTTOMALIGN = 0x20;
    private const uint IMAGE_ICON = 1, LR_LOADFROMFILE = 0x10;

    private static readonly string ClassName = "PreviewMusicTray";
    private static readonly uint s_taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
    private static bool s_classRegistered;
    private static TrayIcon? s_instance;

    private readonly nint _hwnd;
    private nint _icon;
    private string _tip;
    private bool _added;

    public event Action? Activated;

    /// <summary>Menu entries for right click: (text, enabled, action). Null text is a separator.</summary>
    public Func<IReadOnlyList<(string? Text, bool Enabled, Action? Action)>>? MenuItems { get; set; }

    public TrayIcon(string iconPath, string tip)
    {
        _tip = tip;
        nint module = GetModuleHandleW(null);
        if (!s_classRegistered)
        {
            fixed (char* name = ClassName)
            {
                var wc = new WNDCLASSEXW
                {
                    cbSize = (uint)sizeof(WNDCLASSEXW),
                    lpfnWndProc = &WndProc,
                    hInstance = module,
                    lpszClassName = name,
                };
                RegisterClassExW(&wc);
            }

            s_classRegistered = true;
        }

        // A hidden top-level window, not a message-only one: those don't get the TaskbarCreated broadcast.
        _hwnd = CreateWindowExW(0, ClassName, ClassName, 0, 0, 0, 0, 0, 0, 0, module, 0);
        s_instance = this;

        int size = GetSystemMetrics(49 /* SM_CXSMICON */);
        if (File.Exists(iconPath)) _icon = LoadImageW(0, iconPath, IMAGE_ICON, size, size, LR_LOADFROMFILE);
        Add();
    }

    public void SetTip(string tip)
    {
        _tip = tip;
        if (_added) Notify(NIM_MODIFY);
    }

    private void Add() => _added = Notify(NIM_ADD);

    private bool Notify(uint message)
    {
        var data = new NOTIFYICONDATAW
        {
            cbSize = (uint)sizeof(NOTIFYICONDATAW),
            hWnd = _hwnd,
            uID = 1,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = WM_APP_TRAY,
            hIcon = _icon,
        };
        string tip = _tip.Length > 127 ? _tip[..127] : _tip;
        tip.AsSpan().CopyTo(new Span<char>(data.szTip, 128));
        return Shell_NotifyIconW(message, &data);
    }

    private void ShowMenu()
    {
        var items = MenuItems?.Invoke();
        if (items is null || items.Count == 0) return;

        nint menu = CreatePopupMenu();
        try
        {
            for (int i = 0; i < items.Count; i++)
            {
                var (text, enabled, _) = items[i];
                if (text is null) AppendMenuW(menu, MF_SEPARATOR, 0, null);
                else AppendMenuW(menu, MF_STRING | (enabled ? 0 : MF_GRAYED), (nuint)(i + 1), text);
            }

            GetCursorPos(out var pt);
            SetForegroundWindow(_hwnd); // so the menu closes when clicking elsewhere
            int cmd = TrackPopupMenu(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON | TPM_BOTTOMALIGN, pt.X, pt.Y, 0, _hwnd, 0);
            if (cmd > 0 && cmd <= items.Count) items[cmd - 1].Action?.Invoke();
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        try
        {
            var self = s_instance;
            if (self is not null && hwnd == self._hwnd)
            {
                if (msg == WM_APP_TRAY)
                {
                    uint mouse = (uint)(lParam & 0xFFFF);
                    if (mouse is WM_LBUTTONUP or WM_LBUTTONDBLCLK) self.Activated?.Invoke();
                    else if (mouse is WM_RBUTTONUP or WM_CONTEXTMENU) self.ShowMenu();
                    return 0;
                }

                if (msg == s_taskbarCreated && s_taskbarCreated != 0)
                {
                    self.Add(); // Explorer restarted: the icon has to be added again.
                    return 0;
                }
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"tray: {ex}");
        }

        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (_added)
        {
            Notify(NIM_DELETE);
            _added = false;
        }

        if (_icon != 0)
        {
            DestroyIcon(_icon);
            _icon = 0;
        }

        if (_hwnd != 0) DestroyWindow(_hwnd);
        if (ReferenceEquals(s_instance, this)) s_instance = null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public delegate* unmanaged[Stdcall]<nint, uint, nint, nint, nint> lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public char* lpszMenuName;
        public char* lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public nint hIcon;
        public fixed char szTip[128];
        public uint dwState;
        public uint dwStateMask;
        public fixed char szInfo[256];
        public uint uVersion;
        public fixed char szInfoTitle[64];
        public uint dwInfoFlags;
        public Guid guidItem;
        public nint hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint GetModuleHandleW(string? name);

    [LibraryImport("user32.dll")]
    private static partial ushort RegisterClassExW(WNDCLASSEXW* wc);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateWindowExW(uint exStyle, string className, string windowName, uint style, int x, int y, int w, int h, nint parent, nint menu, nint instance, nint param);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(nint hwnd);

    [LibraryImport("user32.dll")]
    private static partial nint DefWindowProcW(nint hwnd, uint msg, nint wParam, nint lParam);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterWindowMessageW(string name);

    [LibraryImport("shell32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Shell_NotifyIconW(uint message, NOTIFYICONDATAW* data);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint LoadImageW(nint instance, string name, uint type, int cx, int cy, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(nint icon);

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int index);

    [LibraryImport("user32.dll")]
    private static partial nint CreatePopupMenu();

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AppendMenuW(nint menu, uint flags, nuint id, string? text);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyMenu(nint menu);

    [LibraryImport("user32.dll")]
    private static partial int TrackPopupMenu(nint menu, uint flags, int x, int y, int reserved, nint hwnd, nint rect);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(out POINT point);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint hwnd);
}
