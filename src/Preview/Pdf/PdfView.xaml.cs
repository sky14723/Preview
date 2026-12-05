using System.Collections.ObjectModel;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Preview.Models;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;

namespace Preview.Pdf;

/// <summary>
/// Continuous-scroll PDF viewer. Pages are laid out as placeholders and only the ones on screen are rendered
/// (at the exact screen resolution), so memory stays low even for documents with thousands of pages.
/// </summary>
public sealed partial class PdfView : UserControl
{
    private const double MarginX = 24;
    private const double MarginY = 16;
    private const double Spacing = 12;
    private const double PointsToDips = 96.0 / 72.0;
    private const double MinScale = 0.1;
    private const double MaxScale = 8;
    private const int MaxRenderPixels = 6000;

    private enum FitMode { None, Width, Page }

    private readonly HashSet<int> _realized = [];
    private ObservableCollection<PdfPageItem> _pages = [];
    private ObservableCollection<PdfThumbItem> _thumbs = [];
    private const double ThumbWidth = 130;
    private bool _syncingThumbs;
    private double[] _tops = [];
    private PdfDocument? _doc;
    private string? _path;
    private double _scale = PointsToDips;
    private FitMode _fit = FitMode.Width;

    private CancellationTokenSource? _searchCts;
    private string? _lastQuery;
    private List<PdfMatch> _matches = [];
    private int _matchIndex = -1;
    private PdfPageItem? _currentMatchPage;

    public PdfView()
    {
        InitializeComponent();
        Scroller.SizeChanged += (_, _) => { if (_fit != FitMode.None) ApplyFit(); };
        Scroller.AddHandler(PointerWheelChangedEvent, new PointerEventHandler(Scroller_PointerWheelChanged), true);
    }

    public event EventHandler? BackRequested;

    /// <summary>In a separate viewer window the back button closes the window instead.</summary>
    public void UseCloseButton()
    {
        BackGlyph.Glyph = "\uE711";
        BackButton.Label = "닫기";
        ToolTipService.SetToolTip(BackButton, "닫기 (Esc)");
    }

    public string? FilePath => _path;

    private double RasterScale => XamlRoot?.RasterizationScale ?? 1.0;

    // ---- Open / close -----------------------------------------------------

    public async Task OpenAsync(string path)
    {
        Close();
        _path = path;
        StatusFile.Text = path;
        Message.Text = "여는 중…";

        string? password = null;
        while (true)
        {
            try
            {
                var doc = await PdfDocument.OpenAsync(path, password);
                if (_path != path)
                {
                    doc.Dispose();
                    return;
                }

                _doc = doc;
                break;
            }
            catch (PdfPasswordException ex)
            {
                password = await AskPasswordAsync(ex.Message);
                if (password is null)
                {
                    Message.Text = "암호가 걸린 PDF예요.";
                    return;
                }
            }
            catch (Exception ex)
            {
                Message.Text = $"PDF를 열 수 없어요.\n{ex.Message}";
                return;
            }
        }

        Message.Text = _doc.PageCount == 0 ? "쪽이 없는 PDF예요." : string.Empty;
        _pages = new ObservableCollection<PdfPageItem>(_doc.PageSizes.Select((s, i) => new PdfPageItem(i, s)));
        PageCountText.Text = $"/ {_doc.PageCount}";
        PageBox.Text = "1";
        _fit = FitMode.Width;
        ApplyFit();
        Pages.ItemsSource = _pages;
        _thumbs = new ObservableCollection<PdfThumbItem>(_doc.PageSizes.Select((sz, i) =>
            new PdfThumbItem(i, ThumbWidth, Math.Round(ThumbWidth * sz.Height / Math.Max(1, sz.Width)))));
        ThumbList.ItemsSource = _thumbs;
        SyncThumbSelection(0);
        Scroller.ChangeView(0, 0, null, true);
        Scroller.Focus(FocusState.Programmatic);
        await OnOpenedExtrasAsync(path);
    }

