using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.Storage;
using Windows.System;

namespace Preview.Documents;

/// <summary>
/// Shows Office / Hancom documents inside the app using the Windows preview handler that
/// Office or Hancom Office installed (the same one Explorer's preview pane uses). The handler
/// runs in a separate Windows process, so the Word/Hangul program window never opens.
/// When no handler is installed, falls back to the document's plain text.
/// </summary>
public sealed partial class DocumentView : UserControl
{
    public static readonly string[] Extensions =
    [
        ".docx", ".docm", ".doc", ".dotx", ".rtf",
        ".pptx", ".pptm", ".ppt", ".ppsx", ".pps",
        ".xlsx", ".xlsm", ".xls",
        ".hwp", ".hwpx",
        ".odt", ".ods", ".odp",
    ];

    private static readonly StrategyBasedComWrappers s_comWrappers = new();

    private nint _parentHwnd;
    private nint _hostHwnd;
    private IPreviewHandler? _handler;
    private string? _path;
    private int _openToken;

    public DocumentView()
    {
        InitializeComponent();
        Host.SizeChanged += (_, _) => UpdateHostBounds();
    }

    public event EventHandler? BackRequested;

    public string? FilePath => _path;

    /// <summary>The top-level window handle that the preview child window is created in.</summary>
    public void AttachWindow(nint hwnd) => _parentHwnd = hwnd;

    public void UseCloseButton()
    {
        BackGlyph.Glyph = "";
        BackButton.Label = "닫기";
        ToolTipService.SetToolTip(BackButton, "닫기");
    }

    public async Task OpenAsync(string path)
    {
        Close();
        int token = ++_openToken;
        _path = path;
        StatusFile.Text = path;
        Message.Text = "불러오는 중…";

        // Let the "loading" text paint before the (possibly slow) handler starts.
        await Task.Delay(30);
        if (token != _openToken) return;

        if (TryStartPreviewHandler(path))
        {
            Message.Text = string.Empty;
            StatusMode.Text = "Windows 미리보기";
            TextToggle.IsChecked = false;
            return;
        }

        await ShowTextAsync(path, token, handlerMissing: true);
    }

    public void Close()
    {
        _openToken++;
        StopPreviewHandler();
        _path = null;
        TextContent.Text = string.Empty;
        TextContent.Visibility = Visibility.Collapsed;
        TextToggle.IsChecked = false;
        Message.Text = StatusFile.Text = StatusMode.Text = string.Empty;
    }

    // ---- Text fallback ----------------------------------------------------

    private async Task ShowTextAsync(string path, int token, bool handlerMissing)
    {
        StopPreviewHandler();
        TextToggle.IsChecked = true;

        if (!DocumentText.CanExtract(path))
        {
            Message.Text = "이 문서를 미리 볼 수 있는 Windows 미리보기 기능이 설치되어 있지 않아요.\n" +
                           "Microsoft Office나 한컴오피스(또는 무료 한컴오피스 뷰어)를 설치하면 여기서 바로 볼 수 있어요.";
            StatusMode.Text = string.Empty;
            return;
        }

        Message.Text = "글자를 읽는 중…";
        string text;
        try
        {
            text = await Task.Run(() => DocumentText.Extract(path));
        }
        catch (Exception ex)
        {
            if (token == _openToken) Message.Text = $"문서를 읽을 수 없어요.\n{ex.Message}";
            return;
        }

        if (token != _openToken) return;
        Message.Text = string.IsNullOrWhiteSpace(text) ? "문서에 글자가 없어요." : string.Empty;
        TextContent.Text = text;
        TextContent.Visibility = Visibility.Visible;
        StatusMode.Text = handlerMissing ? "텍스트만 표시 (미리보기 기능 없음)" : "텍스트만 표시";
    }

    // ---- Preview handler --------------------------------------------------

