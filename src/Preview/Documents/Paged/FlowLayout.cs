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

    /// <summary>Header and footer text, drawn on every page. Runs may contain <see cref="FlowTokens"/>.</summary>
    public List<TextParagraph> Header { get; } = [];

    public List<TextParagraph> Footer { get; } = [];

    /// <summary>Distance from the paper's top edge to the header, and from the bottom edge to the footer.</summary>
    public double HeaderTop { get; set; } = 42.5;

    public double FooterBottom { get; set; } = 42.5;

    public PageNumberPosition PageNumber { get; set; }

    /// <summary>"{0}" is the page number, e.g. "- {0} -".</summary>
    public string PageNumberFormat { get; set; } = "- {0} -";

    public double PageNumberSize { get; set; } = 10;
}

public enum PageNumberPosition { None, TopLeft, TopCenter, TopRight, BottomLeft, BottomCenter, BottomRight }

/// <summary>Placeholders in header/footer text, replaced per page.</summary>
public static class FlowTokens
{
    public const string Page = "\uE000";
    public const string TotalPages = "\uE001";
}

public abstract class FlowBlock;

public sealed class FlowParagraph(TextParagraph paragraph) : FlowBlock
{
    public TextParagraph Paragraph { get; } = paragraph;

    public bool PageBreakBefore { get; init; }

    /// <summary>Footnotes referenced in this paragraph; they go to the bottom of the page it lands on.</summary>
    public List<TextParagraph>? Footnotes { get; set; }
}

/// <summary>From here on the text runs in <see cref="Count"/> columns.</summary>
public sealed class FlowColumns : FlowBlock
{
    public int Count { get; init; } = 1;

    public double Gap { get; init; } = 22.7;
}

public sealed class FlowColumnBreak : FlowBlock;

public enum FlowAnchor { Paper, Page, Paragraph }

/// <summary>
/// A picture or text box. Inline boxes take up room in the text like a picture; floating ones sit
/// at a fixed spot (in front of or behind the text) and don't push the text.
/// </summary>
public sealed class FlowBox : FlowBlock
{
    public string? MediaPath { get; init; }

    public TextBody? Text { get; init; }

    public Color? Fill { get; init; }

    public Color? Line { get; init; }

    public double LineWidth { get; init; }

    /// <summary>Size in points.</summary>
    public double Width { get; init; }

    public double Height { get; init; }

    public bool Floating { get; init; }

    public bool Behind { get; init; }

    public FlowAnchor VerticalAnchor { get; init; } = FlowAnchor.Paragraph;

    public FlowAnchor HorizontalAnchor { get; init; } = FlowAnchor.Paragraph;

    /// <summary>Offsets in points from the anchor.</summary>
    public double X { get; init; }

    public double Y { get; init; }

    public TextAlign Align { get; init; }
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
    public double MinHeight { get; set; }

    public List<FlowCell> Cells { get; } = [];
}

public sealed class FlowCell
{
    public int GridSpan { get; init; } = 1;

    public int RowSpan { get; set; } = 1;

    public bool Merged { get; init; }

    public Color? Fill { get; init; }

    public TextAnchor Anchor { get; init; }

    public CellBorders? Borders { get; init; }

    public List<TextParagraph> Paragraphs { get; } = [];
}

/// <summary>Measures blocks with DirectWrite and cuts them into pages of drawable elements.</summary>
public static class Paginator
{
    private const double CellInsetX = 5.4, CellInsetY = 2;

    private const double NoteGap = 10;

