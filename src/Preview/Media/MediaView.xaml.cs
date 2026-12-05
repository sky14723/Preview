using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.System;
using Windows.UI.Core;

namespace Preview.Media;

/// <summary>
/// Plays video and audio with the Windows media engine (Media Foundation), the same one
/// the Movies &amp; TV app uses, so hardware decoding and installed codecs come for free.
/// </summary>
public sealed partial class MediaView : UserControl
{
    public static readonly string[] VideoExtensions =
    [
        ".mp4", ".m4v", ".mov", ".mkv", ".webm", ".avi", ".wmv", ".asf",
        ".mpg", ".mpeg", ".m2ts", ".mts", ".ts", ".3gp", ".3g2",
    ];

    /// <summary>Formats Windows can't play by itself; they always go through ffmpeg.</summary>
    public static readonly string[] FfmpegOnlyExtensions =
    [
        ".flv", ".f4v", ".ogv", ".rm", ".rmvb", ".vob", ".divx", ".mxf", ".ape", ".dts", ".ac3",
    ];

    public static readonly string[] AudioExtensions =
    [
        ".mp3", ".m4a", ".aac", ".wav", ".flac", ".ogg", ".opus", ".wma", ".mid", ".midi", ".rmi",
    ];

    private MediaPlayer? _player;
    private string? _path;
    private bool _usedFfmpeg;
    private CancellationTokenSource? _cts;

    public MediaView()
    {
        InitializeComponent();
    }

    public event EventHandler? BackRequested;

    public string? FilePath => _path;

    public void UseCloseButton()
    {
        BackGlyph.Glyph = "";
        BackButton.Label = "닫기";
        ToolTipService.SetToolTip(BackButton, "닫기 (Esc)");
    }

    public void Open(string path)
    {
        Close();
        _path = path;
        _resumeAt = IsAudio(path) ? TimeSpan.Zero : PlaybackPositions.Get(path);
        _subtitleFiles = IsAudio(path) ? [] : Subtitles.FindFor(path);
        _subtitleChoice = _subtitleFiles.Count > 0 ? _subtitleFiles[0] : null;
        StatusFile.Text = path;
        Message.Text = string.Empty;
        _cts = new CancellationTokenSource();

        if (FfmpegOnlyExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
        {
            _ = PlayWithFfmpegAsync(path);
            return;
        }

        Play(path);
    }

    private static bool IsAudio(string path) =>
        AudioExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)
        || Path.GetExtension(path).ToLowerInvariant() is ".ape" or ".dts" or ".ac3";

    private void Play(string source)
    {
        ReleasePlayer();

        var player = new MediaPlayer
        {
            AutoPlay = true,
            IsLoopingEnabled = LoopToggle.IsChecked == true,
            IsMuted = MuteToggle.IsChecked == true,
        };
        player.MediaFailed += Player_MediaFailed;
        player.MediaOpened += Player_MediaOpened;
        player.PlaybackSession.PlaybackStateChanged += PlaybackSession_PlaybackStateChanged;
        var media = MediaSource.CreateFromUri(new Uri(source));
        var item = new MediaPlaybackItem(media);
        item.TimedMetadataTracksChanged += Item_TimedMetadataTracksChanged;
        _source = media;
        player.Source = item;
        _player = player;
        Player.SetMediaPlayer(player);
        _ = AttachSubtitleAsync(media, _subtitleChoice);
    }

