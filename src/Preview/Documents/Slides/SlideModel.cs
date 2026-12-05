using System.Globalization;
using System.Xml.Linq;
using Windows.Foundation;
using Windows.UI;

namespace Preview.Documents.Slides;

public sealed class Slide(Fill background, List<SlideElement> elements)
{
    public Fill Background { get; } = background;

    public IReadOnlyList<SlideElement> Elements { get; } = elements;

    /// <summary>Every picture the slide needs, so they can be decoded before drawing.</summary>
    public IEnumerable<string> MediaPaths
    {
        get
        {
            if (Background.ImagePath is { } bg) yield return bg;
            foreach (var e in Elements)
            {
                if (e is PictureElement p) yield return p.MediaPath;
                if (e is ShapeElement { Fill.ImagePath: { } fp }) yield return fp;
            }
        }
    }
}

public abstract class SlideElement
{
    /// <summary>Position and size in points.</summary>
    public Rect Bounds { get; init; }

    /// <summary>Clockwise rotation in degrees.</summary>
    public double Rotation { get; init; }

    public bool FlipH { get; init; }

    public bool FlipV { get; init; }
}

public sealed class Fill
{
    public Color Color { get; init; }

    /// <summary>Gradient stops (position 0..1, color), or null for a solid fill.</summary>
    public List<(double Pos, Color Color)>? Gradient { get; init; }

    public double GradientAngle { get; init; }

    public string? ImagePath { get; init; }
}

public sealed class ShapeElement : SlideElement
{
    public string Geometry { get; set; } = "rect";

    public Dictionary<string, double> Adjust { get; } = [];

    public List<CustomPath> Paths { get; } = [];

    public Fill? Fill { get; set; }

    public Color? LineColor { get; set; }

    public double LineWidth { get; set; }

    public bool LineDash { get; set; }

    public bool HeadArrow { get; set; }

    public bool TailArrow { get; set; }

    public TextBody? Text { get; set; }
}

public sealed class CustomPath
{
    public double Width { get; init; }

    public double Height { get; init; }

    public bool Filled { get; init; } = true;

    public bool Stroked { get; init; } = true;

    public List<PathCommand> Commands { get; } = [];
}

/// <summary>M, L, C, Q, Z, or A (arc: [radii, (startAngle, sweepAngle)] in degrees).</summary>
public sealed record PathCommand(char Kind, Point[] Points);

public sealed class PictureElement : SlideElement
{
    public required string MediaPath { get; init; }

    public double CropLeft { get; init; }

    public double CropTop { get; init; }

    public double CropRight { get; init; }

    public double CropBottom { get; init; }

    public string Geometry { get; init; } = "rect";
}

public sealed class TableElement : SlideElement
{
    /// <summary>Grid line color for every cell; null uses the slide-table defaults.</summary>
    public Color? BorderColor { get; init; }

    public List<double> Columns { get; init; } = [];

    public List<TableRow> Rows { get; } = [];
}

public sealed class TableRow
{
    public double Height { get; init; }

    public List<TableCell> Cells { get; } = [];
}

public sealed class TableCell
{
    public int GridSpan { get; init; } = 1;

    public int RowSpan { get; init; } = 1;

    /// <summary>Covered by a neighbour's span: not drawn on its own.</summary>
    public bool Merged { get; init; }

    public Fill? Fill { get; set; }

    public TextBody? Text { get; set; }

    /// <summary>Per-side lines (word-processor tables); null draws the table's usual grid.</summary>
    public CellBorders? Borders { get; set; }
}

/// <summary>One side of a cell border, in points.</summary>
public sealed record BorderLine(Color Color, double Width, bool Dash);

/// <summary>Cell sides; a null side is not drawn.</summary>
public sealed class CellBorders
{
    public BorderLine? Left { get; init; }

    public BorderLine? Top { get; init; }

    public BorderLine? Right { get; init; }

    public BorderLine? Bottom { get; init; }
}

public enum TextAnchor { Top, Middle, Bottom }

public enum TextAlign { Left, Center, Right, Justify }

public sealed class TextBody
{
    public double InsetLeft { get; set; } = 7.2;

    public double InsetRight { get; set; } = 7.2;

    public double InsetTop { get; set; } = 3.6;

    public double InsetBottom { get; set; } = 3.6;

    public TextAnchor Anchor { get; set; }

    public bool Wrap { get; set; } = true;

    public bool Vertical { get; set; }

    public List<TextParagraph> Paragraphs { get; } = [];

    public bool IsEmpty => Paragraphs.All(p => p.Runs.All(r => r.Text.Trim().Length == 0));

    public static TextBody Simple(string text, double size, Color color)
    {
        var body = new TextBody { Anchor = TextAnchor.Middle };
        var p = new TextParagraph { Align = TextAlign.Center, EmptySize = size };
        p.Runs.Add(new TextRun { Text = text, Size = size, Color = color, FontFamily = "Malgun Gothic", EastAsianFontFamily = "Malgun Gothic" });
        body.Paragraphs.Add(p);
        return body;
    }
}