    public void Close()
    {
        RememberPage();
        ClearExtras();
        _searchCts?.Cancel();
        _searchCts = null;
        _lastQuery = null;
        _matches = [];
        _matchIndex = -1;
        _currentMatchPage = null;
        SearchBar.Visibility = Visibility.Collapsed;
        SearchStatus.Text = string.Empty;

        Pages.ItemsSource = null;
        ThumbList.ItemsSource = null;
        _thumbs = [];
        _realized.Clear();
        _pages = [];
        _tops = [];
        _doc?.Dispose();
        _doc = null;
        _path = null;
        Message.Text = string.Empty;
        StatusFile.Text = StatusZoom.Text = PageCountText.Text = PageBox.Text = string.Empty;
    }

    private async Task<string?> AskPasswordAsync(string message)
    {
        var box = new PasswordBox { PlaceholderText = "암호" };
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(box);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "PDF 암호",
            Content = panel,
            PrimaryButtonText = "열기",
            CloseButtonText = "취소",
            DefaultButton = ContentDialogButton.Primary,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary ? box.Password : null;
    }

    // ---- Layout & zoom ----------------------------------------------------

    private void ApplyFit()
    {
        if (_doc is null || _pages.Count == 0) return;
        double viewW = Scroller.ViewportWidth > 0 ? Scroller.ViewportWidth : Scroller.ActualWidth;
        double viewH = Scroller.ViewportHeight > 0 ? Scroller.ViewportHeight : Scroller.ActualHeight;
        if (viewW <= 0 || viewH <= 0) return;

        double availW = viewW - (2 * MarginX) - 2;
        double scale;
        if (_fit == FitMode.Page)
        {
            var size = _pages[CurrentPageIndex()].PointSize;
            scale = Math.Min(availW / size.Width, (viewH - (2 * MarginY) - 2) / size.Height);
        }
        else
        {
            double maxW = _pages.Max(p => p.PointSize.Width);
            scale = availW / maxW;
        }

        SetScale(scale, _fit);
    }

    private void SetScale(double scale, FitMode fit)
    {
        if (_doc is null) return;
        scale = Math.Clamp(scale, MinScale, MaxScale);
        _fit = fit;

        // Remember where we are (page + position inside it) so zooming doesn't jump.
        int page = _tops.Length > 0 ? CurrentPageIndex() : 0;
        double within = 0;
        if (_tops.Length > 0)
        {
            double pageH = _pages[page].Height;
            within = pageH > 0 ? (Scroller.VerticalOffset - MarginY - _tops[page]) / pageH : 0;
        }

        _scale = scale;
        _tops = new double[_pages.Count];
        double y = 0;
        for (int i = 0; i < _pages.Count; i++)
        {
            var p = _pages[i];
            p.Width = Math.Round(p.PointSize.Width * scale);
            p.Height = Math.Round(p.PointSize.Height * scale);
            _tops[i] = y;
            y += p.Height + Spacing;
        }

        StatusZoom.Text = $"{scale / PointsToDips * 100:0}%";
        Scroller.UpdateLayout();
        if (_pages.Count > 0 && Pages.ItemsSource is not null)
        {
            Scroller.ChangeView(null, MarginY + _tops[page] + (Math.Max(0, within) * _pages[page].Height), null, true);
        }

        foreach (int i in _realized) RequestRender(_pages[i]);
    }

    private void Zoom(double factor) => SetScale(_scale * factor, FitMode.None);

    private int CurrentPageIndex()
    {
        if (_tops.Length == 0) return 0;
        double probe = Scroller.VerticalOffset - MarginY + (Scroller.ViewportHeight * 0.3);
        int index = Array.BinarySearch(_tops, probe);
        if (index < 0) index = ~index - 1;
        return Math.Clamp(index, 0, _tops.Length - 1);
    }