    public void Close()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        RememberPosition();
        ReleasePlayer();
        _path = null;
        _usedFfmpeg = false;
        StatusInfo.Text = string.Empty;
        Message.Text = string.Empty;
        Progress.Visibility = InstallButton.Visibility = DownloadLink.Visibility = CancelButton.Visibility = Visibility.Collapsed;
    }

    private void ReleasePlayer()
    {
        if (_player is { } player)
        {
            player.MediaFailed -= Player_MediaFailed;
            player.MediaOpened -= Player_MediaOpened;
            player.PlaybackSession.PlaybackStateChanged -= PlaybackSession_PlaybackStateChanged;
            player.Pause();
            Player.SetMediaPlayer(null);
            if (player.Source is MediaPlaybackItem item) item.TimedMetadataTracksChanged -= Item_TimedMetadataTracksChanged;
            _source?.Dispose();
            _source = null;
            player.Dispose();
        }

        _player = null;
    }

    public void FocusContent() => PlayButton.Focus(FocusState.Programmatic);

    private void Player_MediaOpened(MediaPlayer sender, object args)
    {
        var session = sender.PlaybackSession;
        string info = FormatTime(session.NaturalDuration);
        if (session.NaturalVideoWidth > 0) info = $"{session.NaturalVideoWidth}×{session.NaturalVideoHeight} · {info}";
        bool audioOnly = session.NaturalVideoWidth == 0;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!ReferenceEquals(sender, _player)) return;
            StatusInfo.Text = _usedFfmpeg ? info + " · ffmpeg로 변환" : info;
            OnOpenedExtras(sender);
            Message.Text = string.Empty;
            if (audioOnly) Message.Text = "♪ " + Path.GetFileName(_path);
        });
    }

    private void Player_MediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
    {
        string ext = Path.GetExtension(_path ?? string.Empty).ToLowerInvariant();
        string hint = ext switch
        {
            ".webm" or ".mkv" => "\n\nVP9·AV1 영상이면 Microsoft Store의 \"VP9 Video Extensions\" / \"AV1 Video Extension\"(무료)이 필요할 수 있어요.",
            ".mov" or ".mp4" or ".m4v" => "\n\nHEVC(H.265) 영상이면 Microsoft Store의 \"HEVC Video Extensions\"가 필요해요.",
            ".ogg" or ".opus" => "\n\nMicrosoft Store의 \"Web Media Extensions\"(무료)가 필요할 수 있어요.",
            _ => string.Empty,
        };
        string message = $"재생할 수 없어요.\n{args.ErrorMessage}{hint}";
        Diagnostics.Write($"media failed {_path}: {args.Error} {args.ErrorMessage}");
        DispatcherQueue.TryEnqueue(() =>
        {
            if (!ReferenceEquals(sender, _player) || _path is not { } path) return;
            if (_usedFfmpeg) Message.Text = message;
            else _ = PlayWithFfmpegAsync(path);
        });
    }

    private void PlaybackSession_PlaybackStateChanged(MediaPlaybackSession sender, object args)
    {
        bool playing = sender.PlaybackState == MediaPlaybackState.Playing;
        DispatcherQueue.TryEnqueue(() =>
        {
            PlayGlyph.Glyph = playing ? "" : "";
            PlayButton.Label = playing ? "일시 정지" : "재생";
        });
    }

    private static string FormatTime(TimeSpan t) =>
        t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");

    // ---- ffmpeg fallback -----------------------------------------------------------

    private async Task PlayWithFfmpegAsync(string path)
    {
        _usedFfmpeg = true;
        ReleasePlayer();
        if (_cts is not { } cts) return;

        InstallButton.Visibility = DownloadLink.Visibility = Visibility.Collapsed;
        Progress.IsIndeterminate = true;
        Progress.Value = 0;
        Progress.Visibility = Visibility.Visible;
        CancelButton.Visibility = Visibility.Visible;

        string? ffmpeg = Ffmpeg.Find();
        if (ffmpeg is null)
        {
            Message.Text = "이 형식은 ffmpeg로 바꿔서 틀어요.\nffmpeg(LGPL)를 처음 한 번만 내려받는 중… (약 80MB)";
            var download = new Progress<double>(v =>
            {
                if (!ReferenceEquals(cts, _cts)) return;
                Progress.IsIndeterminate = false;
                Progress.Value = v;
                Message.Text = $"이 형식은 ffmpeg로 바꿔서 틀어요.\nffmpeg(LGPL)를 처음 한 번만 내려받는 중… {v * 100:0}%";
            });
            try
            {
                ffmpeg = await Task.Run(() => Ffmpeg.EnsureAsync(download, cts.Token), cts.Token);
            }
            catch (OperationCanceledException)
            {
                if (!ReferenceEquals(cts, _cts)) return;
                Progress.Visibility = CancelButton.Visibility = Visibility.Collapsed;
                Message.Text = "ffmpeg 내려받기를 취소했어요.";
                InstallButton.Visibility = Visibility.Visible;
                return;
            }
            catch (Exception ex)
            {
                if (!ReferenceEquals(cts, _cts)) return;
                Diagnostics.Write($"ffmpeg download failed: {ex}");
                Progress.Visibility = CancelButton.Visibility = Visibility.Collapsed;
                Message.Text = $"ffmpeg를 내려받지 못했어요.\n{ex.Message}";
                InstallButton.Visibility = DownloadLink.Visibility = Visibility.Visible;
                return;
            }

            if (!ReferenceEquals(cts, _cts)) return;
        }

        Message.Text = "ffmpeg로 바꾸는 중…";
        Progress.IsIndeterminate = true;
        Progress.Value = 0;

        var progress = new Progress<double>(v =>
        {
            if (!ReferenceEquals(cts, _cts)) return;
            Progress.IsIndeterminate = false;
            Progress.Value = v;
            Message.Text = $"ffmpeg로 바꾸는 중… {v * 100:0}%";
        });

        try
        {
            string output = await Task.Run(() => Ffmpeg.ConvertAsync(ffmpeg, path, IsAudio(path), progress, cts.Token), cts.Token);
            if (!ReferenceEquals(cts, _cts)) return;
            Progress.Visibility = CancelButton.Visibility = Visibility.Collapsed;
            Message.Text = string.Empty;
            Play(output);
        }
        catch (OperationCanceledException)
        {
            if (!ReferenceEquals(cts, _cts)) return;
            Progress.Visibility = CancelButton.Visibility = Visibility.Collapsed;
            Message.Text = "변환을 취소했어요.";
        }
        catch (Exception ex)
        {
            if (!ReferenceEquals(cts, _cts)) return;
            Progress.Visibility = CancelButton.Visibility = Visibility.Collapsed;
            Message.Text = $"재생할 수 없어요.\n{ex.Message}";
        }
    }

    private void Install_Click(object sender, RoutedEventArgs e)
    {
        if (_path is { } path) _ = PlayWithFfmpegAsync(path);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        // Cancel the running work but keep the view usable: swap in a fresh token.
        var old = _cts;
        _cts = new CancellationTokenSource();
        old?.Cancel();
        old?.Dispose();
        Progress.Visibility = CancelButton.Visibility = Visibility.Collapsed;
        Message.Text = "취소했어요.";
        if (_player is null && _usedFfmpeg) InstallButton.Visibility = Visibility.Visible;
    }

    // ---- Controls -----------------------------------------------------------------

    private void TogglePlay()
    {
        if (_player is not { } p) return;
        if (p.PlaybackSession.PlaybackState == MediaPlaybackState.Playing) p.Pause();
        else p.Play();
    }

    private void Seek(double seconds)
    {
        if (_player?.PlaybackSession is not { } s || !s.CanSeek) return;
        var target = s.Position + TimeSpan.FromSeconds(seconds);
        if (target < TimeSpan.Zero) target = TimeSpan.Zero;
        if (s.NaturalDuration > TimeSpan.Zero && target > s.NaturalDuration) target = s.NaturalDuration;
        s.Position = target;
    }

    private void ChangeVolume(double delta)
    {
        if (_player is { } p) p.Volume = Math.Clamp(p.Volume + delta, 0, 1);
    }

    public void HandleKey(KeyRoutedEventArgs e)
    {
        // Leave keys alone while the player's own controls (slider, buttons) have focus.
        bool ownControls = FocusManager.GetFocusedElement(XamlRoot) is DependencyObject d && IsInside(d, Player);
        switch (e.Key)
        {
            case VirtualKey.Space or VirtualKey.K when !ownControls:
                TogglePlay();
                break;
            case VirtualKey.Left when !ownControls:
                Seek(IsDown(VirtualKey.Control) ? -60 : -10);
                break;
            case VirtualKey.Right when !ownControls:
                Seek(IsDown(VirtualKey.Control) ? 60 : 10);
                break;
            case VirtualKey.Up when !ownControls:
                ChangeVolume(0.1);
                break;
            case VirtualKey.Down when !ownControls:
                ChangeVolume(-0.1);
                break;
            case VirtualKey.M:
                MuteToggle.IsChecked = MuteToggle.IsChecked != true;
                if (_player is { } p) p.IsMuted = MuteToggle.IsChecked == true;
                break;
            case VirtualKey.L:
                LoopToggle.IsChecked = LoopToggle.IsChecked != true;
                if (_player is { } lp) lp.IsLoopingEnabled = LoopToggle.IsChecked == true;
                break;
            case VirtualKey.F:
                Player.IsFullWindow = !Player.IsFullWindow;
                break;
            case VirtualKey.Home when !ownControls:
                if (_player?.PlaybackSession is { CanSeek: true } home) home.Position = TimeSpan.Zero;
                break;
            case (VirtualKey)190 when IsDown(VirtualKey.Shift): // >
                StepRate(+1);
                break;
            case (VirtualKey)188 when IsDown(VirtualKey.Shift): // <
                StepRate(-1);
                break;
            case VirtualKey.C when !IsDown(VirtualKey.Control):
                ToggleSubtitles();
                break;
            case VirtualKey.Escape when Player.IsFullWindow:
                Player.IsFullWindow = false;
                break;
            case VirtualKey.Escape:
                BackRequested?.Invoke(this, EventArgs.Empty);
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private static bool IsInside(DependencyObject d, DependencyObject ancestor)
    {
        for (var cur = d; cur is not null; cur = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(cur))
        {
            if (ReferenceEquals(cur, ancestor)) return true;
        }

        return false;
    }

    private static bool IsDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    private void Back_Click(object sender, RoutedEventArgs e) => BackRequested?.Invoke(this, EventArgs.Empty);

    private void PlayPause_Click(object sender, RoutedEventArgs e) => TogglePlay();

    private void Back10_Click(object sender, RoutedEventArgs e) => Seek(-10);

    private void Forward10_Click(object sender, RoutedEventArgs e) => Seek(10);

    private void Mute_Click(object sender, RoutedEventArgs e)
    {
        if (_player is { } p) p.IsMuted = MuteToggle.IsChecked == true;
    }

    private void Loop_Click(object sender, RoutedEventArgs e)
    {
        if (_player is { } p) p.IsLoopingEnabled = LoopToggle.IsChecked == true;
    }

    /// <summary>Hides the toolbar and status bar (and page list) while the window is full screen.</summary>
    public void SetFullScreen(bool on)
    {
        var chrome = on ? Visibility.Collapsed : Visibility.Visible;
        Toolbar.Visibility = chrome;
        StatusBar.Visibility = chrome;
    }
}
