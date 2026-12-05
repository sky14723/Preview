using System.Collections.ObjectModel;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Preview.Models;
using Preview.Shell;
using Preview.Viewer;
using Windows.Storage;
using Windows.System;
using Windows.UI.Core;

namespace Preview.Browser;

/// <summary>Explorer-style browser: folder tree on the left, folder contents on the right.</summary>
public sealed partial class FileBrowserView : UserControl
{
    private const uint IconSize = 96;

    private readonly ObservableCollection<FolderNode> _roots = [];
    private readonly Stack<string> _back = new();
    private readonly Stack<string> _forward = new();
    private ObservableCollection<FileEntry> _items = [];
    private string? _current;
    private int _loadToken;
    private bool _details;
    private bool _showAll;

    public FileBrowserView()
    {
        InitializeComponent();
        BuildRoots();
        FolderTree.ItemsSource = _roots;
        UpdateNavButtons();
        UpdateMenuItem.Text = $"업데이트 확인 (현재 {Update.UpdateService.CurrentText})";
    }

    /// <summary>Raised when the user opens a file this app can show (e.g. an image).</summary>
    public event EventHandler<string>? FileOpenRequested;

    public string? CurrentFolder => _current;

    private ListViewBase ActiveList => _details ? DetailsView : IconView;

    public static string DefaultFolder
    {
        get
        {
            string pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
            return Directory.Exists(pictures) ? pictures : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }
    }

    public void Navigate(string folder, string? select = null, bool addToHistory = true)
    {
        if (!Directory.Exists(folder)) return;
        folder = Path.GetFullPath(folder);

        if (addToHistory && _current is not null && !SamePath(_current, folder))
        {
            _back.Push(_current);
            _forward.Clear();
        }

        _current = folder;
        AddressBox.Text = folder;
        UpdateNavButtons();
        _ = LoadItemsAsync(folder, select);
    }

    public void FocusList() => ActiveList.Focus(FocusState.Programmatic);

    // ---- Loading ----------------------------------------------------------

    private async Task LoadItemsAsync(string folder, string? select)
    {
        int token = ++_loadToken;
        StatusText.Text = "읽는 중…";

        List<FileEntry> entries;
        string? error = null;
        try
        {
            bool showAll = _showAll;
            entries = await Task.Run(() => Enumerate(folder, showAll));
        }
        catch (Exception ex)
        {
            entries = [];
            error = ex.Message;
        }

        if (token != _loadToken) return;

        _items = new ObservableCollection<FileEntry>(entries);
        IconView.ItemsSource = _items;
        DetailsView.ItemsSource = _items;
        StatusText.Text = error ?? $"항목 {entries.Count:N0}개";
        EmptyText.Visibility = entries.Count == 0 && error is null ? Visibility.Visible : Visibility.Collapsed;

        if (select is not null && entries.FirstOrDefault(e => SamePath(e.FullPath, select)) is { } selected)
        {
            ActiveList.SelectedItem = selected;
            ActiveList.ScrollIntoView(selected);
        }
    }

    private static List<FileEntry> Enumerate(string folder, bool showAll)
    {
        var dir = new DirectoryInfo(folder);
        var options = new EnumerationOptions
        {
            AttributesToSkip = System.IO.FileAttributes.Hidden | System.IO.FileAttributes.System,
            IgnoreInaccessible = true,
        };

        var folders = dir.EnumerateDirectories("*", options).Select(FileEntry.ForFolder).ToList();
        // By default only list files Preview can open itself.
        var files = dir.EnumerateFiles("*", options)
            .Where(f => showAll || FileKinds.IsPreviewable(f.Name))
            .Select(FileEntry.ForFile)
            .ToList();
        folders.Sort((a, b) => Native.StrCmpLogicalW(a.Name, b.Name));
        files.Sort((a, b) => Native.StrCmpLogicalW(a.Name, b.Name));
        folders.AddRange(files);
        return folders;
    }

