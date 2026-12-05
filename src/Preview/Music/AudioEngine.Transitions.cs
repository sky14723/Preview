using Microsoft.UI.Dispatching;
using Windows.Media.Audio;
using Windows.Media.Core;
using Windows.Storage;

namespace Preview.Music;

/// <summary>
/// Moving on to the next song without a gap: the window tells the engine which song comes next a
/// little before the end; the engine opens it ahead of time and starts it the moment the current one
/// ends (gapless), or overlaps the two for a few seconds (crossfade).
/// </summary>
internal sealed partial class AudioEngine
{
    private MediaSourceAudioInputNode? _next;
    private string? _nextPath;
    private int _nextVersion;
    private MediaSourceAudioInputNode? _fadingOut;
    private double _fadeIn = 1;
    private double _sleepFade = 1;
    private DispatcherQueueTimer? _fadeTimer;
    private DispatcherQueueTimer? _watchTimer;
    private DateTime _fadeStarted;
    private double _fadeSeconds;

    /// <summary>How long songs overlap when one runs into the next; 0 = straight on, no gap.</summary>
    public double CrossfadeSeconds { get; set; }

    /// <summary>Extra volume factor for the sleep timer's fade-out (1 = normal).</summary>
    public double SleepFade
    {
        get => _sleepFade;
        set
        {
            _sleepFade = Math.Clamp(value, 0, 1);
            ApplyGain();
        }
    }

    /// <summary>The song the engine has ready to follow the current one, if any.</summary>
    public string? NextPath => _next is null ? null : _nextPath;

    /// <summary>Opens <paramref name="path"/> silently so it can follow the current song.</summary>
    public async Task PrepareNextAsync(string path)
    {
        if (_graph is not { } graph || _input is null) return;
        if (_nextPath == path && _next is not null) return;
        CancelNext();
        int version = ++_nextVersion;
        _nextPath = path;
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            var result = await graph.CreateMediaSourceAudioInputNodeAsync(MediaSource.CreateFromStorageFile(file));
            if (version != _nextVersion || !ReferenceEquals(graph, _graph) || result.Status != MediaSourceAudioInputNodeCreationStatus.Success)
            {
                result.Node?.Dispose();
                return;
            }

            var node = result.Node;
            node.Stop();
            node.OutgoingGain = 0;
            node.MediaSourceCompleted += (sender, _) => _ui.TryEnqueue(() => OnCompleted(sender));
            _next = node;
            EnsureWatchTimer();
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"prepare next: {ex.Message}");
            if (version == _nextVersion) _nextPath = null;
        }
    }

    /// <summary>Forgets the prepared next song (the list changed, or another song was picked).</summary>
    public void CancelNext()
    {
        _nextVersion++;
        _nextPath = null;
        if (_next is { } node)
        {
            _next = null;
            try
            {
                node.Dispose();
            }
            catch
            {
            }
        }
    }

    private void OnCompleted(object sender)
    {
        if (ReferenceEquals(sender, _fadingOut))
        {
            FinishFade();
            return;
        }

        if (!ReferenceEquals(sender, _input)) return;
        if (_next is not null) SwitchToNext(0); // gapless
        else Ended?.Invoke();
    }

    private void EnsureWatchTimer()
    {
        if (_watchTimer is not null) return;
        _watchTimer = _ui.CreateTimer();
        _watchTimer.Interval = TimeSpan.FromMilliseconds(100);
        _watchTimer.Tick += (_, _) =>
        {
            if (_next is null || !_playing || _fadingOut is not null || CrossfadeSeconds <= 0) return;
            var duration = Duration;
            if (duration <= TimeSpan.FromSeconds(CrossfadeSeconds * 2)) return; // too short to overlap
            if (duration - Position <= TimeSpan.FromSeconds(CrossfadeSeconds)) SwitchToNext(CrossfadeSeconds);
        };
        _watchTimer.Start();
    }

    /// <summary>Makes the prepared song the current one, fading the old one out over <paramref name="seconds"/>.</summary>
    private void SwitchToNext(double seconds)
    {
        if (_next is not { } next || _nextPath is not { } path || _output is null) return;
        FinishFade();
        _next = null;
        _nextPath = null;
        _nextVersion++;

        var old = _input;
        bool wasTap = _routedToTap;
        try
        {
            next.AddOutgoingConnection(RouteTarget(wasTap));
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"next connect: {ex.Message}");
            next.Dispose();
            Ended?.Invoke();
            return;
        }

        _input = next;
        _path = path;
        _openVersion++;
        if (seconds > 0 && old is not null)
        {
            _fadingOut = old;
            _fadeIn = 0;
            _fadeSeconds = seconds;
            _fadeStarted = DateTime.UtcNow;
            _fadeTimer ??= CreateFadeTimer();
            _fadeTimer.Start();
        }
        else
        {
            _fadeIn = 1;
            DisposeNode(old);
        }

        ApplyGain();
        try
        {
            next.Start();
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"next start: {ex.Message}");
        }

        Advanced?.Invoke(path);
        Opened?.Invoke();
    }

    private DispatcherQueueTimer CreateFadeTimer()
    {
        var timer = _ui.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(40);
        timer.Tick += (_, _) =>
        {
            if (_fadingOut is null)
            {
                timer.Stop();
                return;
            }

            if (!_playing) return; // paused mid-fade: hold
            double t = (DateTime.UtcNow - _fadeStarted).TotalSeconds / Math.Max(0.1, _fadeSeconds);
            _fadeIn = Math.Clamp(t, 0, 1);
            ApplyGain();
            if (t >= 1) FinishFade();
        };
        return timer;
    }

    /// <summary>Ends a crossfade now: the old song goes away, the new one plays at full volume.</summary>
    private void FinishFade()
    {
        _fadeTimer?.Stop();
        var old = _fadingOut;
        _fadingOut = null;
        _fadeIn = 1;
        if (old is not null) DisposeNode(old);
        ApplyGain();
    }

    private void DisposeNode(MediaSourceAudioInputNode? node)
    {
        if (node is null) return;
        try
        {
            if (RouteTarget(_routedToTap) is { } target) node.RemoveOutgoingConnection(target);
        }
        catch
        {
        }

        try
        {
            node.Stop();
            node.Dispose();
        }
        catch
        {
        }
    }
}
