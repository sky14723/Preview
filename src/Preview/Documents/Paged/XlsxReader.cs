using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;
using Preview.Documents.Slides;
using Windows.UI;

namespace Preview.Documents.Paged;

/// <summary>
/// Reads an Excel workbook (.xlsx) into a <see cref="FlowDocument"/>: every visible sheet becomes a
/// table with its column widths, row heights, merged cells, fonts, fills, borders, alignment and
/// number formats (numbers, percentages, dates). Very large sheets are cut to the first part.
/// </summary>
public static class XlsxReader
{
    private static readonly XNamespace S = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/package/2006/relationships";

    private const int MaxRows = 1000;
    private const int MaxColumns = 60;
    private const double Margin = 36;

    public static bool CanOpen(string path) => Path.GetExtension(path).ToLowerInvariant() is ".xlsx" or ".xlsm";

    public static (FlowDocument Flow, ZipArchive Zip) Read(string path)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        try
        {
            return (new Reader(zip).Build(), zip);
        }
        catch
        {
            zip.Dispose();
            throw;
        }
    }

    private sealed record Font(double Size, bool Bold, bool Italic, bool Underline, Color Color, string Name);

    private sealed record Style(int NumFmt, Font Font, Color? Fill, CellBorders? Border, TextAlign? Align, TextAnchor Anchor);

    private static readonly Color Black = Color.FromArgb(255, 0, 0, 0);
    private static readonly BorderLine Grid = new(Color.FromArgb(255, 218, 218, 218), 0.5, false);

    private sealed class Reader(ZipArchive zip)
    {
        private readonly List<string> _shared = [];
        private readonly Dictionary<int, string> _numFmts = [];
        private readonly List<Style> _styles = [];
        private bool _date1904;

        private XElement? Load(string part)
        {
            var entry = zip.GetEntry(part);
            if (entry is null) return null;
            try
            {
                using var s = entry.Open();
                return XDocument.Load(s).Root;
            }
            catch (System.Xml.XmlException)
            {
                return null;
            }
        }

        public FlowDocument Build()
        {
            var workbook = Load("xl/workbook.xml") ?? throw new InvalidDataException("workbook.xml이 없어요.");
            _date1904 = workbook.Element(S + "workbookPr")?.Attribute("date1904")?.Value is "1" or "true";
            var rels = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var r in Load("xl/_rels/workbook.xml.rels")?.Elements(Rel + "Relationship") ?? [])
            {
                if (r.Attribute("Id")?.Value is { } id && r.Attribute("Target")?.Value is { } t) rels[id] = t.StartsWith('/') ? t.TrimStart('/') : "xl/" + t;
            }

            ReadSharedStrings();
            ReadStyles();

            var sheets = new List<(string Name, FlowTable Table, bool Cut)>();
            foreach (var sheet in workbook.Element(S + "sheets")?.Elements(S + "sheet") ?? [])
            {
                if (sheet.Attribute("state")?.Value is "hidden" or "veryHidden") continue;
                if (sheet.Attribute(R + "id")?.Value is not { } rid || !rels.TryGetValue(rid, out var part) || Load(part) is not { } root) continue;
                var (table, cut) = ReadSheet(root);
                sheets.Add((sheet.Attribute("name")?.Value ?? "시트", table, cut));
            }

            // Pages wide enough for the widest sheet (landscape), so cells stay readable.
            double widest = sheets.Select(s => s.Table.Columns.Sum()).DefaultIfEmpty(600).Max();
            var doc = new FlowDocument
            {
                PageWidth = Math.Clamp(widest + (Margin * 2), 842, 2400),
                MarginLeft = Margin,
                MarginRight = Margin,
                MarginTop = Margin,
                MarginBottom = Margin,
            };
            doc.PageHeight = Math.Max(595, doc.PageWidth * 0.707);

            foreach (var (name, table, cut) in sheets)
            {
                if (doc.Blocks.Count > 0) doc.Blocks.Add(new FlowPageBreak());
                var title = new TextParagraph { SpaceAfter = 6, EmptySize = 12 };
                title.Runs.Add(new TextRun { Text = name, Size = 12, Bold = true, Color = Color.FromArgb(255, 33, 115, 70) });
                if (cut) title.Runs.Add(new TextRun { Text = $"   (앞부분 {MaxRows}행·{MaxColumns}열까지만 보여요)", Size = 9, Color = Color.FromArgb(255, 120, 120, 120) });
                doc.Blocks.Add(new FlowParagraph(title));
                if (table.Rows.Count > 0) doc.Blocks.Add(table);
            }

            if (sheets.Count == 0) doc.Blocks.Add(new FlowParagraph(new TextParagraph()));
            return doc;
        }

        private void ReadSharedStrings()
        {
            foreach (var si in Load("xl/sharedStrings.xml")?.Elements(S + "si") ?? [])
            {
                // Plain <t>, or rich text runs <r><t>…</t></r>; phonetic hints (<rPh>) are left out.
                _shared.Add(string.Concat(si.Elements().Where(e => e.Name == S + "t" || e.Name == S + "r").SelectMany(e => e.Name == S + "t" ? new[] { e } : e.Elements(S + "t")).Select(t => t.Value)));
            }
        }

        private static Color? Rgb(XElement? color)
        {
            string? v = color?.Attribute("rgb")?.Value;
            if (v is null || v.Length < 6 || !uint.TryParse(v[^6..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var c)) return null;
            return Color.FromArgb(255, (byte)(c >> 16), (byte)(c >> 8), (byte)c);
        }

        private void ReadStyles()
        {
            var root = Load("xl/styles.xml");
            foreach (var f in root?.Element(S + "numFmts")?.Elements(S + "numFmt") ?? [])
            {
                if (int.TryParse(f.Attribute("numFmtId")?.Value, out int id)) _numFmts[id] = f.Attribute("formatCode")?.Value ?? string.Empty;
            }

            var fonts = (root?.Element(S + "fonts")?.Elements(S + "font") ?? []).Select(f => new Font(
                double.TryParse(f.Element(S + "sz")?.Attribute("val")?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var sz) ? sz : 11,
                f.Element(S + "b") is { } b && b.Attribute("val")?.Value is not ("0" or "false"),
                f.Element(S + "i") is { } i && i.Attribute("val")?.Value is not ("0" or "false"),
                f.Element(S + "u") is { } u && u.Attribute("val")?.Value != "none",
                Rgb(f.Element(S + "color")) ?? Black,
                f.Element(S + "name")?.Attribute("val")?.Value ?? "맑은 고딕")).ToList();

            var fills = (root?.Element(S + "fills")?.Elements(S + "fill") ?? []).Select(f =>
            {
                var pattern = f.Element(S + "patternFill");
                return pattern?.Attribute("patternType")?.Value is "solid" ? Rgb(pattern.Element(S + "fgColor")) : null;
            }).ToList();

            var borders = (root?.Element(S + "borders")?.Elements(S + "border") ?? []).Select(b =>
            {
                BorderLine? Side(string name)
                {
                    var e = b.Element(S + name);
                    string? style = e?.Attribute("style")?.Value;
                    if (style is null or "none") return null;
                    double w = style switch { "medium" or "mediumDashed" or "mediumDashDot" => 1.5, "thick" or "double" => 2.25, "hair" => 0.5, _ => 0.75 };
                    return new BorderLine(Rgb(e!.Element(S + "color")) ?? Black, w, style.Contains("ash", StringComparison.Ordinal) || style is "dotted" or "hair");
                }

                return new CellBorders { Left = Side("left"), Right = Side("right"), Top = Side("top"), Bottom = Side("bottom") };
            }).ToList();

            var defaultFont = fonts.FirstOrDefault() ?? new Font(11, false, false, false, Black, "맑은 고딕");
            foreach (var xf in root?.Element(S + "cellXfs")?.Elements(S + "xf") ?? [])
            {
                int Index(string name) => int.TryParse(xf.Attribute(name)?.Value, out int v) ? v : 0;
                var alignment = xf.Element(S + "alignment");
                _styles.Add(new Style(
                    Index("numFmtId"),
                    Index("fontId") < fonts.Count ? fonts[Index("fontId")] : defaultFont,
                    Index("fillId") < fills.Count ? fills[Index("fillId")] : null,
                    Index("borderId") < borders.Count ? borders[Index("borderId")] : null,
                    alignment?.Attribute("horizontal")?.Value switch
                    {
                        "center" or "centerContinuous" => TextAlign.Center,
                        "right" => TextAlign.Right,
                        "left" => TextAlign.Left,
                        "justify" or "distributed" => TextAlign.Justify,
                        _ => null,
                    },
                    alignment?.Attribute("vertical")?.Value switch { "top" => TextAnchor.Top, "center" => TextAnchor.Middle, _ => TextAnchor.Bottom }));
            }

            if (_styles.Count == 0) _styles.Add(new Style(0, defaultFont, null, null, null, TextAnchor.Bottom));
        }

        private static (int Col, int Row) Ref(string? r)
        {
            if (string.IsNullOrEmpty(r)) return (-1, -1);
            int col = 0, i = 0;
            while (i < r.Length && char.IsLetter(r[i]))
            {
                col = (col * 26) + (char.ToUpperInvariant(r[i]) - 'A' + 1);
                i++;
            }

            return (col - 1, int.TryParse(r.AsSpan(i), out int row) ? row - 1 : -1);
        }

        private (FlowTable Table, bool Cut) ReadSheet(XElement sheet)
        {
            var format = sheet.Element(S + "sheetFormatPr");
            double defaultWidth = double.TryParse(format?.Attribute("defaultColWidth")?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var dw) ? dw : 8.43;
            double defaultHeight = double.TryParse(format?.Attribute("defaultRowHeight")?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var dh) ? dh : 15;

            // Characters of the default font to points: (chars * 7 + 5) pixels at 96 DPI.
            static double ColumnPoints(double chars) => ((chars * 7) + 5) * 0.75;

            var colWidths = new Dictionary<int, double>();
            var hiddenCols = new HashSet<int>();
            foreach (var c in sheet.Element(S + "cols")?.Elements(S + "col") ?? [])
            {
                int min = int.TryParse(c.Attribute("min")?.Value, out var mn) ? mn - 1 : 0;
                int max = int.TryParse(c.Attribute("max")?.Value, out var mx) ? mx - 1 : min;
                double w = double.TryParse(c.Attribute("width")?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var cw) ? cw : defaultWidth;
                bool hidden = c.Attribute("hidden")?.Value is "1" or "true";
                for (int k = min; k <= Math.Min(max, MaxColumns); k++)
                {
                    colWidths[k] = w;
                    if (hidden) hiddenCols.Add(k);
                }
            }

            var cells = new Dictionary<(int Row, int Col), (string Text, Style Style, bool Number)>();
            var rowHeights = new Dictionary<int, double>();
            var hiddenRows = new HashSet<int>();
            int maxRow = -1, maxCol = -1;
            bool cut = false;
            int rowIndex = -1;
            foreach (var row in sheet.Element(S + "sheetData")?.Elements(S + "row") ?? [])
            {
                rowIndex = int.TryParse(row.Attribute("r")?.Value, out var rr) ? rr - 1 : rowIndex + 1;
                if (rowIndex >= MaxRows)
                {
                    cut = true;
                    break;
                }

                if (double.TryParse(row.Attribute("ht")?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var ht)) rowHeights[rowIndex] = ht;
                if (row.Attribute("hidden")?.Value is "1" or "true") hiddenRows.Add(rowIndex);
                int colIndex = -1;
                foreach (var c in row.Elements(S + "c"))
                {
                    var (col, _) = Ref(c.Attribute("r")?.Value);
                    colIndex = col >= 0 ? col : colIndex + 1;
                    if (colIndex >= MaxColumns)
                    {
                        cut = true;
                        continue;
                    }

                    int s = int.TryParse(c.Attribute("s")?.Value, out var si) && si < _styles.Count ? si : 0;
                    var style = _styles[s];
                    var (text, number) = Value(c, style);
                    bool visible = text.Length > 0 || style.Fill is not null || style.Border is { } b && (b.Left ?? b.Right ?? b.Top ?? b.Bottom) is not null;
                    if (!visible) continue;
                    cells[(rowIndex, colIndex)] = (text, style, number);
                    maxRow = Math.Max(maxRow, rowIndex);
                    maxCol = Math.Max(maxCol, colIndex);
                }
            }

            var table = new FlowTable();
            if (maxRow < 0) return (table, cut);

            // Merged ranges: top-left cell spans, the rest are covered.
            var spans = new Dictionary<(int Row, int Col), (int Rows, int Cols)>();
            var covered = new HashSet<(int Row, int Col)>();
            foreach (var m in sheet.Element(S + "mergeCells")?.Elements(S + "mergeCell") ?? [])
            {
                var parts = (m.Attribute("ref")?.Value ?? string.Empty).Split(':');
                if (parts.Length != 2) continue;
                var (c1, r1) = Ref(parts[0]);
                var (c2, r2) = Ref(parts[1]);
                if (r1 < 0 || c1 < 0 || r1 > maxRow || c1 > maxCol) continue;
                r2 = Math.Min(r2, maxRow);
                c2 = Math.Min(c2, maxCol);
                spans[(r1, c1)] = (r2 - r1 + 1, c2 - c1 + 1);
                for (int r = r1; r <= r2; r++)
                {
                    for (int c = c1; c <= c2; c++)
                    {
                        if (r != r1 || c != c1) covered.Add((r, c));
                    }
                }
            }

            var columns = Enumerable.Range(0, maxCol + 1).Where(c => !hiddenCols.Contains(c)).ToList();
            var colPos = columns.Select((c, i) => (c, i)).ToDictionary(x => x.c, x => x.i);
            table.Columns.AddRange(columns.Select(c => ColumnPoints(colWidths.TryGetValue(c, out var w) ? w : defaultWidth)));

            for (int r = 0; r <= maxRow; r++)
            {
                if (hiddenRows.Contains(r)) continue;
                var row = new FlowRow { MinHeight = rowHeights.TryGetValue(r, out var h) ? h : defaultHeight };
                for (int i = 0; i < columns.Count;)
                {
                    int c = columns[i];
                    if (covered.Contains((r, c)))
                    {
                        // Covered by a merge: below the first row it is a placeholder; in the first row the span already took it.
                        row.Cells.Add(new FlowCell { Merged = true });
                        i++;
                        continue;
                    }

                    cells.TryGetValue((r, c), out var cell);
                    var style = cell.Style ?? _styles[0];
                    int colSpan = 1, rowSpan = 1;
                    if (spans.TryGetValue((r, c), out var span))
                    {
                        colSpan = Enumerable.Range(c, span.Cols).Count(k => colPos.ContainsKey(k));
                        rowSpan = Enumerable.Range(r, span.Rows).Count(k => !hiddenRows.Contains(k));
                    }

                    var flowCell = new FlowCell
                    {
                        GridSpan = Math.Max(1, colSpan),
                        RowSpan = Math.Max(1, rowSpan),
                        Fill = style.Fill,
                        Anchor = style.Anchor,
                        Borders = new CellBorders
                        {
                            Left = style.Border?.Left ?? Grid,
                            Right = style.Border?.Right ?? Grid,
                            Top = style.Border?.Top ?? Grid,
                            Bottom = style.Border?.Bottom ?? Grid,
                        },
                    };

                    var p = new TextParagraph
                    {
                        Align = style.Align ?? (cell.Number ? TextAlign.Right : TextAlign.Left),
                        EmptySize = style.Font.Size,
                        LineSpacing = 0.85,
                    };
                    if (!string.IsNullOrEmpty(cell.Text))
                    {
                        p.Runs.Add(new TextRun
                        {
                            Text = cell.Text,
                            Size = style.Font.Size,
                            Bold = style.Font.Bold,
                            Italic = style.Font.Italic,
                            Underline = style.Font.Underline,
                            Color = style.Font.Color,
                            FontFamily = style.Font.Name,
                            EastAsianFontFamily = style.Font.Name.Any(ch => ch >= 0xAC00 && ch <= 0xD7A3) ? style.Font.Name : "Malgun Gothic",
                        });
                    }

                    flowCell.Paragraphs.Add(p);
                    row.Cells.Add(flowCell);

                    // Columns the span covers in this row are taken by the span (the paginator fills them).
                    int taken = 1;
                    while (taken < flowCell.GridSpan && i + taken < columns.Count) taken++;
                    i += taken;
                }

                table.Rows.Add(row);
            }

            return (table, cut);
        }

        private (string Text, bool Number) Value(XElement c, Style style)
        {
            string type = c.Attribute("t")?.Value ?? "n";
            string? v = c.Element(S + "v")?.Value;
            switch (type)
            {
                case "s":
                    return (int.TryParse(v, out int i) && i >= 0 && i < _shared.Count ? _shared[i] : string.Empty, false);
                case "inlineStr":
                    return (string.Concat(c.Element(S + "is")?.Descendants(S + "t").Select(t => t.Value) ?? []), false);
                case "b":
                    return (v == "1" ? "TRUE" : "FALSE", false);
                case "str" or "e":
                    return (v ?? string.Empty, false);
            }

            if (v is null || !double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double n)) return (v ?? string.Empty, true);
            return (FormatNumber(n, style.NumFmt), true);
        }

        private string FormatNumber(double n, int id)
        {
            string fmt = id switch
            {
                1 => "0",
                2 => "0.00",
                3 => "#,##0",
                4 => "#,##0.00",
                9 => "0%",
                10 => "0.00%",
                11 => "0.00E+00",
                14 or 15 or 16 or 17 => "yyyy-mm-dd",
                18 or 19 or 20 or 21 => "hh:mm",
                22 => "yyyy-mm-dd hh:mm",
                45 or 46 or 47 => "mm:ss",
                49 => "@",
                _ => _numFmts.TryGetValue(id, out var custom) ? custom : "General",
            };

            // Only the first section (positive numbers) matters for a preview.
            string section = fmt.Split(';')[0];
            string bare = System.Text.RegularExpressions.Regex.Replace(section, "\"[^\"]*\"|\\[[^\\]]*\\]|\\\\.", string.Empty);
            string lower = bare.ToLowerInvariant();

            if (lower.Contains('y') || lower.Contains('d') || (lower.Contains('h') && lower.Contains('m')) || lower.Contains("ss", StringComparison.Ordinal))
            {
                try
                {
                    var date = DateTime.FromOADate(_date1904 ? n + 1462 : n);
                    bool hasDate = lower.Contains('y') || lower.Contains('d');
                    bool hasTime = lower.Contains('h') || lower.Contains("ss", StringComparison.Ordinal);
                    return hasDate && hasTime ? date.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                        : hasDate ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                        : date.ToString(lower.Contains('h') ? "HH:mm" : "mm:ss", CultureInfo.InvariantCulture);
                }
                catch (ArgumentException)
                {
                    return n.ToString(CultureInfo.InvariantCulture);
                }
            }

            if (section == "@" || section.Equals("General", StringComparison.OrdinalIgnoreCase) || bare.IndexOfAny(['0', '#']) < 0)
            {
                string g = n.ToString("G10", CultureInfo.InvariantCulture);
                return g;
            }

            bool percent = bare.Contains('%');
            if (percent) n *= 100;
            int dot = bare.IndexOf('.');
            int decimals = dot < 0 ? 0 : bare[(dot + 1)..].TakeWhile(ch => ch is '0' or '#').Count();
            bool thousands = bare.Contains(',');
            string number = n.ToString((thousands ? "#,##0" : "0") + (decimals > 0 ? "." + new string('0', decimals) : string.Empty), CultureInfo.InvariantCulture);

            // Currency or unit text around the number ("₩#,##0", "0\"원\"").
            string prefix = System.Text.RegularExpressions.Regex.Match(section, "^(?:\"([^\"]*)\"|\\[\\$([^\\]-]*)[^\\]]*\\]|([₩$€£¥]))").Groups.Values.Skip(1).FirstOrDefault(g => g.Success)?.Value ?? string.Empty;
            string suffix = System.Text.RegularExpressions.Regex.Match(section, "\"([^\"]*)\"\\s*$").Groups[1].Value;
            return prefix + number + (percent ? "%" : string.Empty) + suffix;
        }
    }
}