    private bool TryStartPreviewHandler(string path)
    {
        if (_parentHwnd == 0) return false;
        Guid? clsid = ShellNative.FindPreviewHandler(Path.GetExtension(path));
        Diagnostics.Write($"open {Path.GetExtension(path)} handler={clsid?.ToString() ?? "none"}");
        if (clsid is null) return false;

        object? handlerObject = null;
        try
        {
            // Out-of-process: the handler runs in Windows' preview host, so a crash there can't take us down.
            int hr = ShellNative.CoCreateInstance(clsid.Value, 0, ShellNative.CLSCTX_LOCAL_SERVER, ShellNative.IID_IPreviewHandler, out nint unknown);
            Diagnostics.Write($"CoCreateInstance hr=0x{hr:X8}");
            if (hr < 0 || unknown == 0) return false;
            handlerObject = s_comWrappers.GetOrCreateObjectForComInstance(unknown, CreateObjectFlags.UniqueInstance);
            Marshal.Release(unknown);

            if (!Initialize(handlerObject, path)) throw new NotSupportedException();

            var handler = (IPreviewHandler)handlerObject;
            var rect = CreateHostWindow();
            handler.SetWindow(_hostHwnd, ref rect);
            handler.DoPreview();
            Diagnostics.Write("DoPreview ok");
            _handler = handler;

            // Some handlers (e.g. Hancom) lay out only after a later SetRect; nudge them once more.
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () =>
            {
                await Task.Delay(250);
                UpdateHostBounds();
            });
            return true;
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"preview handler failed: {ex.GetType().Name} 0x{ex.HResult:X8} {ex.Message}");
            if (handlerObject is ComObject com) com.FinalRelease();
            DestroyHostWindow();
            return false;
        }
    }

    /// <summary>Same preference order as Explorer: stream, then shell item, then file path.</summary>
    private static bool Initialize(object handler, string path)
    {
        const uint mode = ShellNative.STGM_READ | ShellNative.STGM_SHARE_DENY_NONE;

        if (handler is IInitializeWithStream withStream &&
            ShellNative.SHCreateStreamOnFileEx(path, mode, 0, 0, 0, out nint stream) >= 0)
        {
            try
            {
                withStream.Initialize(stream, mode);
                Diagnostics.Write("initialized with stream");
                return true;
            }
            catch (Exception)
            {
            }
            finally
            {
                Marshal.Release(stream);
            }
        }

        if (handler is IInitializeWithItem withItem &&
            ShellNative.SHCreateItemFromParsingName(path, 0, ShellNative.IID_IShellItem, out nint item) >= 0)
        {
            try
            {
                withItem.Initialize(item, mode);
                Diagnostics.Write("initialized with item");
                return true;
            }
            catch (Exception)
            {
            }
            finally
            {
                Marshal.Release(item);
            }
        }

        if (handler is IInitializeWithFile withFile)
        {
            try
            {
                withFile.Initialize(path, mode);
                Diagnostics.Write("initialized with file");
                return true;
            }
            catch (Exception)
            {
            }
        }

        return false;
    }

    private void StopPreviewHandler()
    {
        if (_handler is not null)
        {
            try
            {
                _handler.Unload();
            }
            catch (Exception)
            {
            }

            if ((object)_handler is ComObject com) com.FinalRelease();
            _handler = null;
        }

        DestroyHostWindow();
    }

    /// <summary>
    /// The handler draws into an owned pop-up window placed over the document area. A child window
    /// would be covered again by WinUI's own content window whenever it repaints; an owned window always
    /// stays above its owner, moves with it and hides when it is minimised.
    /// </summary>
    private RECT CreateHostWindow()
    {
        DestroyHostWindow();
        var (x, y, w, h) = ScreenBounds();
        _hostHwnd = ShellNative.CreateWindowEx(
            ShellNative.WS_EX_TOOLWINDOW, "STATIC", null,
            ShellNative.WS_POPUP | ShellNative.WS_VISIBLE | ShellNative.WS_CLIPCHILDREN,
            x, y, w, h, _parentHwnd, 0, 0, 0);
        Diagnostics.Write($"host popup=0x{_hostHwnd:X} owner=0x{_parentHwnd:X} screen=({x},{y},{w},{h})");
        return new RECT(0, 0, w, h);
    }

    /// <summary>Keeps the pop-up over the document area. Called on layout changes and when the window moves.</summary>
    public void RefreshPlacement() => UpdateHostBounds();

    private void DestroyHostWindow()
    {
        if (_hostHwnd != 0)
        {
            ShellNative.DestroyWindow(_hostHwnd);
            _hostHwnd = 0;
        }
    }

    /// <summary>The Host element's position in physical pixels relative to the window's client area.</summary>
    private (int X, int Y, int W, int H) HostBounds()
    {
        double scale = XamlRoot?.RasterizationScale ?? 1.0;
        Point origin;
        try
        {
            origin = Host.TransformToVisual(null).TransformPoint(new Point(0, 0));
        }
        catch (Exception)
        {
            origin = default;
        }

        return ((int)Math.Round(origin.X * scale), (int)Math.Round(origin.Y * scale),
                Math.Max(1, (int)Math.Round(Host.ActualWidth * scale)), Math.Max(1, (int)Math.Round(Host.ActualHeight * scale)));
    }

    private (int X, int Y, int W, int H) ScreenBounds()
    {
        var (x, y, w, h) = HostBounds();
        var origin = new ShellNative.POINT { X = x, Y = y };
        ShellNative.ClientToScreen(_parentHwnd, ref origin);
        return (origin.X, origin.Y, w, h);
    }

    private void UpdateHostBounds()
    {
        if (_hostHwnd == 0) return;
        var (x, y, w, h) = ScreenBounds();
        ShellNative.SetWindowPos(_hostHwnd, 0, x, y, w, h, ShellNative.SWP_NOZORDER | ShellNative.SWP_NOACTIVATE);
        if (_handler is not null)
        {
            var rect = new RECT(0, 0, w, h);
            try
            {
                _handler.SetRect(ref rect);
            }
            catch (Exception)
            {
            }
        }
    }

    // ---- Buttons ----------------------------------------------------------

    private async void TextToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_path is not { } path) return;
        int token = ++_openToken;
        if (TextToggle.IsChecked == true)
        {
            await ShowTextAsync(path, token, handlerMissing: false);
        }
        else
        {
            TextContent.Visibility = Visibility.Collapsed;
            TextContent.Text = string.Empty;
            if (TryStartPreviewHandler(path))
            {
                Message.Text = string.Empty;
                StatusMode.Text = "Windows 미리보기";
            }
            else
            {
                await ShowTextAsync(path, token, handlerMissing: true);
            }
        }
    }

    private async void OpenExternal_Click(object sender, RoutedEventArgs e)
    {
        if (_path is null) return;
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(_path);
            await Launcher.LaunchFileAsync(file);
        }
        catch (Exception ex)
        {
            Message.Text = ex.Message;
        }
    }

    private void Back_Click(object sender, RoutedEventArgs e) => BackRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>Called by the window for every key press while this screen is showing.</summary>
    public void HandleKey(KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            BackRequested?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
        }
    }

    /// <summary>Gives keyboard focus to this screen so its shortcuts work right away.</summary>
    public void FocusContent() => BackButton.Focus(FocusState.Programmatic);

    /// <summary>Hides the toolbar and status bar (and page list) while the window is full screen.</summary>
    public void SetFullScreen(bool on)
    {
        var chrome = on ? Visibility.Collapsed : Visibility.Visible;
        Toolbar.Visibility = chrome;
        StatusBar.Visibility = chrome;
    }
}
