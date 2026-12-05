using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage;
using Windows.Storage.FileProperties;

namespace Preview.Music;

/// <summary>What the player shows about a song: tags, audio format and lyrics.</summary>
public sealed record MusicInfo(
    string Title,
    string Artist,
    string Album,
    TimeSpan Duration,
    string Format,
    IReadOnlyList<KeyValuePair<string, string>> Details,
    string? Lyrics);

/// <summary>Reads tags through the Windows property system (ID3, FLAC/Vorbis, MP4, WMA…).</summary>
public static partial class MusicTags
{
    private static readonly string[] CoverNames = ["cover", "folder", "front", "album"];
    private static readonly string[] CoverExtensions = [".jpg", ".jpeg", ".png", ".webp", ".bmp"];

    public static async Task<MusicInfo> ReadAsync(string path)
    {
        string fallbackTitle = Path.GetFileNameWithoutExtension(path);
        var details = new List<KeyValuePair<string, string>>();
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
                    "System.Audio.EncodingBitrate", "System.Music.Lyrics", "System.Comment",
                ]);
            }
            catch
            {
            }

            void Add(string label, string? value)
            {
                if (!string.IsNullOrWhiteSpace(value)) details.Add(new(label, value.Trim()));
            }

            string artist = !string.IsNullOrWhiteSpace(music.Artist) ? music.Artist : music.AlbumArtist ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(music.AlbumArtist) && music.AlbumArtist != music.Artist) Add("앨범 아티스트", music.AlbumArtist);
            if (music.Genre is { Count: > 0 } genres) Add("장르", string.Join(", ", genres));
            // The shell sometimes hands back junk for a broken year tag; only show real years.
            if (music.Year is >= 1000 and <= 2999) Add("연도", music.Year.ToString(CultureInfo.InvariantCulture));
            if (music.TrackNumber > 0) Add("트랙", music.TrackNumber.ToString(CultureInfo.InvariantCulture));
            if (music.Composers is { Count: > 0 } composers) Add("작곡", string.Join(", ", composers));
            if (music.Writers is { Count: > 0 } writers) Add("작사", string.Join(", ", writers));
            if (music.Conductors is { Count: > 0 } conductors) Add("지휘", string.Join(", ", conductors));
            Add("레이블", music.Publisher);
            if (Get(extra, "System.Comment") is string comment) Add("설명", comment);

            string? lyrics = Get(extra, "System.Music.Lyrics") as string;
            return new MusicInfo(
                string.IsNullOrWhiteSpace(music.Title) ? fallbackTitle : music.Title.Trim(),
                artist.Trim(),
                (music.Album ?? string.Empty).Trim(),
                music.Duration,
                FormatAudio(path, music.Bitrate, extra),
                details,
                string.IsNullOrWhiteSpace(lyrics) ? null : lyrics);
        }
        catch (Exception ex)
        {
            Diagnostics.Write($"music tags {path}: {ex.Message}");
            return new MusicInfo(fallbackTitle, string.Empty, string.Empty, TimeSpan.Zero, Ext(path), details, null);
        }
    }

    /// <summary>Embedded cover art (via the shell's thumbnail handler), else cover.jpg/folder.jpg next to the song.</summary>
    public static async Task<ImageSource?> LoadArtAsync(string path, uint size)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            using var thumb = await file.GetThumbnailAsync(ThumbnailMode.MusicView, size, ThumbnailOptions.ResizeThumbnail);
            if (thumb is not null && thumb.Type == ThumbnailType.Image)
            {
                var bitmap = new BitmapImage();
                await bitmap.SetSourceAsync(thumb);
                return bitmap;
            }
        }
        catch
        {
        }

        if (FindCoverFile(path) is { } cover)
            return new BitmapImage { DecodePixelWidth = (int)size, UriSource = new Uri(cover) };
        return null;
    }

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
        catch
        {
        }

        return null;
    }

    private static string Ext(string path) => Path.GetExtension(path).TrimStart('.').ToUpperInvariant();

    private static string FormatAudio(string path, uint bitrate, IDictionary<string, object>? extra)
    {
        var parts = new List<string> { Ext(path) };
        if (Get(extra, "System.Audio.SampleRate") is uint rate and > 0)
            parts.Add(rate % 1000 == 0 ? $"{rate / 1000}kHz" : $"{rate / 1000.0:0.0}kHz");
        if (Get(extra, "System.Audio.SampleSize") is uint bits and > 0) parts.Add($"{bits}bit");
        if (Get(extra, "System.Audio.ChannelCount") is uint ch and > 0)
            parts.Add(ch switch { 1 => "모노", 2 => "스테레오", _ => $"{ch}채널" });
        if (bitrate == 0 && Get(extra, "System.Audio.EncodingBitrate") is uint eb) bitrate = eb;
        if (bitrate > 0) parts.Add($"{bitrate / 1000:N0}kbps");
        return string.Join(" · ", parts);
    }

    private static object? Get(IDictionary<string, object>? map, string key) =>
        map is not null && map.TryGetValue(key, out var v) ? v : null;

    // ---- Lyrics ----------------------------------------------------------------------

    /// <summary>Lyrics for a song: a .lrc file next to it (synced), else the embedded lyrics tag.</summary>
    public static Lyrics? FindLyrics(string path, string? embedded)
    {
        try
        {
            string lrc = Path.ChangeExtension(path, ".lrc");
            if (File.Exists(lrc)) return Lyrics.Parse(ReadText(lrc));
        }
        catch
        {
        }

        return string.IsNullOrWhiteSpace(embedded) ? null : Lyrics.Parse(embedded);
    }

    /// <summary>UTF-8 with a fallback to the Korean code page (old .lrc files are often CP949).</summary>
    private static string ReadText(string path)
    {
        byte[] bytes = File.ReadAllBytes(path);
        try
        {
            return new System.Text.UTF8Encoding(false, true).GetString(bytes).TrimStart('﻿');
        }
        catch (System.Text.DecoderFallbackException)
        {
            try
            {
                System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
                return System.Text.Encoding.GetEncoding(949).GetString(bytes);
            }
            catch
            {
                return System.Text.Encoding.UTF8.GetString(bytes);
            }
        }
    }
}

