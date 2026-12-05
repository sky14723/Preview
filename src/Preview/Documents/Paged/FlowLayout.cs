using Microsoft.Graphics.Canvas;
using Preview.Documents.Slides;
using Windows.Foundation;
using Windows.UI;

namespace Preview.Documents.Paged;

/// <summary>A word-processor document as a stream of blocks, before it is cut into pages.</summary>
public sealed class FlowDocument
{
    /// <summary>Page size and margins in points.</summary>
    public double PageWidth { get; set; } = 595.3;

    public double PageHeight { get; set; } = 841.9;

    public double MarginLeft { get; set; } = 72;

    public double MarginRight { get; set; } = 72;

    public double MarginTop { get; set; } = 72;

    public double MarginBottom { get; set; } = 72;

    public List<FlowBlock> Blocks { get; } = [];
}

public abstract class FlowBlock;

public sealed class FlowParagraph(TextParagraph paragraph) : FlowBlock
{
    public TextParagraph Paragraph { get; } = paragraph;

    public bool PageBreakBefore { get; init; }
}

public sealed class FlowPageBreak : FlowBlock;

public sealed class FlowImage : FlowBlock
{
    public required string MediaPath { get; init; }

    /// <summary>Size in points.</summary>
    public double Width { get; init; }

    public double Height { get; init; }

    public TextAlign Align { get; init; }
}

public sealed class FlowTable : FlowBlock
{
    /// <summary>Column widths in points.</summary>
    public List<double> Columns { get; } = [];

    public List<FlowRow> Rows { get; } = [];
}

public sealed class FlowRow
{
    public double MinHeight { get; init; }

    public List<FlowCell> Cells { get; } = [];
}

public sealed class FlowCell
{
    public int GridSpan { get; init; } = 1;

    public int RowSpan { get; set; } = 1;

    public bool Merged { get; init; }

    public Color? Fill { get; init; }

    public TextAnchor Anchor { get; init; }

    public List<TextParagraph> Paragraphs { get; } = [];
}

/// <summary>Measures blocks with DirectWrite and cuts them into pages of drawable elements.</summary>
public static class Paginator
{
    private const double CellInsetX = 5.4, CellInsetY = 2;

