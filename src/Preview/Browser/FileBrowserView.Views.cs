using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Win32;
using Preview.Models;
using Windows.Foundation;
using Windows.System;
using Windows.UI.Core;

namespace Preview.Browser;

public enum BrowserViewMode { ExtraLarge, Large, Medium, Small, List, Details, Tiles, Content }

/// <summary>View modes (아주 큰 아이콘 … 내용), Alt/Ctrl + wheel zoom, and drag-to-select.</summary>
public sealed partial class FileBrowserView
{
    private const string SettingsKey = @"Software\Preview\Browser";

    private BrowserViewMode _mode = BrowserViewMode.Large;

    // Drag selection
    private ListViewBase? _bandList;
    private Point _bandStart;
    private bool _bandShown;
    private HashSet<FileEntry> _bandBase = [];

    private static bool IsDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    private void InitializeViews()
    {
        foreach (var list in new ListViewBase[] { IconView, DetailsView })
        {
            // handledEventsToo: the list's ScrollViewer and items handle these first.
            list.AddHandler(PointerWheelChangedEvent, new PointerEventHandler(Items_PointerWheelChanged), true);
            list.AddHandler(PointerPressedEvent, new PointerEventHandler(Items_PointerPressed), true);
            list.AddHandler(PointerMovedEvent, new PointerEventHandler(Items_PointerMoved), true);
            list.AddHandler(PointerReleasedEvent, new PointerEventHandler(Items_PointerReleased), true);
            list.PointerCaptureLost += (_, _) => EndBand();
        }

        var mode = BrowserViewMode.Large;
        double size = 96;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(SettingsKey);
            if (key?.GetValue("View") is string saved && Enum.TryParse(saved, out BrowserViewMode m)) mode = m;
            if (key?.GetValue("IconSize") is int s) size = s;
        }
        catch
        {
        }

