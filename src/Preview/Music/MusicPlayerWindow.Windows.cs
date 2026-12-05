using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.Win32;
using Windows.Graphics;

namespace Preview.Music;

/// <summary>
/// Winamp-style separate windows: equalizer, play list, lyrics and song info each have a window
/// of their own. Drop one against an edge of the player (or of a window already stuck to it) and
/// it sticks there and follows the player; drag it away and it stays where you put it.
/// </summary>
public sealed partial class MusicPlayerWindow
{
    private enum Edge { None, Bottom, Right, Left, Top }

    private sealed class Side
    {
        public required string Name;
        public required string Title;
        public required ToggleButton Toggle;
        public required Func<FrameworkElement> Build;
        public Window? Window;
        public bool Open;
        public Edge Edge;           // None = free
        public Side? Anchor;        // null with an edge = the player
        public int Offset;          // along the edge, physical pixels (Left/Right: down; Top/Bottom: right)
        public double Width;        // DIPs, own size; Top/Bottom docked windows take the anchor's width
        public double Height;
        public int? FreeX, FreeY;   // last free position, physical pixels
    }

    private readonly List<Side> _sides = [];
    private Side _eqSide = null!, _listSide = null!, _lyricsSide = null!, _infoSide = null!;
    private bool _layingOut;
    private bool _closingAll;
    private bool _sidesRestored;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _dockTimer;
    private Side? _movedSide;

    // Lyrics and song-info content live in their windows; they're filled even while closed.
    private readonly StackPanel _lyricsPanel = new() { Padding = new Thickness(0, 40, 0, 40), Spacing = 8 };
    private ScrollViewer _lyricsScroller = null!;
    private readonly Grid _detailsGrid = new() { ColumnSpacing = 14, RowSpacing = 4 };
    private readonly Microsoft.UI.Xaml.Controls.Image _infoArt = new() { Stretch = Microsoft.UI.Xaml.Media.Stretch.Uniform, MaxHeight = 220, HorizontalAlignment = HorizontalAlignment.Center };

    private PlaylistWindow? PlaylistWin => _listSide?.Window as PlaylistWindow;

    private bool LyricsVisible => _lyricsSide?.Open == true;

    private void InitSideWindows(RegistryKey? key)
    {
        _detailsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _detailsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _eqSide = AddSide("Eq", "이퀄라이저 · 음향 효과", EqToggle, 420, 440, Edge.Bottom, null, BuildEqualizerWindowContent);
        _listSide = AddSide("Playlist", "재생 목록", ListToggle, 420, 320, Edge.Bottom, _eqSide, () => null!);
        _lyricsSide = AddSide("Lyrics", "가사", LyricsToggle, 340, 300, Edge.Right, null, BuildLyricsContent);
        _infoSide = AddSide("Info", "곡 정보", InfoToggle, 340, 360, Edge.Bottom, _lyricsSide, BuildInfoContent);

        foreach (var side in _sides) LoadSide(side, key);

        AppWindow.Changed += (_, args) =>
        {
            if ((args.DidPositionChange || args.DidSizeChange) && !_layingOut) LayoutDocked();
            if (args.DidVisibilityChange && !AppWindow.IsVisible) HideSides();
        };

        Activated += (_, _) =>
        {
            // First show: open the windows that were open last time.
            if (_sidesRestored) return;
            _sidesRestored = true;
            foreach (var side in _sides.Where(s => s.Open).ToList())
            {
                side.Open = false;
                SetSide(side, true);
            }
        };
    }

    private Side AddSide(string name, string title, ToggleButton toggle, double w, double h, Edge edge, Side? anchor, Func<FrameworkElement> build)
    {
        var side = new Side { Name = name, Title = title, Toggle = toggle, Build = build, Width = w, Height = h, Edge = edge, Anchor = anchor };
        _sides.Add(side);
        return side;
    }

    // ---- Settings -------------------------------------------------------------------------------

