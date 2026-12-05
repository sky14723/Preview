using System.Globalization;
using System.Text.RegularExpressions;
using HtmlAgilityPack;
using Preview.Documents.Slides;
using Windows.UI;

namespace Preview.Documents.Paged;

/// <summary>
/// Turns an HTML file into a <see cref="FlowDocument"/> like a print preview: headings, paragraphs,
/// lists, tables, images, links and basic CSS (inline styles and simple tag/class/id rules).
/// Scripts never run; pages that build themselves with JavaScript are detected and flagged.
/// </summary>
public sealed partial class HtmlReader
{
    public static bool CanOpen(string path) => Path.GetExtension(path).ToLowerInvariant() is ".html" or ".htm" or ".xhtml";

    public sealed class Result
    {
        public required FlowDocument Flow { get; init; }

        /// <summary>The page has almost no text of its own and relies on scripts.</summary>
        public bool IsScriptPage { get; init; }

        public required Dictionary<string, byte[]> InlineImages { get; init; }
    }

    private const double BaseSize = 11; // ≈ 15px
    private const string BaseFont = "Segoe UI";
    private const string KoreanFont = "Malgun Gothic";
    private const string MonoFont = "Cascadia Mono, Consolas";

    private readonly string _folder;
    private readonly FlowDocument _doc = new() { PageWidth = 595.3, PageHeight = 841.9, MarginLeft = 40, MarginRight = 40, MarginTop = 40, MarginBottom = 40 };
    private readonly Dictionary<string, byte[]> _inline = new(StringComparer.Ordinal);
    private readonly List<(Selector Sel, Dictionary<string, string> Decls)> _rules = [];
    private TextParagraph? _para;
    private readonly Stack<int> _listCounters = new();

    private HtmlReader(string folder) => _folder = folder;

    public static Result Read(string path, string html)
    {
        var doc = new HtmlDocument { OptionFixNestedTags = true };
        doc.LoadHtml(html);
        var reader = new HtmlReader(Path.GetDirectoryName(path) ?? ".");

        foreach (var style in doc.DocumentNode.Descendants("style")) reader.ParseCss(style.InnerText);

        var body = doc.DocumentNode.Descendants("body").FirstOrDefault() ?? doc.DocumentNode;
        reader.Walk(body, new Style());
        reader.Flush();

        int scripts = doc.DocumentNode.Descendants("script").Count();
        int textLength = VisibleText(body).Length;
        return new Result
        {
            Flow = reader._doc,
            IsScriptPage = scripts > 0 && textLength < 200,
            InlineImages = reader._inline,
        };
    }