    private void BuildRoots()
    {
        void Add(string name, string? path, string glyph)
        {
            if (!string.IsNullOrEmpty(path) && Directory.Exists(path)) _roots.Add(new FolderNode(name, path, glyph));
        }

        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Add("바탕 화면", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "");
        Add("다운로드", Path.Combine(profile, "Downloads"), "");
        Add("문서", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "");
        Add("사진", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "");

        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady) continue;
                bool removable = drive.DriveType == DriveType.Removable;
                string label = !string.IsNullOrWhiteSpace(drive.VolumeLabel)
                    ? drive.VolumeLabel
                    : removable ? "이동식 디스크" : "로컬 디스크";
                Add($"{label} ({drive.Name.TrimEnd('\\')})", drive.RootDirectory.FullName, removable ? "" : "");
            }
            catch (Exception)
            {
                // Drive disappeared or is not accessible.
            }
        }
    }

    // ---- Opening ----------------------------------------------------------

    private async void Open(FileEntry entry)
    {
        if (entry.IsFolder)
        {
            Navigate(entry.FullPath);
        }
        else if (FileKinds.IsPreviewable(entry.FullPath))
        {
            FileOpenRequested?.Invoke(this, entry.FullPath);
        }
        else
        {
            // Not something we preview yet: hand it to its default Windows app.
            try
            {
                var file = await StorageFile.GetFileFromPathAsync(entry.FullPath);
                await Launcher.LaunchFileAsync(file);
            }
            catch (Exception ex)
            {
                StatusText.Text = ex.Message;
            }
        }
    }

    private void Items_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is FileEntry entry)
        {
            Open(entry);
            e.Handled = true;
        }
    }

    private void Items_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Enter when ActiveList.SelectedItem is FileEntry entry:
                Open(entry);
                break;
            case VirtualKey.Back:
                GoUp();
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    protected override void OnKeyDown(KeyRoutedEventArgs e)
    {
        bool alt = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu).HasFlag(CoreVirtualKeyStates.Down);
        switch (e.Key)
        {
            case VirtualKey.Left when alt:
                GoBack();
                break;
            case VirtualKey.Right when alt:
                GoForward();
                break;
            case VirtualKey.Up when alt:
                GoUp();
                break;
            case VirtualKey.F5:
                Refresh();
                break;
            default:
                base.OnKeyDown(e);
                return;
        }

        e.Handled = true;
    }

    private void Items_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.Item is not FileEntry entry) return;

        if (args.InRecycleQueue)
        {
            entry.Thumbnail = null;
            return;
        }

        if (entry.Thumbnail is null && !entry.IsLoading) _ = LoadThumbnailAsync(entry);
    }

    private static async Task LoadThumbnailAsync(FileEntry entry)
    {
        entry.IsLoading = true;
        try
        {
            entry.Thumbnail = await ThumbnailLoader.LoadAsync(entry.FullPath, entry.IsFolder, IconSize);
        }
        finally
        {
            entry.IsLoading = false;
        }
    }

    // ---- Tree -------------------------------------------------------------

    private async void FolderTree_Expanding(TreeView sender, TreeViewExpandingEventArgs args)
    {
        if (args.Item is FolderNode node) await node.LoadChildrenAsync();
    }

    private void FolderTree_ItemInvoked(TreeView sender, TreeViewItemInvokedEventArgs args)
    {
        if (args.InvokedItem is FolderNode node) Navigate(node.FullPath);
    }

    // ---- Navigation bar ---------------------------------------------------

    private void GoBack()
    {
        if (_back.Count == 0 || _current is null) return;
        _forward.Push(_current);
        Navigate(_back.Pop(), addToHistory: false);
    }

    private void GoForward()
    {
        if (_forward.Count == 0 || _current is null) return;
        _back.Push(_current);
        Navigate(_forward.Pop(), addToHistory: false);
    }

    private void GoUp()
    {
        if (_current is null) return;
        var parent = Directory.GetParent(_current);
        if (parent is not null) Navigate(parent.FullName, select: _current);
    }

    private void Refresh()
    {
        if (_current is not null) _ = LoadItemsAsync(_current, (ActiveList.SelectedItem as FileEntry)?.FullPath);
    }

    private void UpdateNavButtons()
    {
        BackButton.IsEnabled = _back.Count > 0;
        ForwardButton.IsEnabled = _forward.Count > 0;
        UpButton.IsEnabled = _current is not null && Directory.GetParent(_current) is not null;
    }

    private void Back_Click(object sender, RoutedEventArgs e) => GoBack();

    private void Forward_Click(object sender, RoutedEventArgs e) => GoForward();

    private void Up_Click(object sender, RoutedEventArgs e) => GoUp();

    private void Refresh_Click(object sender, RoutedEventArgs e) => Refresh();

    private void AddressBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        string path = Environment.ExpandEnvironmentVariables(AddressBox.Text.Trim().Trim('"'));
        if (Directory.Exists(path))
        {
            Navigate(path);
            FocusList();
        }
        else if (File.Exists(path))
        {
            Navigate(Path.GetDirectoryName(path)!, select: path);
            if (FileKinds.IsPreviewable(path)) FileOpenRequested?.Invoke(this, path);
        }
        else
        {
            StatusText.Text = "경로를 찾을 수 없어요.";
        }

        e.Handled = true;
    }

    private void SetDetails(bool details)
    {
        var selected = ActiveList.SelectedItem;
        _details = details;
        IconView.Visibility = details ? Visibility.Collapsed : Visibility.Visible;
        DetailsPanel.Visibility = details ? Visibility.Visible : Visibility.Collapsed;
        IconsMenuItem.IsChecked = !details;
        DetailsMenuItem.IsChecked = details;
        if (selected is not null)
        {
            ActiveList.SelectedItem = selected;
            ActiveList.ScrollIntoView(selected);
        }
    }

    private void ShowAll_Click(object sender, RoutedEventArgs e)
    {
        _showAll = ShowAllMenuItem.IsChecked;
        Refresh();
    }

    private void ViewIcons_Click(object sender, RoutedEventArgs e) => SetDetails(false);

    private void ViewDetails_Click(object sender, RoutedEventArgs e) => SetDetails(true);

    // ---- Compress / extract ---------------------------------------------

    private List<FileEntry> SelectedEntries() => ActiveList.SelectedItems.OfType<FileEntry>().ToList();

    private void Compress_Click(object sender, RoutedEventArgs e) => _ = CompressSelectedAsync();

    private async Task CompressSelectedAsync()
    {
        var entries = SelectedEntries();
        if (entries.Count == 0)
        {
            StatusText.Text = "압축할 파일이나 폴더를 먼저 고르세요. Ctrl이나 Shift를 누른 채 클릭하면 여러 개를 고를 수 있어요.";
            return;
        }

        string? folder = _current;
        string? archive = await Archives.ArchiveTasks.CompressAsync(XamlRoot, entries.Select(x => x.FullPath).ToList());
        if (archive is null) return;
        StatusText.Text = $"{Path.GetFileName(archive)}을(를) 만들었어요.";
        if (folder is not null && _current is not null && SamePath(folder, _current)) _ = LoadItemsAsync(_current, archive);
    }

    private async Task ExtractSelectedAsync(bool intoFolder)
    {
        string? folder = _current;
        string? last = null;
        foreach (var entry in SelectedEntries().Where(x => !x.IsFolder && Archives.ArchiveStore.IsArchive(x.FullPath)))
        {
            last = await Archives.ArchiveTasks.ExtractAsync(XamlRoot, entry.FullPath, intoFolder, reveal: false) ?? last;
        }

        if (last is null) return;
        StatusText.Text = "압축을 풀었어요.";
        if (folder is not null && _current is not null && SamePath(folder, _current)) _ = LoadItemsAsync(_current, intoFolder ? last : null);
    }

    private void Items_ContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        // Right-clicking an item that isn't selected selects just that item, as in Explorer.
        if ((args.OriginalSource as FrameworkElement)?.DataContext is FileEntry clicked && !ActiveList.SelectedItems.Contains(clicked))
        {
            ActiveList.SelectedItems.Clear();
            ActiveList.SelectedItem = clicked;
        }

        var entries = SelectedEntries();
        if (entries.Count == 0) return;

        var menu = new MenuFlyout();
        if (entries.Count == 1)
        {
            var open = new MenuFlyoutItem { Text = "열기", Icon = new FontIcon { Glyph = "\uE8E5" } };
            var target = entries[0];
            open.Click += (_, _) => Open(target);
            menu.Items.Add(open);
            menu.Items.Add(new MenuFlyoutSeparator());
        }

        var compress = new MenuFlyoutItem { Text = "압축하기…", Icon = new FontIcon { Glyph = "\uF012" } };
        compress.Click += (_, _) => _ = CompressSelectedAsync();
        menu.Items.Add(compress);

        var archives = entries.Where(x => !x.IsFolder && Archives.ArchiveStore.IsArchive(x.FullPath)).ToList();
        if (archives.Count > 0)
        {
            string name = archives.Count == 1 ? Path.GetFileNameWithoutExtension(archives[0].Name) : "각 압축 파일 이름";
            if (name.EndsWith(".tar", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
            var toFolder = new MenuFlyoutItem { Text = $"\"{name}\" 폴더에 풀기", Icon = new FontIcon { Glyph = "\uE8B7" } };
            toFolder.Click += (_, _) => _ = ExtractSelectedAsync(intoFolder: true);
            var here = new MenuFlyoutItem { Text = "여기에 풀기", Icon = new FontIcon { Glyph = "\uE896" } };
            here.Click += (_, _) => _ = ExtractSelectedAsync(intoFolder: false);
            menu.Items.Add(toFolder);
            menu.Items.Add(here);
        }

        if (args.TryGetPosition(sender, out var point)) menu.ShowAt(sender, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = point });
        else menu.ShowAt((FrameworkElement)sender);
        args.Handled = true;
    }

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e) => await Update.UpdateDialog.CheckAsync(XamlRoot, manual: true);

    private async void DefaultApp_Click(object sender, RoutedEventArgs e) => await FileAssociationDialog.ShowAsync(XamlRoot);

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b), StringComparison.OrdinalIgnoreCase);
}
