using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace Preview.Media;

/// <summary>Carry on where a video was left, playback speed, and subtitles from files next to the video.</summary>
public sealed partial class MediaView
{
    private const string ExternalLabel = "외부 자막";
    private static readonly double[] Rates = [0.5, 0.75, 1, 1.25, 1.5, 1.75, 2];
    private static double s_rate = 1;

    private MediaSource? _source;
    private TimeSpan _resumeAt;
    private List<string> _subtitleFiles = [];
    private string? _subtitleChoice;   // file to show, null = none from a file
    private bool _subtitlesOn = true;

    /// <summary>Window handle for the subtitle file picker.</summary>
    public Microsoft.UI.WindowId? PickerWindow { get; set; }

    private void OnOpenedExtras(MediaPlayer player)
    {
        try
        {
            player.PlaybackSession.PlaybackRate = s_rate;
        }
        catch
        {
        }

        UpdateRateLabel();
        if (_resumeAt > TimeSpan.Zero && player.PlaybackSession.CanSeek)
        {
            player.PlaybackSession.Position = _resumeAt;
            Message.Text = $"지난번 {FormatTime(_resumeAt)}부터 이어서 틀어요. 처음부터 보려면 Home";
            var hide = DispatcherQueue.CreateTimer();
            hide.Interval = TimeSpan.FromSeconds(4);
            hide.IsRepeating = false;
            hide.Tick += (_, _) =>
            {
                if (Message.Text.StartsWith("지난번", StringComparison.Ordinal)) Message.Text = string.Empty;
            };
            hide.Start();
        }

        _resumeAt = TimeSpan.Zero;
    }

    private void RememberPosition()
    {
        if (_path is not { } path || IsAudio(path) || _player?.PlaybackSession is not { } session) return;
        try
        {
            var duration = session.NaturalDuration;
            if (duration > TimeSpan.Zero) PlaybackPositions.Set(path, session.Position, duration);
        }
        catch
        {
        }
    }

    // ---- Speed ---------------------------------------------------------------------------

    private void Speed_Click(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout();
        foreach (double rate in Rates)
        {
            var item = new RadioMenuFlyoutItem { Text = RateText(rate), GroupName = "Rate", IsChecked = Math.Abs(rate - s_rate) < 0.01 };
            item.Click += (_, _) => SetRate(rate);
            menu.Items.Add(item);
        }

        menu.ShowAt((FrameworkElement)sender);
    }

    private void StepRate(int direction)
    {
        int i = Array.FindIndex(Rates, r => Math.Abs(r - s_rate) < 0.01);
        if (i < 0) i = 2;
        SetRate(Rates[Math.Clamp(i + direction, 0, Rates.Length - 1)]);
    }

    private void SetRate(double rate)
    {
        s_rate = rate;
        try
        {
            if (_player is { } p) p.PlaybackSession.PlaybackRate = rate;
        }
        catch
        {
        }

        UpdateRateLabel();
    }

    private void UpdateRateLabel()
    {
        SpeedButton.Label = $"속도 {RateText(s_rate)}";
        ToolTipService.SetToolTip(SpeedButton, $"재생 속도 {RateText(s_rate)} (느리게 <, 빠르게 >)");
    }

    private static string RateText(double rate) => rate == 1 ? "보통 (1x)" : $"{rate:0.##}x";

    // ---- Subtitles -----------------------------------------------------------------------

