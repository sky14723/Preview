using System.Runtime.InteropServices;

namespace Preview.Music;

/// <summary>
/// Previous / play-pause / next buttons in the taskbar thumbnail (ITaskbarList3 thumb bar).
/// The buttons are added when Explorer says the taskbar button exists, and clicks arrive as
/// WM_COMMAND through the player's window subclass.
/// </summary>
public sealed partial class MusicPlayerWindow
{
    private const uint ThumbPrevious = 1, ThumbPlay = 2, ThumbNext = 3;
    private const uint THB_ICON = 0x2, THB_TOOLTIP = 0x4, THB_FLAGS = 0x8;
    private const int THBN_CLICKED = 0x1800;
    private const uint WM_COMMAND = 0x0111;

    private static uint s_taskbarCreatedMessage;
    private nint _taskbar;             // ITaskbarList3*
    private bool _thumbButtonsAdded;
    private nint _iconPrevious, _iconPlay, _iconPause, _iconNext;

    private static void RegisterTaskbarMessage()
    {
        try
        {
            if (s_taskbarCreatedMessage == 0) s_taskbarCreatedMessage = RegisterWindowMessageW("TaskbarButtonCreated");
        }
        catch
        {
        }
    }

    /// <summary>Called from the window subclass; true when the message was ours.</summary>
    private static bool HandleTaskbarMessage(uint msg, nint wParam)
    {
        var self = s_current;
        if (self is null) return false;
        try
        {
            if (msg == s_taskbarCreatedMessage && msg != 0)
            {
                self._thumbButtonsAdded = false;
                self.AddTaskbarButtons();
                return false; // let the default handling see it too
            }

            if (msg == WM_COMMAND && ((int)wParam >> 16 & 0xFFFF) == THBN_CLICKED)
            {
                switch ((uint)wParam & 0xFFFF)
                {
                    case ThumbPrevious: self.Previous(); return true;
                    case ThumbPlay: self.TogglePlay(); return true;
                    case ThumbNext: self.Next(manual: true); return true;
                }
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"taskbar buttons: {ex.Message}");
        }

        return false;
    }

    private unsafe void AddTaskbarButtons()
    {
        if (_thumbButtonsAdded) return;
        nint hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        if (_taskbar == 0)
        {
            Guid clsid = new("56FDF344-FD6D-11d0-958A-006097C9A090");
            Guid iid = new("ea1afb91-9e28-4b86-90e9-9e9f8a5eefaf");
            nint list;
            if (CoCreateInstance(&clsid, 0, 1 /* CLSCTX_INPROC_SERVER */, &iid, &list) < 0 || list == 0) return;
            if (Call(list, 3) < 0) // HrInit
            {
                Marshal.Release(list);
                return;
            }

            _taskbar = list;
        }

        if (_iconPlay == 0)
        {
            int size = Math.Max(16, GetSystemMetrics(49 /* SM_CXSMICON */));
            _iconPrevious = MakeIcon(size, (x, y) => (x >= 0.16f && x <= 0.28f && y >= 0.2f && y <= 0.8f) || InTriangle(x, y, 0.84f, 0.2f, 0.84f, 0.8f, 0.32f, 0.5f));
            _iconNext = MakeIcon(size, (x, y) => (x >= 0.72f && x <= 0.84f && y >= 0.2f && y <= 0.8f) || InTriangle(x, y, 0.16f, 0.2f, 0.16f, 0.8f, 0.68f, 0.5f));
            _iconPlay = MakeIcon(size, (x, y) => InTriangle(x, y, 0.24f, 0.14f, 0.24f, 0.86f, 0.86f, 0.5f));
            _iconPause = MakeIcon(size, (x, y) => y >= 0.18f && y <= 0.82f && ((x >= 0.22f && x <= 0.42f) || (x >= 0.58f && x <= 0.78f)));
        }

        var buttons = stackalloc THUMBBUTTON[3];
        Fill(ref buttons[0], ThumbPrevious, _iconPrevious, "이전 곡");
        Fill(ref buttons[1], ThumbPlay, _player.IsPlaying ? _iconPause : _iconPlay, _player.IsPlaying ? "일시 정지" : "재생");
        Fill(ref buttons[2], ThumbNext, _iconNext, "다음 곡");
        // ThumbBarAddButtons is slot 15.
        int hr = ((delegate* unmanaged[Stdcall]<nint, nint, uint, THUMBBUTTON*, int>)(*(void***)_taskbar)[15])(_taskbar, hwnd, 3, buttons);
        _thumbButtonsAdded = hr >= 0;
    }