    public static List<Slide> Paginate(FlowDocument doc, ICanvasResourceCreator rc)
    {
        var pages = new List<List<SlideElement>>();
        var current = new List<SlideElement>();
        double top = doc.MarginTop;
        double fullLeft = doc.MarginLeft;
        double fullWidth = Math.Max(50, doc.PageWidth - doc.MarginLeft - doc.MarginRight);
        double pageBottom = Math.Max(top + 50, doc.PageHeight - doc.MarginBottom);
        double y = top;

        // Columns: the text fills column 0 top to bottom, then column 1, … then the next page.
        int colCount = 1, col = 0;
        double colGap = 0, colTop = top, colMaxY = top;
        double left = fullLeft, width = fullWidth;
        bool placed = false;

        // Footnotes waiting for the bottom of this page.
        var notes = new List<(TextParagraph P, double H)>();
        double notesHeight = 0;

        double Bottom() => pageBottom - notesHeight;

        void SetColumn(int index)
        {
            col = index;
            width = colCount <= 1 ? fullWidth : Math.Max(30, (fullWidth - (colGap * (colCount - 1))) / colCount);
            left = fullLeft + (index * (width + colGap));
        }

        void FinishPage()
        {
            if (notes.Count > 0)
            {
                double ny = pageBottom - notesHeight + NoteGap;
                current.Add(new ShapeElement
                {
                    Bounds = new Rect(fullLeft, ny - (NoteGap / 2), fullWidth / 3, 0.6),
                    Fill = new Fill { Color = Color.FromArgb(255, 0, 0, 0) },
                });
                foreach (var (p, h) in notes)
                {
                    current.Add(TextElement([p], fullLeft, ny, fullWidth, h));
                    ny += h;
                }
            }

            pages.Add(current);
            current = [];
            notes.Clear();
            notesHeight = 0;
        }

        void NewPage()
        {
            FinishPage();
            y = top;
            colTop = top;
            colMaxY = top;
            placed = false;
            SetColumn(0);
        }

        void Advance()
        {
            colMaxY = Math.Max(colMaxY, y);
            if (col < colCount - 1)
            {
                SetColumn(col + 1);
                y = colTop;
                placed = false;
            }
            else
            {
                NewPage();
            }
        }

        bool AtTop() => !placed && colTop <= top + 0.5;

        double NotesHeight(List<TextParagraph>? list)
        {
            if (list is null || list.Count == 0) return 0;
            double h = notes.Count == 0 ? NoteGap : 0;
            foreach (var n in list) h += MeasureParagraph(rc, n, fullWidth);
            return h;
        }

        void AddNotes(List<TextParagraph>? list)
        {
            if (list is null || list.Count == 0) return;
            if (notes.Count == 0) notesHeight += NoteGap;
            foreach (var n in list)
            {
                double h = MeasureParagraph(rc, n, fullWidth);
                notes.Add((n, h));
                notesHeight += h;
            }
        }

        foreach (var block in doc.Blocks)
        {
            switch (block)
            {
                case FlowPageBreak:
                    NewPage();
                    break;

                case FlowColumnBreak:
                    Advance();
                    break;

                case FlowColumns columns:
                {
                    int count = Math.Clamp(columns.Count, 1, 8);
                    if (count == colCount && Math.Abs(columns.Gap - colGap) < 0.1) break;
                    colMaxY = Math.Max(colMaxY, y);
                    colTop = placed || col > 0 ? colMaxY + 4 : y;
                    colCount = count;
                    colGap = Math.Max(0, columns.Gap);
                    SetColumn(0);
                    y = colTop;
                    placed = false;
                    break;
                }

                case FlowParagraph fp:
                {
                    if (fp.PageBreakBefore && !(AtTop() && current.Count == 0)) NewPage();
                    var p = fp.Paragraph;
                    var pendingNotes = fp.Footnotes;
                    while (p is not null)
                    {
                        if (placed) y += p.SpaceBefore;
                        double extra = NotesHeight(pendingNotes);
                        double textWidth = Math.Max(10, width - p.MarginLeft);
                        using var layout = SlideRenderer.CreateLayout(rc, p, textWidth, wrap: true);
                        double h = SlideRenderer.ParagraphHeight(layout, p);
                        if (y + h <= Bottom() - extra || (AtTop() && layout is null))
                        {
                            Place(p, h);
                            AddNotes(pendingNotes);
                            y += h + p.SpaceAfter;
                            p = null;
                            continue;
                        }

                        // Doesn't fit: keep the lines that do, carry the rest to the next column or page.
                        int chars = 0;
                        double used = 0;
                        if (layout is not null)
                        {
                            foreach (var line in layout.LineMetrics)
                            {
                                if (y + used + line.Height > Bottom() - extra) break;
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
                                AddNotes(pendingNotes);
                                Advance();
                                p = null;
                            }
                            else
                            {
                                Advance();
                            }

                            continue;
                        }

                        var (first, rest) = Split(p, chars);
                        Place(first, used);
                        AddNotes(pendingNotes);
                        pendingNotes = null;
                        Advance();
                        p = rest;
                    }

                    break;
                }

                case FlowImage img:
                {
                    double scale = Math.Min(1, Math.Min(width / Math.Max(1, img.Width), (pageBottom - top) / Math.Max(1, img.Height)));
                    double w = img.Width * scale, h = img.Height * scale;
                    if (y + h > Bottom() && !AtTop()) Advance();
                    double x = img.Align switch
                    {
                        TextAlign.Center => left + ((width - w) / 2),
                        TextAlign.Right => left + width - w,
                        _ => left,
                    };
                    current.Add(new PictureElement { Bounds = new Rect(x, y, w, h), MediaPath = img.MediaPath });
                    y += h + 4;
                    placed = true;
                    break;
                }

                case FlowBox box when box.Floating:
                {
                    double x = box.HorizontalAnchor switch
                    {
                        FlowAnchor.Paper => 0,
                        FlowAnchor.Page => fullLeft,
                        _ => left,
                    };
                    double refWidth = box.HorizontalAnchor switch
                    {
                        FlowAnchor.Paper => doc.PageWidth,
                        FlowAnchor.Page => fullWidth,
                        _ => width,
                    };
                    x += box.Align switch
                    {
                        TextAlign.Center => ((refWidth - box.Width) / 2) + box.X,
                        TextAlign.Right => refWidth - box.Width - box.X,
                        _ => box.X,
                    };
                    double by = box.VerticalAnchor switch
                    {
                        FlowAnchor.Paper => box.Y,
                        FlowAnchor.Page => top + box.Y,
                        _ => y + box.Y,
                    };
                    var element = BoxElement(box, new Rect(x, by, box.Width, box.Height));
                    if (box.Behind) current.InsertRange(0, element);
                    else current.AddRange(element);
                    break;
                }

                case FlowBox box:
                {
                    double w = Math.Min(width, Math.Max(4, box.Width));
                    double h = Math.Max(4, box.Height);
                    if (box.Text is { } text) h = Math.Max(h, SlideRenderer.MeasureText(rc, text, w) + text.InsetTop + text.InsetBottom);
                    if (box.MediaPath is not null && box.Width > width) h = box.Height * (width / box.Width);
                    h = Math.Min(h, pageBottom - top);
                    if (y + h > Bottom() && !AtTop()) Advance();
                    double x = box.Align switch
                    {
                        TextAlign.Center => left + ((width - w) / 2),
                        TextAlign.Right => left + width - w,
                        _ => left + Math.Clamp(box.X, 0, Math.Max(0, width - w)),
                    };
                    current.AddRange(BoxElement(box, new Rect(x, y, w, h)));
                    y += h + 4;
                    placed = true;
                    break;
                }

                case FlowTable table:
                    PlaceTable(table);
                    break;
            }
        }

        if (current.Count > 0 || notes.Count > 0 || pages.Count == 0) FinishPage();
        return Decorate(doc, pages, rc);

        void Place(TextParagraph p, double height)
        {
            current.Add(TextElement([p], left, y, width, height));
            placed = true;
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
                        h = Math.Max(h, SlideRenderer.MeasureText(rc, CellBody(cell), cw) + (CellInsetY * 2));
                    }

                    c += cell.Merged ? 1 : span;
                }