    private void GoToPage(int index)
    {
        if (_tops.Length == 0) return;
        index = Math.Clamp(index, 0, _tops.Length - 1);
        Scroller.ChangeView(null, MarginY + _tops[index], null, true);
        PageBox.Text = (index + 1).ToString();
    }

    private void Scroller_ViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (_tops.Length == 0) return;
        int current = CurrentPageIndex();
        if (PageBox.FocusState == FocusState.Unfocused) PageBox.Text = (current + 1).ToString();
        if (!e.IsIntermediate) SyncThumbSelection(current);
    }

    private void Scroller_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (!IsDown(VirtualKey.Control)) return;
        int delta = e.GetCurrentPoint(Scroller).Properties.MouseWheelDelta;
        if (delta != 0) Zoom(Math.Pow(1.15, delta / 120.0));
        e.Handled = true;
    }

    // ---- Rendering --------------------------------------------------------

    private void Pages_ElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Index < 0 || args.Index >= _pages.Count) return;
        _realized.Add(args.Index);
        RequestRender(_pages[args.Index]);
    }

    private void Pages_ElementClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        int index = sender.GetElementIndex(args.Element);
        if (index < 0 || index >= _pages.Count) return;
        _realized.Remove(index);
        var page = _pages[index];
        page.RenderVersion++;
        page.Image = null;
        page.RenderedScale = 0;
    }

    private void RequestRender(PdfPageItem page, bool force = false)
    {
        var doc = _doc;
        if (doc is null) return;

        double target = _scale * RasterScale;
        if (!force && page.Image is not null && page.RenderedScale == target) return;

        int width = (int)Math.Round(page.PointSize.Width * target);
        int height = (int)Math.Round(page.PointSize.Height * target);
        if (width <= 0 || height <= 0) return;
        if (width > MaxRenderPixels || height > MaxRenderPixels)
        {
            double cap = (double)MaxRenderPixels / Math.Max(width, height);
            width = Math.Max(1, (int)(width * cap));
            height = Math.Max(1, (int)(height * cap));
        }

        int version = ++page.RenderVersion;
        _ = RenderAsync(doc, page, version, target, width, height, page.Highlights, page.Current);
    }

    private async Task RenderAsync(PdfDocument doc, PdfPageItem page, int version, double scale, int width, int height, List<Rect>? highlights, IReadOnlyList<Rect>? current)
    {
        byte[] pixels;
        try
        {
            pixels = await Task.Run(() => doc.RenderPage(page.Index, width, height, highlights, current));
        }
        catch (Exception)
        {
            return;
        }

        if (page.RenderVersion != version || !ReferenceEquals(doc, _doc)) return;

        var bitmap = new WriteableBitmap(width, height);
        using (var stream = bitmap.PixelBuffer.AsStream())
        {
            stream.Write(pixels, 0, pixels.Length);
        }

        bitmap.Invalidate();
        page.Image = bitmap;
        page.RenderedScale = scale;
    }

    // ---- Page list --------------------------------------------------------

    private void SyncThumbSelection(int index)
    {
        if (index < 0 || index >= _thumbs.Count || ThumbList.SelectedIndex == index) return;
        _syncingThumbs = true;
        ThumbList.SelectedIndex = index;
        ThumbList.ScrollIntoView(_thumbs[index]);
        _syncingThumbs = false;
    }

    private void ThumbList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (!_syncingThumbs && e.ClickedItem is PdfThumbItem item) GoToPage(item.Index);
    }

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
        var doc = _doc;
        if (doc is null) return;
        item.IsLoading = true;
        int version = ++item.Version;
        double scale = RasterScale;
        int w = Math.Max(1, (int)Math.Round(item.Width * scale));
        int h = Math.Max(1, (int)Math.Round(item.Height * scale));
        try
        {
            byte[] pixels = await Task.Run(() => doc.RenderPage(item.Index, w, h, null, null));
            if (item.Version != version || !ReferenceEquals(doc, _doc)) return;
            var bitmap = new WriteableBitmap(w, h);
            using (var stream = bitmap.PixelBuffer.AsStream()) stream.Write(pixels, 0, pixels.Length);
            bitmap.Invalidate();
            item.Image = bitmap;
        }
        catch (Exception)
        {
        }
        finally
        {
            item.IsLoading = false;
        }
    }

    private void ThumbToggle_Click(object sender, RoutedEventArgs e)
    {
        if (ThumbToggle.IsChecked == true) OutlineToggle.IsChecked = false;
        UpdateSidePanels();
    }

    // ---- Search -----------------------------------------------------------

    private void ShowSearch()
    {
        if (_doc is null) return;
        SearchBar.Visibility = Visibility.Visible;
        SearchBox.Focus(FocusState.Programmatic);
        SearchBox.SelectAll();
    }

    private void CloseSearch()
    {
        _searchCts?.Cancel();
        SearchBar.Visibility = Visibility.Collapsed;
        SearchStatus.Text = string.Empty;
        _lastQuery = null;
        _matches = [];
        _matchIndex = -1;
        _currentMatchPage = null;
        foreach (var page in _pages)
        {
            if (page.Highlights is not null || page.Current is not null)
            {
                page.Highlights = null;
                page.Current = null;
                if (_realized.Contains(page.Index)) RequestRender(page, force: true);
            }
        }

        Scroller.Focus(FocusState.Programmatic);
    }

    private async Task FindAsync(bool backwards)
    {
        var doc = _doc;
        string query = SearchBox.Text.Trim();
        if (doc is null || query.Length == 0) return;

        if (query != _lastQuery)
        {
            _searchCts?.Cancel();
            var cts = _searchCts = new CancellationTokenSource();
            SearchStatus.Text = "찾는 중…";
            List<PdfMatch> matches;
            try
            {
                matches = await Task.Run(() => doc.Search(query, cts.Token), cts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                SearchStatus.Text = ex.Message;
                return;
            }

            if (cts.IsCancellationRequested || !ReferenceEquals(doc, _doc)) return;

            _lastQuery = query;
            _matches = matches;
            _currentMatchPage = null;
            foreach (var page in _pages)
            {
                page.Highlights = null;
                page.Current = null;
            }

            foreach (var group in matches.GroupBy(m => m.Page))
            {
                _pages[group.Key].Highlights = group.SelectMany(m => m.Rects).ToList();
            }

            foreach (int i in _realized) RequestRender(_pages[i], force: true);

            if (matches.Count == 0)
            {
                SearchStatus.Text = "결과 없음";
                _matchIndex = -1;
                return;
            }

            // Start from the page currently on screen.
            int current = CurrentPageIndex();
            int first = matches.FindIndex(m => m.Page >= current);
            SelectMatch(first < 0 ? 0 : first);
            return;
        }

        if (_matches.Count == 0) return;
        int next = backwards ? _matchIndex - 1 : _matchIndex + 1;
        SelectMatch(((next % _matches.Count) + _matches.Count) % _matches.Count);
    }

    private void SelectMatch(int index)
    {
        if (_currentMatchPage is not null)
        {
            _currentMatchPage.Current = null;
            if (_realized.Contains(_currentMatchPage.Index)) RequestRender(_currentMatchPage, force: true);
        }

        _matchIndex = index;
        var match = _matches[index];
        var page = _pages[match.Page];
        page.Current = match.Rects;
        _currentMatchPage = page;
        if (_realized.Contains(page.Index)) RequestRender(page, force: true);

        var first = match.Rects[0];
        double y = MarginY + _tops[match.Page] + (first.Y * _scale) - (Scroller.ViewportHeight / 3);
        double? x = Scroller.ExtentWidth > Scroller.ViewportWidth
            ? Math.Max(0, MarginX + (first.X * _scale) - (Scroller.ViewportWidth / 3))
            : null;
        Scroller.ChangeView(x, Math.Max(0, y), null, true);
        SearchStatus.Text = $"{index + 1} / {_matches.Count}";
    }

    private void SearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        _ = FindAsync(backwards: IsDown(VirtualKey.Shift));
        e.Handled = true;
    }

    // ---- Keyboard & buttons -----------------------------------------------

    /// <summary>Called by the window for every key press while this screen is showing.</summary>
    public void HandleKey(KeyRoutedEventArgs e)
    {
        bool ctrl = IsDown(VirtualKey.Control);
        switch (e.Key)
        {
            case VirtualKey.F when ctrl:
                ShowSearch();
                break;
            case VirtualKey.F3:
                _ = FindAsync(backwards: IsDown(VirtualKey.Shift));
                break;
            case VirtualKey.C when ctrl && IsDown(VirtualKey.Shift):
                SelectToggle.IsChecked = SelectToggle.IsChecked != true;
                SelectToggle_Click(SelectToggle, new RoutedEventArgs());
                break;
            case VirtualKey.Escape when SearchBar.Visibility == Visibility.Visible:
                CloseSearch();
                break;
            case VirtualKey.Escape:
                BackRequested?.Invoke(this, EventArgs.Empty);
                break;
            case (VirtualKey)187 or VirtualKey.Add when ctrl:
                Zoom(1.25);
                break;
            case (VirtualKey)189 or VirtualKey.Subtract when ctrl:
                Zoom(1 / 1.25);
                break;
            case VirtualKey.Number0 or VirtualKey.NumberPad0 when ctrl:
                _fit = FitMode.Width;
                ApplyFit();
                break;
            case VirtualKey.Number9 or VirtualKey.NumberPad9 when ctrl:
                _fit = FitMode.Page;
                ApplyFit();
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private static bool IsDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    private void PageBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        if (int.TryParse(PageBox.Text, out int n)) GoToPage(n - 1);
        Scroller.Focus(FocusState.Programmatic);
        e.Handled = true;
    }

    private void PageBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (_tops.Length > 0) PageBox.Text = (CurrentPageIndex() + 1).ToString();
    }

    private void Back_Click(object sender, RoutedEventArgs e) => BackRequested?.Invoke(this, EventArgs.Empty);

    private void PrevPage_Click(object sender, RoutedEventArgs e) => GoToPage(CurrentPageIndex() - 1);

    private void NextPage_Click(object sender, RoutedEventArgs e) => GoToPage(CurrentPageIndex() + 1);

    private void ZoomIn_Click(object sender, RoutedEventArgs e) => Zoom(1.25);

    private void ZoomOut_Click(object sender, RoutedEventArgs e) => Zoom(1 / 1.25);

    private void FitWidth_Click(object sender, RoutedEventArgs e)
    {
        _fit = FitMode.Width;
        ApplyFit();
    }

    private void FitPage_Click(object sender, RoutedEventArgs e)
    {
        _fit = FitMode.Page;
        ApplyFit();
    }

    private void Find_Click(object sender, RoutedEventArgs e) => ShowSearch();

    private void FindNext_Click(object sender, RoutedEventArgs e) => _ = FindAsync(backwards: false);

    private void FindPrev_Click(object sender, RoutedEventArgs e) => _ = FindAsync(backwards: true);

    private void CloseSearch_Click(object sender, RoutedEventArgs e) => CloseSearch();

    /// <summary>Gives keyboard focus to this screen so its shortcuts work right away.</summary>
    public void FocusContent() => Scroller.Focus(FocusState.Programmatic);

    /// <summary>Hides the toolbar and status bar (and page list) while the window is full screen.</summary>
    public void SetFullScreen(bool on)
    {
        var chrome = on ? Visibility.Collapsed : Visibility.Visible;
        Toolbar.Visibility = chrome;
        StatusBar.Visibility = chrome;
        _fullScreen = on;
        UpdateSidePanels();
    }
}