    // "open;edge;anchor;offset;width;height;freeX;freeY"
    private void LoadSide(Side side, RegistryKey? key)
    {
        side.Open = side == _listSide; // the play list is open the first time
        try
        {
            if (key?.GetValue("Window" + side.Name) is not string value) return;
            var p = value.Split(';');
            if (p.Length < 8) return;
            side.Open = p[0] == "1";
            if (Enum.TryParse<Edge>(p[1], out var edge)) side.Edge = edge;
            side.Anchor = _sides.FirstOrDefault(s => s.Name == p[2] && s != side);
            if (int.TryParse(p[3], out var offset)) side.Offset = offset;
            if (double.TryParse(p[4], NumberStyles.Float, CultureInfo.InvariantCulture, out var w) && w >= 150) side.Width = w;
            if (double.TryParse(p[5], NumberStyles.Float, CultureInfo.InvariantCulture, out var h) && h >= 100) side.Height = h;
            if (int.TryParse(p[6], out var x) && int.TryParse(p[7], out var y)) (side.FreeX, side.FreeY) = (x, y);
        }
        catch
        {
        }

        // Never keep an anchor that leads back to itself.
        if (AnchorsTo(side.Anchor, side)) side.Anchor = null;
    }

    private void SaveSides(RegistryKey key)
    {
        if (_closingAll || _sides.Count == 0) return;
        foreach (var side in _sides)
        {
            string value = string.Join(';',
                side.Open ? "1" : "0",
                side.Edge.ToString(),
                side.Anchor?.Name ?? "Player",
                side.Offset.ToString(CultureInfo.InvariantCulture),
                side.Width.ToString("0", CultureInfo.InvariantCulture),
                side.Height.ToString("0", CultureInfo.InvariantCulture),
                (side.FreeX ?? int.MinValue).ToString(CultureInfo.InvariantCulture),
                (side.FreeY ?? int.MinValue).ToString(CultureInfo.InvariantCulture));
            key.SetValue("Window" + side.Name, value, RegistryValueKind.String);
        }
    }

    // ---- Opening and closing ------------------------------------------------------------------

    private void SetPlaylistWindow(bool open) => SetSide(_listSide, open);

    private void SetEqualizerWindow(bool open) => SetSide(_eqSide, open);

    private void SetLyricsWindow(bool open) => SetSide(_lyricsSide, open);

    private void SetInfoWindow(bool open) => SetSide(_infoSide, open);

    private void Eq_Click(object sender, RoutedEventArgs e) => SetEqualizerWindow(EqToggle.IsChecked == true);

    private void Info_Click(object sender, RoutedEventArgs e) => SetInfoWindow(InfoToggle.IsChecked == true);

    private void SetSide(Side side, bool open)
    {
        side.Toggle.IsChecked = open;
        if (open == side.Open && (!open || side.Window is not null)) return;
        side.Open = open;

        if (!open)
        {
            try { side.Window?.AppWindow.Hide(); } catch { }
            LayoutDocked();
            SaveSettings();
            return;
        }

        try
        {
            side.Window ??= CreateSide(side);
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"music window {side.Name}: {ex}");
            side.Open = false;
            side.Toggle.IsChecked = false;
            return;
        }

        if (side == _listSide && _currentTrack is { } t) PlaylistWin?.ScrollTo(t);
        if (side == _lyricsSide) _lyricIndex = -2;
        if (!AppWindow.IsVisible || _mini) return; // in the tray or mini: shown again with the full player

        var w = side.Window;
        double scale = ScaleOf(w);
        if (side.Edge == Edge.None && side.FreeX is int x && side.FreeY is int y && x != int.MinValue)
            w.AppWindow.MoveAndResize(new RectInt32(x, y, (int)(side.Width * scale), (int)(side.Height * scale)));
        else if (side.Edge == Edge.None)
            side.Edge = Edge.Bottom; // never placed: start under the player

        try
        {
            w.AppWindow.Show(false);
        }
        catch
        {
        }

