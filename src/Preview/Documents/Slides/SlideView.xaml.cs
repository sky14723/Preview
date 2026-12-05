using System.Collections.ObjectModel;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Preview.Models;
using Windows.Foundation;
using Windows.System;
using Windows.UI;

namespace Preview.Documents.Slides;

/// <summary>
/// Shows a PowerPoint file drawn by the app itself: a slide list on the left, the current slide on the right.
/// </summary>
public sealed partial class SlideView : UserControl
{
    public static bool CanOpen(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".pptx" or ".pptm" or ".ppsx" or ".potx"
        || Paged.DocxReader.CanOpen(path) || Paged.HwpxReader.CanOpen(path) || Paged.HwpReader.CanOpen(path) || Paged.XlsxReader.CanOpen(path) || Paged.HtmlReader.CanOpen(path);

    private static bool IsSlides(string path) => Path.GetExtension(path).ToLowerInvariant() is ".pptx" or ".pptm" or ".ppsx" or ".potx";

    /// <summary>Set while opening an HTML page that builds itself with scripts.</summary>
    [ThreadStatic]
    private static bool t_scriptPage;

    private static IPagedSource OpenHtml(string path)
    {
        var text = Text.TextLoader.LoadAsync(path).GetAwaiter().GetResult();
        var result = Paged.HtmlReader.Read(path, text.Text);
        t_scriptPage = result.IsScriptPage;
        var pages = Paged.Paginator.Paginate(result.Flow, CanvasDevice.GetSharedDevice());
        return new Paged.PagedDocument(result.Flow, pages, key =>
        {
            if (result.InlineImages.TryGetValue(key, out var data)) return data;
            try
            {
                return File.Exists(key) ? File.ReadAllBytes(key) : null;
            }
            catch (IOException)
            {
                return null;
            }
        }, null);
    }

    /// <summary>Slides are read as-is; Word and Hangul documents are laid out into pages first.</summary>
    private static IPagedSource OpenSource(string path)
    {
        if (IsSlides(path)) return PptxDocument.Open(path);
        if (Paged.HtmlReader.CanOpen(path)) return OpenHtml(path);
        if (Paged.HwpReader.CanOpen(path))
        {
            var (hwp, media) = Paged.HwpReader.Read(path);
            return new Paged.PagedDocument(hwp, Paged.Paginator.Paginate(hwp, CanvasDevice.GetSharedDevice()), media, null);
        }

        var (flow, zip) = Paged.DocxReader.CanOpen(path) ? Paged.DocxReader.Read(path)
            : Paged.XlsxReader.CanOpen(path) ? Paged.XlsxReader.Read(path)
            : Paged.HwpxReader.Read(path);
        try
        {
            var pages = Paged.Paginator.Paginate(flow, CanvasDevice.GetSharedDevice());
            return new Paged.PagedDocument(flow, pages, part => Paged.DocxReader.ReadMedia(zip, part), zip);
        }
        catch
        {
            zip.Dispose();
            throw;
        }
    }

    private const double ThumbWidth = 150;

    private IPagedSource? _doc;
    private SlideImageCache? _images;
    private ObservableCollection<PdfThumbItem> _thumbs = [];
    private string? _path;
    private int _index;
    private int _openToken;
    private bool _syncing;

    public SlideView()
    {
        InitializeComponent();
    }

    public event EventHandler? BackRequested;

    /// <summary>The user wants the Windows preview handler instead of our drawing.</summary>
    public event EventHandler<string>? WindowsPreviewRequested;

    public string? FilePath => _path;

    public void UseCloseButton()
    {
        BackGlyph.Glyph = "";
        BackButton.Label = "닫기";
        ToolTipService.SetToolTip(BackButton, "닫기 (Esc)");
    }

    /// <summary>Opens the file; returns false if it can't be read, so the caller can fall back.</summary>
    public async Task<bool> OpenAsync(string path)
    {
        Close();
        int token = ++_openToken;
        _path = path;
        StatusFile.Text = path;
        Message.Text = IsSlides(path) ? "불러오는 중…" : "쪽을 나누는 중…";
        string unit = IsSlides(path) ? "슬라이드" : "쪽";
        ThumbToggle.Label = $"{unit} 목록";
        PrevButton.Label = $"이전 {unit}";
        NextButton.Label = $"다음 {unit}";
        ToolTipService.SetToolTip(PrevButton, $"이전 {unit} (←)");
        ToolTipService.SetToolTip(NextButton, $"다음 {unit} (→)");
        StatusNote.Text = IsSlides(path)
            ? "앱에서 직접 그린 화면 · 일부 효과는 빠질 수 있어요"
            : "앱에서 직접 쪽을 나눈 화면 · 쪽 나눔과 모양이 원본과 조금 다를 수 있어요";

        IPagedSource doc;
        bool scriptPage = false;
        try
        {
            doc = await Task.Run(() =>
            {
                t_scriptPage = false;
                IPagedSource d = OpenSource(path);
                scriptPage = t_scriptPage;
                if (d.SlideCount > 0) d.GetSlide(0);
                return d;
            });
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"pptx open failed {path}: {ex}");
            if (token == _openToken) Message.Text = string.Empty;
            return false;
        }

        if (token != _openToken)
        {
            doc.Dispose();
            return true;
        }

        _doc = doc;
        _images = new SlideImageCache(doc);
        Message.Text = doc.SlideCount == 0 ? "슬라이드가 없어요." : string.Empty;
        bool html = Paged.HtmlReader.CanOpen(path);
        CodeButton.Visibility = BrowserButton.Visibility = html ? Visibility.Visible : Visibility.Collapsed;
        WindowsPreviewButton.Visibility = html ? Visibility.Collapsed : Visibility.Visible;
        if (scriptPage)
        {
            Message.Text = "이 페이지는 스크립트(JavaScript)로 내용을 만드는 페이지라 여기서는 제대로 보이지 않아요.\n툴바의 \"기본 브라우저로 열기\"로 열어 보세요.";
        }

        double thumbHeight = Math.Round(ThumbWidth * doc.Height / Math.Max(1, doc.Width));
        _thumbs = new ObservableCollection<PdfThumbItem>(Enumerable.Range(0, doc.SlideCount).Select(i => new PdfThumbItem(i, ThumbWidth, thumbHeight)));
        ThumbList.ItemsSource = _thumbs;
        await GoToAsync(0);
        return true;
    }

