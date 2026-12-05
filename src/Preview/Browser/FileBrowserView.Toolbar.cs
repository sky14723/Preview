using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.Win32;
using Preview.Models;
using Preview.Shell;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Preview.Browser;

public enum SortKey { Name, Modified, Size, Type }

/// <summary>The big-icon main menu, size slider, preview pane and status bar.</summary>
public sealed partial class FileBrowserView
{
    private SortKey _sortKey = SortKey.Name;
    private bool _sortDescending;
    private bool _syncingSlider;
    private bool _ready;
    private int _previewToken;
    private double _treeWidth = 260;
    private double _previewWidth = 300;

    /// <summary>"편집하기": the window opens the file for editing in its own window.</summary>
    public event EventHandler<string>? EditRequested;

    private void InitializeToolbar()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(SettingsKey);
            if (key?.GetValue("Sort") is string sort && Enum.TryParse(sort, out SortKey k)) _sortKey = k;
            _sortDescending = key?.GetValue("SortDescending") is int d && d != 0;
            if (key?.GetValue("PreviewPane") is int pane) PreviewPaneToggle.IsChecked = pane != 0;
            if (key?.GetValue("TreeWidth") is string tw && double.TryParse(tw, System.Globalization.CultureInfo.InvariantCulture, out double t)) _treeWidth = Math.Clamp(t, 120, 900);
            if (key?.GetValue("PreviewWidth") is string pw && double.TryParse(pw, System.Globalization.CultureInfo.InvariantCulture, out double v)) _previewWidth = Math.Clamp(v, 160, 1200);
        }
        catch
        {
        }

        TreeColumn.Width = new GridLength(_treeWidth);
        TreeSplitter.Target = TreeColumn;
        TreeSplitter.MinSize = 120;
        TreeSplitter.MaxSize = 900;
        TreeSplitter.Resized += (_, w) =>
        {
            _treeWidth = w;
            SaveSetting("TreeWidth", w.ToString(System.Globalization.CultureInfo.InvariantCulture));
        };
        PreviewSplitter.Target = PreviewColumn;
        PreviewSplitter.Invert = true;
        PreviewSplitter.MinSize = 160;
        PreviewSplitter.MaxSize = 1200;
        PreviewSplitter.Resized += (_, w) =>
        {
            _previewWidth = w;
            SaveSetting("PreviewWidth", w.ToString(System.Globalization.CultureInfo.InvariantCulture));
        };
        try
        {
            Windows.ApplicationModel.DataTransfer.Clipboard.ContentChanged += (_, _) => DispatcherQueue.TryEnqueue(UpdateCommandStates);
        }
        catch
        {
        }

        var theme = Appearance.Theme;
        ThemeSystem.IsChecked = theme == AppThemeChoice.System;
        ThemeLight.IsChecked = theme == AppThemeChoice.Light;
        ThemeDark.IsChecked = theme == AppThemeChoice.Dark;

        SyncSortMenu();
        ApplyPreviewPane();
        SyncSizeSlider();
        UpdateSelectionInfo();
    }

    private void Theme_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag } && Enum.TryParse(tag, out AppThemeChoice theme)) Appearance.SetTheme(theme);
    }

        private void SaveSetting(string name, object value)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(SettingsKey);
            if (value is bool b) key.SetValue(name, b ? 1 : 0, RegistryValueKind.DWord);
            else key.SetValue(name, value.ToString()!);
        }
        catch
        {
        }
    }

    // ---- Commands ----------------------------------------------------------------

    private void OpenSelected_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedEntries() is { Count: > 0 } entries) Open(entries[0]);
        else StatusText.Text = "먼저 파일을 고르세요.";
    }

    private void Copy_Click(object sender, RoutedEventArgs e) => _ = SetClipboardAsync(cut: false);

    private void Cut_Click(object sender, RoutedEventArgs e) => _ = SetClipboardAsync(cut: true);

    private void Paste_Click(object sender, RoutedEventArgs e) => _ = PasteAsync();

    private void Delete_Click(object sender, RoutedEventArgs e) => _ = DeleteSelectedAsync(permanent: false);

    private void Rename_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedEntries() is { Count: 1 } one) _ = RenameAsync(one[0]);
        else StatusText.Text = "이름을 바꿀 파일을 하나만 고르세요.";
    }

    private void NewFolder_Click(object sender, RoutedEventArgs e) => _ = NewFolderAsync();

    private void SelectAll_Click(object sender, RoutedEventArgs e) => ActiveList.SelectAll();

    private void Edit_Click(object sender, RoutedEventArgs e)
    {
        var entry = SelectedEntries().FirstOrDefault(x => !x.IsFolder);
        if (entry is null)
        {
            StatusText.Text = "편집할 파일을 고르세요.";
            return;
        }

        var kind = FileKinds.Get(entry.FullPath);
        if (kind is FileKind.Image or FileKind.Text) EditRequested?.Invoke(this, entry.FullPath);
        else DefaultApp.Open(entry.FullPath, OwnerWindow);
    }

    // ---- Sorting ------------------------------------------------------------------

    private void SyncSortMenu()
    {
        foreach (var item in SortMenu.Items.OfType<RadioMenuFlyoutItem>())
        {
            item.IsChecked = item.Tag as string == (item.GroupName == "SortKey" ? _sortKey.ToString() : _sortDescending ? "Descending" : "Ascending");
        }
    }

    private void Sort_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag } && Enum.TryParse(tag, out SortKey key))
        {
            _sortKey = key;
            SaveSetting("Sort", key);
            SyncSortMenu();
            Refresh();
        }
    }

    private void SortDirection_Click(object sender, RoutedEventArgs e)
    {
        _sortDescending = (sender as FrameworkElement)?.Tag as string == "Descending";
        SaveSetting("SortDescending", _sortDescending);
        SyncSortMenu();
        Refresh();
    }

    // ---- Size slider ----------------------------------------------------------------

    private void SyncSizeSlider()
    {
        _syncingSlider = true;
        SizeSlider.Value = IsIconMode(_mode) ? ViewLayout.Current.IconSize : ViewLayout.MinIconSize;
        _syncingSlider = false;
    }

    private void SizeSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncingSlider || !_ready) return;
        ViewLayout.Current.IconSize = e.NewValue;
        double now = ViewLayout.Current.IconSize;
        var nearest = now >= 192 ? BrowserViewMode.ExtraLarge : now >= 72 ? BrowserViewMode.Large : BrowserViewMode.Medium;
        if (nearest != _mode) ApplyMode(nearest);
        else
        {
            RefreshThumbnails();
            SaveViewSettings();
        }
    }

    // ---- Preview pane and status bar ------------------------------------------------

    private void PreviewPane_Click(object sender, RoutedEventArgs e)
    {
        ApplyPreviewPane();
        SaveSetting("PreviewPane", PreviewPaneToggle.IsChecked == true);
        UpdateSelectionInfo();
    }

    private void ApplyPreviewPane()
    {
        bool on = PreviewPaneToggle.IsChecked == true;
        PreviewColumn.Width = new GridLength(on ? _previewWidth : 0);
        PreviewPane.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        PreviewSplitter.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateSelectionInfo()
    {
        var selected = SelectedEntries();
        TotalText.Text = $"총 {_items.Count:N0}개 개체";
        long bytes = selected.Where(x => !x.IsFolder).Sum(x => x.Size);
        SelectionText.Text = selected.Count == 0 ? string.Empty : $"{selected.Count:N0}개 개체 선택 ({FormatSize(bytes)})";
        ImageInfoText.Text = string.Empty;
        UpdateCommandStates(selected);
        _ = ShowPreviewAsync(selected.Count == 1 ? selected[0] : null);
    }

    private void UpdateCommandStates() => UpdateCommandStates(SelectedEntries());

    /// <summary>Buttons that need a selection are greyed out when nothing is selected.</summary>
    private void UpdateCommandStates(List<FileEntry> selected)
    {
        bool any = selected.Count > 0;
        OpenButton.IsEnabled = any;
        CopyButton.IsEnabled = any;
        CutButton.IsEnabled = any;
        DeleteButton.IsEnabled = any;
        CompressButton.IsEnabled = any;
        RenameButton.IsEnabled = selected.Count == 1;
        EditButton.IsEnabled = selected.Count == 1 && !selected[0].IsFolder;
        bool rotatable = selected.Any(x => !x.IsFolder && (s_orientationFormats.Contains(Path.GetExtension(x.FullPath)) || s_pixelFormats.Contains(Path.GetExtension(x.FullPath))));
        RotateLeftButton.IsEnabled = rotatable;
        RotateRightButton.IsEnabled = rotatable;
        ConvertButton.IsEnabled = selected.Any(x => !x.IsFolder && Imaging.ImageConvertTasks.CanConvert(x.FullPath));
        PasteButton.IsEnabled = ClipboardHasFiles();
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.##} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024.0:0.##} MB",
        _ => $"{bytes / 1024.0 / 1024.0 / 1024.0:0.##} GB",
    };

    private async Task ShowPreviewAsync(FileEntry? entry)
    {
        int token = ++_previewToken;
        if (entry is null)
        {
            PreviewImage.Source = null;
            PreviewName.Text = string.Empty;
            PreviewInfo.Text = string.Empty;
            return;
        }

        PreviewName.Text = entry.Name;
        PreviewInfo.Text = entry.IsFolder ? entry.TypeName : $"{entry.TypeName} · {FormatSize(entry.Size)} · {entry.ModifiedText}";
        await Task.Delay(120); // don't load for every item while the selection is moving
        if (token != _previewToken) return;

        bool showPane = PreviewPaneToggle.IsChecked == true;
        if (showPane)
        {
            var image = await ThumbnailLoader.LoadAsync(entry.FullPath, entry.IsFolder, 512);
            if (token != _previewToken) return;
            PreviewImage.Source = image;
        }

        if (!entry.IsFolder && FileKinds.Get(entry.FullPath) == FileKind.Image)
        {
            try
            {
                var file = await StorageFile.GetFileFromPathAsync(entry.FullPath);
                var props = await file.Properties.GetImagePropertiesAsync();
                if (token != _previewToken || props.Width == 0) return;
                ImageInfoText.Text = $"{props.Width} x {props.Height}";
                PreviewInfo.Text = $"{props.Width} x {props.Height} · {FormatSize(entry.Size)} · {entry.ModifiedText}";
            }
            catch
            {
            }
        }
    }

    // ---- Rotate pictures ------------------------------------------------------------

    private void RotateLeft_Click(object sender, RoutedEventArgs e) => _ = RotateSelectedAsync(clockwise: false);

    private void RotateRight_Click(object sender, RoutedEventArgs e) => _ = RotateSelectedAsync(clockwise: true);

    private static readonly HashSet<string> s_orientationFormats = new(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".jfif", ".tif", ".tiff", ".heic", ".heif" };
    private static readonly HashSet<string> s_pixelFormats = new(StringComparer.OrdinalIgnoreCase) { ".png", ".bmp", ".gif" };

    /// <summary>
    /// JPEG/TIFF/HEIC: only the orientation tag changes, so the picture isn't re-compressed.
    /// PNG/BMP/GIF: the pixels are turned (these formats are lossless).
    /// </summary>
    private async Task RotateSelectedAsync(bool clockwise)
    {
        var targets = SelectedEntries().Where(x => !x.IsFolder && (s_orientationFormats.Contains(Path.GetExtension(x.FullPath)) || s_pixelFormats.Contains(Path.GetExtension(x.FullPath)))).ToList();
        if (targets.Count == 0)
        {
            StatusText.Text = "돌릴 사진(JPEG, PNG, BMP, GIF, TIFF, HEIC)을 고르세요.";
            return;
        }

        int done = 0;
        var failures = new List<string>();
        foreach (var entry in targets)
        {
            try
            {
                await RotateFileAsync(entry.FullPath, clockwise);
                done++;
            }
            catch (Exception ex)
            {
                failures.Add($"{entry.Name}: {ex.Message}");
            }
        }

        StatusText.Text = failures.Count == 0 ? $"{done}장을 돌렸어요." : $"{done}장을 돌렸고 {failures.Count}장은 못 돌렸어요. {failures[0]}";
        foreach (var entry in targets)
        {
            entry.Thumbnail = null;
            entry.ThumbnailSize = 0;
            if (ActiveList.ContainerFromItem(entry) is not null) _ = LoadThumbnailAsync(entry);
        }

        UpdateSelectionInfo();
    }

    private static async Task RotateFileAsync(string path, bool clockwise)
    {
        var file = await StorageFile.GetFileFromPathAsync(path);
        string ext = Path.GetExtension(path);
        using var stream = await file.OpenAsync(FileAccessMode.ReadWrite);
        var decoder = await BitmapDecoder.CreateAsync(stream);

        if (s_orientationFormats.Contains(ext))
        {
            ushort current = 1;
            var existing = await decoder.BitmapProperties.GetPropertiesAsync(["System.Photo.Orientation"]);
            if (existing.TryGetValue("System.Photo.Orientation", out var value) && value.Value is ushort o and >= 1 and <= 8) current = o;
            ushort next = (ushort)(clockwise
                ? current switch { 1 => 6, 6 => 3, 3 => 8, 8 => 1, 2 => 7, 7 => 4, 4 => 5, _ => 2 }
                : current switch { 1 => 8, 8 => 3, 3 => 6, 6 => 1, 2 => 5, 5 => 4, 4 => 7, _ => 2 });
            var props = new BitmapPropertySet { ["System.Photo.Orientation"] = new BitmapTypedValue(next, Windows.Foundation.PropertyType.UInt16) };

            try
            {
                // Lossless: rewrite just the tag in place.
                var inPlace = await BitmapEncoder.CreateForInPlacePropertyEncodingAsync(decoder);
                await inPlace.BitmapProperties.SetPropertiesAsync(props);
                await inPlace.FlushAsync();
                return;
            }
            catch
            {
                // Not enough room for the tag in the file: copy it with the new tag (JPEG data stays as is).
            }

            using var copy = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateForTranscodingAsync(copy, decoder);
            await encoder.BitmapProperties.SetPropertiesAsync(props);
            await encoder.FlushAsync();
            await ReplaceAsync(stream, copy);
            return;
        }

        using (var copy = new InMemoryRandomAccessStream())
        {
            var encoder = await BitmapEncoder.CreateForTranscodingAsync(copy, decoder);
            encoder.BitmapTransform.Rotation = clockwise ? BitmapRotation.Clockwise90Degrees : BitmapRotation.Clockwise270Degrees;
            await encoder.FlushAsync();
            await ReplaceAsync(stream, copy);
        }
    }

    private static async Task ReplaceAsync(IRandomAccessStream target, IRandomAccessStream source)
    {
        source.Seek(0);
        target.Seek(0);
        target.Size = 0;
        await RandomAccessStream.CopyAsync(source, target);
        await target.FlushAsync();
    }
}