        ViewLayout.Current.IconSize = size;
        ApplyMode(mode, save: false);
    }

    /// <summary>Thumbnail size to ask Windows for in the current view (bigger than shown, for HiDPI).</summary>
    private uint ThumbnailRequestSize => _mode switch
    {
        BrowserViewMode.Small or BrowserViewMode.List or BrowserViewMode.Details => 32,
        BrowserViewMode.Tiles or BrowserViewMode.Content => 96,
        _ => ViewLayout.Current.IconSize switch { <= 64 => 96u, <= 128 => 160u, _ => 256u },
    };

    private void ViewMode_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag } && Enum.TryParse(tag, out BrowserViewMode mode))
        {
            switch (mode)
            {
                case BrowserViewMode.ExtraLarge: ViewLayout.Current.IconSize = 256; break;
                case BrowserViewMode.Large: ViewLayout.Current.IconSize = 96; break;
                case BrowserViewMode.Medium: ViewLayout.Current.IconSize = 48; break;
            }

            ApplyMode(mode);
        }
    }

    private static bool IsIconMode(BrowserViewMode mode) => mode is BrowserViewMode.ExtraLarge or BrowserViewMode.Large or BrowserViewMode.Medium;

    private void ApplyMode(BrowserViewMode mode, bool save = true)
    {
        var selected = SelectedEntries();
        var previousList = ActiveList;
        _mode = mode;

        bool listView = mode is BrowserViewMode.Details or BrowserViewMode.Content;
        IconView.Visibility = listView ? Visibility.Collapsed : Visibility.Visible;
        DetailsPanel.Visibility = listView ? Visibility.Visible : Visibility.Collapsed;
        DetailsHeader.Visibility = mode == BrowserViewMode.Details ? Visibility.Visible : Visibility.Collapsed;

        if (listView)
        {
            DetailsView.ItemTemplate = (DataTemplate)Resources[mode == BrowserViewMode.Details ? "DetailsTemplate" : "ContentTemplate"];
        }
        else
        {
            bool columns = mode == BrowserViewMode.List;
            ViewLayout.Current.RowWidth = columns ? 260 : 220;
            IconView.ItemTemplate = (DataTemplate)Resources[mode switch
            {
                BrowserViewMode.Small or BrowserViewMode.List => "RowTemplate",
                BrowserViewMode.Tiles => "TileTemplate",
                _ => "IconTemplate",
            }];
            IconView.ItemsPanel = (ItemsPanelTemplate)Resources[columns ? "ColumnsPanel" : "RowsPanel"];
            ScrollViewer.SetHorizontalScrollMode(IconView, columns ? ScrollMode.Enabled : ScrollMode.Disabled);
            ScrollViewer.SetHorizontalScrollBarVisibility(IconView, columns ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled);
            ScrollViewer.SetVerticalScrollMode(IconView, columns ? ScrollMode.Disabled : ScrollMode.Enabled);
            ScrollViewer.SetVerticalScrollBarVisibility(IconView, columns ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto);
        }

        foreach (var item in ViewMenu.Items.OfType<RadioMenuFlyoutItem>())
        {
            item.IsChecked = item.Tag as string == mode.ToString();
        }

        if (!ReferenceEquals(previousList, ActiveList) || selected.Count > 0)
        {
            RestoreSelection(selected);
        }

        RefreshThumbnails();
        if (save) SaveViewSettings();
    }

    private void RestoreSelection(List<FileEntry> selected)
    {
        var list = ActiveList;
        list.SelectedItems.Clear();
        foreach (var entry in selected)
        {
            if (_items.Contains(entry)) list.SelectedItems.Add(entry);
        }

        if (selected.Count > 0) list.ScrollIntoView(selected[0]);
    }

    private void SaveViewSettings()
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(SettingsKey);
            key.SetValue("View", _mode.ToString());
            key.SetValue("IconSize", (int)ViewLayout.Current.IconSize, RegistryValueKind.DWord);
        }
        catch
        {
        }
    }

    /// <summary>Reloads thumbnails that are now too small for the view (realized items only; the rest load on scroll).</summary>
    private void RefreshThumbnails()
    {
        uint needed = ThumbnailRequestSize;
        var list = ActiveList;
        foreach (var entry in _items)
        {
            if (entry.ThumbnailSize >= needed || entry.IsLoading) continue;
            if (list.ContainerFromItem(entry) is null)
            {
                entry.Thumbnail = null;
                entry.ThumbnailSize = 0;
                continue;
            }

            _ = LoadThumbnailAsync(entry);
        }
    }

    // ---- Alt/Ctrl + wheel ---------------------------------------------------

    /// <summary>Zoom ladder, like Explorer: 자세히 → 목록 → 작은 아이콘 → icons from 32 to 256 px.</summary>
    private void Items_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (!IsDown(VirtualKey.Menu) && !IsDown(VirtualKey.Control)) return;
        int delta = e.GetCurrentPoint((UIElement)sender).Properties.MouseWheelDelta;
        if (delta == 0) return;
        e.Handled = true;
        bool bigger = delta > 0;
        double size = ViewLayout.Current.IconSize;

        switch (_mode)
        {
            case BrowserViewMode.Details:
                if (bigger) ApplyMode(BrowserViewMode.List);
                return;
            case BrowserViewMode.List:
                ApplyMode(bigger ? BrowserViewMode.Small : BrowserViewMode.Details);
                return;
            case BrowserViewMode.Small:
                if (bigger)
                {
                    ViewLayout.Current.IconSize = ViewLayout.MinIconSize;
                    ApplyMode(BrowserViewMode.Medium);
                }
                else
                {
                    ApplyMode(BrowserViewMode.List);
                }

                return;
            case BrowserViewMode.Tiles:
            case BrowserViewMode.Content:
                ViewLayout.Current.IconSize = 48;
                ApplyMode(BrowserViewMode.Medium);
                return;
        }

        // Icon views: change size smoothly; below the smallest icon size go to 작은 아이콘.
        if (!bigger && size <= ViewLayout.MinIconSize)
        {
            ApplyMode(BrowserViewMode.Small);
            return;
        }

        double step = size >= 128 ? 32 : 16;
        ViewLayout.Current.IconSize = bigger ? size + step : size - step;
        double now = ViewLayout.Current.IconSize;
        var nearest = now >= 192 ? BrowserViewMode.ExtraLarge : now >= 72 ? BrowserViewMode.Large : BrowserViewMode.Medium;
        if (nearest != _mode) ApplyMode(nearest);
        else
        {
            RefreshThumbnails();
            SaveViewSettings();
        }
    }

    // ---- Drag to select -------------------------------------------------------

    private static bool IsOnItemOrScrollBar(DependencyObject? element, DependencyObject stop)
    {
        while (element is not null && !ReferenceEquals(element, stop))
        {
            if (element is SelectorItem or ScrollBar) return true;
            element = VisualTreeHelper.GetParent(element);
        }

        return false;
    }

    private void Items_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var list = (ListViewBase)sender;
        var point = e.GetCurrentPoint(list);
        if (!point.Properties.IsLeftButtonPressed || IsOnItemOrScrollBar(e.OriginalSource as DependencyObject, list)) return;

        bool add = IsDown(VirtualKey.Control) || IsDown(VirtualKey.Shift);
        _bandBase = add ? [.. SelectedEntries()] : [];
        if (!add) list.SelectedItems.Clear();
        _bandList = list;
        _bandStart = point.Position;
        _bandShown = false;
        list.CapturePointer(e.Pointer);
        list.Focus(FocusState.Pointer);
    }

    private void Items_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_bandList is not { } list || !ReferenceEquals(sender, list)) return;
        var now = e.GetCurrentPoint(list).Position;
        if (!_bandShown && Math.Abs(now.X - _bandStart.X) < 4 && Math.Abs(now.Y - _bandStart.Y) < 4) return;
        _bandShown = true;

        var band = new Rect(_bandStart, now);
        var toOverlay = list.TransformToVisual(SelectionOverlay);
        var shown = toOverlay.TransformBounds(band);
        Canvas.SetLeft(SelectionRect, shown.X);
        Canvas.SetTop(SelectionRect, shown.Y);
        SelectionRect.Width = shown.Width;
        SelectionRect.Height = shown.Height;
        SelectionRect.Visibility = Visibility.Visible;

        var wanted = new HashSet<FileEntry>(_bandBase);
        foreach (var entry in _items)
        {
            if (list.ContainerFromItem(entry) is not FrameworkElement container) continue;
            var bounds = container.TransformToVisual(list).TransformBounds(new Rect(0, 0, container.ActualWidth, container.ActualHeight));
            if (Intersects(bounds, band)) wanted.Add(entry);
        }

        var current = new HashSet<FileEntry>(list.SelectedItems.OfType<FileEntry>());
        foreach (var entry in current)
        {
            if (!wanted.Contains(entry)) list.SelectedItems.Remove(entry);
        }

        foreach (var entry in wanted)
        {
            if (!current.Contains(entry)) list.SelectedItems.Add(entry);
        }
    }

    private void Items_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_bandList is { } list && ReferenceEquals(sender, list)) list.ReleasePointerCapture(e.Pointer);
        EndBand();
    }

    private void EndBand()
    {
        _bandList = null;
        _bandShown = false;
        SelectionRect.Visibility = Visibility.Collapsed;
    }

    private static bool Intersects(Rect a, Rect b) =>
        a.X < b.X + b.Width && b.X < a.X + a.Width && a.Y < b.Y + b.Height && b.Y < a.Y + a.Height;

    private void Items_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(sender, ActiveList)) return;
        int selected = ActiveList.SelectedItems.Count;
        StatusText.Text = selected > 1 ? $"항목 {_items.Count:N0}개 중 {selected:N0}개 선택" : $"항목 {_items.Count:N0}개";
    }
}