public sealed class TextParagraph
{
    public TextAlign Align { get; set; }

    public double MarginLeft { get; set; }

    public double Indent { get; set; }

    public double SpaceBefore { get; set; }

    public double SpaceAfter { get; set; }

    /// <summary>Line height as a multiple of single spacing.</summary>
    public double LineSpacing { get; set; } = 1;

    public string? Bullet { get; set; }

    public Color? BulletColor { get; set; }

    public double BulletSize { get; set; }

    public string? BulletFont { get; set; }

    /// <summary>Font size of an empty paragraph's line, in points.</summary>
    public double EmptySize { get; set; } = 18;

    public List<TextRun> Runs { get; } = [];

    /// <summary>Same paragraph settings, no text.</summary>
    public TextParagraph CloneEmpty() => new()
    {
        Align = Align,
        MarginLeft = MarginLeft,
        Indent = Indent,
        SpaceBefore = SpaceBefore,
        SpaceAfter = SpaceAfter,
        LineSpacing = LineSpacing,
        Bullet = Bullet,
        BulletColor = BulletColor,
        BulletSize = BulletSize,
        BulletFont = BulletFont,
        EmptySize = EmptySize,
    };
}

public sealed class TextRun
{
    public required string Text { get; init; }

    public double Size { get; init; } = 18;

    public bool Bold { get; init; }

    public bool Italic { get; init; }

    public bool Underline { get; init; }

    public bool Strike { get; init; }

    public Color Color { get; init; }

    public string FontFamily { get; init; } = "Malgun Gothic";

    public string EastAsianFontFamily { get; init; } = "Malgun Gothic";

    /// <summary>Superscript (&gt;0) or subscript (&lt;0) shift as a share of the font size.</summary>
    public double Baseline { get; init; }

    public TextRun WithText(string text) => new()
    {
        Text = text,
        Size = Size,
        Bold = Bold,
        Italic = Italic,
        Underline = Underline,
        Strike = Strike,
        Color = Color,
        FontFamily = FontFamily,
        EastAsianFontFamily = EastAsianFontFamily,
        Baseline = Baseline,
    };
}

/// <summary>Theme colors and fonts, plus the master's color mapping (tx1 → dk1 and so on).</summary>
public sealed class Theme
{
    private static readonly XNamespace A = PptxDocument.A;
    private readonly Dictionary<string, Color> _colors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _map = new(StringComparer.Ordinal);
    private readonly string _majorLatin = "Malgun Gothic", _minorLatin = "Malgun Gothic";
    private readonly string _majorEa = "Malgun Gothic", _minorEa = "Malgun Gothic";

    public Theme(XElement? theme, XElement? clrMap)
    {
        var elements = theme?.Element(A + "themeElements");
        foreach (var c in elements?.Element(A + "clrScheme")?.Elements() ?? [])
        {
            if (ParseBaseColor(c.Elements().FirstOrDefault()) is { } color) _colors[c.Name.LocalName] = color;
        }

        var fonts = elements?.Element(A + "fontScheme");
        string? Font(string group, string script)
        {
            var g = fonts?.Element(A + group);
            string? v = g?.Element(A + script)?.Attribute("typeface")?.Value;
            if (string.IsNullOrEmpty(v) && script == "ea")
            {
                v = g?.Elements(A + "font").FirstOrDefault(f => f.Attribute("script")?.Value == "Hang")?.Attribute("typeface")?.Value;
            }

            return string.IsNullOrEmpty(v) ? null : v;
        }

        _majorLatin = Font("majorFont", "latin") ?? _majorLatin;
        _minorLatin = Font("minorFont", "latin") ?? _minorLatin;
        _majorEa = Font("majorFont", "ea") ?? "Malgun Gothic";
        _minorEa = Font("minorFont", "ea") ?? "Malgun Gothic";

        foreach (var a in clrMap?.Attributes() ?? [])
        {
            _map[a.Name.LocalName] = a.Value;
        }
    }

    public string ResolveFont(string name) => name switch
    {
        "+mj-lt" => _majorLatin,
        "+mn-lt" => _minorLatin,
        "+mj-ea" => _majorEa,
        "+mn-ea" => _minorEa,
        "+mj-cs" => _majorLatin,
        "+mn-cs" => _minorLatin,
        _ => name,
    };

    /// <summary>A scheme color by name (tx1, bg1, accent1…), following the master's mapping.</summary>
    public Color? Scheme(string name)
    {
        if (_map.TryGetValue(name, out var mapped)) name = mapped;
        name = name switch { "tx1" => "dk1", "tx2" => "dk2", "bg1" => "lt1", "bg2" => "lt2", _ => name };
        return _colors.TryGetValue(name, out var c) ? c : null;
    }