    public static List<Slide> Paginate(FlowDocument doc, ICanvasResourceCreator rc)
    {
        var pages = new List<Slide>();
        var current = new List<SlideElement>();
        double left = doc.MarginLeft, top = doc.MarginTop;
        double width = Math.Max(50, doc.PageWidth - doc.MarginLeft - doc.MarginRight);
        double bottom = Math.Max(top + 50, doc.PageHeight - doc.MarginBottom);
        double y = top;

        void NewPage()
        {
            pages.Add(new Slide(new Fill { Color = Color.FromArgb(255, 255, 255, 255) }, current));
            current = [];
            y = top;
        }

        bool AtTop() => current.Count == 0;

        foreach (var block in doc.Blocks)
        {
            switch (block)
            {
                case FlowPageBreak:
                    NewPage();
                    break;

                case FlowParagraph fp:
                {
                    if (fp.PageBreakBefore && !AtTop()) NewPage();
                    var p = fp.Paragraph;
                    while (p is not null)
                    {
                        if (!AtTop()) y += p.SpaceBefore;
                        double textWidth = Math.Max(10, width - p.MarginLeft);
                        using var layout = SlideRenderer.CreateLayout(rc, p, textWidth, wrap: true);
                        double h = SlideRenderer.ParagraphHeight(layout, p);
                        if (y + h <= bottom || (AtTop() && layout is null))
                        {
                            Place(p, h);
                            y += h + p.SpaceAfter;
                            p = null;
                            continue;
                        }

                        // Doesn't fit: keep the lines that do, carry the rest to the next page.
                        int chars = 0;
                        double used = 0;
                        if (layout is not null)
                        {
                            foreach (var line in layout.LineMetrics)
                            {
                                if (y + used + line.Height > bottom) break;
                                used += line.Height;
                                chars += line.CharacterCount;
                            }
                        }

                        if (chars == 0)
                        {
                            if (AtTop())
                            {
                                // Taller than a page and not splittable: place anyway.
                                Place(p, h);
                                NewPage();
                                p = null;
                            }
                            else
                            {
                                NewPage();
                            }

                            continue;
                        }

                        var (first, rest) = Split(p, chars);
                        Place(first, used);
                        NewPage();
                        p = rest;
                    }

                    break;
                }

                case FlowImage img:
                {
                    double scale = Math.Min(1, Math.Min(width / Math.Max(1, img.Width), (bottom - top) / Math.Max(1, img.Height)));
                    double w = img.Width * scale, h = img.Height * scale;
                    if (y + h > bottom && !AtTop()) NewPage();
                    double x = img.Align switch
                    {
                        TextAlign.Center => left + (width - w) / 2,
                        TextAlign.Right => left + width - w,
                        _ => left,
                    };
                    current.Add(new PictureElement { Bounds = new Rect(x, y, w, h), MediaPath = img.MediaPath });
                    y += h + 4;
                    break;
                }

                case FlowTable table:
                    PlaceTable(table);
                    break;
            }
        }

        if (current.Count > 0 || pages.Count == 0) NewPage();
        return pages;

        void Place(TextParagraph p, double height)
        {
            var body = new TextBody { InsetLeft = 0, InsetRight = 0, InsetTop = 0, InsetBottom = 0, Anchor = TextAnchor.Top };
            body.Paragraphs.Add(p);
            current.Add(new ShapeElement { Bounds = new Rect(left, y, width, height), Text = body });
        }

        void PlaceTable(FlowTable t)
        {
            if (t.Columns.Count == 0 || t.Rows.Count == 0) return;
            double total = t.Columns.Sum();
            double scale = total > width ? width / total : 1;
            var cols = t.Columns.Select(c => c * scale).ToList();

            // Row heights grow to fit their text.
            var heights = new List<double>();
            foreach (var row in t.Rows)
            {
                double h = row.MinHeight;
                int c = 0;
                foreach (var cell in row.Cells)
                {
                    int span = Math.Max(1, cell.GridSpan);
                    if (!cell.Merged && cell.RowSpan <= 1 && c < cols.Count)
                    {
                        double cw = cols.Skip(c).Take(span).Sum();
                        h = Math.Max(h, SlideRenderer.MeasureText(rc, CellBody(cell), cw) + CellInsetY * 2);
                    }

                    c += span;
                }

                heights.Add(Math.Max(h, 12));
            }

            int r = 0;
            while (r < t.Rows.Count)
            {
                if (y + heights[r] > bottom && !AtTop()) NewPage();
                var element = new TableElement { Bounds = new Rect(left, y, cols.Sum(), 0), Columns = cols, BorderColor = Color.FromArgb(255, 90, 90, 90) };
                double used = 0;
                while (r < t.Rows.Count && (element.Rows.Count == 0 || y + used + heights[r] <= bottom))
                {
                    var row = new TableRow { Height = heights[r] };
                    foreach (var cell in t.Rows[r].Cells)
                    {
                        var tc = new TableCell
                        {
                            GridSpan = Math.Max(1, cell.GridSpan),
                            RowSpan = Math.Max(1, cell.RowSpan),
                            Merged = cell.Merged,
                            Fill = cell.Fill is { } f ? new Fill { Color = f } : null,
                            Text = CellBody(cell),
                        };
                        row.Cells.Add(tc);
                    }

                    element.Rows.Add(row);
                    used += heights[r];
                    r++;
                }

                current.Add(element);
                y += used + 6;
                if (r < t.Rows.Count) NewPage();
            }
        }
    }

    private static TextBody CellBody(FlowCell cell)
    {
        var body = new TextBody
        {
            InsetLeft = CellInsetX,
            InsetRight = CellInsetX,
            InsetTop = CellInsetY,
            InsetBottom = CellInsetY,
            Anchor = cell.Anchor,
        };
        body.Paragraphs.AddRange(cell.Paragraphs);
        return body;
    }

    /// <summary>Cuts a paragraph after <paramref name="chars"/> characters of its text.</summary>
    private static (TextParagraph First, TextParagraph Rest) Split(TextParagraph p, int chars)
    {
        var first = p.CloneEmpty();
        var rest = p.CloneEmpty();
        rest.Bullet = null;
        rest.Indent = 0;
        rest.SpaceBefore = 0;
        first.SpaceAfter = 0;
        int seen = 0;
        foreach (var run in p.Runs)
        {
            if (run.Text.Length == 0) continue;
            if (seen + run.Text.Length <= chars) first.Runs.Add(run);
            else if (seen >= chars) rest.Runs.Add(run);
            else
            {
                int cut = chars - seen;
                first.Runs.Add(run.WithText(run.Text[..cut]));
                rest.Runs.Add(run.WithText(run.Text[cut..]));
            }

            seen += run.Text.Length;
        }

        return (first, rest);
    }
}

/// <summary>A paginated word-processor document, shown by the page view like slides.</summary>
public sealed class PagedDocument(FlowDocument flow, List<Slide> pages, Func<string, byte[]?> media, IDisposable? owner) : IPagedSource
{
    public double Width => flow.PageWidth;

    public double Height => flow.PageHeight;

    public int SlideCount => pages.Count;

    public Slide GetSlide(int index) => pages[index];

    public byte[]? GetMedia(string partPath)
    {
        lock (pages) return media(partPath);
    }

    public void Dispose() => owner?.Dispose();
}
