using System.Collections.ObjectModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Win32;
using Microsoft.Windows.Storage.Pickers;
using Preview.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Media;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.System;
using Windows.UI.Core;

namespace Preview.Music;

/// <summary>
/// A small music player window of its own: now playing (cover, tags), transport, volume,
/// the folder's songs as a play list, and lyrics (.lrc next to the song or the lyrics tag).
/// </summary>
public sealed partial class MusicPlayerWindow : Window
{
    private const string SettingsKey = @"Software\Preview\Music";
    private const string WindowTitle = "뮤직플레이어";
    private enum RepeatMode { Off, All, One }

    /// <summary>What the window's X button does. Ask is the default until the user picks one.</summary>
    private enum CloseAction { Ask = 0, Exit = 1, Tray = 2 }

    private static MusicPlayerWindow? s_current;

    private readonly ObservableCollection<MusicTrack> _tracks = [];
    // Created before InitializeComponent: the volume slider's first ValueChanged already uses it.
    private readonly AudioEngine _player = new(Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread());
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _timer;
    private readonly List<int> _history = [];
    private readonly Random _random = new();
    private MusicTrack? _currentTrack;
    private Lyrics? _lyrics;
    private int _lyricIndex = -2;
    private int _openVersion;
    private int _tagVersion;
    private int _failures;
    private bool _settingSeek;
    private bool _settingVolume;
    private bool _shuffle;
    private RepeatMode _repeat = RepeatMode.All;
    private CancellationTokenSource? _convertCts;
    private CloseAction _closeAction;
    private TrayIcon? _tray;
    private bool _exiting;
    private bool _askingClose;

