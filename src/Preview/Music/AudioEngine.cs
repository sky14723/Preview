using Microsoft.UI.Dispatching;
using Windows.Media;
using Windows.Media.Audio;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Media.Render;
using Windows.Storage;

namespace Preview.Music;

/// <summary>
/// Music playback through AudioGraph (file → equalizer → speakers), so an equalizer can sit in
/// the path; MediaPlayer can't host the built-in one. The system media controls (media keys,
/// volume flyout, lock screen) are driven by hand through an idle MediaPlayer's SMTC.
/// All events are raised on the UI thread.
/// </summary>
internal sealed partial class AudioEngine : IDisposable
{
    /// <summary>Center frequencies of the ten equalizer bands, in Hz.</summary>
    public static readonly float[] BandFrequencies = [31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000];

    public const double MaxGainDb = 12;

    private readonly DispatcherQueue _ui;
    private readonly MediaPlayer _smtcHost = new();
    private readonly SystemMediaTransportControls _smtc;
    private readonly double[] _gainsDb = new double[BandFrequencies.Length];

    private AudioGraph? _graph;
    private AudioDeviceOutputNode? _output;
    private MediaSourceAudioInputNode? _input;
    private readonly List<EqualizerEffectDefinition> _eq = [];
    private string? _path;
    private int _openVersion;
    private bool _playing;
    private bool _eqEnabled;
    private double _volume = 0.8;
    private bool _muted;
    private bool _disposed;

    public AudioEngine(DispatcherQueue ui)
    {
        _ui = ui;
        _smtcHost.CommandManager.IsEnabled = false;
        _smtc = _smtcHost.SystemMediaTransportControls;
        _smtc.IsEnabled = true;
        _smtc.IsPlayEnabled = _smtc.IsPauseEnabled = _smtc.IsNextEnabled = _smtc.IsPreviousEnabled = true;
        _smtc.IsStopEnabled = false;
        _smtc.PlaybackStatus = MediaPlaybackStatus.Closed;
        _smtc.ButtonPressed += (_, args) =>
        {
            var button = args.Button;
            _ui.TryEnqueue(() =>
            {
                switch (button)
                {
                    case SystemMediaTransportControlsButton.Play: Play(); break;
                    case SystemMediaTransportControlsButton.Pause: Pause(); break;
                    case SystemMediaTransportControlsButton.Next: NextPressed?.Invoke(); break;
                    case SystemMediaTransportControlsButton.Previous: PreviousPressed?.Invoke(); break;
                }
            });
        };
    }

    public event Action? Opened;
    public event Action? Ended;
    public event Action<string>? Failed;
    public event Action<bool>? PlayingChanged;
    public event Action? NextPressed;
    public event Action? PreviousPressed;

    /// <summary>Moved on to the prepared next song by itself (gapless or crossfade); the path of the new song.</summary>
    public event Action<string>? Advanced;

    public bool HasSource => _input is not null || _midiOpen;
    public bool IsPlaying => _playing && (_input is not null || _midiOpen);
    public TimeSpan Duration => _midiOpen ? MidiLength : _input?.Duration ?? TimeSpan.Zero;

    public TimeSpan Position
    {
        get
        {
            if (_midiOpen) return MidiPosition;
            try { return _input?.Position ?? TimeSpan.Zero; }
            catch { return TimeSpan.Zero; }
        }
        set
        {
            if (_midiOpen)
            {
                MidiSeek(value);
                return;
            }

            if (_input is not { } input) return;
            var target = value < TimeSpan.Zero ? TimeSpan.Zero : value;
            if (input.Duration > TimeSpan.Zero && target > input.Duration) target = input.Duration;
            try { input.Seek(target); } catch (Exception ex) { Diagnostics.Write($"audio seek: {ex.Message}"); }
        }
    }

    public double Volume
    {
        get => _volume;
        set
        {
            _volume = Math.Clamp(value, 0, 1);
            ApplyGain();
        }
    }

    public bool IsMuted
    {
        get => _muted;
        set
        {
            _muted = value;
            ApplyGain();
        }
    }

    // ---- Equalizer --------------------------------------------------------------------

    public bool EqualizerEnabled
    {
        get => _eqEnabled;
        set
        {
            _eqEnabled = value;
            ApplyEqualizerSwitch();
        }
    }

