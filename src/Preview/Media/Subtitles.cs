using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Preview.Text;

namespace Preview.Media;

/// <summary>
/// Subtitle files next to a video (.srt, .smi, .vtt, .ass, .ssa). Windows reads SRT/VTT/SSA itself
/// but wants UTF-8, and doesn't know SAMI (.smi, common in Korea) at all, so every file is turned
/// into a UTF-8 copy first, SAMI into SRT.
/// </summary>
internal static partial class Subtitles
{
    private static readonly string[] Extensions = [".srt", ".smi", ".sami", ".vtt", ".ass", ".ssa"];

    /// <summary>Subtitle files for <paramref name="video"/>: same name (also "name.ko.srt" and the like), Korean first.</summary>
    public static List<string> FindFor(string video)
    {
        try
        {
            string? dir = Path.GetDirectoryName(video);
            if (dir is null || !Directory.Exists(dir)) return [];
            string stem = Path.GetFileNameWithoutExtension(video);
            return Directory.EnumerateFiles(dir)
                .Where(f => Extensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase))
                .Where(f =>
                {
                    string name = Path.GetFileNameWithoutExtension(f);
                    return string.Equals(name, stem, StringComparison.OrdinalIgnoreCase)
                        || name.StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase);
                })
                .OrderBy(f => Rank(Path.GetFileNameWithoutExtension(f), stem))
                .ThenBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    private static int Rank(string name, string stem)
    {
        string tag = name.Length > stem.Length ? name[(stem.Length + 1)..].ToLowerInvariant() : string.Empty;
        return tag switch
        {
            "" => 1,
            "ko" or "kor" or "korean" or "kr" or "한국어" => 0,
            _ => 2,
        };
    }

    /// <summary>A UTF-8 file Windows can read for <paramref name="subtitle"/> (SAMI becomes SRT).</summary>
    public static async Task<string> PrepareAsync(string subtitle)
    {
        var content = await TextLoader.LoadAsync(subtitle);
        string ext = Path.GetExtension(subtitle).ToLowerInvariant();
        string text = content.Text;
        if (ext is ".smi" or ".sami")
        {
            text = SamiToSrt(text);
            ext = ".srt";
        }

        string folder = Path.Combine(Path.GetTempPath(), "Preview", "subtitles");
        Directory.CreateDirectory(folder);
        string name = $"{(uint)StringComparer.OrdinalIgnoreCase.GetHashCode(subtitle):x8}{ext}";
        string output = Path.Combine(folder, name);
        await File.WriteAllTextAsync(output, text, new UTF8Encoding(true));
        return output;
    }

    /// <summary>SAMI (&lt;SYNC Start=ms&gt;&lt;P Class=KRCC&gt;text) to SRT; Korean class first when there are several.</summary>
    public static string SamiToSrt(string sami)
    {
        var syncs = SyncRegex().Matches(sami);
        var cues = new List<(int Start, string Class, string Text)>();
        foreach (Match m in syncs)
        {
            if (!int.TryParse(m.Groups[1].Value, out int start)) continue;
            string body = m.Groups[2].Value;
            var p = ParagraphRegex().Match(body);
            string cls = p.Success ? p.Groups[1].Value.ToUpperInvariant() : string.Empty;
            string inner = p.Success ? body[(p.Index + p.Length)..] : body;
            inner = BreakRegex().Replace(inner, "\n");
            inner = TagRegex().Replace(inner, string.Empty);
            inner = WebUtility.HtmlDecode(inner).Replace(' ', ' ');
            string line = string.Join('\n', inner.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0));
            cues.Add((start, cls, line));
        }

        var classes = cues.Select(c => c.Class).Distinct().ToList();
        string chosen = classes.FirstOrDefault(c => c.StartsWith("KR") || c.StartsWith("KO")) ?? classes.FirstOrDefault() ?? string.Empty;
        var mine = cues.Where(c => c.Class == chosen || c.Class.Length == 0).OrderBy(c => c.Start).ToList();

        var srt = new StringBuilder();
        int n = 1;
        for (int i = 0; i < mine.Count; i++)
        {
            if (mine[i].Text.Length == 0) continue; // an "end" marker
            int start = mine[i].Start;
            int end = i + 1 < mine.Count ? mine[i + 1].Start : start + 4000;
            if (end <= start) end = start + 2000;
            srt.Append(n++).Append('\n')
               .Append(Time(start)).Append(" --> ").Append(Time(end)).Append('\n')
               .Append(mine[i].Text).Append("\n\n");
        }

        return srt.ToString();
    }

    private static string Time(int ms)
    {
        var t = TimeSpan.FromMilliseconds(ms);
        return $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00},{t.Milliseconds:000}";
    }

    [GeneratedRegex(@"<SYNC\s+Start\s*=\s*[""']?(\d+)[""']?[^>]*>(.*?)(?=<SYNC|</BODY|\z)", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex SyncRegex();

    [GeneratedRegex(@"<P[^>]*?Class\s*=\s*[""']?([\w-]+)[""']?[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex ParagraphRegex();

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex BreakRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex TagRegex();
}