    /// <summary>Reads the color element inside <paramref name="parent"/> (solidFill, gs, fillRef…), applying its modifiers.</summary>
    public Color? ReadColor(XElement? parent)
    {
        var el = parent?.Elements().FirstOrDefault(e => e.Name.LocalName is "srgbClr" or "schemeClr" or "sysClr" or "prstClr" or "scrgbClr" or "hslClr");
        if (el is null) return null;
        Color? baseColor = el.Name.LocalName == "schemeClr" ? (el.Attribute("val")?.Value is { } v ? (v == "phClr" ? Color.FromArgb(255, 128, 128, 128) : Scheme(v)) : null) : ParseBaseColor(el);
        if (baseColor is not { } c) return null;
        return ApplyModifiers(c, el);
    }

    private static Color? ParseBaseColor(XElement? el)
    {
        if (el is null) return null;
        switch (el.Name.LocalName)
        {
            case "srgbClr":
                return ParseHex(el.Attribute("val")?.Value);
            case "sysClr":
                return ParseHex(el.Attribute("lastClr")?.Value) ?? (el.Attribute("val")?.Value == "window" ? Color.FromArgb(255, 255, 255, 255) : Color.FromArgb(255, 0, 0, 0));
            case "scrgbClr":
                return Color.FromArgb(255, Lin(el.Attribute("r")), Lin(el.Attribute("g")), Lin(el.Attribute("b")));
            case "prstClr":
                return el.Attribute("val")?.Value switch
                {
                    "white" => Color.FromArgb(255, 255, 255, 255),
                    "black" => Color.FromArgb(255, 0, 0, 0),
                    "red" => Color.FromArgb(255, 255, 0, 0),
                    "green" => Color.FromArgb(255, 0, 128, 0),
                    "blue" => Color.FromArgb(255, 0, 0, 255),
                    "yellow" => Color.FromArgb(255, 255, 255, 0),
                    "gray" or "grey" => Color.FromArgb(255, 128, 128, 128),
                    _ => Color.FromArgb(255, 0, 0, 0),
                };
            default:
                return null;
        }

        static byte Lin(XAttribute? a) => (byte)Math.Clamp(Math.Pow(PptxDocument.Num(a) / 100000.0, 1 / 2.2) * 255, 0, 255);
    }

    private static Color? ParseHex(string? hex) =>
        hex is { Length: 6 } && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v)
            ? Color.FromArgb(255, (byte)(v >> 16), (byte)(v >> 8), (byte)v)
            : null;

    private static Color ApplyModifiers(Color c, XElement el)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0, alpha = 1;
        foreach (var m in el.Elements())
        {
            double val = PptxDocument.Num(m.Attribute("val")) / 100000.0;
            switch (m.Name.LocalName)
            {
                case "alpha":
                    alpha = val;
                    break;
                case "lumMod":
                case "lumOff":
                {
                    var (h, s, l) = ToHsl(r, g, b);
                    l = m.Name.LocalName == "lumMod" ? l * val : l + val;
                    (r, g, b) = FromHsl(h, s, Math.Clamp(l, 0, 1));
                    break;
                }

                case "satMod":
                {
                    var (h, s, l) = ToHsl(r, g, b);
                    (r, g, b) = FromHsl(h, Math.Clamp(s * val, 0, 1), l);
                    break;
                }

                case "tint":
                    r = 1 - (1 - r) * val;
                    g = 1 - (1 - g) * val;
                    b = 1 - (1 - b) * val;
                    break;
                case "shade":
                    r *= val;
                    g *= val;
                    b *= val;
                    break;
            }
        }

        return Color.FromArgb((byte)Math.Round(Math.Clamp(alpha, 0, 1) * 255), To255(r), To255(g), To255(b));

        static byte To255(double v) => (byte)Math.Round(Math.Clamp(v, 0, 1) * 255);
    }

    private static (double H, double S, double L) ToHsl(double r, double g, double b)
    {
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
        double l = (max + min) / 2, h = 0, s = 0;
        if (max - min > 1e-9)
        {
            double d = max - min;
            s = l > 0.5 ? d / (2 - max - min) : d / (max + min);
            if (max == r) h = (g - b) / d + (g < b ? 6 : 0);
            else if (max == g) h = (b - r) / d + 2;
            else h = (r - g) / d + 4;
            h /= 6;
        }

        return (h, s, l);
    }

    private static (double R, double G, double B) FromHsl(double h, double s, double l)
    {
        if (s < 1e-9) return (l, l, l);
        double q = l < 0.5 ? l * (1 + s) : l + s - l * s, p = 2 * l - q;
        return (Hue(p, q, h + 1 / 3.0), Hue(p, q, h), Hue(p, q, h - 1 / 3.0));

        static double Hue(double p, double q, double t)
        {
            if (t < 0) t += 1;
            if (t > 1) t -= 1;
            if (t < 1 / 6.0) return p + (q - p) * 6 * t;
            if (t < 1 / 2.0) return q;
            if (t < 2 / 3.0) return p + (q - p) * (2 / 3.0 - t) * 6;
            return p;
        }
    }
}
