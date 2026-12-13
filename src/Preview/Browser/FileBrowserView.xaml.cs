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
    private readonly ObservableCollection<FolderNode> _roots = [];
    private readonly Stack<string> _back = new();
    private readonly Stack<string> _forward = new();
    private ObservableCollection<FileEntry> _items = [];
    private string? _current;
    private int _loadToken;
    private bool _showAll;

    public FileBrowserView()
    {
        try
        {
            InitializeComponent();
        }
        catch (Exception ex)
        {
            // The window only reports "cannot create FileBrowserView"; keep the real reason (with line number).
            CrashLog.Write(ex);
            throw;
        }

        BuildRoots();
        UpdateNavButtons();
        try
        {
            InitializeViews();
            InitializeToolbar();
        }
        catch (Exception ex)
        {
            // Never lose the whole file list over a view setting.
            CrashLog.Write(ex);
        }

        try
        {
            UpdateMenuItem.Text = $"업데이트… (현재 {Update.UpdateService.CurrentText})";
        }
        catch (Exception ex)
        {
            CrashLog.Write(ex);
        }

        _ready = true;
    }

    /// <summary>Raised when the user opens a file this app can show (e.g. an image).</summary>
    public event EventHandler<string>? FileOpenRequested;

    public string? CurrentFolder => _current;

    private ListViewBase ActiveList => ListFor(_mode);

    private ListViewBase ListFor(BrowserViewMode mode) => mode switch
    {
        BrowserViewMode.Small => SmallView,
        BrowserViewMode.List => ListModeView,
        BrowserViewMode.Tiles => TileView,
        BrowserViewMode.Details => DetailsView,
        BrowserViewMode.Content => ContentView,
        _ => IconView,
    };

    private ListViewBase[] AllLists => [IconView, SmallView, ListModeView, TileView, DetailsView, ContentView];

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
        ResetSearch();
        UpdateFavoriteGlyph();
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
            var sortKey = _sortKey;
            bool descending = _sortDescending;
            entries = await Task.Run(() => Enumerate(folder, showAll, sortKey, descending));
        }
        catch (Exception ex)
        {
            entries = [];
            error = ex.Message;
        }

        if (token != _loadToken) return;

        _folderItems = entries;
        if (SearchBox.Text.Trim().Length > 0 && !_searchingSubfolders) entries = FilterByName(entries, SearchBox.Text.Trim());
        _items = new ObservableCollection<FileEntry>(entries);
        // Only the list on screen gets the items, so hidden lists don't load thumbnails.
        foreach (var list in AllLists) list.ItemsSource = ReferenceEquals(list, ActiveList) ? _items : null;
        StatusText.Text = error ?? string.Empty;
        UpdateSelectionInfo();
        EmptyText.Visibility = entries.Count == 0 && error is null ? Visibility.Visible : Visibility.Collapsed;

        if (select is not null && entries.FirstOrDefault(e => SamePath(e.FullPath, select)) is { } selected)
        {
            ActiveList.SelectedItem = selected;
            ActiveList.ScrollIntoView(selected);
        }
    }

    private static List<FileEntry> Enumerate(string folder, bool showAll, SortKey sortKey, bool descending)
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
        Comparison<FileEntry> byName = (a, b) => Native.StrCmpLogicalW(a.Name, b.Name);
        Comparison<FileEntry> compare = sortKey switch
        {
            SortKey.Modified => (a, b) => a.Modified.CompareTo(b.Modified) is var c and not 0 ? c : byName(a, b),
            SortKey.Size => (a, b) => a.Size.CompareTo(b.Size) is var c and not 0 ? c : byName(a, b),
            SortKey.Type => (a, b) => string.Compare(a.TypeName, b.TypeName, StringComparison.CurrentCultureIgnoreCase) is var c and not 0 ? c : byName(a, b),
            _ => byName,
        };
        Comparison<FileEntry> ordered = descending ? (a, b) => compare(b, a) : compare;
        // Folders always come first, as in Explorer.
        folders.Sort(sortKey is SortKey.Size or SortKey.Type ? byName : ordered);
        files.Sort(ordered);
        folders.AddRange(files);
        return folders;
    }

    private void BuildRoots()
    {
        void Add(string name, string? path, string glyph)
        {
            if (string.IsNullOrEmpty(path) || !Directory.Exists(path)) return;
            var folder = new FolderNode(name, path, glyph);
            _roots.Add(folder);
            FolderTree.RootNodes.Add(new TreeViewNode { Content = folder, HasUnrealizedChildren = true });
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
            case VirtualKey.Enter when IsDown(VirtualKey.Menu) && SelectedEntries() is { Count: > 0 } props:
                FileOperations.ShowProperties(OwnerWindow, props[0].FullPath);
                break;
            case VirtualKey.Enter when ActiveList.SelectedItem is FileEntry entry:
                Open(entry);
                break;
            case VirtualKey.Back:
                GoUp();
                break;
            default:
                if (!HandleFileKey(e.Key)) return;
                break;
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
            case VirtualKey.F when IsDown(VirtualKey.Control):
            case VirtualKey.F3:
                SearchBox.Focus(FocusState.Keyboard);
                SearchBox.SelectAll();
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
            entry.ThumbnailSize = 0;
            return;
        }

        if (entry.Thumbnail is null && !entry.IsLoading) _ = LoadThumbnailAsync(entry);
    }

    private async Task LoadThumbnailAsync(FileEntry entry)
    {
        entry.IsLoading = true;
        try
        {
            uint size = ThumbnailRequestSize;
            var thumb = await ThumbnailLoader.LoadAsync(entry.FullPath, entry.IsFolder, size);
            entry.Thumbnail = thumb;
            entry.ThumbnailSize = thumb is null ? 0 : size;
        }
        finally
        {
            entry.IsLoading = false;
        }
    }

    // ---- Tree -------------------------------------------------------------

    private async void FolderTree_Expanding(TreeView sender, TreeViewExpandingEventArgs args)
    {
        try
        {
            var treeNode = args.Node;
            if (treeNode?.Content is not FolderNode folder || !treeNode.HasUnrealizedChildren || folder.IsLoading) return;
            folder.IsLoading = true;
            var subfolders = await folder.ListSubfoldersAsync();
            treeNode.HasUnrealizedChildren = false;
            // Add the children in one go, after the expand has finished laying out.
            foreach (var sub in subfolders)
            {
                treeNode.Children.Add(new TreeViewNode { Content = sub, HasUnrealizedChildren = true });
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"tree expand: {ex.Message}");
        }
    }

    private void FolderTree_ItemInvoked(TreeView sender, TreeViewItemInvokedEventArgs args)
    {
        var folder = args.InvokedItem switch
        {
            TreeViewNode n => n.Content as FolderNode,
            FolderNode f => f,
            _ => null,
        };
        if (folder is not null) Navigate(folder.FullPath);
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
        if (_searchingSubfolders && SearchBox.Text.Trim().Length > 0)
        {
            _ = SearchSubfoldersAsync(SearchBox.Text.Trim());
            return;
        }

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

    private void ShowAll_Click(object sender, RoutedEventArgs e)
    {
        _showAll = ShowAllMenuItem.IsChecked == true;
        Refresh();
    }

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

    private void Convert_Click(object sender, RoutedEventArgs e) => _ = ConvertSelectedAsync();

    private async Task ConvertSelectedAsync()
    {
        var files = SelectedEntries().Where(x => !x.IsFolder && Imaging.ImageConvertTasks.CanConvert(x.FullPath)).Select(x => x.FullPath).ToList();
        if (files.Count == 0)
        {
            StatusText.Text = "변환할 사진을 먼저 고르세요.";
            return;
        }

        string? folder = _current;
        var written = await Imaging.ImageConvertTasks.ConvertAsync(XamlRoot, files, OwnerWindow);
        if (written.Count == 0) return;
        StatusText.Text = written.Count == 1 ? $"{Path.GetFileName(written[0])}(으)로 변환했어요." : $"사진 {written.Count}개를 변환했어요.";
        if (folder is not null && _current is not null && SamePath(folder, _current)) _ = LoadItemsAsync(_current, written[0]);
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

    private async void CheckUpdate_Click(object sender, RoutedEventArgs e) => await Update.UpdateDialog.CheckAsync(XamlRoot, manual: true);

    private async void About_Click(object sender, RoutedEventArgs e) => await AboutDialog.ShowAsync(XamlRoot);

    private void Duplicates_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null) StatusText.Text = "중복을 찾을 폴더를 먼저 여세요.";
        else Imaging.DuplicatesWindow.Open(_current, OwnerWindow);
    }

    private async void QrCode_Click(object sender, RoutedEventArgs e) => Imaging.QrCodeWindow.Open(await Imaging.QrCodeWindow.ClipboardUrlAsync());

    private async void DefaultApp_Click(object sender, RoutedEventArgs e) => await FileAssociationDialog.ShowAsync(XamlRoot, OwnerWindow);

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b), StringComparison.OrdinalIgnoreCase);
}