/// <summary>Plain or time-synced (LRC "[mm:ss.xx]") lyrics.</summary>
public sealed partial class Lyrics
{
    public required IReadOnlyList<LyricLine> Lines { get; init; }

    public bool IsSynced { get; init; }

    [GeneratedRegex(@"\[(\d{1,3}):(\d{1,2})(?:[.:](\d{1,3}))?\]")]
    private static partial Regex TimeTag();

    public static Lyrics Parse(string text)
    {
        var timed = new List<LyricLine>();
        var plain = new List<LyricLine>();
        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            var matches = TimeTag().Matches(raw);
            if (matches.Count == 0)
            {
                // Skip LRC header tags like [ar:…] [ti:…].
                if (raw.StartsWith('[') && raw.TrimEnd().EndsWith(']') && raw.Contains(':')) continue;
                plain.Add(new LyricLine(TimeSpan.Zero, raw.Trim()));
                continue;
            }

            string lyric = TimeTag().Replace(raw, string.Empty).Trim();
            foreach (Match m in matches)
            {
                int min = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                int sec = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                string frac = m.Groups[3].Success ? m.Groups[3].Value : "0";
                int ms = int.Parse(frac.PadRight(3, '0')[..3], CultureInfo.InvariantCulture);
                timed.Add(new LyricLine(new TimeSpan(0, 0, min, sec, ms), lyric));
            }
        }

        if (timed.Count > 0)
        {
            timed.Sort((a, b) => a.Time.CompareTo(b.Time));
            return new Lyrics { Lines = timed, IsSynced = true };
        }

        while (plain.Count > 0 && plain[^1].Text.Length == 0) plain.RemoveAt(plain.Count - 1);
        return new Lyrics { Lines = plain, IsSynced = false };
    }

    /// <summary>Index of the line being sung at <paramref name="position"/>, or -1 before the first.</summary>
    public int IndexAt(TimeSpan position)
    {
        int lo = 0, hi = Lines.Count - 1, found = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (Lines[mid].Time <= position)
            {
                found = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return found;
    }
}

public sealed record LyricLine(TimeSpan Time, string Text);
