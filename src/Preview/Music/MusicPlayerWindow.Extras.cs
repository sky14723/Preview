using System.Collections.Specialized;
using System.Globalization;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Win32;
using Microsoft.Windows.Storage.Pickers;

namespace Preview.Music;

/// <summary>
/// Resume (list, last song and position kept between runs), .m3u lists, songs running into each
/// other (gapless / crossfade), loudness leveling and the sleep timer.
/// </summary>
public sealed partial class MusicPlayerWindow
{
    private static readonly string StateFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Preview", "Music");

    private static string LastListPath => Path.Combine(StateFolder, "last.m3u8");

    private string? _resumePath;
    private TimeSpan _resumePosition;
    private MusicTrack? _preparedTrack;
    private int _plannedShuffle = -1;
    private double _crossfade;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _saveListTimer;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _sleepTimer;
    private DateTime? _sleepAt;
    private bool _stopAfterSong;

    private void InitExtras()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(SettingsKey);
            _player.Normalize = key?.GetValue("Normalize") is int n && n != 0;
            if (key?.GetValue("Crossfade") is int c and >= 0 and <= 12) _crossfade = c;
            _player.CrossfadeSeconds = _crossfade;
            if (key?.GetValue("LastTrack") is string last && last.Length > 0)
            {
                _resumePath = last;
                if (key.GetValue("LastPosition") is int seconds && seconds > 0) _resumePosition = TimeSpan.FromSeconds(seconds);
            }
        }
        catch
        {
        }

        // Last run's list comes back; opening a song from it carries on from there.
        foreach (string path in ReadPlaylist(LastListPath))
        {
            if (File.Exists(path) && IndexOf(path) < 0) _tracks.Add(new MusicTrack(path));
        }

        if (_tracks.Count > 0) _ = LoadListTagsAsync();

        _tracks.CollectionChanged += Tracks_CollectionChanged;
        _player.Advanced += OnAdvanced;
        _player.PlayingChanged += _ => UpdateTaskbarButtons();
    }

    private void StopExtras()
    {
        _saveListTimer?.Stop();
        _sleepTimer?.Stop();
        RemoveTaskbarButtons();
    }

    private void SaveExtras(RegistryKey key)
    {
        key.SetValue("Normalize", _player.Normalize ? 1 : 0, RegistryValueKind.DWord);
        key.SetValue("Crossfade", (int)_crossfade, RegistryValueKind.DWord);
        if (_currentTrack is { } track)
        {
            key.SetValue("LastTrack", track.FilePath, RegistryValueKind.String);
            key.SetValue("LastPosition", (int)_player.Position.TotalSeconds, RegistryValueKind.DWord);
        }
    }

    private void Tracks_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // Moved, added or removed songs: what comes next may be different now.
        _history.Clear();
        if (_currentTrack is not null && _tracks.IndexOf(_currentTrack) is int i and >= 0) _history.Add(i);
        ForgetPreparedNext();
        SavePlaylistSoon();
    }

    // ---- Resume ------------------------------------------------------------------------------

    /// <summary>The first time last run's song is played again, it starts where it was left.</summary>
    private TimeSpan TakeResumePosition(MusicTrack track)
    {
        if (_resumePath is null) return TimeSpan.Zero;
        bool same = string.Equals(_resumePath, track.FilePath, StringComparison.OrdinalIgnoreCase);
        var position = _resumePosition;
        _resumePath = null;
        return same && position > TimeSpan.FromSeconds(3) ? position : TimeSpan.Zero;
    }

    // ---- Play list files ----------------------------------------------------------------------

    private void SavePlaylistSoon()
    {
        if (_saveListTimer is null)
        {
            _saveListTimer = DispatcherQueue.CreateTimer();
            _saveListTimer.Interval = TimeSpan.FromSeconds(2);
            _saveListTimer.IsRepeating = false;
            _saveListTimer.Tick += (_, _) => SavePlaylistNow();
        }

        _saveListTimer.Stop();
        _saveListTimer.Start();
    }

    private void SavePlaylistNow()
    {
        _saveListTimer?.Stop();
        try
        {
            Directory.CreateDirectory(StateFolder);
            WritePlaylist(LastListPath, _tracks.ToList());
            SaveSettings();
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"music save list: {ex.Message}");
        }
    }

    private static void WritePlaylist(string path, List<MusicTrack> tracks)
    {
        var text = new StringBuilder("#EXTM3U\r\n");
        foreach (var t in tracks)
        {
            int seconds = t.Info?.Duration is { } d && d > TimeSpan.Zero ? (int)d.TotalSeconds : -1;
            string name = string.IsNullOrEmpty(t.Info?.Artist) ? t.Title : $"{t.Info!.Artist} - {t.Title}";
            text.Append(CultureInfo.InvariantCulture, $"#EXTINF:{seconds},{name.Replace('\r', ' ').Replace('\n', ' ')}\r\n");
            text.Append(t.FilePath).Append("\r\n");
        }

        string temp = path + ".tmp";
        File.WriteAllText(temp, text.ToString(), new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>Song paths in an .m3u/.m3u8 list; relative ones are relative to the list's folder.</summary>
    private static List<string> ReadPlaylist(string path)
    {
        var songs = new List<string>();
        try
        {
            if (!File.Exists(path)) return songs;
            string dir = Path.GetDirectoryName(path) ?? string.Empty;
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var encoding = path.EndsWith(".m3u", StringComparison.OrdinalIgnoreCase) && !HasUtf8Bom(path)
                ? Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.ANSICodePage)
                : Encoding.UTF8;
            foreach (string raw in File.ReadLines(path, encoding))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                if (line.StartsWith("file:///", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(line, UriKind.Absolute, out var uri)) line = uri.LocalPath;
                if (line.Contains("://", StringComparison.Ordinal)) continue; // web streams aren't supported
                string full = Path.IsPathRooted(line) ? line : Path.GetFullPath(Path.Combine(dir, line));
                if (IsAudio(full)) songs.Add(full);
                if (songs.Count >= 10000) break;
            }
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"music read list {path}: {ex.Message}");
        }

        return songs;
    }

    private static bool HasUtf8Bom(string path)
    {
        try
        {
            using var f = File.OpenRead(path);
            Span<byte> b = stackalloc byte[3];
            return f.Read(b) == 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF;
        }
        catch
        {
            return false;
        }
    }

    internal async void LoadPlaylistFromPicker()
    {
        try
        {
            var picker = new FileOpenPicker(AppWindow.Id) { SuggestedStartLocation = PickerLocationId.MusicLibrary };
            picker.FileTypeFilter.Add(".m3u8");
            picker.FileTypeFilter.Add(".m3u");
            var file = await picker.PickSingleFileAsync();
            if (file is null) return;
            var songs = ReadPlaylist(file.Path).Where(File.Exists).ToList();
            if (songs.Count == 0) return;
            _tracks.Clear();
            _history.Clear();
            _currentTrack = null;
            foreach (var song in songs.Distinct(StringComparer.OrdinalIgnoreCase)) _tracks.Add(new MusicTrack(song));
            _ = LoadListTagsAsync();
            PlayIndex(0);
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"music open list: {ex.Message}");
        }
    }

    internal async void SavePlaylistToPicker()
    {
        if (_tracks.Count == 0) return;
        try
        {
            var picker = new FileSavePicker(AppWindow.Id)
            {
                SuggestedStartLocation = PickerLocationId.MusicLibrary,
                SuggestedFileName = "재생 목록",
            };
            picker.FileTypeChoices.Add("재생 목록 (UTF-8)", [".m3u8"]);
            var file = await picker.PickSaveFileAsync();
            if (file is null) return;
            WritePlaylist(file.Path, _tracks.ToList());
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"music save list as: {ex.Message}");
        }
    }

    internal void ClearList()
    {
        if (_tracks.Count == 0) return;
        RemoveTracks(_tracks.ToList());
    }

    // ---- Next song ready ahead of time (gapless / crossfade) ---------------------------------------

    /// <summary>A few seconds before the end, opens the song that will follow so there is no gap.</summary>
    private void PrepareNextIfDue()
    {
        if (!_player.IsPlaying || _preparedTrack is not null || _stopAfterSong || _currentTrack is null) return;
        var duration = _player.Duration;
        if (duration <= TimeSpan.Zero || duration - _player.Position > TimeSpan.FromSeconds(_crossfade + 8)) return;
        if (NeedsFfmpeg(_currentTrack.FilePath)) return; // converted songs open the usual way

        int next = PeekNextIndex();
        if (next < 0 || next >= _tracks.Count) return;
        var track = _tracks[next];
        if (NeedsFfmpeg(track.FilePath) || ReferenceEquals(track, _currentTrack)) return;
        _preparedTrack = track;
        _ = _player.PrepareNextAsync(track.FilePath);
    }

    /// <summary>What <see cref="Next"/> would pick when the song ends by itself; -1 for none.</summary>
    private int PeekNextIndex()
    {
        if (_repeat == RepeatMode.One || _tracks.Count == 0) return -1;
        int current = CurrentIndex;
        if (_shuffle && _tracks.Count > 1)
        {
            if (_plannedShuffle < 0 || _plannedShuffle >= _tracks.Count || _plannedShuffle == current)
            {
                do _plannedShuffle = _random.Next(_tracks.Count);
                while (_plannedShuffle == current);
            }

            return _plannedShuffle;
        }

        int next = current + 1;
        if (next < _tracks.Count) return next;
        return _repeat == RepeatMode.All ? 0 : -1;
    }

    private void ForgetPreparedNext()
    {
        if (_preparedTrack is null) return;
        _preparedTrack = null;
        _player.CancelNext();
    }

    /// <summary>The engine moved on to the prepared song by itself: show it as the current one.</summary>
    private void OnAdvanced(string path)
    {
        var track = _preparedTrack;
        _preparedTrack = null;
        _plannedShuffle = -1;
        int index = track is null ? -1 : _tracks.IndexOf(track);
        if (index < 0) index = IndexOf(path);
        if (index >= 0) PlayIndex(index, open: false);
    }

    // ---- Menu: crossfade, leveling, sleep timer ----------------------------------------------------

    private void AddPlaybackMenuItems(MenuFlyout menu)
    {
        var fade = new MenuFlyoutSubItem { Text = "곡 넘김", Icon = new FontIcon { Glyph = "" } };
        foreach (var (text, seconds) in new[] { ("끊김 없이 바로", 0), ("2초 겹치기", 2), ("5초 겹치기", 5), ("8초 겹치기", 8) })
        {
            var item = new RadioMenuFlyoutItem { Text = text, GroupName = "Crossfade", IsChecked = (int)_crossfade == seconds };
            item.Click += (_, _) =>
            {
                _crossfade = seconds;
                _player.CrossfadeSeconds = seconds;
                SaveSettings();
            };
            fade.Items.Add(item);
        }

        var level = new ToggleMenuFlyoutItem { Text = "음량 맞추기 (곡마다 소리 크기 고르게)", IsChecked = _player.Normalize, Icon = new FontIcon { Glyph = "" } };
        level.Click += (_, _) =>
        {
            _player.Normalize = level.IsChecked;
            SaveSettings();
        };

        string sleepText = _stopAfterSong ? "취침 타이머 (이 곡 끝나면)"
            : _sleepAt is { } at ? $"취침 타이머 ({Math.Max(1, (int)Math.Ceiling((at - DateTime.Now).TotalMinutes))}분 남음)"
            : "취침 타이머";
        var sleep = new MenuFlyoutSubItem { Text = sleepText, Icon = new FontIcon { Glyph = "" } };
        foreach (var (text, minutes) in new[] { ("끔", 0), ("15분 뒤", 15), ("30분 뒤", 30), ("45분 뒤", 45), ("1시간 뒤", 60), ("1시간 30분 뒤", 90), ("2시간 뒤", 120), ("이 곡 끝나면", -1) })
        {
            bool on = minutes == 0 ? _sleepAt is null && !_stopAfterSong : minutes == -1 && _stopAfterSong;
            var item = new RadioMenuFlyoutItem { Text = text, GroupName = "Sleep", IsChecked = on };
            item.Click += (_, _) => SetSleep(minutes);
            sleep.Items.Add(item);
        }

        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(fade);
        menu.Items.Add(level);
        menu.Items.Add(sleep);
    }

    /// <summary>Minutes from now, 0 = off, -1 = when this song ends.</summary>
    private void SetSleep(int minutes)
    {
        _sleepAt = null;
        _stopAfterSong = false;
        _player.SleepFade = 1;
        _sleepTimer?.Stop();
        if (minutes == -1)
        {
            _stopAfterSong = true;
            ForgetPreparedNext();
            return;
        }

        if (minutes <= 0) return;
        _sleepAt = DateTime.Now.AddMinutes(minutes);
        if (_sleepTimer is null)
        {
            _sleepTimer = DispatcherQueue.CreateTimer();
            _sleepTimer.Interval = TimeSpan.FromMilliseconds(250);
            _sleepTimer.Tick += (_, _) => SleepTick();
        }

        _sleepTimer.Start();
    }

    private void SleepTick()
    {
        if (_sleepAt is not { } at)
        {
            _sleepTimer?.Stop();
            return;
        }

        // The last 15 seconds fade out, then playback pauses.
        double left = (at - DateTime.Now).TotalSeconds;
        if (left > 15)
        {
            _player.SleepFade = 1;
            return;
        }

        if (left > 0)
        {
            _player.SleepFade = left / 15;
            return;
        }

        _player.Pause();
        SetSleep(0);
    }

    /// <summary>Called when a song ends by itself; true if the sleep timer stopped playback here.</summary>
    private bool StopForSleep()
    {
        if (!_stopAfterSong) return false;
        _stopAfterSong = false;
        _player.Pause();
        _player.Position = TimeSpan.Zero;
        return true;
    }
}
