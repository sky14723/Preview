using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;

namespace Preview.Music;

/// <summary>
/// MIDI (.mid .midi .rmi) through Windows' own synthesizer (Microsoft GS Wavetable Synth), driven
/// with MCI. AudioGraph can't open MIDI, so these songs skip the equalizer and effects; volume goes
/// through the app's mixer volume. Playback position, seeking and the end of the song work as usual.
/// </summary>
internal sealed partial class AudioEngine
{
    private const string MidiAlias = "previewmidi";

    private bool _midiOpen;
    private TimeSpan _midiLength;
    private DispatcherQueueTimer? _midiTimer;

    public static bool IsMidi(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".mid" or ".midi" or ".rmi" or ".kar";

    private TimeSpan MidiLength => _midiLength;

    private TimeSpan MidiPosition =>
        _midiOpen && long.TryParse(Mci($"status {MidiAlias} position"), NumberStyles.Integer, CultureInfo.InvariantCulture, out long ms)
            ? TimeSpan.FromMilliseconds(ms)
            : TimeSpan.Zero;

    private void OpenMidi(string path, bool autoPlay, TimeSpan start)
    {
        // Leaves AudioGraph idle while the synthesizer plays.
        try
        {
            _graph?.Stop();
        }
        catch
        {
        }

        if (!MciOk($"open \"{path}\" type sequencer alias {MidiAlias}", out string error))
        {
            Failed?.Invoke($"MIDI 파일을 열 수 없어요. {error}");
            return;
        }

        _midiOpen = true;
        Mci($"set {MidiAlias} time format milliseconds");
        _midiLength = long.TryParse(Mci($"status {MidiAlias} length"), NumberStyles.Integer, CultureInfo.InvariantCulture, out long ms)
            ? TimeSpan.FromMilliseconds(ms)
            : TimeSpan.Zero;
        ApplyGain();
        if (start > TimeSpan.Zero && start < _midiLength) Mci($"seek {MidiAlias} to {(long)start.TotalMilliseconds}");

        if (_midiTimer is null)
        {
            _midiTimer = _ui.CreateTimer();
            _midiTimer.Interval = TimeSpan.FromMilliseconds(250);
            _midiTimer.Tick += (_, _) => CheckMidiEnded();
        }

        _midiTimer.Start();
        Opened?.Invoke();
        if (autoPlay) MidiPlay();
    }

    private void MidiPlay()
    {
        if (!_midiOpen) return;
        long position = (long)MidiPosition.TotalMilliseconds;
        if (_midiLength > TimeSpan.Zero && position >= (long)_midiLength.TotalMilliseconds - 50) position = 0;
        if (!MciOk($"play {MidiAlias} from {position}", out string error))
        {
            Diagnostics.Write($"midi play: {error}");
            return;
        }

        SetPlaying(true);
    }

    private void MidiPause()
    {
        if (!_midiOpen) return;
        long position = (long)MidiPosition.TotalMilliseconds;
        Mci($"stop {MidiAlias}");
        Mci($"seek {MidiAlias} to {position}");
    }

    private void MidiSeek(TimeSpan value)
    {
        long ms = (long)Math.Clamp(value.TotalMilliseconds, 0, Math.Max(0, _midiLength.TotalMilliseconds - 1));
        if (_playing) Mci($"play {MidiAlias} from {ms}");
        else Mci($"seek {MidiAlias} to {ms}");
    }

    private void CheckMidiEnded()
    {
        if (!_midiOpen)
        {
            _midiTimer?.Stop();
            return;
        }

        if (!_playing) return;
        string mode = Mci($"status {MidiAlias} mode");
        if (mode == "playing" || mode == "seeking") return;
        if (MidiPosition < _midiLength - TimeSpan.FromMilliseconds(300)) return;

        SetPlaying(false);
        Ended?.Invoke();
    }

    private void CloseMidi()
    {
        if (!_midiOpen) return;
        _midiOpen = false;
        _midiTimer?.Stop();
        Mci($"stop {MidiAlias}");
        Mci($"close {MidiAlias}");
        _midiLength = TimeSpan.Zero;
        SetMidiVolume(1); // give the app's mixer volume back to AudioGraph songs
    }

    private static void SetMidiVolume(double level)
    {
        try
        {
            uint v = (uint)Math.Round(Math.Clamp(level, 0, 1) * 0xFFFF);
            waveOutSetVolume(0, v | (v << 16));
        }
        catch
        {
        }
    }

    private static string Mci(string command) => MciOk(command, out string result) ? result : string.Empty;

    private static unsafe bool MciOk(string command, out string result)
    {
        char* buffer = stackalloc char[512];
        buffer[0] = '\0';
        uint error = mciSendStringW(command, buffer, 512, 0);
        if (error == 0)
        {
            result = new string(buffer).Trim();
            return true;
        }

        char* message = stackalloc char[256];
        message[0] = '\0';
        mciGetErrorStringW(error, message, 256);
        result = new string(message);
        return false;
    }

    [LibraryImport("winmm.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial uint mciSendStringW(string command, char* returnString, uint returnLength, nint callback);

    [LibraryImport("winmm.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool mciGetErrorStringW(uint error, char* buffer, uint length);

    [LibraryImport("winmm.dll")]
    private static partial uint waveOutSetVolume(nint device, uint volume);
}
