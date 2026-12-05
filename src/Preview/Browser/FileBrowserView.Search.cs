using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Preview.Models;
using Preview.Shell;
using Windows.System;

namespace Preview.Browser;

/// <summary>
/// Finding files: typing filters the current folder by name; Enter searches the subfolders too.
/// Also the favorite folders and recently opened files menus next to the address bar.
/// </summary>
public sealed partial class FileBrowserView
{
    private const int MaxSearchResults = 3000;

    private List<FileEntry> _folderItems = [];
    private bool _searchingSubfolders;
    private bool _resettingSearch;
    private CancellationTokenSource? _searchCts;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _filterTimer;

    private static List<FileEntry> FilterByName(IEnumerable<FileEntry> entries, string query) =>
        entries.Where(e => e.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToList();

    private void ResetSearch()
    {
        _searchCts?.Cancel();
        _searchingSubfolders = false;
        if (SearchBox.Text.Length == 0) return;
        _resettingSearch = true;
        SearchBox.Text = string.Empty;
        _resettingSearch = false;
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_resettingSearch) return;
        _filterTimer ??= CreateFilterTimer();
        _filterTimer.Stop();
        _filterTimer.Start();
    }

    private Microsoft.UI.Dispatching.DispatcherQueueTimer CreateFilterTimer()
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(200);
        timer.IsRepeating = false;
        timer.Tick += (_, _) => ApplyFilter();
        return timer;
    }

    /// <summary>Shows the folder's items whose name contains the search text (all of them when it's empty).</summary>
    private void ApplyFilter()
    {
        _searchCts?.Cancel();
        _searchingSubfolders = false;
        string query = SearchBox.Text.Trim();
        var shown = query.Length == 0 ? _folderItems : FilterByName(_folderItems, query);
        ShowEntries(shown);
        StatusText.Text = query.Length == 0 ? string.Empty : $"'{query}' {shown.Count:N0}개 · Enter를 누르면 하위 폴더까지 찾아요";
        EmptyText.Visibility = _folderItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowEntries(List<FileEntry> entries)
    {
        _items = new ObservableCollection<FileEntry>(entries);
        foreach (var list in AllLists) list.ItemsSource = ReferenceEquals(list, ActiveList) ? _items : null;
        UpdateSelectionInfo();
    }

    private void SearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Enter when SearchBox.Text.Trim().Length > 0:
                _ = SearchSubfoldersAsync(SearchBox.Text.Trim());
                break;
            case VirtualKey.Escape:
                ResetSearch();
                ApplyFilter();
                FocusList();
                break;
            case VirtualKey.Down when _items.Count > 0:
                ActiveList.SelectedIndex = 0;
                FocusList();
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    /// <summary>Looks through every folder under the current one for names containing <paramref name="query"/>.</summary>
    private async Task SearchSubfoldersAsync(string query)
    {
        if (_current is not { } root) return;
        _searchCts?.Cancel();
        var cts = new CancellationTokenSource();
        _searchCts = cts;
        _searchingSubfolders = true;
        StatusText.Text = $"'{query}' 하위 폴더까지 찾는 중…";
        bool showAll = _showAll;

        List<FileEntry> found;
        bool capped = false;
        try
        {
            (found, capped) = await Task.Run(() => Search(root, query, showAll, cts.Token), cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            StatusText.Text = $"찾지 못했어요. {ex.Message}";
            return;
        }

        if (cts.IsCancellationRequested || !ReferenceEquals(cts, _searchCts)) return;
        ShowEntries(found);
        EmptyText.Visibility = Visibility.Collapsed;
        StatusText.Text = found.Count == 0 ? $"'{query}' 하위 폴더까지 찾았지만 없어요"
            : capped ? $"'{query}' 하위 폴더 포함 {found.Count:N0}개 (더 있지만 여기까지만 보여요)"
            : $"'{query}' 하위 폴더 포함 {found.Count:N0}개";
    }

    private static (List<FileEntry> Found, bool Capped) Search(string root, string query, bool showAll, CancellationToken token)
    {
        var options = new EnumerationOptions
        {
            AttributesToSkip = System.IO.FileAttributes.Hidden | System.IO.FileAttributes.System,
            IgnoreInaccessible = true,
            RecurseSubdirectories = true,
        };

        var found = new List<FileEntry>();
        var dir = new DirectoryInfo(root);
        foreach (var info in dir.EnumerateFileSystemInfos("*", options))
        {
            token.ThrowIfCancellationRequested();
            if (!info.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)) continue;
            if (info is DirectoryInfo d) found.Add(FileEntry.ForFolder(d));
            else if (info is FileInfo f && (showAll || FileKinds.IsPreviewable(f.Name))) found.Add(FileEntry.ForFile(f));
            if (found.Count >= MaxSearchResults) return (found, true);
        }

        return (found, false);
    }

    // ---- Favorites and recent files ------------------------------------------------------

    private void UpdateFavoriteGlyph()
    {
        bool on = _current is not null && RecentFiles.IsFavorite(_current);
        FavoritesGlyph.Glyph = on ? "" : ""; // filled / outline star
    }

    private void Favorites_Click(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout();
        if (_current is { } current)
        {
            bool on = RecentFiles.IsFavorite(current);
            var toggle = new MenuFlyoutItem
            {
                Text = on ? "이 폴더를 즐겨찾기에서 빼기" : "이 폴더를 즐겨찾기에 추가",
                Icon = new FontIcon { Glyph = on ? "" : "" },
            };
            toggle.Click += (_, _) =>
            {
                RecentFiles.SetFavorite(current, !on);
                UpdateFavoriteGlyph();
            };
            menu.Items.Add(toggle);
        }

        var favorites = RecentFiles.Favorites();
        if (favorites.Count > 0) menu.Items.Add(new MenuFlyoutSeparator());
        foreach (string folder in favorites)
        {
            bool exists = Directory.Exists(folder);
            var item = new MenuFlyoutItem
            {
                Text = Path.GetFileName(folder.TrimEnd('\\')) is { Length: > 0 } name ? name : folder,
                Icon = new FontIcon { Glyph = "" },
                IsEnabled = exists,
            };
            ToolTipService.SetToolTip(item, folder);
            item.Click += (_, _) => Navigate(folder);
            menu.Items.Add(item);
        }

        menu.ShowAt((FrameworkElement)sender);
    }

    private void Recent_Click(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout();
        var recent = RecentFiles.Recent();
        if (recent.Count == 0)
        {
            menu.Items.Add(new MenuFlyoutItem { Text = "최근 연 파일이 없어요", IsEnabled = false });
        }

        foreach (string path in recent)
        {
            var item = new MenuFlyoutItem { Text = Path.GetFileName(path), Icon = new FontIcon { Glyph = "" } };
            ToolTipService.SetToolTip(item, path);
            item.Click += (_, _) => FileOpenRequested?.Invoke(this, path);
            menu.Items.Add(item);
        }

        if (recent.Count > 0)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            var folder = new MenuFlyoutItem { Text = "마지막 파일의 폴더로 가기", Icon = new FontIcon { Glyph = "" } };
            folder.Click += (_, _) =>
            {
                if (Path.GetDirectoryName(recent[0]) is { } dir) Navigate(dir, recent[0]);
            };
            menu.Items.Add(folder);
            var clear = new MenuFlyoutItem { Text = "목록 지우기", Icon = new FontIcon { Glyph = "" } };
            clear.Click += (_, _) => RecentFiles.ClearRecent();
            menu.Items.Add(clear);
        }

        menu.ShowAt((FrameworkElement)sender);
    }
}
