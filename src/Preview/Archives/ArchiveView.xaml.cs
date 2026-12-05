using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Preview.Models;
using Preview.Shell;
using Windows.System;

namespace Preview.Archives;

/// <summary>Lists what's inside a zip/7z/rar/tar and opens files from it without unpacking everything.</summary>
public sealed partial class ArchiveView : UserControl
{
    private string? _path;
    private List<ArchiveItem> _all = [];
    private string _folder = string.Empty;
    private int _token;
    private CancellationTokenSource? _extractCts;

    public ArchiveView()
    {
        InitializeComponent();
    }

    public event EventHandler? BackRequested;

    /// <summary>Show these images (virtual archive paths) in the viewer, starting at the index.</summary>
    public event EventHandler<(IReadOnlyList<string> Files, int Index)>? ImagesRequested;

    /// <summary>Open this unpacked temp file in the matching viewer.</summary>
    public event EventHandler<string>? FileRequested;

    public string? FilePath => _path;

    public bool IsOpen => _path is not null;

    public void UseCloseButton()
    {
        BackGlyph.Glyph = "";
        BackButton.Label = "닫기";
        ToolTipService.SetToolTip(BackButton, "닫기 (Esc)");
    }

    public async Task OpenAsync(string path)
    {
        Close();
        int token = ++_token;
        _path = path;
        StatusFile.Text = path;
        Message.Text = "여는 중…";
        try
        {
            var items = await Task.Run(() => ArchiveStore.List(path));
            if (token != _token) return;
            _all = items;
            Message.Text = items.Count == 0 ? "비어 있는 압축 파일이에요." : string.Empty;

            // Many archives wrap everything in one top folder: step into it.
            var top = items.Where(i => !i.Key.Contains('/')).ToList();
            ShowFolder(top.Count == 1 && top[0].IsDirectory ? top[0].Key : string.Empty);
        }
        catch (Exception ex)
        {
            if (token != _token) return;
            Diagnostics.Write($"archive open {path}: {ex}");
            Message.Text = $"압축 파일을 읽을 수 없어요.\n{ex.Message}";
        }
    }

    public void Close()
    {
        _token++;
        _extractCts?.Cancel();
        if (_path is not null) ArchiveStore.Release(_path);
        _path = null;
        _all = [];
        _folder = string.Empty;
        Items.ItemsSource = null;
        Breadcrumb.Text = StatusFile.Text = StatusCount.Text = Message.Text = string.Empty;
        Progress.Visibility = Visibility.Collapsed;
    }

    public void FocusContent()
    {
        Items.Focus(FocusState.Programmatic);
        if (Items.SelectedIndex < 0 && Items.Items.Count > 0) Items.SelectedIndex = 0;
    }

