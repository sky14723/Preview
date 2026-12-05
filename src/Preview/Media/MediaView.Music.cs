using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.Storage.FileProperties;

namespace Preview.Media;

/// <summary>Music player look for audio files: album art, tags (title, artist, album…) and simple transport.</summary>
public sealed partial class MediaView
{
    private static readonly string[] CoverNames = ["cover", "folder", "front", "album", "albumart", "albumartlarge"];
    private static readonly string[] CoverExtensions = [".jpg", ".jpeg", ".png", ".webp", ".bmp"];

    private DispatcherQueueTimer? _positionTimer;
    private bool _settingSeek;
    private bool _settingVolume;
    private int _musicVersion;

    private void ShowMusicPanel(string path)
    {
        int version = ++_musicVersion;
        MusicPanel.Visibility = Visibility.Visible;
        TrackTitle.Text = Path.GetFileNameWithoutExtension(path);
        TrackArtist.Text = string.Empty;
        TrackAlbum.Text = string.Empty;
        TrackDetails.Children.Clear();
        TrackDetails.RowDefinitions.Clear();
        ArtImage.Source = null;
        ArtBackdrop.Source = null;
        ArtPlaceholder.Visibility = Visibility.Visible;
        SetSeek(0);
        PositionText.Text = DurationText.Text = "0:00";
        MusicPlayGlyph.Glyph = "";

        if (_positionTimer is null)
        {
            _positionTimer = DispatcherQueue.CreateTimer();
            _positionTimer.Interval = TimeSpan.FromMilliseconds(250);
            _positionTimer.Tick += (_, _) => UpdatePosition();
        }

        _positionTimer.Start();
        _ = LoadMusicInfoAsync(path, version);
    }

    private void HideMusicPanel()
    {
        _musicVersion++;
        _positionTimer?.Stop();
        MusicPanel.Visibility = Visibility.Collapsed;
        ArtImage.Source = null;
        ArtBackdrop.Source = null;
    }

    private async Task LoadMusicInfoAsync(string path, int version)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            var music = await file.Properties.GetMusicPropertiesAsync();
            IDictionary<string, object>? extra = null;
            try
            {
                extra = await file.Properties.RetrievePropertiesAsync(
                [
                    "System.Audio.SampleRate", "System.Audio.ChannelCount", "System.Audio.SampleSize",
                    "System.Audio.EncodingBitrate", "System.Comment",
                ]);
            }
            catch { }

            if (version != _musicVersion) return;

            if (!string.IsNullOrWhiteSpace(music.Title)) TrackTitle.Text = music.Title;
            TrackArtist.Text = !string.IsNullOrWhiteSpace(music.Artist) ? music.Artist
                : !string.IsNullOrWhiteSpace(music.AlbumArtist) ? music.AlbumArtist
                : "알 수 없는 아티스트";
            TrackAlbum.Text = music.Album ?? string.Empty;

            if (!string.IsNullOrWhiteSpace(music.AlbumArtist) && music.AlbumArtist != music.Artist)
                AddDetail("앨범 아티스트", music.AlbumArtist);
            if (music.Genre is { Count: > 0 } genres) AddDetail("장르", string.Join(", ", genres));
            if (music.Year > 0) AddDetail("연도", music.Year.ToString());
            if (music.TrackNumber > 0) AddDetail("트랙", music.TrackNumber.ToString());
            if (music.Composers is { Count: > 0 } composers) AddDetail("작곡", string.Join(", ", composers));
            if (music.Conductors is { Count: > 0 } conductors) AddDetail("지휘", string.Join(", ", conductors));
            if (!string.IsNullOrWhiteSpace(music.Publisher)) AddDetail("레이블", music.Publisher);
            if (music.Rating > 0) AddDetail("평점", new string('★', (int)Math.Round(music.Rating / 20.0)));
            AddDetail("형식", FormatAudio(path, music, extra));
            if (extra?.TryGetValue("System.Comment", out var c) == true && c is string comment && !string.IsNullOrWhiteSpace(comment))
                AddDetail("설명", comment.Trim());
            if (music.Duration > TimeSpan.Zero) DurationText.Text = FormatTime(music.Duration);