                heights.Add(Math.Max(h, 12));
            }

            int r = 0;
            while (r < t.Rows.Count)
            {
                if (y + heights[r] > Bottom() && !AtTop()) Advance();
                var element = new TableElement { Bounds = new Rect(left, y, cols.Sum(), 0), Columns = cols, BorderColor = Color.FromArgb(255, 90, 90, 90) };
                double used = 0;
                while (r < t.Rows.Count && (element.Rows.Count == 0 || y + used + heights[r] <= Bottom()))
                {
                    var row = new TableRow { Height = heights[r] };
                    foreach (var cell in t.Rows[r].Cells)
                    {
                        row.Cells.Add(new TableCell
                        {
                            GridSpan = Math.Max(1, cell.GridSpan),
                            RowSpan = Math.Max(1, cell.RowSpan),
                            Merged = cell.Merged,
                            Fill = cell.Fill is { } f ? new Fill { Color = f } : null,
                            Text = CellBody(cell),
                            Borders = cell.Borders,
                        });

                        // The table drawer walks one cell per grid column: fill the spanned ones.
                        if (!cell.Merged)
                        {
                            for (int k = 1; k < cell.GridSpan; k++) row.Cells.Add(new TableCell { Merged = true });
                        }
                    }

                    element.Rows.Add(row);
                    used += heights[r];
                    r++;
                }

                current.Add(element);
                y += used + 6;
                placed = true;
                if (r < t.Rows.Count) Advance();
            }
        }
    }

    private static double MeasureParagraph(ICanvasResourceCreator rc, TextParagraph p, double width)
    {
        using var layout = SlideRenderer.CreateLayout(rc, p, Math.Max(10, width - p.MarginLeft), wrap: true);
        return p.SpaceBefore + SlideRenderer.ParagraphHeight(layout, p) + p.SpaceAfter;
    }

    private static ShapeElement TextElement(IEnumerable<TextParagraph> paragraphs, double x, double y, double width, double height)
    {
        var body = new TextBody { InsetLeft = 0, InsetRight = 0, InsetTop = 0, InsetBottom = 0, Anchor = TextAnchor.Top };
        body.Paragraphs.AddRange(paragraphs);
        return new ShapeElement { Bounds = new Rect(x, y, width, height), Text = body };
    }

    private static List<SlideElement> BoxElement(FlowBox box, Rect bounds)
    {
        var list = new List<SlideElement>();
        if (box.MediaPath is { } media) list.Add(new PictureElement { Bounds = bounds, MediaPath = media });
        if (box.Text is not null || box.Fill is not null || box.Line is not null)
        {
            list.Add(new ShapeElement
            {
                Bounds = bounds,
                Fill = box.Fill is { } f ? new Fill { Color = f } : null,
                LineColor = box.Line,
                LineWidth = box.Line is null ? 0 : Math.Max(0.5, box.LineWidth),
                Text = box.Text,
            });
        }

        return list;
    }

    /// <summary>Adds the header, footer and page number to every page.</summary>
    private static List<Slide> Decorate(FlowDocument doc, List<List<SlideElement>> pages, ICanvasResourceCreator rc)
    {
        var result = new List<Slide>(pages.Count);
        double width = Math.Max(50, doc.PageWidth - doc.MarginLeft - doc.MarginRight);
        for (int i = 0; i < pages.Count; i++)
        {
            var elements = pages[i];
            string page = (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            string total = pages.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);

            if (doc.Header.Count > 0)
            {
                var paragraphs = doc.Header.Select(p => Substitute(p, page, total)).ToList();
                double h = paragraphs.Sum(p => MeasureParagraph(rc, p, width));
                elements.Add(TextElement(paragraphs, doc.MarginLeft, doc.HeaderTop, width, h));
            }

            if (doc.Footer.Count > 0)
            {
                var paragraphs = doc.Footer.Select(p => Substitute(p, page, total)).ToList();
                double h = paragraphs.Sum(p => MeasureParagraph(rc, p, width));
                elements.Add(TextElement(paragraphs, doc.MarginLeft, doc.PageHeight - doc.FooterBottom - h, width, h));
            }

            if (doc.PageNumber != PageNumberPosition.None)
            {
                var p = new TextParagraph
                {
                    Align = doc.PageNumber switch
                    {
                        PageNumberPosition.TopCenter or PageNumberPosition.BottomCenter => TextAlign.Center,
                        PageNumberPosition.TopRight or PageNumberPosition.BottomRight => TextAlign.Right,
                        _ => TextAlign.Left,
                    },
                    EmptySize = doc.PageNumberSize,
                };
                p.Runs.Add(new TextRun
                {
                    Text = string.Format(System.Globalization.CultureInfo.InvariantCulture, doc.PageNumberFormat, i + 1),
                    Size = doc.PageNumberSize,
                    Color = Color.FromArgb(255, 0, 0, 0),
                });
                double h = MeasureParagraph(rc, p, width);
                bool atTop = doc.PageNumber is PageNumberPosition.TopLeft or PageNumberPosition.TopCenter or PageNumberPosition.TopRight;
                elements.Add(TextElement([p], doc.MarginLeft, atTop ? doc.HeaderTop : doc.PageHeight - doc.FooterBottom - h, width, h));
            }

            result.Add(new Slide(new Fill { Color = Color.FromArgb(255, 255, 255, 255) }, elements));
        }

        return result;
    }

    private static TextParagraph Substitute(TextParagraph p, string page, string total)
    {
        if (!p.Runs.Any(r => r.Text.Contains(FlowTokens.Page, StringComparison.Ordinal) || r.Text.Contains(FlowTokens.TotalPages, StringComparison.Ordinal))) return p;
        var copy = p.CloneEmpty();
        foreach (var run in p.Runs)
        {
            copy.Runs.Add(run.WithText(run.Text.Replace(FlowTokens.Page, page, StringComparison.Ordinal).Replace(FlowTokens.TotalPages, total, StringComparison.Ordinal)));
        }

        return copy;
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
    private static (TextParagraph Head, TextParagraph Tail) Split(TextParagraph p, int chars)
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
