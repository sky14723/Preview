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

    public static readonly string[] AudioExtensions =
    [
        ".mp3", ".m4a", ".aac", ".wav", ".flac", ".ogg", ".opus", ".wma",
    ];

    private MediaPlayer? _player;
    private string? _path;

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
        StatusFile.Text = path;
        Message.Text = string.Empty;

        var player = new MediaPlayer
        {
            AutoPlay = true,
            IsLoopingEnabled = LoopToggle.IsChecked == true,
            IsMuted = MuteToggle.IsChecked == true,
        };
        player.MediaFailed += Player_MediaFailed;
        player.MediaOpened += Player_MediaOpened;
        player.PlaybackSession.PlaybackStateChanged += PlaybackSession_PlaybackStateChanged;
        player.Source = MediaSource.CreateFromUri(new Uri(path));
        _player = player;
        Player.SetMediaPlayer(player);
    }

    public void Close()
    {
        if (_player is { } player)
        {
            player.MediaFailed -= Player_MediaFailed;
            player.MediaOpened -= Player_MediaOpened;
            player.PlaybackSession.PlaybackStateChanged -= PlaybackSession_PlaybackStateChanged;
            player.Pause();
            Player.SetMediaPlayer(null);
            (player.Source as IDisposable)?.Dispose();
            player.Dispose();
        }

        _player = null;
        _path = null;
        StatusInfo.Text = string.Empty;
        Message.Text = string.Empty;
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
            StatusInfo.Text = info;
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
        DispatcherQueue.TryEnqueue(() =>
        {
            if (ReferenceEquals(sender, _player)) Message.Text = message;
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
            case VirtualKey.F11 or VirtualKey.F:
                Player.IsFullWindow = !Player.IsFullWindow;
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
}