    public static bool IsAudio(string path)
    {
        string ext = Path.GetExtension(path);
        return MediaView.AudioExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase)
            || ext.ToLowerInvariant() is ".ape" or ".dts" or ".ac3";
    }

    private static bool NeedsFfmpeg(string path) =>
        MediaView.FfmpegOnlyExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>Plays <paramref name="path"/> in this process's player window, opening one if needed.</summary>
    public static void Open(string path)
    {
        if (s_current is { } existing)
        {
            existing.PlayFile(path);
            existing.BringToFront();
            return;
        }

        var window = new MusicPlayerWindow();
        App.Track(window);
        window.Activate();
        window.PlayFile(path);
        window.BringToFront();
    }

    public MusicPlayerWindow()
    {
        InitializeComponent();
        s_current = this;

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleDrag);
        try
        {
            AppWindow.TitleBar.PreferredTheme = TitleBarTheme.Dark;
            // With the content extended into the title bar, WinUI draws the caption buttons itself
            // (and keeps a maximize button even when maximizing is off). Collapsed hides them all;
            // the title bar draws its own minimize and close buttons instead.
            AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Collapsed;
            AppWindow.TitleBar.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
            AppWindow.TitleBar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
        }
        catch
        {
        }

        if (Appearance.UseMica(this)) Root.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0x99, 0x1C, 0x1C, 0x20));
        if (File.Exists(AppInfo.IconPath)) AppWindow.SetIcon(AppInfo.IconPath);
        string png = Path.Combine(AppContext.BaseDirectory, "Assets", "Preview.png");
        if (File.Exists(png)) TitleIcon.Source = new BitmapImage(new Uri(png));
        SetTitle(null);

        AppWindow.Resize(new Windows.Graphics.SizeInt32(Scale(400), Scale(FullHeight)));
        ApplyPlayerSize();
        BlockMaximize();

        // Title, artist and album stay on one line and scroll sideways when they don't fit.
        bool marquees = false;
        Root.Loaded += (_, _) =>
        {
            if (marquees) return;
            marquees = true;
            Marquee.Attach(TrackTitle);
            Marquee.Attach(TrackArtist);
            Marquee.Attach(TrackAlbum);
            Marquee.Attach(MiniTitle);
            // Moved to a screen with another scale: the fixed height is in pixels, so set it again.
            double lastScale = Root.XamlRoot.RasterizationScale;
            Root.XamlRoot.Changed += (_, _) =>
            {
                if (Root.XamlRoot.RasterizationScale == lastScale) return;
                lastScale = Root.XamlRoot.RasterizationScale;
                ApplyPlayerSize();
            };
        };

        TitleDrag.Loaded += (_, _) => UpdateTitleBarInsets();
        Root.SizeChanged += (_, _) => UpdateTitleBarInsets();

        // AudioGraph playback with the equalizer; media keys and the lock screen go through the engine too.
        _player.Opened += OnMediaOpened;
        _player.Ended += OnMediaEnded;
        _player.Failed += OnMediaFailed;
        _player.PlayingChanged += playing => PlayGlyph.Glyph = MiniPlayGlyph.Glyph = playing ? "" : "";
        _player.NextPressed += () => Next(manual: true);
        _player.PreviousPressed += Previous;

        LoadSettings();
        InitExtras();
        AppWindow.Closing += AppWindow_Closing;
        try
        {
            using var sideKey = Registry.CurrentUser.OpenSubKey(SettingsKey);
            InitSideWindows(sideKey);
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"music windows: {ex}");
        }

        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(200);
        _timer.Tick += (_, _) =>
        {
            UpdatePosition();
            PrepareNextIfDue();
        };
        _timer.Start();

        Closed += (_, _) =>
        {
            SavePlaylistNow();
            CloseSides();
            RemoveMaximizeBlock();
            StopExtras();
            _timer.Stop();
            _convertCts?.Cancel();
            try
            {
                _player.Dispose();
            }
            catch
            {
            }

            _tray?.Dispose();
            _tray = null;
            MusicPipe.Stop();
            if (ReferenceEquals(s_current, this)) s_current = null;
        };

        MusicPipe.Start(path => DispatcherQueue.TryEnqueue(() =>
        {
            PlayFile(path);
            BringToFront();
        }));
    }

    private int Scale(double dip) => (int)Math.Round(dip * Native.GetDpiForWindow(Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id)) / 96.0);

    public void BringToFront()
    {
        try
        {
            if (!AppWindow.IsVisible)
            {
                AppWindow.Show();
                ShowOpenSides();
            }

            _tray?.Dispose();
            _tray = null;
            if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } p) p.Restore();
            AppWindow.MoveInZOrderAtTop();
            Native.SetForegroundWindow(Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id));
            Activate();
        }
        catch
        {
        }
    }

    private string? _nowPlaying;

    private void SetTitle(string? song)
    {
        Title = WindowTitle;
        TitleText.Text = WindowTitle;
        _tray?.SetTip(song is null ? WindowTitle : $"{song} - {WindowTitle}");
        MiniTitle.Text = song ?? "재생할 곡이 없어요";
        _nowPlaying = song;
    }

    private void UpdateTitleBarInsets()
    {
        try
        {
            double scale = Root.XamlRoot?.RasterizationScale ?? 1;
            if (scale <= 0) scale = 1;
            TitleLeftInset.Width = new GridLength(Math.Max(0, AppWindow.TitleBar.LeftInset / scale));
            TitleRightInset.Width = new GridLength(Math.Max(0, AppWindow.TitleBar.RightInset / scale) + 4);
        }
        catch
        {
        }
    }

    // ---- Play list --------------------------------------------------------------------

    /// <summary>Plays a song. A song from another folder brings that folder's songs in as the list.</summary>
    public void PlayFile(string path)
    {
        int index = IndexOf(path);
        if (index < 0)
        {
            var songs = FolderSongs(path);
            int at = songs.FindIndex(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
            if (at < 0)
            {
                songs.Insert(0, path);
                at = 0;
            }

            _tracks.Clear();
            _history.Clear();
            foreach (var song in songs) _tracks.Add(new MusicTrack(song));
            index = at;
            _ = LoadListTagsAsync();
        }

        PlayIndex(index);
    }

    private int IndexOf(string path)
    {
        for (int i = 0; i < _tracks.Count; i++)
        {
            if (string.Equals(_tracks[i].FilePath, path, StringComparison.OrdinalIgnoreCase)) return i;
        }

        return -1;
    }

    private static List<string> FolderSongs(string path)
    {
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (dir is null) return [path];
            var list = Directory.EnumerateFiles(dir).Where(IsAudio).ToList();
            list.Sort((a, b) => Native.StrCmpLogicalW(Path.GetFileName(a), Path.GetFileName(b)));
            return list.Take(5000).ToList();
        }
        catch
        {
            return [path];
        }
    }

    /// <summary>Adds songs (files or whole folders) to the end of the list; starts playing if idle.</summary>
    private void AddPaths(IEnumerable<string> paths)
    {
        int before = _tracks.Count;
        foreach (string p in paths)
        {
            try
            {
                if (Directory.Exists(p))
                {
                    var files = Directory.EnumerateFiles(p, "*", SearchOption.AllDirectories).Where(IsAudio).ToList();
                    files.Sort((a, b) => Native.StrCmpLogicalW(a, b));
                    foreach (var f in files.Take(5000)) if (IndexOf(f) < 0) _tracks.Add(new MusicTrack(f));
                }
                else if (IsAudio(p) && IndexOf(p) < 0)
                {
                    _tracks.Add(new MusicTrack(p));
                }
            }
            catch
            {
            }
        }

        if (_tracks.Count == before) return;
        _ = LoadListTagsAsync();
        if (_currentTrack is null || !_player.IsPlaying) PlayIndex(before);
    }

    /// <summary>Fills titles, artists and lengths in the list, one song at a time.</summary>
    private async Task LoadListTagsAsync()
    {
        int version = ++_tagVersion;
        await Task.Delay(300);
        for (int i = 0; i < _tracks.Count; i++)
        {
            if (version != _tagVersion) return;
            var track = _tracks[i];
            if (track.TagsLoaded) continue;
            var info = await MusicTags.ReadAsync(track.FilePath);
            if (version != _tagVersion) return;
            ApplyTrackInfo(track, info);
        }
    }

    private static void ApplyTrackInfo(MusicTrack track, MusicInfo info)
    {
        track.TagsLoaded = true;
        track.Info = info;
        track.Title = info.Title;
        track.Subtitle = string.IsNullOrEmpty(info.Album) ? info.Artist : string.IsNullOrEmpty(info.Artist) ? info.Album : $"{info.Artist} · {info.Album}";
        if (info.Duration > TimeSpan.Zero) track.DurationText = FormatTime(info.Duration);
    }

    // ---- Playback ---------------------------------------------------------------------

    private void PlayIndex(int index) => PlayIndex(index, open: true);

    /// <summary>Shows a song as the current one; <paramref name="open"/> false when the engine already plays it.</summary>
    private void PlayIndex(int index, bool open)
    {
        if (index < 0 || index >= _tracks.Count) return;
        var track = _tracks[index];
        if (_currentTrack is { } old) old.IsCurrent = false;
        _currentTrack = track;
        track.IsCurrent = true;
        if (_history.Count == 0 || _history[^1] != index) _history.Add(index);
        if (_history.Count > 500) _history.RemoveAt(0);
        PlaylistWin?.ScrollTo(track);

        int version = ++_openVersion;
        _convertCts?.Cancel();
        _convertCts = null;
        _lyrics = null;
        _lyricIndex = -2;
        ShowTrack(track);
        _preparedTrack = null;
        _plannedShuffle = -1;
        if (open)
        {
            if (NeedsFfmpeg(track.FilePath)) _ = PlayConvertedAsync(track, version);
            else SetSource(track, track.FilePath);
        }

        _ = LoadNowPlayingAsync(track, version);
        SavePlaylistSoon();
    }

    private void SetSource(MusicTrack track, string source)
    {
        _player.SetDisplay(track.Title, track.Info?.Artist, track.Info?.Album);
        var start = TakeResumePosition(track);
        _ = _player.OpenAsync(source, autoPlay: true, start: start);
    }

    private async Task PlayConvertedAsync(MusicTrack track, int version)
    {
        var cts = new CancellationTokenSource();
        _convertCts = cts;
        string ffmpeg;
        try
        {
            if (Ffmpeg.Find() is null) TrackFormat.Text = "ffmpeg(LGPL)를 처음 한 번만 내려받는 중…";
            var download = new Progress<double>(v =>
            {
                if (version == _openVersion) TrackFormat.Text = $"ffmpeg(LGPL)를 처음 한 번만 내려받는 중… {v * 100:0}%";
            });
            ffmpeg = await Task.Run(() => Ffmpeg.EnsureAsync(download, cts.Token), cts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"ffmpeg download failed: {ex}");
            if (version == _openVersion) TrackFormat.Text = "ffmpeg를 내려받지 못해서 이 형식은 들을 수 없어요.";
            return;
        }

        if (version != _openVersion) return;
        TrackFormat.Text = "ffmpeg로 바꾸는 중…";
        var progress = new Progress<double>(v =>
        {
            if (version == _openVersion) TrackFormat.Text = $"ffmpeg로 바꾸는 중… {v * 100:0}%";
        });
        try
        {
            string output = await Task.Run(() => Ffmpeg.ConvertAsync(ffmpeg, track.FilePath, true, progress, cts.Token), cts.Token);
            if (version != _openVersion) return;
            TrackFormat.Text = track.Info?.Format ?? string.Empty;
            SetSource(track, output);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (version == _openVersion) OnMediaFailed(ex.Message);
        }
    }

    private void ShowTrack(MusicTrack track)
    {
        TrackTitle.Text = track.Title;
        TrackArtist.Text = track.Info?.Artist ?? string.Empty;
        TrackAlbum.Text = track.Info?.Album ?? string.Empty;
        TrackFormat.Text = track.Info?.Format ?? string.Empty;
        ArtImage.Source = null;
        _infoArt.Source = null;
        MiniArt.Source = null;
        ArtPlaceholder.Visibility = Visibility.Visible;
        PositionText.Text = "0:00";
        DurationText.Text = track.DurationText.Length > 0 ? track.DurationText : "0:00";
        SetSeek(0);
        SetTitle(track.Title);
        ShowLyrics();
    }

    private async Task LoadNowPlayingAsync(MusicTrack track, int version)
    {
        var info = track.Info ?? await MusicTags.ReadAsync(track.FilePath);
        if (version != _openVersion) return;
        ApplyTrackInfo(track, info);
        TrackTitle.Text = info.Title;
        TrackArtist.Text = string.IsNullOrEmpty(info.Artist) ? "알 수 없는 아티스트" : info.Artist;
        TrackAlbum.Text = info.Album;
        if (!TrackFormat.Text.StartsWith("ffmpeg", StringComparison.Ordinal)) TrackFormat.Text = info.Format;
        SetTitle(string.IsNullOrEmpty(info.Artist) ? info.Title : $"{info.Artist} - {info.Title}");
        FillDetails(info, track.FilePath);
        UpdateSystemControls(info);

        _lyrics = await Task.Run(() => MusicTags.FindLyrics(track.FilePath, info.Lyrics));
        if (version != _openVersion) return;
        _lyricIndex = -2;
        ShowLyrics();

        var art = await MusicTags.LoadArtAsync(track.FilePath, 300);
        if (version != _openVersion || art is null) return;
        ArtImage.Source = art;
        _infoArt.Source = art;
        MiniArt.Source = art;
        ArtPlaceholder.Visibility = Visibility.Collapsed;
    }

    private void UpdateSystemControls(MusicInfo info)
    {
        _player.SetDisplay(info.Title, info.Artist, info.Album);
    }

    private void FillDetails(MusicInfo info, string path)
    {
        _detailsGrid.Children.Clear();
        _detailsGrid.RowDefinitions.Clear();
        var rows = new List<KeyValuePair<string, string>>
        {
            new("제목", info.Title),
        };
        if (info.Artist.Length > 0) rows.Add(new("아티스트", info.Artist));
        if (info.Album.Length > 0) rows.Add(new("앨범", info.Album));
        rows.AddRange(info.Details);
        if (info.Duration > TimeSpan.Zero) rows.Add(new("길이", FormatTime(info.Duration)));
        rows.Add(new("형식", info.Format));
        rows.Add(new("파일", path));

        foreach (var (label, value) in rows)
        {
            int row = _detailsGrid.RowDefinitions.Count;
            _detailsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var l = new TextBlock { Text = label, FontSize = 12, Opacity = 0.6 };
            var v = new TextBlock { Text = value, FontSize = 12, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            Grid.SetRow(l, row);
            Grid.SetRow(v, row);
            Grid.SetColumn(v, 1);
            _detailsGrid.Children.Add(l);
            _detailsGrid.Children.Add(v);
        }
    }

    private void OnMediaOpened()
    {
        _failures = 0;
        var duration = _player.Duration;
        if (duration > TimeSpan.Zero)
        {
            DurationText.Text = FormatTime(duration);
            if (_currentTrack is { } t) t.DurationText = FormatTime(duration);
        }
    }

    private void OnMediaEnded()
    {
        if (StopForSleep()) return;
        if (_repeat == RepeatMode.One)
        {
            _player.Position = TimeSpan.Zero;
            _player.Play();
            return;
        }

        Next(manual: false);
    }

    private void OnMediaFailed(string message)
    {
        string path = _currentTrack?.FilePath ?? string.Empty;
        Diagnostics.Write($"music failed {path}: {message}");
        TrackFormat.Text = "재생할 수 없는 파일이에요.";

        // Try ffmpeg once for formats Windows can't decode; otherwise move on (but not forever).
        if (_currentTrack is { } track && !NeedsFfmpeg(path) && Ffmpeg.Find() is not null && _failures == 0)
        {
            _failures++;
            _ = PlayConvertedAsync(track, _openVersion);
            return;
        }

        _failures++;
        if (_failures < Math.Min(_tracks.Count, 5))
        {
            int version = _openVersion;
            var t = DispatcherQueue.CreateTimer();
            t.Interval = TimeSpan.FromSeconds(1.2);
            t.IsRepeating = false;
            t.Tick += (_, _) =>
            {
                if (version == _openVersion) Next(manual: false);
            };
            t.Start();
        }
    }

    private int CurrentIndex => _currentTrack is null ? -1 : _tracks.IndexOf(_currentTrack);

    private void Next(bool manual)
    {
        if (_tracks.Count == 0) return;
        int current = CurrentIndex;
        int next;
        if (_shuffle && _tracks.Count > 1)
        {
            do next = _random.Next(_tracks.Count);
            while (next == current);
        }
        else
        {
            next = current + 1;
            if (next >= _tracks.Count)
            {
                if (_repeat == RepeatMode.Off && !manual)
                {
                    _player.Pause();
                    _player.Position = TimeSpan.Zero;
                    return;
                }

                next = 0;
            }
        }

        PlayIndex(next);
    }

    private void Previous()
    {
        if (_tracks.Count == 0) return;

        // Like most players: a few seconds in, "previous" restarts the song.
        if (_player.Position > TimeSpan.FromSeconds(3))
        {
            _player.Position = TimeSpan.Zero;
            return;
        }

        int index;
        if (_shuffle && _history.Count > 1)
        {
            _history.RemoveAt(_history.Count - 1);
            index = _history[^1];
            _history.RemoveAt(_history.Count - 1);
        }
        else
        {
            index = CurrentIndex - 1;
            if (index < 0) index = _tracks.Count - 1;
        }

        PlayIndex(index);
    }

    private void TogglePlay()
    {
        if (!_player.HasSource)
        {
            if (_tracks.Count > 0) PlayIndex(Math.Max(0, PlaylistWin?.SelectedIndex ?? 0));
            return;
        }

        if (_player.IsPlaying) _player.Pause();
        else _player.Play();
    }

    private void Seek(double seconds)
    {
        if (!_player.HasSource) return;
        _player.Position += TimeSpan.FromSeconds(seconds);
    }

    private void UpdatePosition()
    {
        if (!_player.HasSource) return;
        var position = _player.Position;
        var duration = _player.Duration;
        PositionText.Text = FormatTime(position);
        if (_mini) MiniTime.Text = duration > TimeSpan.Zero ? $"{FormatTime(position)} / {FormatTime(duration)}" : FormatTime(position);
        if (duration > TimeSpan.Zero) SetSeek(position.TotalSeconds / duration.TotalSeconds);
        UpdateLyricHighlight(position);
    }

    private void SetSeek(double value)
    {
        _settingSeek = true;
        SeekSlider.Value = Math.Clamp(double.IsFinite(value) ? value : 0, 0, 1);
        _settingSeek = false;
    }

    private static string FormatTime(TimeSpan t) =>
        t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");

    // ---- Lyrics -----------------------------------------------------------------------

    private void ShowLyrics()
    {
        _lyricsPanel.Children.Clear();
        if (_lyrics is not { Lines.Count: > 0 } lyrics)
        {
            _lyricsPanel.Children.Add(new TextBlock
            {
                Text = "가사가 없어요.\n곡과 같은 이름의 .lrc 파일을 같은 폴더에 두면 시간에 맞춰 보여줘요.",
                Opacity = 0.55,
                TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
            });
            return;
        }

        foreach (var line in lyrics.Lines)
        {
            _lyricsPanel.Children.Add(new TextBlock
            {
                Text = line.Text.Length == 0 ? " " : line.Text,
                FontSize = 15,
                Opacity = lyrics.IsSynced ? 0.45 : 0.9,
                TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = !lyrics.IsSynced,
            });
        }
    }

    private void UpdateLyricHighlight(TimeSpan position)
    {
        if (_lyrics is not { IsSynced: true } lyrics || _lyricsPanel.Children.Count != lyrics.Lines.Count) return;
        int index = lyrics.IndexAt(position + TimeSpan.FromMilliseconds(150));
        if (index == _lyricIndex) return;

        if (_lyricIndex >= 0 && _lyricIndex < _lyricsPanel.Children.Count && _lyricsPanel.Children[_lyricIndex] is TextBlock old)
        {
            old.Opacity = 0.45;
            old.FontWeight = Microsoft.UI.Text.FontWeights.Normal;
        }

        _lyricIndex = index;
        if (index < 0 || _lyricsPanel.Children[index] is not TextBlock current) return;
        current.Opacity = 1;
        current.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
        if (LyricsVisible)
        {
            current.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0.4, AnimationDesired = true });
        }
    }

    // ---- Panels and window size ---------------------------------------------------------

    // ---- Player size: fixed height, free width; mini player -------------------------------

    private const double FullHeight = 300;
    private const double MiniHeight = 92;
    private bool _mini;

    private void Mini_Click(object sender, RoutedEventArgs e) => SetMini(MiniToggle.IsChecked == true);

    private void SetMini(bool mini)
    {
        _mini = mini;
        MiniToggle.IsChecked = mini;
        MiniGlyph.Glyph = mini ? "\uE740" : "\uE73F";
        ToolTipService.SetToolTip(MiniToggle, mini ? "크게 보기 (N)" : "미니 플레이어 (N)");
        var full = mini ? Visibility.Collapsed : Visibility.Visible;
        FullNowPlaying.Visibility = FullPosition.Visibility = FullTransport.Visibility = FullVolume.Visibility = full;
        MiniBar.Visibility = mini ? Visibility.Visible : Visibility.Collapsed;
        ApplyPlayerSize();
        UpdatePosition();

        // The mini player travels light: stuck and free windows hide with it and come back after.
        if (mini) HideSides();
        else if (AppWindow.IsVisible) ShowOpenSides();
    }

    private void Minimize_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (AppWindow.Presenter is OverlappedPresenter p) p.Minimize();
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"minimize: {ex.Message}");
        }
    }

    /// <summary>The player can't be maximized and its height is fixed; only the width changes.</summary>
    private void ApplyPlayerSize()
    {
        int height = Scale(_mini ? MiniHeight : FullHeight);
        try
        {
            if (AppWindow.Presenter is OverlappedPresenter p)
            {
                p.IsMaximizable = false;
                p.IsMinimizable = true;
                if (p.State == OverlappedPresenterState.Maximized) p.Restore();
                p.PreferredMaximumHeight = null;
                p.PreferredMinimumHeight = height;
                p.PreferredMaximumHeight = height;
                p.PreferredMinimumWidth = Scale(_mini ? 280 : 340);
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"player size: {ex.Message}");
        }

        try
        {
            if (AppWindow.Size.Height != height) AppWindow.Resize(new Windows.Graphics.SizeInt32(AppWindow.Size.Width, height));
        }
        catch
        {
        }
    }


    private void List_Click(object sender, RoutedEventArgs e) => SetPlaylistWindow(ListToggle.IsChecked == true);

    private void Lyrics_Click(object sender, RoutedEventArgs e) => SetLyricsWindow(LyricsToggle.IsChecked == true);

    private void Pin_Click(object sender, RoutedEventArgs e) => ApplyPin();

    private void ApplyPin()
    {
        if (AppWindow.Presenter is OverlappedPresenter p) p.IsAlwaysOnTop = PinToggle.IsChecked == true;
        ApplyPinToSides();
    }

    // ---- Buttons ----------------------------------------------------------------------

    private void PlayPause_Click(object sender, RoutedEventArgs e) => TogglePlay();

    private void Next_Click(object sender, RoutedEventArgs e) => Next(manual: true);

    private void Previous_Click(object sender, RoutedEventArgs e) => Previous();

    private void Shuffle_Click(object sender, RoutedEventArgs e)
    {
        _shuffle = !_shuffle;
        UpdateModeGlyphs();
    }

    private void Repeat_Click(object sender, RoutedEventArgs e)
    {
        _repeat = _repeat switch { RepeatMode.Off => RepeatMode.All, RepeatMode.All => RepeatMode.One, _ => RepeatMode.Off };
        UpdateModeGlyphs();
    }

    private void UpdateModeGlyphs()
    {
        ForgetPreparedNext(); // repeat or shuffle changed: the next song may be another one
        ShuffleGlyph.Opacity = _shuffle ? 1 : 0.4;
        SetAccent(ShuffleGlyph, _shuffle);
        RepeatGlyph.Glyph = _repeat == RepeatMode.One ? "" : "";
        RepeatGlyph.Opacity = _repeat == RepeatMode.Off ? 0.4 : 1;
        if (ShuffleGlyph.Parent is DependencyObject shuffleButton)
            ToolTipService.SetToolTip(shuffleButton, _shuffle ? "랜덤 재생: 켬 (S)" : "랜덤 재생: 끔 (S)");
        if (RepeatGlyph.Parent is DependencyObject repeatButton)
            ToolTipService.SetToolTip(repeatButton, _repeat switch { RepeatMode.One => "한 곡 반복 (R)", RepeatMode.All => "전체 반복 (R)", _ => "반복 안 함 (R)" });
        SetAccent(RepeatGlyph, _repeat != RepeatMode.Off);
        ToolTipService.SetToolTip(ShuffleButton, _shuffle ? "섞어 듣기 켜짐 (S)" : "섞어 듣기 꺼짐 (S)");
        ToolTipService.SetToolTip(RepeatButton, _repeat switch { RepeatMode.Off => "반복 안 함 (R)", RepeatMode.All => "전체 반복 (R)", _ => "한 곡 반복 (R)" });
    }

    private static void SetAccent(FontIcon icon, bool on)
    {
        if (on && Application.Current.Resources.TryGetValue("AccentTextFillColorPrimaryBrush", out var brush) && brush is Microsoft.UI.Xaml.Media.Brush b)
            icon.Foreground = b;
        else
            icon.ClearValue(IconElement.ForegroundProperty);
    }

    private void Mute_Click(object sender, RoutedEventArgs e)
    {
        _player.IsMuted = !_player.IsMuted;
        UpdateVolumeGlyph();
    }

    private void VolumeSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_settingVolume) return;
        _player.Volume = e.NewValue / 100.0;
        UpdateVolumeGlyph();
    }

    private void ChangeVolume(double delta)
    {
        _settingVolume = true;
        VolumeSlider.Value = Math.Clamp(VolumeSlider.Value + delta, 0, 100);
        _settingVolume = false;
        _player.Volume = VolumeSlider.Value / 100.0;
        UpdateVolumeGlyph();
    }

    private void UpdateVolumeGlyph()
    {
        double v = VolumeSlider.Value;
        VolumeGlyph.Glyph = _player.IsMuted || v <= 0 ? "" : v < 34 ? "" : v < 67 ? "" : "";
    }

    private void SeekSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_settingSeek) return;
        var duration = _player.Duration;
        if (!_player.HasSource || duration <= TimeSpan.Zero) return;
        _player.Position = TimeSpan.FromSeconds(duration.TotalSeconds * e.NewValue);
        PositionText.Text = FormatTime(_player.Position);
    }

    // ---- Called by the play list window ----------------------------------------------------

    internal void PlayTrack(MusicTrack track) => PlayIndex(_tracks.IndexOf(track));

    internal void RemoveTracks(List<MusicTrack> selected)
    {
        if (selected.Count == 0) return;
        bool removingCurrent = _currentTrack is not null && selected.Contains(_currentTrack);
        foreach (var t in selected) _tracks.Remove(t);
        _history.Clear();
        if (removingCurrent)
        {
            _currentTrack = null;
            _player.Close();
            if (_tracks.Count > 0) PlayIndex(0);
            else
            {
                TrackTitle.Text = "재생할 곡이 없어요";
                TrackArtist.Text = TrackAlbum.Text = TrackFormat.Text = string.Empty;
                ArtImage.Source = null;
                ArtPlaceholder.Visibility = Visibility.Visible;
                SetTitle(null);
            }
        }
    }

    internal async void AddFilesFromPicker()
    {
        try
        {
            var picker = new FileOpenPicker(AppWindow.Id) { SuggestedStartLocation = PickerLocationId.MusicLibrary };
            foreach (string ext in MediaView.AudioExtensions) picker.FileTypeFilter.Add(ext);
            var files = await picker.PickMultipleFilesAsync();
            if (files is { Count: > 0 }) AddPaths(files.Select(f => f.Path));
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"music add files: {ex.Message}");
        }
    }

    internal async void AddFolderFromPicker()
    {
        try
        {
            var picker = new FolderPicker(AppWindow.Id) { SuggestedStartLocation = PickerLocationId.MusicLibrary };
            var folder = await picker.PickSingleFolderAsync();
            if (folder is not null) AddPaths([folder.Path]);
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"music add folder: {ex.Message}");
        }
    }

    // ---- Drag and drop, keys -------------------------------------------------------------

    private void Root_DragOver(object sender, DragEventArgs e) => OnDragOver(e);

    private void Root_Drop(object sender, DragEventArgs e) => OnDrop(e);

    internal void OnDragOver(DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "재생 목록에 추가";
        }
    }

    internal async void OnDrop(DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            AddPaths(items.Select(i => i.Path).Where(p => !string.IsNullOrEmpty(p)));
        }
        catch
        {
        }
    }

    private void Root_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        bool inSlider = FocusManager.GetFocusedElement(Root.XamlRoot) is Slider;
        e.Handled = HandleKey(e.Key, inList: false, inSlider: inSlider);
    }

    /// <summary>The player's keys, shared by all its windows. Returns false for keys it doesn't use.</summary>
    internal bool HandleKey(VirtualKey key, bool inList, bool inSlider)
    {
        bool ctrl = IsDown(VirtualKey.Control);
        switch (key)
        {
            case VirtualKey.Space:
                TogglePlay();
                break;
            case VirtualKey.Left when ctrl:
                Previous();
                break;
            case VirtualKey.Right when ctrl:
                Next(manual: true);
                break;
            case VirtualKey.Left when !inSlider:
                Seek(-5);
                break;
            case VirtualKey.Right when !inSlider:
                Seek(5);
                break;
            case VirtualKey.Up when !inList && !inSlider:
                ChangeVolume(5);
                break;
            case VirtualKey.Down when !inList && !inSlider:
                ChangeVolume(-5);
                break;
            case VirtualKey.M:
                Mute_Click(this, new RoutedEventArgs());
                break;
            case VirtualKey.S:
                Shuffle_Click(this, new RoutedEventArgs());
                break;
            case VirtualKey.R:
                Repeat_Click(this, new RoutedEventArgs());
                break;
            case VirtualKey.Y:
                SetLyricsWindow(LyricsToggle.IsChecked != true);
                break;
            case VirtualKey.P:
                SetPlaylistWindow(ListToggle.IsChecked != true);
                break;
            case VirtualKey.I:
                SetInfoWindow(InfoToggle.IsChecked != true);
                break;
            case VirtualKey.E:
                SetEqualizerWindow(EqToggle.IsChecked != true);
                break;
            case VirtualKey.N:
                SetMini(!_mini);
                break;
            case VirtualKey.T:
                PinToggle.IsChecked = PinToggle.IsChecked != true;
                ApplyPin();
                break;
            case VirtualKey.F1:
                _ = AboutDialog.ShowAsync(Root.XamlRoot);
                break;
            case VirtualKey.Escape:
                Close();
                break;
            default:
                return false;
        }

        return true;
    }

    private static bool IsDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    // ---- Settings ---------------------------------------------------------------------

    private void LoadSettings()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(SettingsKey);
            if (key?.GetValue("Volume") is int volume) VolumeSlider.Value = Math.Clamp(volume, 0, 100);
            _shuffle = key?.GetValue("Shuffle") is int s && s != 0;
            if (key?.GetValue("Repeat") is int r and >= 0 and <= 2) _repeat = (RepeatMode)r;
            PinToggle.IsChecked = key?.GetValue("OnTop") is int t && t != 0;
            if (key?.GetValue("Mini") is int mini && mini != 0) SetMini(true);
            if (key?.GetValue("CloseAction") is int c and >= 0 and <= 2) _closeAction = (CloseAction)c;
            LoadEqualizerSettings(key);
        }
        catch
        {
        }

        _player.Volume = VolumeSlider.Value / 100.0;
        UpdateVolumeGlyph();
        UpdateModeGlyphs();
        ApplyPin();
    }

    private void SaveSettings()
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(SettingsKey);
            key.SetValue("Volume", (int)Math.Round(VolumeSlider.Value), RegistryValueKind.DWord);
            key.SetValue("Shuffle", _shuffle ? 1 : 0, RegistryValueKind.DWord);
            key.SetValue("Repeat", (int)_repeat, RegistryValueKind.DWord);
            key.SetValue("OnTop", PinToggle.IsChecked == true ? 1 : 0, RegistryValueKind.DWord);
            key.SetValue("Mini", _mini ? 1 : 0, RegistryValueKind.DWord);
            key.SetValue("CloseAction", (int)_closeAction, RegistryValueKind.DWord);
            SaveEqualizerSettings(key);
            SaveSides(key);
            SaveExtras(key);
        }
        catch
        {
        }
    }

    // ---- Close button: exit or keep playing in the tray -------------------------------

    private void AppWindow_Closing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_exiting) return;
        args.Cancel = true;
        _ = HandleCloseRequestAsync();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => _ = HandleCloseRequestAsync();

    /// <summary>X (ours or Alt+F4): exit or hide to the tray, asking the first time.</summary>
    private async Task HandleCloseRequestAsync()
    {
        try
        {
            var action = _closeAction;
            if (action == CloseAction.Ask)
            {
                if (_askingClose) return;
                _askingClose = true;
                try
                {
                    action = await AskCloseActionAsync();
                }
                finally
                {
                    _askingClose = false;
                }

                if (action == CloseAction.Ask) return; // cancelled
                _closeAction = action;
                SaveSettings();
            }

            if (action == CloseAction.Tray) HideToTray();
            else ExitPlayer();
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"music close: {ex}");
            ExitPlayer();
        }
    }

    // Dragging by the title also works without a system title bar.
    private void TitleDrag_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        try
        {
            if (!e.GetCurrentPoint(TitleDrag).Properties.IsLeftButtonPressed) return;
            nint hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id);
            ReleaseCapture();
            SendMessage(hwnd, 0x00A1 /* WM_NCLBUTTONDOWN */, 2 /* HTCAPTION */, 0);
        }
        catch
        {
        }
    }

    [System.Runtime.InteropServices.LibraryImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool ReleaseCapture();

    [System.Runtime.InteropServices.LibraryImport("user32.dll", EntryPoint = "SendMessageW")]
    private static partial nint SendMessage(nint hwnd, uint msg, nint wParam, nint lParam);

    private async Task<CloseAction> AskCloseActionAsync()
    {
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            RequestedTheme = ElementTheme.Dark,
            Title = "창을 닫을까요?",
            Content = new TextBlock
            {
                Text = "트레이로 숨기면 음악은 계속 나오고, 작업 표시줄 오른쪽 아이콘으로 다시 열 수 있어요.\n이 선택은 기억해 두고, 나중에 ⋯ 메뉴의 '닫기 버튼 동작'에서 바꿀 수 있어요.",
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = "트레이로 숨기기",
            SecondaryButtonText = "프로그램 종료",
            CloseButtonText = "취소",
            DefaultButton = ContentDialogButton.Primary,
        };

        return await dialog.ShowAsync() switch
        {
            ContentDialogResult.Primary => CloseAction.Tray,
            ContentDialogResult.Secondary => CloseAction.Exit,
            _ => CloseAction.Ask,
        };
    }

    private void HideToTray()
    {
        try
        {
            _tray ??= CreateTray();
            AppWindow.Hide();
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"tray failed: {ex}");
            ExitPlayer();
        }
    }

    private TrayIcon CreateTray()
    {
        var tray = new TrayIcon(AppInfo.IconPath, _nowPlaying is null ? WindowTitle : $"{_nowPlaying} - {WindowTitle}");
        tray.Activated += ShowFromTray;
        tray.MenuItems = () =>
        [
            ("열기", true, ShowFromTray),
            (null, false, null),
            (_player.IsPlaying ? "일시 정지" : "재생", _currentTrack is not null, TogglePlay),
            ("이전 곡", _tracks.Count > 0, Previous),
            ("다음 곡", _tracks.Count > 0, () => Next(manual: true)),
            (null, false, null),
            ("QR 코드 만들기…", true, () => DispatcherQueue.TryEnqueue(async () => Imaging.QrCodeWindow.Open(await Imaging.QrCodeWindow.ClipboardUrlAsync()))),
            (null, false, null),
            ("종료", true, ExitPlayer),
        ];
        return tray;
    }

    private void ShowFromTray() => BringToFront();

    private void ExitPlayer()
    {
        _exiting = true;
        Close();
    }

    private void More_Click(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout();
        var sub = new MenuFlyoutSubItem { Text = "닫기 버튼(X) 동작", Icon = new FontIcon { Glyph = "\uE8BB" } };
        foreach (var (text, action) in new[] { ("매번 묻기", CloseAction.Ask), ("트레이로 숨기기", CloseAction.Tray), ("프로그램 종료", CloseAction.Exit) })
        {
            var item = new RadioMenuFlyoutItem { Text = text, GroupName = "CloseAction", IsChecked = _closeAction == action };
            item.Click += (_, _) =>
            {
                _closeAction = action;
                SaveSettings();
            };
            sub.Items.Add(item);
        }

        var repeat = new MenuFlyoutSubItem { Text = "반복", Icon = new FontIcon { Glyph = "\uE8EE" } };
        foreach (var (text, mode) in new[] { ("한 곡 반복", RepeatMode.One), ("전체 반복", RepeatMode.All), ("반복 안 함", RepeatMode.Off) })
        {
            var item = new RadioMenuFlyoutItem { Text = text, GroupName = "Repeat", IsChecked = _repeat == mode };
            item.Click += (_, _) =>
            {
                _repeat = mode;
                UpdateModeGlyphs();
                SaveSettings();
            };
            repeat.Items.Add(item);
        }

        var shuffle = new ToggleMenuFlyoutItem { Text = "랜덤 재생", IsChecked = _shuffle, Icon = new FontIcon { Glyph = "\uE8B1" } };
        shuffle.Click += (_, _) =>
        {
            _shuffle = shuffle.IsChecked;
            UpdateModeGlyphs();
            SaveSettings();
        };

        var eq = new MenuFlyoutItem { Text = _player.EqualizerEnabled ? $"이퀄라이저 창 ({_eqPreset})" : "이퀄라이저 창 (끔)", Icon = new FontIcon { Glyph = "\uE9E9" } };
        eq.Click += (_, _) => SetEqualizerWindow(true);
        var list = new MenuFlyoutItem { Text = "재생 목록 창", Icon = new FontIcon { Glyph = "\uEA37" } };
        list.Click += (_, _) => SetPlaylistWindow(true);
        menu.Items.Add(eq);
        menu.Items.Add(list);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(repeat);
        menu.Items.Add(shuffle);
        AddPlaybackMenuItems(menu);
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(sub);
        menu.Items.Add(new MenuFlyoutSeparator());
        var exit = new MenuFlyoutItem { Text = "프로그램 종료", Icon = new FontIcon { Glyph = "\uE7E8" } };
        exit.Click += (_, _) => ExitPlayer();
        menu.Items.Add(exit);
        menu.ShowAt((FrameworkElement)sender);
    }
}
