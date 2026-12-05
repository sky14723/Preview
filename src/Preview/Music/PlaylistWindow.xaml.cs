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

    public int SelectedIndex => PlaylistView.SelectedIndex;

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

    private void Tracks_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateHeader();

    private void UpdateHeader()
    {
        ListHeader.Text = _tracks.Count == 0 ? "재생 목록" : $"재생 목록 · {_tracks.Count}곡";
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
}