        LayoutDocked();
        SaveSettings();
    }

    private Window CreateSide(Side side)
    {
        Window w;
        if (side == _listSide)
        {
            w = new PlaylistWindow(this, _tracks);
        }
        else
        {
            w = new Window();
            var root = new Grid
            {
                RequestedTheme = ElementTheme.Dark,
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x1C, 0x1C, 0x20)),
            };
            root.Children.Add(side.Build());
            root.PreviewKeyDown += (_, e) =>
            {
                bool inSlider = FocusManager.GetFocusedElement(root.XamlRoot) is Slider;
                e.Handled = HandleKey(e.Key, inList: false, inSlider: inSlider);
            };
            w.Content = root;
        }

        w.Title = side.Title;
        AddSideTitleBar(w, side);
        BlockMaximize(w);
        try
        {
            w.AppWindow.TitleBar.PreferredTheme = TitleBarTheme.Dark;
            w.AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Collapsed;
            if (File.Exists(AppInfo.IconPath)) w.AppWindow.SetIcon(AppInfo.IconPath);
            w.AppWindow.IsShownInSwitchers = false; // only the player shows on the taskbar
            if (w.AppWindow.Presenter is OverlappedPresenter p)
            {
                p.IsMinimizable = false;
                p.IsMaximizable = false;
                p.IsAlwaysOnTop = PinToggle.IsChecked == true;
            }

            double scale = ScaleOf(w);
            w.AppWindow.Resize(new SizeInt32((int)(side.Width * scale), (int)(side.Height * scale)));
        }
        catch
        {
        }

        // X on one of these just hides it; the player decides when they really close.
        w.AppWindow.Closing += (_, args) =>
        {
            if (_closingAll) return;
            args.Cancel = true;
            SetSide(side, false);
        };

        w.AppWindow.Changed += (_, args) =>
        {
            if (_layingOut || !side.Open || !w.AppWindow.IsVisible) return;
            if (args.DidSizeChange)
            {
                double scale = ScaleOf(w);
                side.Height = w.AppWindow.Size.Height / scale;
                if (side.Edge is not (Edge.Top or Edge.Bottom)) side.Width = w.AppWindow.Size.Width / scale;
            }

            if (args.DidPositionChange && !args.DidSizeChange)
            {
                // Dragged by the user: it comes loose now, and may stick again where it's dropped.
                side.Edge = Edge.None;
                _movedSide = side;
                _dockTimer ??= CreateDockTimer();
                _dockTimer.Stop();
                _dockTimer.Start();
            }

            // Windows stuck to this one move along with it.
            LayoutDocked();
        };

        App.Track(w);
        return w;
    }

    /// <summary>
    /// Same look as the player: no system caption buttons (WinUI's are hidden by a collapsed title
    /// bar), our own title row with the icon, the window's name and an X that hides the window.
    /// </summary>
    private void AddSideTitleBar(Window w, Side side)
    {
        var content = w.Content as UIElement;
        w.Content = null;

        var root = new Grid
        {
            RequestedTheme = ElementTheme.Dark,
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0x1C, 0x1C, 0x20)),
        };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var bar = new Grid { Height = 32 };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var drag = new Grid { Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent), ColumnSpacing = 8 };
        drag.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        drag.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        string png = Path.Combine(AppContext.BaseDirectory, "Assets", "Preview.png");
        var icon = new Image { Width = 14, Height = 14, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        if (File.Exists(png)) icon.Source = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(png));
        var title = new TextBlock { Text = side.Title, FontSize = 12, Opacity = 0.8, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        Grid.SetColumn(title, 1);
        drag.Children.Add(icon);
        drag.Children.Add(title);
        drag.PointerPressed += (_, e) =>
        {
            try
            {
                if (!e.GetCurrentPoint(drag).Properties.IsLeftButtonPressed) return;
                ReleaseCapture();
                SendMessage(Microsoft.UI.Win32Interop.GetWindowFromWindowId(w.AppWindow.Id), 0x00A1 /* WM_NCLBUTTONDOWN */, 2 /* HTCAPTION */, 0);
            }
            catch
            {
            }
        };
        bar.Children.Add(drag);

        var close = new Button
        {
            Width = 40,
            Height = 28,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 2, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
            Content = new FontIcon { Glyph = "\uE8BB", FontSize = 10 },
        };
        ToolTipService.SetToolTip(close, "닫기");
        close.Click += (_, _) => SetSide(side, false);
        Grid.SetColumn(close, 1);
        bar.Children.Add(close);

        root.Children.Add(bar);
        if (content is not null)
        {
            Grid.SetRow((FrameworkElement)content, 1);
            root.Children.Add(content);
        }

        w.Content = root;
        try
        {
            w.ExtendsContentIntoTitleBar = true;
            w.SetTitleBar(drag);
        }
        catch
        {
        }
    }

    private Microsoft.UI.Dispatching.DispatcherQueueTimer CreateDockTimer()
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(300);
        timer.IsRepeating = false;
        timer.Tick += (_, _) =>
        {
            if (_movedSide is not { } side) return;
            _movedSide = null;
            TrySnap(side);
            LayoutDocked();
            SaveSettings();
        };
        return timer;
    }

    private void HideSides()
    {
        foreach (var side in _sides)
        {
            try { side.Window?.AppWindow.Hide(); } catch { }
        }
    }

    /// <summary>After the player comes back from the tray: show the windows that were open.</summary>
    private void ShowOpenSides()
    {
        if (_mini) return;
        foreach (var side in _sides.Where(s => s.Open))
        {
            try
            {
                side.Window ??= CreateSide(side);
                side.Window.AppWindow.Show(false);
            }
            catch
            {
            }
        }

        LayoutDocked();
    }

    private void CloseSides()
    {
        SaveSettings();
        _closingAll = true;
        foreach (var side in _sides)
        {
            try { side.Window?.Close(); } catch { }
            side.Window = null;
        }
    }

    private void ApplyPinToSides()
    {
        foreach (var side in _sides)
        {
            if (side.Window?.AppWindow.Presenter is OverlappedPresenter p) p.IsAlwaysOnTop = PinToggle.IsChecked == true;
        }
    }

    // ---- Content of the lyrics and song-info windows --------------------------------------------

    private FrameworkElement BuildLyricsContent()
    {
        _lyricsScroller = new ScrollViewer
        {
            Padding = new Thickness(20, 12, 20, 12),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = _lyricsPanel,
        };
        return _lyricsScroller;
    }

    private FrameworkElement BuildInfoContent()
    {
        var panel = new StackPanel { Spacing = 14, Padding = new Thickness(18, 14, 18, 18) };
        panel.Children.Add(_infoArt);
        panel.Children.Add(_detailsGrid);
        return new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = panel };
    }

    private FrameworkElement BuildEqualizerWindowContent()
    {
        var panel = BuildEqualizerPanel();
        panel.Margin = new Thickness(16, 10, 16, 10);
        return new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Auto,
            Content = panel,
        };
    }

    // ---- Sticking together -----------------------------------------------------------------------

    /// <summary>True if following <paramref name="from"/>'s anchors reaches <paramref name="target"/>.</summary>
    private static bool AnchorsTo(Side? from, Side target)
    {
        for (int guard = 0; from is not null && guard < 10; guard++, from = from.Edge == Edge.None ? null : from.Anchor)
        {
            if (from == target) return true;
        }

        return false;
    }

    /// <summary>Moves every stuck window to its place next to what it's stuck to.</summary>
    private void LayoutDocked()
    {
        if (_layingOut || !AppWindow.IsVisible || _mini || _sides.Count == 0) return;
        _layingOut = true;
        try
        {
            var placed = new Dictionary<Side, RectInt32>();
            var player = VisibleBounds(this);
            foreach (var side in _sides) Place(side, player, placed, 0);
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"music layout: {ex.Message}");
        }
        finally
        {
            _layingOut = false;
        }
    }

    /// <summary>Places <paramref name="side"/> (and what it hangs on first) and returns its visible bounds.</summary>
    private RectInt32? Place(Side side, RectInt32 player, Dictionary<Side, RectInt32> placed, int depth)
    {
        if (placed.TryGetValue(side, out var done)) return done;
        if (!side.Open || side.Window is not { } w || depth > 8) return null;

        if (side.Edge == Edge.None)
        {
            var free = VisibleBounds(w);
            placed[side] = free;
            return free;
        }

        // Hanging on a closed window: hang where that one would have hung.
        var anchor = side.Anchor;
        var edge = side.Edge;
        while (anchor is { Open: false } closed)
        {
            if (closed.Edge == Edge.None) break;
            anchor = closed.Anchor;
        }

        RectInt32 a = player;
        if (anchor is { Open: true })
        {
            if (Place(anchor, player, placed, depth + 1) is not { } r) return null;
            a = r;
        }
        else if (anchor is not null)
        {
            // A closed, free window: stay put.
            var free = VisibleBounds(w);
            placed[side] = free;
            return free;
        }

        double scale = ScaleOf(w);
        int width = edge is Edge.Top or Edge.Bottom ? a.Width : (int)Math.Round(side.Width * scale);
        int height = (int)Math.Round(side.Height * scale);
        var target = edge switch
        {
            Edge.Bottom => new RectInt32(a.X + side.Offset, a.Y + a.Height, width, height),
            Edge.Top => new RectInt32(a.X + side.Offset, a.Y - height, width, height),
            Edge.Right => new RectInt32(a.X + a.Width, a.Y + side.Offset, width, height),
            _ => new RectInt32(a.X - width, a.Y + side.Offset, width, height),
        };
        if (edge is Edge.Top or Edge.Bottom) target.X = a.X; // same width, lined up

        var (padLeft, padTop, padRight, padBottom) = FramePadding(w);
        var outer = new RectInt32(target.X - padLeft, target.Y - padTop, target.Width + padLeft + padRight, target.Height + padTop + padBottom);
        var pos = w.AppWindow.Position;
        var size = w.AppWindow.Size;
        if (pos.X != outer.X || pos.Y != outer.Y || size.Width != outer.Width || size.Height != outer.Height)
            w.AppWindow.MoveAndResize(outer);
        if (!w.AppWindow.IsVisible) w.AppWindow.Show(false);

        placed[side] = target;
        return target;
    }

    /// <summary>Sticks a dropped window to the nearest edge of the player or of another open window.</summary>
    private void TrySnap(Side moved)
    {
        if (moved.Window is not { } w) return;
        var r = VisibleBounds(w);
        int tolerance = (int)(20 * ScaleOf(w));

        var candidates = new List<(Side? Side, RectInt32 Rect)> { (null, VisibleBounds(this)) };
        foreach (var s in _sides)
        {
            if (s == moved || !s.Open || s.Window is null || AnchorsTo(s, moved)) continue;
            candidates.Add((s, VisibleBounds(s.Window)));
        }

        (Side? Side, Edge Edge, int Offset, int Distance) best = (null, Edge.None, 0, int.MaxValue);
        foreach (var (s, t) in candidates)
        {
            bool overlapX = r.X < t.X + t.Width && t.X < r.X + r.Width;
            bool overlapY = r.Y < t.Y + t.Height && t.Y < r.Y + r.Height;
            void Consider(Edge e, int distance, int offset)
            {
                if (distance <= tolerance && distance < best.Distance) best = (s, e, offset, distance);
            }

            if (overlapX) Consider(Edge.Bottom, Math.Abs(r.Y - (t.Y + t.Height)), 0);
            if (overlapX) Consider(Edge.Top, Math.Abs(r.Y + r.Height - t.Y), 0);
            if (overlapY) Consider(Edge.Right, Math.Abs(r.X - (t.X + t.Width)), SnapOffset(r.Y - t.Y, tolerance));
            if (overlapY) Consider(Edge.Left, Math.Abs(r.X + r.Width - t.X), SnapOffset(r.Y - t.Y, tolerance));
        }

        if (best.Edge == Edge.None)
        {
            moved.Edge = Edge.None;
            (moved.FreeX, moved.FreeY) = (w.AppWindow.Position.X, w.AppWindow.Position.Y);
            return;
        }

        moved.Edge = best.Edge;
        moved.Anchor = best.Side;
        moved.Offset = best.Offset;
    }

    // Close to the top edge: line the tops up exactly.
    private static int SnapOffset(int offset, int tolerance) => Math.Abs(offset) <= tolerance ? 0 : offset;

    private static double ScaleOf(Window w) =>
        Math.Max(1, Native.GetDpiForWindow(Microsoft.UI.Win32Interop.GetWindowFromWindowId(w.AppWindow.Id)) / 96.0);

    // Windows 10/11 windows have invisible resize borders; line up the visible edges, not the outer ones.
    private static RectInt32 VisibleBounds(Window w)
    {
        nint hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(w.AppWindow.Id);
        if (DwmGetWindowAttribute(hwnd, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, out var r, Marshal.SizeOf<RECT>()) == 0 && r.Right > r.Left)
            return new RectInt32(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
        return new RectInt32(w.AppWindow.Position.X, w.AppWindow.Position.Y, w.AppWindow.Size.Width, w.AppWindow.Size.Height);
    }

    private static (int Left, int Top, int Right, int Bottom) FramePadding(Window w)
    {
        var visible = VisibleBounds(w);
        var pos = w.AppWindow.Position;
        var size = w.AppWindow.Size;
        return (visible.X - pos.X, visible.Y - pos.Y, pos.X + size.Width - (visible.X + visible.Width), pos.Y + size.Height - (visible.Y + visible.Height));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out RECT value, int size);
}