    private unsafe void UpdateTaskbarButtons()
    {
        if (!_thumbButtonsAdded || _taskbar == 0) return;
        try
        {
            nint hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id);
            var button = stackalloc THUMBBUTTON[1];
            Fill(ref button[0], ThumbPlay, _player.IsPlaying ? _iconPause : _iconPlay, _player.IsPlaying ? "일시 정지" : "재생");
            // ThumbBarUpdateButtons is slot 16.
            _ = ((delegate* unmanaged[Stdcall]<nint, nint, uint, THUMBBUTTON*, int>)(*(void***)_taskbar)[16])(_taskbar, hwnd, 1, button);
        }
        catch
        {
        }
    }

    private void RemoveTaskbarButtons()
    {
        if (_taskbar != 0)
        {
            Marshal.Release(_taskbar);
            _taskbar = 0;
        }

        foreach (nint icon in new[] { _iconPrevious, _iconPlay, _iconPause, _iconNext })
        {
            if (icon != 0) DestroyIcon(icon);
        }

        _iconPrevious = _iconPlay = _iconPause = _iconNext = 0;
        _thumbButtonsAdded = false;
    }

    private static unsafe void Fill(ref THUMBBUTTON b, uint id, nint icon, string tip)
    {
        b.dwMask = THB_ICON | THB_TOOLTIP | THB_FLAGS;
        b.iId = id;
        b.hIcon = icon;
        b.dwFlags = 0; // THBF_ENABLED
        fixed (char* dst = b.szTip)
        {
            int n = Math.Min(tip.Length, 259);
            tip.AsSpan(0, n).CopyTo(new Span<char>(dst, 260));
            dst[n] = '\0';
        }
    }

    private static unsafe int Call(nint obj, int slot) =>
        ((delegate* unmanaged[Stdcall]<nint, int>)(*(void***)obj)[slot])(obj);

    private static bool InTriangle(float px, float py, float ax, float ay, float bx, float by, float cx, float cy)
    {
        float d1 = (px - bx) * (ay - by) - (ax - bx) * (py - by);
        float d2 = (px - cx) * (by - cy) - (bx - cx) * (py - cy);
        float d3 = (px - ax) * (cy - ay) - (cx - ax) * (py - ay);
        bool neg = d1 < 0 || d2 < 0 || d3 < 0;
        bool pos = d1 > 0 || d2 > 0 || d3 > 0;
        return !(neg && pos);
    }

    /// <summary>A white, anti-aliased icon drawn from a shape test in 0..1 coordinates.</summary>
    private static unsafe nint MakeIcon(int size, Func<float, float, bool> inside)
    {
        var header = new BITMAPINFOHEADER { biSize = (uint)sizeof(BITMAPINFOHEADER), biWidth = size, biHeight = -size, biPlanes = 1, biBitCount = 32 };
        void* bits;
        nint color = CreateDIBSection(0, &header, 0, &bits, 0, 0);
        if (color == 0) return 0;
        uint* px = (uint*)bits;
        const int ss = 4;
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                int hits = 0;
                for (int sy = 0; sy < ss; sy++)
                {
                    for (int sx = 0; sx < ss; sx++)
                    {
                        if (inside((x + (sx + 0.5f) / ss) / size, (y + (sy + 0.5f) / ss) / size)) hits++;
                    }
                }

                uint a = (uint)(hits * 255 / (ss * ss));
                px[y * size + x] = (a << 24) | 0x00FFFFFF;
            }
        }

        int stride = (size + 15) / 16 * 2;
        var maskBits = new byte[stride * size];
        nint mask;
        fixed (byte* m = maskBits) mask = CreateBitmap(size, size, 1, 1, m);
        var info = new ICONINFO { fIcon = 1, hbmMask = mask, hbmColor = color };
        nint icon = CreateIconIndirect(&info);
        DeleteObject(color);
        DeleteObject(mask);
        return icon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct THUMBBUTTON
    {
        public uint dwMask;
        public uint iId;
        public uint iBitmap;
        public nint hIcon;
        public fixed char szTip[260];
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public int fIcon;
        public int xHotspot;
        public int yHotspot;
        public nint hbmMask;
        public nint hbmColor;
    }

    [LibraryImport("ole32.dll")]
    private static unsafe partial int CoCreateInstance(Guid* clsid, nint outer, uint context, Guid* iid, nint* result);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterWindowMessageW(string name);

    [LibraryImport("user32.dll")]
    private static partial int GetSystemMetrics(int index);

    [LibraryImport("user32.dll")]
    private static unsafe partial nint CreateIconIndirect(ICONINFO* info);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(nint icon);

    [LibraryImport("gdi32.dll")]
    private static unsafe partial nint CreateDIBSection(nint dc, BITMAPINFOHEADER* info, uint usage, void** bits, nint section, uint offset);

    [LibraryImport("gdi32.dll")]
    private static unsafe partial nint CreateBitmap(int width, int height, uint planes, uint bitCount, void* bits);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteObject(nint obj);
}