    public double GetBandGain(int band) => _gainsDb[band];

    public void SetBandGain(int band, double db)
    {
        _gainsDb[band] = Math.Clamp(db, -MaxGainDb, MaxGainDb);
        ApplyBand(band);
    }

    private void ApplyBand(int band)
    {
        int effect = band / 4, slot = band % 4;
        if (effect >= _eq.Count) return;
        try
        {
            // FXEQ limits: gain 0.126..7.94 (about ±18 dB).
            _eq[effect].Bands[slot].Gain = Math.Clamp(Math.Pow(10, _gainsDb[band] / 20), 0.126, 7.94);
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"eq band {band}: {ex.Message}");
        }
    }

    private void ApplyEqualizerSwitch()
    {
        if (_output is not { } output) return;
        try
        {
            foreach (var def in _eq)
            {
                if (_eqEnabled) output.EnableEffectsByDefinition(def);
                else output.DisableEffectsByDefinition(def);
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"eq switch: {ex.Message}");
        }
    }

    // ---- Graph ------------------------------------------------------------------------

    private async Task<bool> EnsureGraphAsync()
    {
        if (_graph is not null) return true;

        var settings = new AudioGraphSettings(AudioRenderCategory.Media);
        var created = await AudioGraph.CreateAsync(settings);
        if (created.Status != AudioGraphCreationStatus.Success)
        {
            Diagnostics.Write($"audio graph: {created.Status} {created.ExtendedError?.Message}");
            return false;
        }

        var graph = created.Graph;
        var output = await graph.CreateDeviceOutputNodeAsync();
        if (output.Status != AudioDeviceNodeCreationStatus.Success)
        {
            Diagnostics.Write($"audio output: {output.Status} {output.ExtendedError?.Message}");
            graph.Dispose();
            return false;
        }

        // Ten bands from three four-band equalizers in a row; the two spare bands stay flat.
        _eq.Clear();
        for (int e = 0; e < 3; e++)
        {
            var def = new EqualizerEffectDefinition(graph);
            for (int slot = 0; slot < 4; slot++)
            {
                int band = e * 4 + slot;
                var b = def.Bands[slot];
                if (band < BandFrequencies.Length)
                {
                    b.FrequencyCenter = BandFrequencies[band];
                    b.Bandwidth = 1.0;
                }

                b.Gain = 1.0;
            }

            output.DeviceOutputNode.EffectDefinitions.Add(def);
            _eq.Add(def);
        }

        graph.UnrecoverableErrorOccurred += (sender, args) =>
        {
            var error = args.Error;
            _ui.TryEnqueue(() => RecoverAsync(error).ContinueWith(t => Diagnostics.Write($"audio recover: {t.Exception}"), TaskContinuationOptions.OnlyOnFaulted));
        };

        _graph = graph;
        _output = output.DeviceOutputNode;
        CreateEffects(graph, output.DeviceOutputNode);
        for (int band = 0; band < BandFrequencies.Length; band++) ApplyBand(band);
        ApplyEqualizerSwitch();
        return true;
    }

    /// <summary>The output device went away or changed: build a new graph and carry on where we were.</summary>
    private async Task RecoverAsync(AudioGraphUnrecoverableError error)
    {
        if (_disposed) return;
        Diagnostics.Write($"audio graph error {error}, rebuilding");
        string? path = _path;
        var position = Position;
        bool wasPlaying = _playing;
        TearDownGraph();
        if (path is null) return;
        await OpenAsync(path, autoPlay: wasPlaying, start: position);
    }

    private void TearDownGraph()
    {
        try
        {
            _graph?.Stop();
        }
        catch
        {
        }

        CancelNext();
        FinishFade();
        DisposeInput();
        try
        {
            _graph?.Dispose();
        }
        catch
        {
        }

        _graph = null;
        _output = null;
        _eq.Clear();
        DropEffects();
    }

    private void DisposeInput()
    {
        if (_input is { } input)
        {
            _input = null;
            try
            {
                if (RouteTarget(routedToTap: _routedToTap) is { } target) input.RemoveOutgoingConnection(target);
                input.Stop();
                input.Dispose();
            }
            catch
            {
            }
        }
    }

    private void ApplyGain()
    {
        double level = _muted ? 0 : _volume * _sleepFade;
        if (_midiOpen) SetMidiVolume(level);
        if (_input is { } input)
        {
            try { input.OutgoingGain = level * _fadeIn; } catch { }
        }

        if (_fadingOut is { } old)
        {
            try { old.OutgoingGain = level * (1 - _fadeIn); } catch { }
        }
    }

    // ---- Playback ---------------------------------------------------------------------

    public Task OpenAsync(string path) => OpenAsync(path, autoPlay: true, start: TimeSpan.Zero);

    /// <summary>Opens a song, optionally starting part way in (resume) and/or paused.</summary>
    public async Task OpenAsync(string path, bool autoPlay, TimeSpan start)
    {
        int version = ++_openVersion;
        _path = path;
        CancelNext();
        FinishFade();
        DisposeInput();
        CloseMidi();
        SetPlaying(false);

        if (IsMidi(path))
        {
            OpenMidi(path, autoPlay, start);
            return;
        }

        try
        {
            if (!await EnsureGraphAsync())
            {
                if (version == _openVersion) Failed?.Invoke("소리를 낼 장치를 열 수 없어요.");
                return;
            }

            var file = await StorageFile.GetFileFromPathAsync(path);
            var source = MediaSource.CreateFromStorageFile(file);
            var result = await _graph!.CreateMediaSourceAudioInputNodeAsync(source);
            if (version != _openVersion)
            {
                result.Node?.Dispose();
                return;
            }

            if (result.Status != MediaSourceAudioInputNodeCreationStatus.Success)
            {
                Failed?.Invoke(result.Status switch
                {
                    MediaSourceAudioInputNodeCreationStatus.FormatNotSupported => "Windows가 이 형식을 직접 열 수 없어요.",
                    MediaSourceAudioInputNodeCreationStatus.NetworkError => "파일을 읽을 수 없어요.",
                    _ => $"열 수 없어요 ({result.Status}). {result.ExtendedError?.Message}",
                });
                return;
            }

            var input = result.Node;
            _routedToTap = NeedsProcessing && _tap is not null;
            input.AddOutgoingConnection(RouteTarget(_routedToTap));
            input.MediaSourceCompleted += (sender, _) => _ui.TryEnqueue(() => OnCompleted(sender));
            _input = input;
            ApplyGain();
            if (start > TimeSpan.Zero) Position = start;

            Opened?.Invoke();
            if (autoPlay) Play();
        }
        catch (Exception ex)
        {
            if (version == _openVersion) Failed?.Invoke(ex.Message);
        }
    }

    public void Play()
    {
        if (_midiOpen)
        {
            MidiPlay();
            return;
        }

        if (_graph is null || _input is null) return;
        try
        {
            _input.Start();
            _graph.Start();
            SetPlaying(true);
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"audio play: {ex.Message}");
        }
    }

    public void Pause()
    {
        if (_midiOpen) MidiPause();

        try
        {
            _graph?.Stop();
        }
        catch
        {
        }

        SetPlaying(false);
    }

    /// <summary>Stops and forgets the current song.</summary>
    public void Close()
    {
        CloseMidi();
        _openVersion++;
        CancelNext();
        FinishFade();
        Pause();
        DisposeInput();
        _path = null;
        _smtc.PlaybackStatus = MediaPlaybackStatus.Closed;
    }

    private void SetPlaying(bool playing)
    {
        bool changed = _playing != playing;
        _playing = playing;
        try
        {
            _smtc.PlaybackStatus = _input is null && !_midiOpen && !playing ? MediaPlaybackStatus.Stopped
                : playing ? MediaPlaybackStatus.Playing : MediaPlaybackStatus.Paused;
        }
        catch
        {
        }

        if (changed) PlayingChanged?.Invoke(playing);
    }

    /// <summary>What the media flyout and lock screen show.</summary>
    public void SetDisplay(string title, string? artist, string? album)
    {
        try
        {
            var d = _smtc.DisplayUpdater;
            d.Type = MediaPlaybackType.Music;
            d.MusicProperties.Title = title;
            d.MusicProperties.Artist = artist ?? string.Empty;
            d.MusicProperties.AlbumTitle = album ?? string.Empty;
            d.Update();
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CloseMidi();
        TearDownGraph();
        try
        {
            _smtc.DisplayUpdater.ClearAll();
            _smtc.IsEnabled = false;
            _smtcHost.Dispose();
        }
        catch
        {
        }
    }
}