            await LoadArtAsync(file, path, version);
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"music tags {path}: {ex.Message}");
        }
    }

    private async Task LoadArtAsync(StorageFile file, string path, int version)
    {
        BitmapImage? art = null;
        try
        {
            // The shell reads embedded cover art (ID3 APIC, FLAC PICTURE, MP4 covr…) through its thumbnail handler.
            using var thumb = await file.GetThumbnailAsync(ThumbnailMode.MusicView, 600, ThumbnailOptions.ResizeThumbnail);
            if (thumb is not null && thumb.Type == ThumbnailType.Image)
            {
                art = new BitmapImage();
                await art.SetSourceAsync(thumb);
            }
        }
        catch { art = null; }

        if (art is null && FindCoverFile(path) is { } cover)
        {
            art = new BitmapImage { DecodePixelWidth = 600 };
            art.UriSource = new Uri(cover);
        }

        if (version != _musicVersion || art is null) return;
        ArtImage.Source = art;
        ArtBackdrop.Source = art;
        ArtPlaceholder.Visibility = Visibility.Collapsed;
    }

    /// <summary>cover.jpg / folder.jpg … next to the song, as most players do.</summary>
    private static string? FindCoverFile(string path)
    {
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (dir is null) return null;
            foreach (var file in Directory.EnumerateFiles(dir))
            {
                string name = Path.GetFileNameWithoutExtension(file).ToLowerInvariant();
                string ext = Path.GetExtension(file).ToLowerInvariant();
                if (CoverExtensions.Contains(ext) && (CoverNames.Contains(name) || name.StartsWith("albumart", StringComparison.Ordinal)))
                    return file;
            }
        }
        catch { }

        return null;
    }

    private static string FormatAudio(string path, MusicProperties music, IDictionary<string, object>? extra)
    {
        var parts = new List<string> { Path.GetExtension(path).TrimStart('.').ToUpperInvariant() };
        if (Get(extra, "System.Audio.SampleRate") is uint rate and > 0)
            parts.Add(rate % 1000 == 0 ? $"{rate / 1000}kHz" : $"{rate / 1000.0:0.0}kHz");
        if (Get(extra, "System.Audio.SampleSize") is uint bits and > 0) parts.Add($"{bits}bit");
        if (Get(extra, "System.Audio.ChannelCount") is uint ch and > 0)
            parts.Add(ch switch { 1 => "모노", 2 => "스테레오", _ => $"{ch}채널" });
        uint bitrate = music.Bitrate;
        if (bitrate == 0 && Get(extra, "System.Audio.EncodingBitrate") is uint eb) bitrate = eb;
        if (bitrate > 0) parts.Add($"{bitrate / 1000:N0}kbps");
        return string.Join(" · ", parts);
    }

    private static object? Get(IDictionary<string, object>? map, string key) =>
        map is not null && map.TryGetValue(key, out var v) ? v : null;

    private void AddDetail(string label, string value)
    {
        int row = TrackDetails.RowDefinitions.Count;
        TrackDetails.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var l = new TextBlock { Text = label, FontSize = 13, Opacity = 0.55 };
        var v = new TextBlock { Text = value, FontSize = 13, Opacity = 0.9, TextWrapping = TextWrapping.Wrap, MaxLines = 3, TextTrimming = TextTrimming.CharacterEllipsis, IsTextSelectionEnabled = true };
        Grid.SetRow(l, row);
        Grid.SetRow(v, row);
        Grid.SetColumn(v, 1);
        TrackDetails.Children.Add(l);
        TrackDetails.Children.Add(v);
    }

    private void UpdatePosition()
    {
        if (_player?.PlaybackSession is not { } s) return;
        var duration = s.NaturalDuration;
        PositionText.Text = FormatTime(s.Position);
        if (duration > TimeSpan.Zero)
        {
            DurationText.Text = FormatTime(duration);
            SetSeek(s.Position.TotalSeconds / duration.TotalSeconds);
        }
    }

    private void SetSeek(double value)
    {
        _settingSeek = true;
        SeekSlider.Value = Math.Clamp(value, 0, 1);
        _settingSeek = false;
    }

    private void SeekSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_settingSeek || _player?.PlaybackSession is not { } s || !s.CanSeek) return;
        var duration = s.NaturalDuration;
        if (duration <= TimeSpan.Zero) return;
        s.Position = TimeSpan.FromSeconds(duration.TotalSeconds * e.NewValue);
        PositionText.Text = FormatTime(s.Position);
    }

    private void VolumeSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_settingVolume) return;
        if (_player is { } p) p.Volume = e.NewValue / 100.0;
        UpdateVolumeGlyph();
    }

    private void SyncVolumeSlider()
    {
        if (_player is not { } p) return;
        _settingVolume = true;
        VolumeSlider.Value = Math.Round(p.Volume * 100);
        _settingVolume = false;
        UpdateVolumeGlyph();
    }

    private void UpdateVolumeGlyph()
    {
        double v = VolumeSlider.Value;
        bool muted = MuteToggle.IsChecked == true;
        VolumeGlyph.Glyph = muted || v <= 0 ? "" : v < 34 ? "" : v < 67 ? "" : "";
    }

    private void UpdateMusicPlayGlyph(bool playing) => MusicPlayGlyph.Glyph = playing ? "" : "";

    /// <summary>Album art beside the tags when there's room, above them when the window is narrow.</summary>
    private void MusicPanel_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool narrow = e.NewSize.Width < 760;
        Grid.SetColumn(MusicInfo, narrow ? 0 : 1);
        Grid.SetRow(MusicInfo, narrow ? 1 : 0);
        double art = narrow ? Math.Clamp(Math.Min(e.NewSize.Width - 80, e.NewSize.Height * 0.4), 140, 300) : 300;
        ArtFrame.Width = ArtFrame.Height = art;
        MusicInfo.HorizontalAlignment = narrow ? HorizontalAlignment.Stretch : HorizontalAlignment.Left;
    }
}
