using Windows.Foundation;
using Windows.Media;
using Windows.Media.Audio;

namespace Preview.Music;

/// <summary>
/// Sound effects after the equalizer:
/// <list type="bullet">
/// <item>Wide: mid/side stereo widening (the "spread out" sound).</item>
/// <item>Room: the built-in reverb, mixed in lightly.</item>
/// <item>Headphones: crossfeed, a little of each channel, delayed and softened, into the other
/// one, so hard-panned recordings sound less tiring on headphones.</item>
/// </list>
/// Wide and headphones need the samples, so while either is on, the song goes through a frame
/// output node, gets processed on the graph thread and comes back through a frame input node
/// (one 10 ms quantum later). With both off the song goes straight to the speakers.
/// </summary>
internal sealed partial class AudioEngine
{
    private AudioFrameOutputNode? _tap;
    private AudioFrameInputNode? _inject;
    private ReverbEffectDefinition? _reverb;
    private bool _routedToTap;
    private int _sampleRate = 48000;
    private int _channels = 2;
    private bool _dspFailed;

    private volatile float _widen;      // 0..1
    private volatile float _crossfeed;  // 0..1
    private volatile bool _normalize;

    // Loudness leveling state (graph thread only).
    private float _energy = 0.01f;   // smoothed mean square
    private float _levelGain = 1f;
    private double _reverbAmount;       // 0..1

    // Crossfeed state (graph thread only).
    private float _lowL, _lowR;
    private readonly float[] _delayL = new float[64];
    private readonly float[] _delayR = new float[64];
    private int _delayPos;

    /// <summary>Stereo widening, 0 (off) to 1.</summary>
    public double Widen
    {
        get => _widen;
        set
        {
            _widen = (float)Math.Clamp(value, 0, 1);
            UpdateRouting();
        }
    }

    /// <summary>Headphone crossfeed, 0 (off) to 1.</summary>
    public double Crossfeed
    {
        get => _crossfeed;
        set
        {
            _crossfeed = (float)Math.Clamp(value, 0, 1);
            UpdateRouting();
        }
    }

    /// <summary>Evens out loudness between songs (slow automatic gain with a soft limiter).</summary>
    public bool Normalize
    {
        get => _normalize;
        set
        {
            _normalize = value;
            UpdateRouting();
        }
    }

    /// <summary>Room (reverb), 0 (off) to 1.</summary>
    public double ReverbAmount
    {
        get => _reverbAmount;
        set
        {
            _reverbAmount = Math.Clamp(value, 0, 1);
            ApplyReverb();
        }
    }

    private bool NeedsProcessing => !_dspFailed && (_widen > 0.005f || _crossfeed > 0.005f || _normalize);

    private IAudioNode? RouteTarget(bool routedToTap) => routedToTap ? _tap : _output;

    private void CreateEffects(AudioGraph graph, AudioDeviceOutputNode output)
    {
        try
        {
            var reverb = new ReverbEffectDefinition(graph);
            output.EffectDefinitions.Add(reverb);
            _reverb = reverb;
            ApplyReverb();
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"reverb: {ex.Message}");
            _reverb = null;
        }

