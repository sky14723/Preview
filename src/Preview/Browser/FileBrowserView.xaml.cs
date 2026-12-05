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

    public FileBrowserView()
    {
        InitializeComponent();
        BuildRoots();
        FolderTree.ItemsSource = _roots;
        UpdateNavButtons();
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
            entries = await Task.Run(() => Enumerate(folder));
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

    private static List<FileEntry> Enumerate(string folder)
    {
        var dir = new DirectoryInfo(folder);
        var options = new EnumerationOptions
        {
            AttributesToSkip = System.IO.FileAttributes.Hidden | System.IO.FileAttributes.System,
            IgnoreInaccessible = true,
        };

        var folders = dir.EnumerateDirectories("*", options).Select(FileEntry.ForFolder).ToList();
        var files = dir.EnumerateFiles("*", options).Select(FileEntry.ForFile).ToList();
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
        else if (FolderNavigator.IsSupported(entry.FullPath))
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
            if (FolderNavigator.IsSupported(path)) FileOpenRequested?.Invoke(this, path);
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

    private void ViewIcons_Click(object sender, RoutedEventArgs e) => SetDetails(false);

    private void ViewDetails_Click(object sender, RoutedEventArgs e) => SetDetails(true);

    private async void DefaultApp_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            FileAssociation.Register();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"등록하지 못했어요: {ex.Message}";
            return;
        }

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "기본 앱으로 설정",
            Content = "Preview를 Windows에 등록했어요.\n\n" +
                      "Windows는 앱이 스스로 기본 앱이 되는 것을 막아두어서, 마지막 선택은 직접 해주셔야 해요. " +
                      "이어서 열리는 '기본 앱' 설정에서 Preview를 찾아 .png, .jpg 등 원하는 형식을 Preview로 바꿔 주세요.\n\n" +
                      "또는 탐색기에서 이미지를 오른쪽 클릭 → 연결 프로그램 → 다른 앱 선택 → Preview → '항상'을 눌러도 돼요.",
            PrimaryButtonText = "설정 열기",
            CloseButtonText = "닫기",
            DefaultButton = ContentDialogButton.Primary,
        };

        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            await FileAssociation.OpenDefaultAppsSettingsAsync();
        }
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b), StringComparison.OrdinalIgnoreCase);
}