    private async Task AttachSubtitleAsync(MediaSource media, string? subtitle)
    {
        UpdateSubtitleLabel();
        if (subtitle is null) return;
        try
        {
            string prepared = await Task.Run(() => Subtitles.PrepareAsync(subtitle));
            if (!ReferenceEquals(media, _source)) return;
            var timed = TimedTextSource.CreateFromUri(new Uri(prepared));
            timed.Resolved += (_, args) =>
            {
                if (args.Error is not null)
                {
                    Diagnostics.Write($"subtitle {subtitle}: {args.Error.ErrorCode}");
                    return;
                }

                foreach (var track in args.Tracks) track.Label = ExternalLabel;
            };
            media.ExternalTimedTextSources.Add(timed);
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"subtitle {subtitle}: {ex.Message}");
        }
    }

    private void Item_TimedMetadataTracksChanged(MediaPlaybackItem sender, Windows.Foundation.Collections.IVectorChangedEventArgs args) =>
        DispatcherQueue.TryEnqueue(() => ApplySubtitleMode(sender));

    /// <summary>Shows one subtitle track: the file's if there is one, otherwise the first one inside the video.</summary>
    private void ApplySubtitleMode(MediaPlaybackItem item)
    {
        try
        {
            var tracks = item.TimedMetadataTracks;
            int show = -1;
            for (int i = 0; i < tracks.Count; i++)
            {
                if (tracks[i].Label == ExternalLabel) show = i;
            }

            if (show < 0 && tracks.Count > 0 && _subtitleChoice is null) show = 0;
            for (int i = 0; i < tracks.Count; i++)
            {
                item.TimedMetadataTracks.SetPresentationMode((uint)i,
                    _subtitlesOn && i == show ? TimedMetadataTrackPresentationMode.PlatformPresented : TimedMetadataTrackPresentationMode.Disabled);
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"subtitle mode: {ex.Message}");
        }

        UpdateSubtitleLabel();
    }

    private void ToggleSubtitles()
    {
        _subtitlesOn = !_subtitlesOn;
        if (_player?.Source is MediaPlaybackItem item) ApplySubtitleMode(item);
        Message.Text = _subtitlesOn ? string.Empty : "자막을 껐어요. C를 누르면 다시 켜져요.";
    }

    private void UpdateSubtitleLabel()
    {
        bool has = _subtitleChoice is not null || (_player?.Source is MediaPlaybackItem { TimedMetadataTracks.Count: > 0 });
        SubtitleButton.Label = !has ? "자막" : _subtitlesOn ? "자막 켬" : "자막 끔";
    }

    private void Subtitle_Click(object sender, RoutedEventArgs e)
    {
        var menu = new MenuFlyout();
        var on = new ToggleMenuFlyoutItem { Text = "자막 보기 (C)", IsChecked = _subtitlesOn };
        on.Click += (_, _) => ToggleSubtitles();
        menu.Items.Add(on);
        if (_subtitleFiles.Count > 0) menu.Items.Add(new MenuFlyoutSeparator());
        foreach (string file in _subtitleFiles)
        {
            var item = new RadioMenuFlyoutItem { Text = Path.GetFileName(file), GroupName = "Subtitle", IsChecked = string.Equals(file, _subtitleChoice, StringComparison.OrdinalIgnoreCase) };
            item.Click += (_, _) => UseSubtitleFile(file);
            menu.Items.Add(item);
        }

        menu.Items.Add(new MenuFlyoutSeparator());
        var open = new MenuFlyoutItem { Text = "자막 파일 열기…", Icon = new FontIcon { Glyph = "" } };
        open.Click += async (_, _) =>
        {
            if (PickerWindow is not { } id) return;
            try
            {
                var picker = new FileOpenPicker(id);
                foreach (string ext in new[] { ".srt", ".smi", ".vtt", ".ass", ".ssa" }) picker.FileTypeFilter.Add(ext);
                var file = await picker.PickSingleFileAsync();
                if (file is null) return;
                if (!_subtitleFiles.Contains(file.Path, StringComparer.OrdinalIgnoreCase)) _subtitleFiles.Add(file.Path);
                UseSubtitleFile(file.Path);
            }
            catch (Exception ex)
            {
                Diagnostics.Write($"subtitle pick: {ex.Message}");
            }
        };
        menu.Items.Add(open);
        menu.ShowAt((FrameworkElement)sender);
    }

    /// <summary>Switches to another subtitle file: the video reopens at the same spot.</summary>
    private void UseSubtitleFile(string file)
    {
        _subtitleChoice = file;
        _subtitlesOn = true;
        if (_player is not { } player || player.Source is not MediaPlaybackItem item || _source is not { } media) return;
        try
        {
            // Drop the old file's tracks and add the new one in place.
            for (int i = media.ExternalTimedTextSources.Count - 1; i >= 0; i--) media.ExternalTimedTextSources.RemoveAt(i);
        }
        catch
        {
        }

        _ = AttachSubtitleAsync(media, file);
        ApplySubtitleMode(item);
    }
}