    private static string VisibleText(HtmlNode node)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var t in node.DescendantsAndSelf().OfType<HtmlTextNode>())
        {
            if (t.ParentNode?.Name is "script" or "style" or "noscript" or "template") continue;
            sb.Append(t.Text.Trim());
        }

        return sb.ToString();
    }

    // ---- Styles -------------------------------------------------------------------

    private sealed record Style
    {
        public double Size { get; init; } = BaseSize;
        public bool Bold { get; init; }
        public bool Italic { get; init; }
        public bool Underline { get; init; }
        public bool Strike { get; init; }
        public Color Color { get; init; } = Color.FromArgb(255, 32, 32, 32);
        public string Font { get; init; } = BaseFont;
        public bool Pre { get; init; }
        public TextAlign Align { get; init; }
        public double Indent { get; init; }
        public double Baseline { get; init; }
        public Color? Background { get; init; }
    }

    private sealed record Selector(string? Tag, string? Class, string? Id);

    private void ParseCss(string css)
    {
        css = CommentRegex().Replace(css, string.Empty);
        foreach (Match m in RuleRegex().Matches(css))
        {
            var decls = ParseDeclarations(m.Groups[2].Value);
            if (decls.Count == 0) continue;
            foreach (var raw in m.Groups[1].Value.Split(','))
            {
                string sel = raw.Trim();
                if (sel.Length == 0 || sel.Contains(' ') || sel.Contains('>') || sel.Contains(':') || sel.Contains('[')) continue; // simple selectors only
                string? tag = null, cls = null, id = null;
                var parts = Regex.Split(sel, @"(?=[.#])");
                foreach (var p in parts.Where(p => p.Length > 0))
                {
                    if (p[0] == '.') cls = p[1..];
                    else if (p[0] == '#') id = p[1..];
                    else tag = p.ToLowerInvariant();
                }

                _rules.Add((new Selector(tag, cls, id), decls));
            }
        }
    }

    private static Dictionary<string, string> ParseDeclarations(string text)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in text.Split(';'))
        {
            int colon = part.IndexOf(':');
            if (colon <= 0) continue;
            d[part[..colon].Trim()] = part[(colon + 1)..].Replace("!important", string.Empty).Trim();
        }

        return d;
    }

    private Style Apply(HtmlNode node, Style parent, out bool hidden)
    {
        hidden = false;
        var s = parent with { Background = null };
        string tag = node.Name;
        s = tag switch
        {
            "b" or "strong" or "th" => s with { Bold = true },
            "i" or "em" or "cite" or "var" or "dfn" => s with { Italic = true },
            "u" or "ins" => s with { Underline = true },
            "s" or "strike" or "del" => s with { Strike = true },
            "a" when node.GetAttributeValue("href", null) is not null => s with { Underline = true, Color = Color.FromArgb(255, 0, 102, 204) },
            "code" or "kbd" or "samp" or "tt" => s with { Font = MonoFont, Size = s.Size * 0.92 },
            "pre" => s with { Font = MonoFont, Pre = true, Size = s.Size * 0.92 },
            "small" => s with { Size = s.Size * 0.85 },
            "big" => s with { Size = s.Size * 1.2 },
            "sup" => s with { Baseline = 0.3 },
            "sub" => s with { Baseline = -0.2 },
            "mark" => s with { Background = Color.FromArgb(255, 255, 240, 120) },
            "h1" => s with { Size = BaseSize * 2, Bold = true },
            "h2" => s with { Size = BaseSize * 1.5, Bold = true },
            "h3" => s with { Size = BaseSize * 1.17, Bold = true },
            "h4" => s with { Bold = true },
            "h5" => s with { Size = BaseSize * 0.83, Bold = true },
            "h6" => s with { Size = BaseSize * 0.67, Bold = true },
            "blockquote" => s with { Indent = s.Indent + 24, Color = Color.FromArgb(255, 90, 90, 90) },
            "center" => s with { Align = TextAlign.Center },
            "font" => FontTag(node, s),
            _ => s,
        };

        if (node.GetAttributeValue("align", null) is { } align) s = s with { Align = ParseAlign(align, s.Align) };

        // CSS: tag rules, then class rules, then id rules, then the inline style attribute.
        string[] classes = node.GetAttributeValue("class", string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string? id = node.GetAttributeValue("id", null);
        foreach (var (sel, decls) in _rules.Where(r => r.Sel.Class is null && r.Sel.Id is null && r.Sel.Tag == tag)) s = ApplyDecls(decls, s, ref hidden);
        foreach (var (sel, decls) in _rules.Where(r => r.Sel.Class is not null && classes.Contains(r.Sel.Class) && (r.Sel.Tag is null || r.Sel.Tag == tag))) s = ApplyDecls(decls, s, ref hidden);
        foreach (var (sel, decls) in _rules.Where(r => r.Sel.Id is not null && r.Sel.Id == id)) s = ApplyDecls(decls, s, ref hidden);
        if (node.GetAttributeValue("style", null) is { } inline) s = ApplyDecls(ParseDeclarations(inline), s, ref hidden);
        if (node.Attributes.Contains("hidden")) hidden = true;
        return s;
    }

    private static Style FontTag(HtmlNode node, Style s)
    {
        if (ParseColor(node.GetAttributeValue("color", null)) is { } c) s = s with { Color = c };
        if (node.GetAttributeValue("face", null) is { } face) s = s with { Font = face.Split(',')[0].Trim(' ', '"', '\'') };
        if (int.TryParse(node.GetAttributeValue("size", null), out var size))
        {
            s = s with { Size = size switch { 1 => 7.5, 2 => 10, 3 => 12, 4 => 13.5, 5 => 18, 6 => 24, _ => 36 } * BaseSize / 12 };
        }

        return s;
    }

    private static Style ApplyDecls(Dictionary<string, string> d, Style s, ref bool hidden)
    {
        foreach (var (key, value) in d)
        {
            string v = value.Trim().ToLowerInvariant();
            switch (key.ToLowerInvariant())
            {
                case "display" when v == "none":
                case "visibility" when v == "hidden":
                    hidden = true;
                    break;
                case "color" when ParseColor(v) is { } c:
                    s = s with { Color = c };
                    break;
                case "background-color" or "background" when ParseColor(v.Split(' ')[0]) is { } bg:
                    s = s with { Background = bg };
                    break;
                case "font-size" when ParseLength(v, s.Size) is { } size:
                    s = s with { Size = Math.Clamp(size, 4, 96) };
                    break;
                case "font-weight":
                    s = s with { Bold = v is "bold" or "bolder" || (int.TryParse(v, out var w) && w >= 600) };
                    break;
                case "font-style":
                    s = s with { Italic = v is "italic" or "oblique" };
                    break;
                case "font-family":
                    s = s with { Font = value.Split(',')[0].Trim(' ', '"', '\'') is { Length: > 0 } f && f is not ("sans-serif" or "serif" or "system-ui" or "-apple-system") ? (f == "monospace" ? MonoFont : f) : s.Font };
                    break;
                case "text-align":
                    s = s with { Align = ParseAlign(v, s.Align) };
                    break;
                case "text-decoration" or "text-decoration-line":
                    s = s with { Underline = v.Contains("underline"), Strike = v.Contains("line-through") };
                    break;
                case "margin-left" or "padding-left" when ParseLength(v, s.Size) is { } indent && indent > 0:
                    s = s with { Indent = s.Indent + Math.Min(indent, 200) };
                    break;
                case "white-space" when v.StartsWith("pre", StringComparison.Ordinal):
                    s = s with { Pre = true };
                    break;
            }
        }

        return s;
    }

    private static TextAlign ParseAlign(string v, TextAlign fallback) => v.ToLowerInvariant() switch
    {
        "center" => TextAlign.Center,
        "right" or "end" => TextAlign.Right,
        "justify" => TextAlign.Justify,
        "left" or "start" => TextAlign.Left,
        _ => fallback,
    };

    /// <summary>A CSS length in points (px are 0.75pt; em/% are relative to the current size).</summary>
    private static double? ParseLength(string v, double current)
    {
        v = v.Trim();
        var m = Regex.Match(v, @"^(-?[\d.]+)\s*(px|pt|em|rem|%|)$");
        if (!m.Success)
        {
            return v switch
            {
                "xx-small" => 7, "x-small" => 7.5, "small" => 10, "medium" => 12, "large" => 13.5, "x-large" => 18, "xx-large" => 24,
                "smaller" => current * 0.83, "larger" => current * 1.2,
                _ => null,
            };
        }

        double n = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        return m.Groups[2].Value switch
        {
            "pt" => n,
            "em" => n * current,
            "rem" => n * BaseSize,
            "%" => n / 100 * current,
            _ => n * 0.75,
        };
    }

    private static Color? ParseColor(string? v)
    {
        if (string.IsNullOrWhiteSpace(v)) return null;
        v = v.Trim().ToLowerInvariant();
        if (v.StartsWith('#'))
        {
            string hex = v[1..];
            if (hex.Length == 3) hex = string.Concat(hex.Select(c => $"{c}{c}"));
            if (hex.Length >= 6 && uint.TryParse(hex[..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var c6))
            {
                return Color.FromArgb(255, (byte)(c6 >> 16), (byte)(c6 >> 8), (byte)c6);
            }

            return null;
        }

        var rgb = Regex.Match(v, @"^rgba?\(\s*(\d+)[\s,]+(\d+)[\s,]+(\d+)");
        if (rgb.Success)
        {
            return Color.FromArgb(255, (byte)Math.Min(255, int.Parse(rgb.Groups[1].Value, CultureInfo.InvariantCulture)),
                (byte)Math.Min(255, int.Parse(rgb.Groups[2].Value, CultureInfo.InvariantCulture)),
                (byte)Math.Min(255, int.Parse(rgb.Groups[3].Value, CultureInfo.InvariantCulture)));
        }

        return v switch
        {
            "black" => Color.FromArgb(255, 0, 0, 0),
            "white" => Color.FromArgb(255, 255, 255, 255),
            "red" => Color.FromArgb(255, 255, 0, 0),
            "green" => Color.FromArgb(255, 0, 128, 0),
            "blue" => Color.FromArgb(255, 0, 0, 255),
            "gray" or "grey" => Color.FromArgb(255, 128, 128, 128),
            "silver" => Color.FromArgb(255, 192, 192, 192),
            "navy" => Color.FromArgb(255, 0, 0, 128),
            "maroon" => Color.FromArgb(255, 128, 0, 0),
            "purple" => Color.FromArgb(255, 128, 0, 128),
            "orange" => Color.FromArgb(255, 255, 165, 0),
            "yellow" => Color.FromArgb(255, 255, 255, 0),
            "teal" => Color.FromArgb(255, 0, 128, 128),
            _ => null,
        };
    }

    // ---- Walking the tree -------------------------------------------------------------

    private static readonly HashSet<string> Blocks =
    [
        "p", "div", "section", "article", "header", "footer", "main", "nav", "aside", "address", "figure", "figcaption",
        "h1", "h2", "h3", "h4", "h5", "h6", "blockquote", "pre", "ul", "ol", "li", "dl", "dt", "dd", "center",
        "form", "fieldset", "legend", "details", "summary", "hr", "table", "caption",
    ];

    private void Walk(HtmlNode node, Style style)
    {
        foreach (var child in node.ChildNodes)
        {
            switch (child)
            {
                case HtmlTextNode text:
                    AddText(HtmlEntity.DeEntitize(text.Text), style);
                    break;
                case { NodeType: HtmlNodeType.Element } el:
                    Element(el, style);
                    break;
            }
        }
    }

    private void Element(HtmlNode el, Style parent)
    {
        string tag = el.Name;
        if (tag is "script" or "style" or "head" or "template" or "svg" or "iframe" or "object" or "embed" or "canvas" or "select" or "button" or "input" or "textarea") return;
        var style = Apply(el, parent, out bool hidden);
        if (hidden) return;

        switch (tag)
        {
            case "br":
                Para(style).Runs.Add(Run("\n", style));
                return;
            case "img":
                AddImage(el, style);
                return;
            case "hr":
                Flush();
                var rule = new TextParagraph { Align = TextAlign.Center, SpaceBefore = 6, SpaceAfter = 6 };
                rule.Runs.Add(Run(new string('─', 40), style with { Color = Color.FromArgb(255, 200, 200, 200), Size = 8 }));
                _doc.Blocks.Add(new FlowParagraph(rule));
                return;
            case "table":
                Flush();
                AddTable(el, style);
                return;
            case "ul" or "ol":
                Flush();
                _listCounters.Push(tag == "ol" ? int.TryParse(el.GetAttributeValue("start", "1"), out var start) ? start - 1 : 0 : -1);
                Walk(el, style with { Indent = style.Indent + 22 });
                _listCounters.Pop();
                Flush();
                return;
            case "li":
            {
                Flush();
                var p = Para(style);
                if (_listCounters.Count > 0)
                {
                    int counter = _listCounters.Pop();
                    if (counter >= 0)
                    {
                        counter++;
                        p.Bullet = counter.ToString(CultureInfo.InvariantCulture) + ".";
                    }
                    else
                    {
                        p.Bullet = _listCounters.Count % 2 == 0 ? "•" : "◦";
                    }

                    _listCounters.Push(counter);
                    p.BulletSize = style.Size;
                    p.BulletColor = style.Color;
                    p.Indent = -16;
                }

                Walk(el, style);
                Flush();
                return;
            }
        }

        bool block = Blocks.Contains(tag);
        if (block) Flush();
        if (tag is "h1" or "h2" or "h3" or "h4" or "h5" or "h6")
        {
            var p = Para(style);
            p.SpaceBefore = style.Size * 0.7;
            p.SpaceAfter = style.Size * 0.4;
        }
        else if (tag is "p" or "blockquote" or "pre" or "dl" or "figure")
        {
            var p = Para(style);
            p.SpaceBefore = Math.Max(p.SpaceBefore, 4);
            p.SpaceAfter = 6;
        }

        Walk(el, style);
        if (block) Flush();
    }

    private TextParagraph Para(Style style)
    {
        if (_para is null)
        {
            _para = new TextParagraph
            {
                Align = style.Align,
                MarginLeft = style.Indent,
                SpaceAfter = 3,
                LineSpacing = 1.1,
                EmptySize = style.Size,
            };
        }

        return _para;
    }

    private void Flush()
    {
        if (_para is null) return;
        // Trim the whitespace that collapsing left at the start and end.
        while (_para.Runs.Count > 0 && _para.Runs[0].Text.Trim().Length == 0 && _para.Runs[0].Text != "\n") _para.Runs.RemoveAt(0);
        while (_para.Runs.Count > 0 && (_para.Runs[^1].Text.Trim().Length == 0)) _para.Runs.RemoveAt(_para.Runs.Count - 1);
        if (_para.Runs.Count > 0)
        {
            var first = _para.Runs[0];
            if (first.Text.StartsWith(' ')) _para.Runs[0] = first.WithText(first.Text.TrimStart());
            _doc.Blocks.Add(new FlowParagraph(_para));
        }

        _para = null;
    }

    private void AddText(string text, Style style)
    {
        if (!style.Pre)
        {
            text = WhitespaceRegex().Replace(text, " ");
            if (text.Length == 0 || (text == " " && (_para is null || _para.Runs.Count == 0 || _para.Runs[^1].Text.EndsWith(' ') || _para.Runs[^1].Text.EndsWith('\n')))) return;
        }
        else
        {
            text = text.Replace("\r\n", "\n").Replace('\t', ' ');
        }

        Para(style).Runs.Add(Run(text, style));
    }

    private static TextRun Run(string text, Style s) => new()
    {
        Text = text,
        Size = s.Size,
        Bold = s.Bold,
        Italic = s.Italic,
        Underline = s.Underline,
        Strike = s.Strike,
        Color = s.Color,
        FontFamily = s.Font,
        EastAsianFontFamily = KoreanFont,
        Baseline = s.Baseline,
    };

    private void AddImage(HtmlNode img, Style style)
    {
        string? src = img.GetAttributeValue("src", null);
        if (string.IsNullOrWhiteSpace(src)) return;
        string? key = null;
        byte[]? data = null;
        if (src.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            int comma = src.IndexOf(',');
            if (comma > 0 && src[..comma].Contains("base64", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    data = Convert.FromBase64String(src[(comma + 1)..]);
                    key = $"data:{_inline.Count}";
                    _inline[key] = data;
                }
                catch (FormatException)
                {
                }
            }
        }
        else if (!src.Contains("://", StringComparison.Ordinal))
        {
            try
            {
                string local = Path.GetFullPath(Path.Combine(_folder, Uri.UnescapeDataString(src.Split('?', '#')[0]).Replace('/', Path.DirectorySeparatorChar)));
                if (File.Exists(local))
                {
                    key = local;
                    data = File.ReadAllBytes(local);
                }
            }
            catch (Exception)
            {
            }
        }

        if (key is null || data is null)
        {
            // Web images aren't fetched; show the alt text instead.
            if (img.GetAttributeValue("alt", null) is { Length: > 0 } alt) Para(style).Runs.Add(Run($"[{alt}]", style with { Color = Color.FromArgb(255, 128, 128, 128) }));
            return;
        }

        var (nw, nh) = ImageSize(data);
        double w = AttrLength(img, "width") ?? nw * 0.75, h = AttrLength(img, "height") ?? nh * 0.75;
        if (AttrLength(img, "width") is { } aw && AttrLength(img, "height") is null && nw > 0) h = aw * nh / nw;
        if (AttrLength(img, "height") is { } ah && AttrLength(img, "width") is null && nh > 0) w = ah * nw / nh;
        if (w <= 0 || h <= 0) (w, h) = (200, 150);

        Flush();
        _doc.Blocks.Add(new FlowImage { MediaPath = key, Width = w, Height = h, Align = style.Align });
    }

    private static double? AttrLength(HtmlNode node, string name)
    {
        string? v = node.GetAttributeValue(name, null);
        if (v is null && node.GetAttributeValue("style", null) is { } style)
        {
            var d = ParseDeclarations(style);
            d.TryGetValue(name, out v);
        }

        if (v is null || v.EndsWith('%')) return null;
        return ParseLength(v.All(char.IsDigit) ? v + "px" : v, BaseSize);
    }

    /// <summary>Pixel size from a PNG, GIF, BMP or JPEG header (no decoding).</summary>
    private static (int W, int H) ImageSize(byte[] d)
    {
        try
        {
            if (d.Length > 24 && d[0] == 0x89 && d[1] == 'P') return ((d[16] << 24) | (d[17] << 16) | (d[18] << 8) | d[19], (d[20] << 24) | (d[21] << 16) | (d[22] << 8) | d[23]);
            if (d.Length > 10 && d[0] == 'G' && d[1] == 'I') return (d[6] | (d[7] << 8), d[8] | (d[9] << 8));
            if (d.Length > 26 && d[0] == 'B' && d[1] == 'M') return (BitConverter.ToInt32(d, 18), Math.Abs(BitConverter.ToInt32(d, 22)));
            if (d.Length > 4 && d[0] == 0xFF && d[1] == 0xD8)
            {
                int i = 2;
                while (i + 9 < d.Length)
                {
                    if (d[i] != 0xFF) { i++; continue; }
                    byte marker = d[i + 1];
                    int len = (d[i + 2] << 8) | d[i + 3];
                    if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC) return ((d[i + 7] << 8) | d[i + 8], (d[i + 5] << 8) | d[i + 6]);
                    i += 2 + len;
                }
            }
        }
        catch (IndexOutOfRangeException)
        {
        }

        return (0, 0);
    }

    private void AddTable(HtmlNode tableNode, Style style)
    {
        var rows = tableNode.Descendants("tr").Where(tr => tr.Ancestors("table").FirstOrDefault() == tableNode).ToList();
        if (rows.Count == 0) return;
        int cols = rows.Max(r => r.ChildNodes.Where(c => c.Name is "td" or "th").Sum(c => Math.Max(1, c.GetAttributeValue("colspan", 1))));
        if (cols == 0) return;

        var table = new FlowTable();
        double width = _doc.PageWidth - _doc.MarginLeft - _doc.MarginRight - style.Indent;
        for (int i = 0; i < cols; i++) table.Columns.Add(width / cols);

        var pending = new Dictionary<int, int>(); // column → rows still covered by a rowspan
        foreach (var tr in rows)
        {
            var row = new FlowRow();
            var trStyle = Apply(tr, style, out _);
            int col = 0;
            foreach (var cellNode in tr.ChildNodes.Where(c => c.Name is "td" or "th"))
            {
                while (pending.TryGetValue(col, out var left) && left > 0)
                {
                    row.Cells.Add(new FlowCell { Merged = true });
                    pending[col] = left - 1;
                    col++;
                }

                var cellStyle = Apply(cellNode, trStyle, out _);
                if (cellNode.Name == "th") cellStyle = cellStyle with { Bold = true, Align = cellNode.GetAttributeValue("align", null) is null ? TextAlign.Center : cellStyle.Align };
                int span = Math.Max(1, cellNode.GetAttributeValue("colspan", 1));
                int rowSpan = Math.Max(1, cellNode.GetAttributeValue("rowspan", 1));
                var cell = new FlowCell
                {
                    GridSpan = span,
                    RowSpan = rowSpan,
                    Fill = cellStyle.Background ?? trStyle.Background ?? (cellNode.Name == "th" ? Color.FromArgb(255, 242, 242, 242) : null),
                    Anchor = TextAnchor.Middle,
                };

                // Lay the cell's content out with a private reader so its paragraphs stay in the cell.
                var inner = new HtmlReader(_folder);
                inner._rules.AddRange(_rules);
                inner.Walk(cellNode, cellStyle with { Indent = 0 });
                inner.Flush();
                foreach (var b in inner._doc.Blocks)
                {
                    if (b is FlowParagraph fp) cell.Paragraphs.Add(fp.Paragraph);
                }

                foreach (var (k, v) in inner._inline) _inline[k] = v;
                row.Cells.Add(cell);
                if (rowSpan > 1)
                {
                    for (int c = 0; c < span; c++) pending[col + c] = rowSpan - 1;
                }

                col += span;
            }

            while (col < cols)
            {
                bool covered = pending.TryGetValue(col, out var left) && left > 0;
                if (covered) pending[col] = left - 1;
                row.Cells.Add(new FlowCell { Merged = covered });
                col++;
            }

            table.Rows.Add(row);
        }

        _doc.Blocks.Add(table);
    }

    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex CommentRegex();

    [GeneratedRegex(@"([^{}]+)\{([^{}]*)\}")]
    private static partial Regex RuleRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
}