    /// <summary>After coming back from the viewer, select the file that was being looked at.</summary>
    public void Reveal(string? virtualPath)
    {
        if (virtualPath is null || !ArchivePath.TryParse(virtualPath, out var archive, out var key)
            || !string.Equals(archive, _path, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string folder = key.Contains('/') ? key[..key.LastIndexOf('/')] : string.Empty;
        if (!string.Equals(folder, _folder, StringComparison.OrdinalIgnoreCase)) ShowFolder(folder);
        if (Items.ItemsSource is List<ArchiveRow> rows && rows.FindIndex(r => r.Item.Key.Equals(key, StringComparison.OrdinalIgnoreCase)) is int i and >= 0)
        {
            Items.SelectedIndex = i;
            Items.ScrollIntoView(rows[i]);
        }
    }

    private void ShowFolder(string folder)
    {
        _folder = folder;
        string prefix = folder.Length == 0 ? string.Empty : folder + "/";
        var rows = _all
            .Where(i => i.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && i.Key.Length > prefix.Length && !i.Key[prefix.Length..].Contains('/'))
            .OrderBy(i => !i.IsDirectory)
            .ThenBy(i => i.Name, NaturalFileNameComparer.Instance)
            .Select(ToRow)
            .ToList();
        Items.ItemsSource = rows;
        Breadcrumb.Text = Path.GetFileName(_path) + (folder.Length > 0 ? "  ›  " + folder.Replace("/", "  ›  ") : string.Empty);
        UpButton.IsEnabled = folder.Length > 0;
        int images = rows.Count(r => !r.Item.IsDirectory && FileKinds.Get(r.Name) == FileKind.Image);
        SlideshowButton.IsEnabled = images > 0;
        StatusCount.Text = $"폴더 {rows.Count(r => r.Item.IsDirectory)}개 · 파일 {rows.Count(r => !r.Item.IsDirectory)}개";
        if (rows.Count > 0) Items.SelectedIndex = 0;
    }

    private static ArchiveRow ToRow(ArchiveItem item)
    {
        if (item.IsDirectory) return new ArchiveRow(item, "", "폴더");
        string ext = Path.GetExtension(item.Name).TrimStart('.').ToUpperInvariant();
        string glyph = FileKinds.Get(item.Name) switch
        {
            FileKind.Image => "",
            FileKind.Pdf => "",
            FileKind.Text => "",
            FileKind.Document => "",
            FileKind.Media => "",
            FileKind.Archive => "",
            _ => "",
        };
        string type = item.IsEncrypted ? $"{ext} (암호)" : ext.Length > 0 ? $"{ext} 파일" : "파일";
        return new ArchiveRow(item, glyph, type);
    }

    private async Task OpenRowAsync(ArchiveRow row)
    {
        if (_path is not { } archive) return;
        var item = row.Item;
        if (item.IsDirectory)
        {
            ShowFolder(item.Key);
            return;
        }

        var kind = FileKinds.Get(item.Name);
        if (kind == FileKind.Image)
        {
            var images = CurrentImages();
            int index = images.FindIndex(p => p.EndsWith(ArchivePath.Separator + item.Key, StringComparison.OrdinalIgnoreCase));
            ImagesRequested?.Invoke(this, (images, Math.Max(0, index)));
            return;
        }

        // Everything else needs a real file: unpack just this one to temp.
        int token = _token;
        Message.Text = $"{item.Name} 꺼내는 중…";
        try
        {
            string temp = await Task.Run(() => ArchiveStore.ExtractToTemp(archive, item.Key));
            if (token != _token) return;
            Message.Text = string.Empty;
            if (kind is FileKind.Other)
            {
                await Launcher.LaunchFileAsync(await Windows.Storage.StorageFile.GetFileFromPathAsync(temp));
            }
            else
            {
                FileRequested?.Invoke(this, temp);
            }
        }
        catch (Exception ex)
        {
            if (token == _token) Message.Text = $"{item.Name}을(를) 열 수 없어요.\n{ex.Message}";
        }
    }

    private List<string> CurrentImages() =>
        (Items.ItemsSource as List<ArchiveRow> ?? [])
            .Where(r => !r.Item.IsDirectory && FileKinds.Get(r.Name) == FileKind.Image)
            .Select(r => ArchivePath.Make(_path!, r.Item.Key))
            .ToList();

    private void GoUp()
    {
        if (_folder.Length == 0) return;
        string from = _folder;
        ShowFolder(_folder.Contains('/') ? _folder[.._folder.LastIndexOf('/')] : string.Empty);
        if (Items.ItemsSource is List<ArchiveRow> rows && rows.FindIndex(r => r.Item.Key == from) is int i and >= 0) Items.SelectedIndex = i;
    }

    public void HandleKey(KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Back:
                if (_folder.Length == 0) return;
                GoUp();
                break;
            case VirtualKey.Escape:
                BackRequested?.Invoke(this, EventArgs.Empty);
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private void Items_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && Items.SelectedItem is ArchiveRow row)
        {
            _ = OpenRowAsync(row);
            e.Handled = true;
        }
    }

    private void Items_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is ArchiveRow row) _ = OpenRowAsync(row);
    }

    private void Back_Click(object sender, RoutedEventArgs e) => BackRequested?.Invoke(this, EventArgs.Empty);

    private void Up_Click(object sender, RoutedEventArgs e) => GoUp();

    private void ViewImages_Click(object sender, RoutedEventArgs e)
    {
        var images = CurrentImages();
        if (images.Count == 0) return;
        int index = Items.SelectedItem is ArchiveRow row ? images.FindIndex(p => p.EndsWith(ArchivePath.Separator + row.Item.Key, StringComparison.OrdinalIgnoreCase)) : 0;
        ImagesRequested?.Invoke(this, (images, Math.Max(0, index)));
    }

    private async void ExtractAll_Click(object sender, RoutedEventArgs e)
    {
        if (_path is not { } archive) return;
        if (SevenZip.CanExtract(archive))
        {
            // 7-Zip handles passwords and split archives; it shows its own progress dialog.
            await ArchiveTasks.ExtractAsync(XamlRoot, archive, intoFolder: true, reveal: true);
            return;
        }

        string name = Path.GetFileNameWithoutExtension(archive);
        if (name.EndsWith(".tar", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        string parent = Path.GetDirectoryName(archive)!;
        string destination = Path.Combine(parent, name);
        for (int n = 2; Directory.Exists(destination) || File.Exists(destination); n++) destination = Path.Combine(parent, $"{name} ({n})");

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "압축 풀기",
            Content = $"아래 폴더에 전체를 풀어요.\n{destination}",
            PrimaryButtonText = "풀기",
            CloseButtonText = "취소",
            DefaultButton = ContentDialogButton.Primary,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        _extractCts?.Cancel();
        var cts = _extractCts = new CancellationTokenSource();
        int token = _token;
        Message.Text = "압축 푸는 중…";
        Progress.Value = 0;
        Progress.Visibility = Visibility.Visible;
        var progress = new Progress<double>(v => { if (token == _token) Progress.Value = v; });
        try
        {
            int count = await Task.Run(() => ArchiveStore.ExtractAll(archive, null, destination, progress, cts.Token));
            if (token != _token) return;
            Message.Text = string.Empty;
            StatusCount.Text = $"{count}개 파일을 풀었어요";
            await Launcher.LaunchFolderPathAsync(destination);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (token == _token) Message.Text = $"압축을 풀 수 없어요.\n{ex.Message}";
        }
        finally
        {
            if (token == _token) Progress.Visibility = Visibility.Collapsed;
        }
    }
}