        try
        {
            var props = graph.EncodingProperties;
            if (props.Subtype != "Float" || props.BitsPerSample != 32)
            {
                Diagnostics.Write($"audio effects: graph format {props.Subtype}/{props.BitsPerSample}, skipped");
                return;
            }

            _sampleRate = (int)Math.Max(8000, props.SampleRate);
            _channels = (int)props.ChannelCount;
            var tap = graph.CreateFrameOutputNode(props);
            var inject = graph.CreateFrameInputNode(props);
            inject.AddOutgoingConnection(output);
            inject.Start();
            graph.QuantumStarted += OnQuantumStarted;
            _tap = tap;
            _inject = inject;
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"audio effects: {ex.Message}");
            _tap = null;
            _inject = null;
        }
    }

    private void DropEffects()
    {
        _tap = null;
        _inject = null;
        _reverb = null;
        _routedToTap = false;
    }

    private void ApplyReverb()
    {
        if (_reverb is not { } reverb || _output is not { } output) return;
        try
        {
            if (_reverbAmount <= 0.005)
            {
                output.DisableEffectsByDefinition(reverb);
                return;
            }

            // Mostly dry; more room means more of it and a longer tail.
            reverb.WetDryMix = 8 + _reverbAmount * 42;
            reverb.DecayTime = 0.8 + _reverbAmount * 2.2;
            output.EnableEffectsByDefinition(reverb);
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"reverb set: {ex.Message}");
        }
    }

    /// <summary>Sends the song through the processing path only while it's needed.</summary>
    private void UpdateRouting()
    {
        if (_input is not { } input || _output is null || _tap is null) return;
        bool want = NeedsProcessing;
        if (want == _routedToTap) return;
        FinishFade();
        try
        {
            if (RouteTarget(_routedToTap) is { } old) input.RemoveOutgoingConnection(old);
            ResetDsp();
            if (want) DrainTap();
            input.AddOutgoingConnection(RouteTarget(want));
            _routedToTap = want;
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"audio route: {ex.Message}");
            try
            {
                input.AddOutgoingConnection(_output);
                _routedToTap = false;
            }
            catch
            {
            }
        }
    }

    private void DrainTap()
    {
        try
        {
            using var stale = _tap?.GetFrame();
        }
        catch
        {
        }
    }

    private void ResetDsp()
    {
        _lowL = _lowR = 0;
        Array.Clear(_delayL);
        Array.Clear(_delayR);
        _delayPos = 0;
    }

    // ---- Processing (graph thread) -----------------------------------------------------

    private unsafe void OnQuantumStarted(AudioGraph sender, object args)
    {
        var tap = _tap;
        var inject = _inject;
        if (tap is null || inject is null || !_routedToTap) return;
        try
        {
            using var inFrame = tap.GetFrame();
            AudioFrame outFrame;
            using (var inBuffer = inFrame.LockBuffer(AudioBufferAccessMode.Read))
            {
                uint length = inBuffer.Length;
                if (length == 0) return;
                outFrame = new AudioFrame(length);
                using var outBuffer = outFrame.LockBuffer(AudioBufferAccessMode.Write);
                outBuffer.Length = length;
                using var inRef = inBuffer.CreateReference();
                using var outRef = outBuffer.CreateReference();
                float* src = (float*)BufferBytes(inRef, out uint inCapacity);
                float* dst = (float*)BufferBytes(outRef, out uint outCapacity);
                int samples = (int)(Math.Min(length, Math.Min(inCapacity, outCapacity)) / sizeof(float));
                Process(src, dst, samples);
            }

            inject.AddFrame(outFrame);
        }
        catch (Exception ex)
        {
            // Never leave the music silent: give up on processing and go straight to the speakers.
            Diagnostics.Write($"audio effects failed: {ex}");
            _dspFailed = true;
            _ui.TryEnqueue(UpdateRouting);
        }
    }

    private unsafe void Process(float* src, float* dst, int samples)
    {
        if (_channels != 2)
        {
            Buffer.MemoryCopy(src, dst, samples * sizeof(float), samples * sizeof(float));
            if (_normalize) Level(dst, samples, Math.Max(1, _channels));
            return;
        }

        float widen = _widen;
        float sideGain = 1 + 1.6f * widen;
        float makeup = 1 / (1 + 0.45f * widen); // keep the loudness about the same
        float feed = _crossfeed * 0.5f;          // up to about -6 dB into the other ear
        float norm = 1 / (1 + feed);
        float alpha = 1 - MathF.Exp(-2 * MathF.PI * 700f / _sampleRate);
        int delay = Math.Clamp((int)MathF.Round(0.0003f * _sampleRate), 1, _delayL.Length);
        int pos = _delayPos % delay;

        for (int i = 0; i + 1 < samples; i += 2)
        {
            float l = src[i], r = src[i + 1];

            if (widen > 0)
            {
                float mid = (l + r) * 0.5f;
                float side = (l - r) * 0.5f * sideGain;
                l = (mid + side) * makeup;
                r = (mid - side) * makeup;
            }

            if (feed > 0)
            {
                _lowL += alpha * (l - _lowL);
                _lowR += alpha * (r - _lowR);
                float fromL = _delayL[pos], fromR = _delayR[pos];
                _delayL[pos] = _lowL;
                _delayR[pos] = _lowR;
                if (++pos >= delay) pos = 0;
                (l, r) = ((l + feed * fromR) * norm, (r + feed * fromL) * norm);
            }

            dst[i] = l;
            dst[i + 1] = r;
        }

        _delayPos = pos;
        if (_normalize) Level(dst, samples, 2);
        else
        {
            for (int i = 0; i < samples; i++) dst[i] = Math.Clamp(dst[i], -1f, 1f);
        }
    }

    /// <summary>
    /// Brings quiet songs up and loud ones down toward one listening level: the level is measured
    /// over a few seconds, the gain follows slowly (faster going down), at most ±9 dB, and peaks are
    /// rounded off softly instead of clipping. Silence never pumps the gain up.
    /// </summary>
    private unsafe void Level(float* buf, int samples, int channels)
    {
        const float target = 0.01f;                 // mean square of about -20 dBFS RMS
        const float silence = 0.00001f;             // about -50 dBFS
        float measure = 1f / (3f * _sampleRate);    // ~3 s window
        float down = 1f / (0.8f * _sampleRate);
        float up = 1f / (5f * _sampleRate);
        float energy = _energy, gain = _levelGain;

        for (int i = 0; i + channels <= samples; i += channels)
        {
            float sum = 0;
            for (int c = 0; c < channels; c++) sum += buf[i + c] * buf[i + c];
            energy += measure * (sum / channels - energy);

            if (energy > silence)
            {
                float want = Math.Clamp(MathF.Sqrt(target / energy), 0.35f, 2.8f);
                gain += (want < gain ? down : up) * (want - gain);
            }

            for (int c = 0; c < channels; c++) buf[i + c] = SoftLimit(buf[i + c] * gain);
        }

        _energy = energy;
        _levelGain = gain;
    }

    // Linear up to 0.8, then bends smoothly toward 1.0.
    private static float SoftLimit(float x)
    {
        float a = MathF.Abs(x);
        if (a <= 0.8f) return x;
        float over = (a - 0.8f) / 0.2f;
        float y = 0.8f + 0.2f * (over / (1 + over));
        return x < 0 ? -y : y;
    }

    private static readonly Guid IID_IMemoryBufferByteAccess = new("5b0d3235-4dba-4d44-865e-8f1d0e4fd04d");

    /// <summary>The raw bytes behind a buffer reference (IMemoryBufferByteAccess::GetBuffer).</summary>
    private static unsafe byte* BufferBytes(IMemoryBufferReference reference, out uint capacity)
    {
        nint unknown = WinRT.MarshalInspectable<object>.FromManaged(reference);
        if (unknown == 0) throw new InvalidOperationException("no buffer");
        try
        {
            Guid iid = IID_IMemoryBufferByteAccess;
            nint access;
            int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)(*(void***)unknown)[0])(unknown, &iid, &access);
            if (hr < 0) throw new InvalidOperationException($"IMemoryBufferByteAccess 0x{hr:X8}");
            try
            {
                byte* data;
                uint size;
                hr = ((delegate* unmanaged[Stdcall]<nint, byte**, uint*, int>)(*(void***)access)[3])(access, &data, &size);
                if (hr < 0) throw new InvalidOperationException($"GetBuffer 0x{hr:X8}");
                capacity = size;
                return data;
            }
            finally
            {
                System.Runtime.InteropServices.Marshal.Release(access);
            }
        }
        finally
        {
            System.Runtime.InteropServices.Marshal.Release(unknown);
        }
    }
}
