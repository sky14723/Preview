using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace Preview.Music;

/// <summary>The play list as a window of its own, next to the player (like Winamp's).</summary>
public sealed partial class PlaylistWindow : Window
{
    private readonly MusicPlayerWindow _owner;
    private readonly ObservableCollection<MusicTrack> _tracks;

    internal PlaylistWindow(MusicPlayerWindow owner, ObservableCollection<MusicTrack> tracks)
    {
        InitializeComponent();
        _owner = owner;
        _tracks = tracks;
        Title = "재생 목록";
        PlaylistView.ItemsSource = tracks;
        tracks.CollectionChanged += Tracks_CollectionChanged;
        Closed += (_, _) => tracks.CollectionChanged -= Tracks_CollectionChanged;
        UpdateHeader();
    }

    /// <summary>Index of the selected song in the whole list (also while a search shows only some).</summary>
    public int SelectedIndex => PlaylistView.SelectedItem is MusicTrack t ? _tracks.IndexOf(t) : -1;

    public void ScrollTo(MusicTrack track)
    {
        try
        {
            PlaylistView.ScrollIntoView(track);
        }
        catch
        {
        }
    }

    private void Tracks_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        UpdateHeader();
        if (_filtered) ApplyFilter();
    }

    // ---- Search ------------------------------------------------------------------------------------

    private bool _filtered;

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    /// <summary>Shows only matching songs; the order can't be changed while searching.</summary>
    private void ApplyFilter()
    {
        string query = SearchBox.Text.Trim();
        if (query.Length == 0)
        {
            if (!_filtered) return;
            _filtered = false;
            PlaylistView.ItemsSource = _tracks;
            PlaylistView.CanReorderItems = true;
            UpdateHeader();
            return;
        }

        _filtered = true;
        PlaylistView.CanReorderItems = false;
        PlaylistView.ItemsSource = _tracks.Where(t => Matches(t, query)).ToList();
        UpdateHeader();
    }

    private static bool Matches(MusicTrack t, string query) =>
        t.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase)
        || t.Subtitle.Contains(query, StringComparison.CurrentCultureIgnoreCase)
        || Path.GetFileName(t.FilePath).Contains(query, StringComparison.CurrentCultureIgnoreCase);

    private void SearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && PlaylistView.ItemsSource is IList<MusicTrack> shown && shown.Count > 0)
        {
            _owner.PlayTrack(PlaylistView.SelectedItem as MusicTrack ?? shown[0]);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Down && PlaylistView.Items.Count > 0)
        {
            PlaylistView.SelectedIndex = 0;
            (PlaylistView.ContainerFromIndex(0) as Control)?.Focus(FocusState.Keyboard);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Escape)
        {
            SearchBox.Text = string.Empty;
            PlaylistView.Focus(FocusState.Keyboard);
            e.Handled = true;
        }
    }

    private void ListMore_Click(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout();
        void Add(string text, string glyph, bool enabled, Action action)
        {
            var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph }, IsEnabled = enabled };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }

        Add("재생 목록 열기 (.m3u)…", "\uE8E5", true, _owner.LoadPlaylistFromPicker);
        Add("재생 목록 저장 (.m3u8)…", "\uE74E", _tracks.Count > 0, _owner.SavePlaylistToPicker);
        menu.Items.Add(new MenuFlyoutSeparator());
        Add("목록 비우기", "\uE74D", _tracks.Count > 0, _owner.ClearList);
        menu.ShowAt((FrameworkElement)sender);
    }

    private void UpdateHeader()
    {
        ListHeader.Text = _tracks.Count == 0 ? "재생 목록"
            : _filtered && PlaylistView.ItemsSource is IList<MusicTrack> shown ? $"재생 목록 · {shown.Count}/{_tracks.Count}곡"
            : $"재생 목록 · {_tracks.Count}곡";
        EmptyListText.Visibility = _tracks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void PlaylistView_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is MusicTrack track) _owner.PlayTrack(track);
    }

    private void RemoveSelected_Click(object sender, RoutedEventArgs e) => RemoveSelected();

    private void RemoveSelected() => _owner.RemoveTracks(PlaylistView.SelectedItems.OfType<MusicTrack>().ToList());

    private void AddFiles_Click(object sender, RoutedEventArgs e) => _owner.AddFilesFromPicker();

    private void AddFolder_Click(object sender, RoutedEventArgs e) => _owner.AddFolderFromPicker();

    private void Root_DragOver(object sender, DragEventArgs e) => _owner.OnDragOver(e);

    private void Root_Drop(object sender, DragEventArgs e) => _owner.OnDrop(e);

    private void Root_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var focused = FocusManager.GetFocusedElement(Root.XamlRoot) as DependencyObject;
        if (e.Key == VirtualKey.F && InputKeyboardSourceDown(VirtualKey.Control))
        {
            SearchBox.Focus(FocusState.Keyboard);
            SearchBox.SelectAll();
            e.Handled = true;
            return;
        }

        if (focused is TextBox) return; // typing in the search box
        bool inList = focused is ListViewItem or ListView;
        if (inList && e.Key == VirtualKey.Enter && PlaylistView.SelectedItem is MusicTrack selected)
        {
            _owner.PlayTrack(selected);
            e.Handled = true;
            return;
        }

        if (inList && e.Key == VirtualKey.Delete)
        {
            RemoveSelected();
            e.Handled = true;
            return;
        }

        // Up/Down move in the list; everything else (space, arrows, M, S, R...) goes to the player.
        if (inList && e.Key is VirtualKey.Up or VirtualKey.Down or VirtualKey.PageUp or VirtualKey.PageDown or VirtualKey.Home or VirtualKey.End) return;
        e.Handled = _owner.HandleKey(e.Key, inList: inList, inSlider: false);
    }

    private static bool InputKeyboardSourceDown(VirtualKey key) =>
        Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
}