    public void Close()
    {
        _openToken++;
        ThumbList.ItemsSource = null;
        _thumbs = [];
        _images?.Dispose();
        _images = null;
        _doc?.Dispose();
        _doc = null;
        _path = null;
        _index = 0;
        PageText.Text = string.Empty;
        Message.Text = string.Empty;
        Surface.Invalidate();
    }

    public void FocusContent() => Surface.Focus(FocusState.Programmatic);

    // ---- Navigation ------------------------------------------------------------------

    private async Task GoToAsync(int index)
    {
        if (_doc is not { } doc || _images is not { } images || doc.SlideCount == 0) return;
        index = Math.Clamp(index, 0, doc.SlideCount - 1);
        _index = index;
        PageText.Text = $"{index + 1} / {doc.SlideCount}";
        SyncThumbSelection(index);

        int token = _openToken;
        Slide slide;
        try
        {
            slide = await Task.Run(() => doc.GetSlide(index));
            if (token != _openToken) return;
            await images.EnsureAsync(slide, Surface);
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"slide {index + 1}: {ex}");
            Message.Text = $"{index + 1}번 슬라이드를 그릴 수 없어요.\n{ex.Message}";
            return;
        }

        if (token != _openToken || _index != index) return;
        Message.Text = string.Empty;
        Surface.Invalidate();
    }

    private void SyncThumbSelection(int index)
    {
        if (index < 0 || index >= _thumbs.Count) return;
        _syncing = true;
        ThumbList.SelectedIndex = index;
        ThumbList.ScrollIntoView(_thumbs[index]);
        _syncing = false;
    }

    public void HandleKey(KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Right or VirtualKey.Down or VirtualKey.PageDown or VirtualKey.Space:
                _ = GoToAsync(_index + 1);
                break;
            case VirtualKey.Left or VirtualKey.Up or VirtualKey.PageUp or VirtualKey.Back:
                _ = GoToAsync(_index - 1);
                break;
            case VirtualKey.Home:
                _ = GoToAsync(0);
                break;
            case VirtualKey.End:
                _ = GoToAsync(int.MaxValue);
                break;
            case VirtualKey.Escape:
                BackRequested?.Invoke(this, EventArgs.Empty);
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private void Prev_Click(object sender, RoutedEventArgs e) => _ = GoToAsync(_index - 1);

    private void Next_Click(object sender, RoutedEventArgs e) => _ = GoToAsync(_index + 1);

    private void Back_Click(object sender, RoutedEventArgs e) => BackRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>The user wants to see the HTML source in the text viewer.</summary>
    public event EventHandler<string>? CodeViewRequested;

    private void Code_Click(object sender, RoutedEventArgs e)
    {
        if (_path is { } path) CodeViewRequested?.Invoke(this, path);
    }

    private void Browser_Click(object sender, RoutedEventArgs e)
    {
        if (_path is { } path) Shell.DefaultBrowser.Open(path);
    }

    private void WindowsPreview_Click(object sender, RoutedEventArgs e)
    {
        if (_path is { } path) WindowsPreviewRequested?.Invoke(this, path);
    }

    private void ThumbToggle_Click(object sender, RoutedEventArgs e) =>
        ThumbList.Visibility = ThumbToggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

    private void ThumbList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (!_syncing && e.ClickedItem is PdfThumbItem item) _ = GoToAsync(item.Index);
    }

    private DateTime _lastWheel;

    private void Surface_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        // One slide per wheel gesture, not per notch burst.
        if (DateTime.UtcNow - _lastWheel < TimeSpan.FromMilliseconds(180)) return;
        _lastWheel = DateTime.UtcNow;
        int delta = e.GetCurrentPoint(Surface).Properties.MouseWheelDelta;
        _ = GoToAsync(_index + (delta < 0 ? 1 : -1));
        e.Handled = true;
    }

    // ---- Drawing ---------------------------------------------------------------------

    private void Surface_SizeChanged(object sender, SizeChangedEventArgs e) => Surface.Invalidate();

    private void Surface_Draw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        if (_doc is not { } doc || _images is not { } images || doc.SlideCount == 0) return;
        Slide slide;
        try
        {
            slide = doc.GetSlide(_index);
        }
        catch
        {
            return;
        }

        const double margin = 24;
        double availW = sender.ActualWidth - margin * 2, availH = sender.ActualHeight - margin * 2;
        if (availW <= 0 || availH <= 0) return;
        double scale = Math.Min(availW / doc.Width, availH / doc.Height);
        double w = doc.Width * scale, h = doc.Height * scale;
        double x = (sender.ActualWidth - w) / 2, y = (sender.ActualHeight - h) / 2;

        var ds = args.DrawingSession;
        ds.FillRectangle(new Rect(x + 2, y + 3, w, h), Color.FromArgb(40, 0, 0, 0));
        ds.Transform = Matrix3x2.CreateScale((float)scale) * Matrix3x2.CreateTranslation((float)x, (float)y);
        SlideRenderer.Draw(ds, slide, doc.Width, doc.Height, images);
        ds.Transform = Matrix3x2.Identity;
    }

    // ---- Thumbnails ------------------------------------------------------------------

    private void ThumbList_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.Item is not PdfThumbItem item) return;
        if (args.InRecycleQueue)
        {
            item.Version++;
            item.Image = null;
            return;
        }

        if (item.Image is null && !item.IsLoading) _ = RenderThumbAsync(item);
    }

    private async Task RenderThumbAsync(PdfThumbItem item)
    {
        if (_doc is not { } doc || _images is not { } images) return;
        int token = _openToken, version = item.Version;
        item.IsLoading = true;
        try
        {
            var slide = await Task.Run(() => doc.GetSlide(item.Index));
            if (token != _openToken) return;
            var device = CanvasDevice.GetSharedDevice();
            await images.EnsureAsync(slide, device);
            if (token != _openToken || version != item.Version) return;

            float dpi = 96f * (float)(XamlRoot?.RasterizationScale ?? 1);
            var source = new CanvasImageSource(device, (float)item.Width, (float)item.Height, dpi);
            using (var ds = source.CreateDrawingSession(Color.FromArgb(255, 255, 255, 255)))
            {
                ds.Transform = Matrix3x2.CreateScale((float)(item.Width / doc.Width));
                SlideRenderer.Draw(ds, slide, doc.Width, doc.Height, images);
            }

            item.Image = source;
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"slide thumb {item.Index + 1}: {ex.Message}");
        }
        finally
        {
            item.IsLoading = false;
        }
    }

    /// <summary>Hides the toolbar and status bar (and page list) while the window is full screen.</summary>
    public void SetFullScreen(bool on)
    {
        var chrome = on ? Visibility.Collapsed : Visibility.Visible;
        Toolbar.Visibility = chrome;
        StatusBar.Visibility = chrome;
        ThumbList.Visibility = !on && ThumbToggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }
}
