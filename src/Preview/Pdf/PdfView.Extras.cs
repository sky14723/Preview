using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;

namespace Preview.Pdf;

/// <summary>Table of contents, the last page read, and copying text (drag a box, or the whole page).</summary>
public sealed partial class PdfView
{
    private bool _fullScreen;
    private bool _pointerHooked;
    private bool _selecting;
    private int _selectPage = -1;
    private FrameworkElement? _selectElement;
    private Point _selectStart;
    private Point _selectEnd;

    private void UpdateSidePanels()
    {
        bool outline = !_fullScreen && OutlineToggle.IsChecked == true;
        OutlineList.Visibility = outline ? Visibility.Visible : Visibility.Collapsed;
        ThumbList.Visibility = !_fullScreen && !outline && ThumbToggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task OnOpenedExtrasAsync(string path)
    {
        HookPointer();
        if (_doc is not { } doc) return;

        // Table of contents.
        List<(int Level, string Title, int Page)> outline;
        try
        {
            outline = await Task.Run(() => doc.GetOutline());
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"pdf outline: {ex.Message}");
            outline = [];
        }

        if (_path != path) return;
        OutlineList.Items.Clear();
        foreach (var (level, title, page) in outline)
        {
            OutlineList.Items.Add(new TextBlock
            {
                Text = title,
                Tag = page,
                Margin = new Thickness(level * 14, 0, 0, 0),
                FontWeight = level == 0 ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Opacity = page >= 0 ? 1 : 0.6,
            });
        }

        OutlineToggle.IsEnabled = outline.Count > 0;
        ToolTipService.SetToolTip(OutlineToggle, outline.Count > 0 ? "목차(책갈피) 보기" : "이 PDF에는 목차가 없어요");
        if (outline.Count == 0) OutlineToggle.IsChecked = false;
        UpdateSidePanels();

        // Carry on from the page read last time.
        int last = LastPages.Get(path);
        if (last > 0 && last < doc.PageCount)
        {
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (_path != path) return;
                GoToPage(last);
                SyncThumbSelection(last);
                StatusFile.Text = $"{path} · 지난번 본 {last + 1}쪽부터 보여줘요";
            });
        }
    }

    private void RememberPage()
    {
        if (_path is { } path && _doc is not null && _tops.Length > 0) LastPages.Set(path, CurrentPageIndex());
    }

    private void ClearExtras()
    {
        OutlineList.Items.Clear();
        EndSelection();
    }

    private void OutlineToggle_Click(object sender, RoutedEventArgs e)
    {
        UpdateSidePanels();
    }

    private void OutlineList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is FrameworkElement { Tag: int page } && page >= 0)
        {
            GoToPage(page);
            SyncThumbSelection(page);
        }
    }

    // ---- Copying text ----------------------------------------------------------------------

    private async void CopyPageText_Click(object sender, RoutedEventArgs e)
    {
        if (_doc is not { } doc) return;
        int page = CurrentPageIndex();
        string text = await Task.Run(() => doc.GetPageText(page));
        CopyText(text, $"{page + 1}쪽");
    }

    /// <summary>OCR of the current page: renders it at about 300 DPI and reads it with Windows' recognizer.</summary>
    private async void RecognizeText_Click(object sender, RoutedEventArgs e)
    {
        if (_doc is not { } doc || XamlRoot is null) return;
        int index = CurrentPageIndex();
        var points = _pages[index].PointSize;
        double scale = Math.Min(300.0 / 72, Imaging.TextRecognition.MaxDimension / Math.Max(1, Math.Max(points.Width, points.Height)));
        int width = Math.Max(1, (int)(points.Width * scale)), height = Math.Max(1, (int)(points.Height * scale));
        await Imaging.TextRecognition.ShowAsync(XamlRoot, $"{index + 1}쪽", async () =>
        {
            byte[] pixels = await Task.Run(() => doc.RenderPage(index, width, height, null, null));
            return await Imaging.TextRecognition.FromPixelsAsync(pixels, width, height);
        });
    }

    private void CopyText(string text, string what)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            StatusFile.Text = $"{what}에 복사할 글자가 없어요. (스캔한 그림 PDF는 글자가 없어요)";
            return;
        }

        var data = new DataPackage();
        data.SetText(text);
        Clipboard.SetContent(data);
        Clipboard.Flush();
        StatusFile.Text = $"{what}의 글자 {text.Length:N0}자를 복사했어요.";
    }

    private void SelectToggle_Click(object sender, RoutedEventArgs e)
    {
        EndSelection();
        bool on = SelectToggle.IsChecked == true;
        StatusFile.Text = on ? "복사할 부분을 끌어서 고르세요. 놓으면 바로 복사돼요." : _path ?? string.Empty;
    }

    private void HookPointer()
    {
        if (_pointerHooked) return;
        _pointerHooked = true;
        Scroller.AddHandler(PointerPressedEvent, new PointerEventHandler(Select_PointerPressed), true);
        Scroller.AddHandler(PointerMovedEvent, new PointerEventHandler(Select_PointerMoved), true);
        Scroller.AddHandler(PointerReleasedEvent, new PointerEventHandler(Select_PointerReleased), true);
        Scroller.AddHandler(PointerCaptureLostEvent, new PointerEventHandler((_, _) => EndSelection()), true);
    }

    /// <summary>The page under the pointer and the point on it in page DIPs.</summary>
    private (int Page, FrameworkElement? Element, Point Point) PageAt(PointerRoutedEventArgs e)
    {
        foreach (int i in _realized)
        {
            if (Pages.TryGetElement(i) is not FrameworkElement element) continue;
            var p = e.GetCurrentPoint(element).Position;
            if (p.X >= 0 && p.Y >= 0 && p.X <= element.ActualWidth && p.Y <= element.ActualHeight) return (i, element, p);
        }

        return (-1, null, default);
    }

    private void Select_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (SelectToggle.IsChecked != true || _doc is null) return;
        if (!e.GetCurrentPoint(Scroller).Properties.IsLeftButtonPressed) return;
        var (page, element, point) = PageAt(e);
        if (page < 0 || element is null) return;
        _selecting = true;
        _selectPage = page;
        _selectElement = element;
        _selectStart = _selectEnd = point;
        Scroller.CapturePointer(e.Pointer);
        DrawSelection();
        e.Handled = true;
    }

    private void Select_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_selecting || _selectElement is not { } element) return;
        var p = e.GetCurrentPoint(element).Position;
        _selectEnd = new Point(Math.Clamp(p.X, 0, element.ActualWidth), Math.Clamp(p.Y, 0, element.ActualHeight));
        DrawSelection();
        e.Handled = true;
    }

    private async void Select_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_selecting || _doc is not { } doc) return;
        int page = _selectPage;
        var a = _selectStart;
        var b = _selectEnd;
        double scale = _scale;
        Scroller.ReleasePointerCapture(e.Pointer);
        EndSelection();
        e.Handled = true;
        if (Math.Abs(a.X - b.X) < 3 && Math.Abs(a.Y - b.Y) < 3) return;

        // Page DIPs to displayed points.
        var rect = new Rect(Math.Min(a.X, b.X) / scale, Math.Min(a.Y, b.Y) / scale, Math.Abs(a.X - b.X) / scale, Math.Abs(a.Y - b.Y) / scale);
        string text = await Task.Run(() => doc.GetTextInRect(page, rect));
        CopyText(text, "고른 부분");
    }

    private void DrawSelection()
    {
        if (_selectElement is not { } element) return;
        try
        {
            var transform = element.TransformToVisual(SelectionCanvas);
            var p1 = transform.TransformPoint(_selectStart);
            var p2 = transform.TransformPoint(_selectEnd);
            Canvas.SetLeft(SelectionRect, Math.Min(p1.X, p2.X));
            Canvas.SetTop(SelectionRect, Math.Min(p1.Y, p2.Y));
            SelectionRect.Width = Math.Abs(p2.X - p1.X);
            SelectionRect.Height = Math.Abs(p2.Y - p1.Y);
            SelectionRect.Visibility = Visibility.Visible;
        }
        catch
        {
        }
    }

    private void EndSelection()
    {
        _selecting = false;
        _selectElement = null;
        _selectPage = -1;
        SelectionRect.Visibility = Visibility.Collapsed;
    }
}

