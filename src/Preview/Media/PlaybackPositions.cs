using System.Globalization;

namespace Preview.Media;

/// <summary>Where each video was left off (the last 300 videos), so it can carry on from there.</summary>
internal static class PlaybackPositions
{
    private const int MaxEntries = 300;
    private static readonly object s_lock = new();

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Preview", "video-positions.txt");

    public static TimeSpan Get(string video)
    {
        lock (s_lock)
        {
            foreach (var (path, seconds) in Read())
            {
                if (string.Equals(path, video, StringComparison.OrdinalIgnoreCase)) return TimeSpan.FromSeconds(seconds);
            }
        }

        return TimeSpan.Zero;
    }

    /// <summary>Remembers the position; near the start or the end it forgets the video instead.</summary>
    public static void Set(string video, TimeSpan position, TimeSpan duration)
    {
        bool keep = position > TimeSpan.FromSeconds(30) && duration - position > TimeSpan.FromSeconds(30);
        lock (s_lock)
        {
            try
            {
                var list = Read().Where(e => !string.Equals(e.Path, video, StringComparison.OrdinalIgnoreCase)).ToList();
                if (keep) list.Insert(0, (video, position.TotalSeconds));
                if (list.Count > MaxEntries) list.RemoveRange(MaxEntries, list.Count - MaxEntries);
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.WriteAllLines(FilePath, list.Select(e => $"{e.Seconds.ToString("0.0", CultureInfo.InvariantCulture)}\t{e.Path}"));
            }
            catch (Exception ex)
            {
                Diagnostics.Write($"video position save: {ex.Message}");
            }
        }
    }

    private static List<(string Path, double Seconds)> Read()
    {
        var list = new List<(string, double)>();
        try
        {
            if (!File.Exists(FilePath)) return list;
            foreach (string line in File.ReadLines(FilePath))
            {
                int tab = line.IndexOf('\t');
                if (tab <= 0) continue;
                if (double.TryParse(line.AsSpan(0, tab), NumberStyles.Float, CultureInfo.InvariantCulture, out double s)) list.Add((line[(tab + 1)..], s));
            }
        }
        catch
        {
        }

        return list;
    }
}