/// <summary>The page each PDF was left on (the last 300 files).</summary>
internal static class LastPages
{
    private const int MaxEntries = 300;
    private static readonly object s_lock = new();

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Preview", "pdf-pages.txt");

    public static int Get(string pdf)
    {
        lock (s_lock)
        {
            foreach (var (path, page) in Read())
            {
                if (string.Equals(path, pdf, StringComparison.OrdinalIgnoreCase)) return page;
            }
        }

        return 0;
    }

    public static void Set(string pdf, int page)
    {
        lock (s_lock)
        {
            try
            {
                var list = Read().Where(e => !string.Equals(e.Path, pdf, StringComparison.OrdinalIgnoreCase)).ToList();
                if (page > 0) list.Insert(0, (pdf, page));
                if (list.Count > MaxEntries) list.RemoveRange(MaxEntries, list.Count - MaxEntries);
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.WriteAllLines(FilePath, list.Select(e => $"{e.Page.ToString(CultureInfo.InvariantCulture)}\t{e.Path}"));
            }
            catch (Exception ex)
            {
                Diagnostics.Write($"pdf page save: {ex.Message}");
            }
        }
    }

    private static List<(string Path, int Page)> Read()
    {
        var list = new List<(string, int)>();
        try
        {
            if (!File.Exists(FilePath)) return list;
            foreach (string line in File.ReadLines(FilePath))
            {
                int tab = line.IndexOf('\t');
                if (tab > 0 && int.TryParse(line.AsSpan(0, tab), NumberStyles.Integer, CultureInfo.InvariantCulture, out int p)) list.Add((line[(tab + 1)..], p));
            }
        }
        catch
        {
        }

        return list;
    }
}
