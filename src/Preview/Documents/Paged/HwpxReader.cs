using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;
using Preview.Documents.Slides;
using Windows.UI;

namespace Preview.Documents.Paged;

/// <summary>
/// Reads a Hangul (.hwpx, OWPML) file into a <see cref="FlowDocument"/>: character and
/// paragraph shapes from header.xml, page size and margins, tables, pictures and page breaks.
/// Elements are matched by local name so both 2011 and newer namespaces work.
/// </summary>
public static class HwpxReader
{
    public static bool CanOpen(string path) => Path.GetExtension(path).Equals(".hwpx", StringComparison.OrdinalIgnoreCase);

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

    private static IEnumerable<XElement> Kids(XElement? e, string local) => e?.Elements().Where(x => x.Name.LocalName == local) ?? [];

    private static XElement? Kid(XElement? e, string local) => e?.Elements().FirstOrDefault(x => x.Name.LocalName == local);

    private static string? Attr(XElement? e, string local) => e?.Attributes().FirstOrDefault(a => a.Name.LocalName == local)?.Value;

    private static double Num(string? v, double fallback = 0) =>
        v is not null && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : fallback;

    /// <summary>HWPUNIT (1/7200 inch) to points.</summary>
    private static double Pt(string? v, double fallback = 0) => Num(v, fallback * 100) / 100.0;

    private static Color? ParseColor(string? v)
    {
        if (v is null || v.Length != 7 || v[0] != '#' || !uint.TryParse(v.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var c)) return null;
        return Color.FromArgb(255, (byte)(c >> 16), (byte)(c >> 8), (byte)c);
    }

    private sealed record CharShape(double Size, bool Bold, bool Italic, bool Underline, bool Strike, Color Color, string Hangul, string Latin, double Baseline);

    private sealed record ParaShape(TextAlign Align, double Left, double Indent, double Before, double After, double LineSpacing, bool LineIsPercent);

    private sealed class Reader
    {
        private readonly ZipArchive _zip;
        private readonly Dictionary<string, CharShape> _chars = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ParaShape> _paras = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Color> _fills = new(StringComparer.Ordinal);
        private readonly Dictionary<string, CellBorders> _borders = new(StringComparer.Ordinal);
        private readonly List<FlowBlock> _endnotes = [];
        private int _noteNumber;
        private int _currentNote;
        private readonly Dictionary<string, string> _binItems = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (string ParaPr, string CharPr)> _styles = new(StringComparer.Ordinal);
        private readonly FlowDocument _doc = new();
        private bool _pageSet;

        public Reader(ZipArchive zip)
        {
            _zip = zip;
            ReadManifest();
            ReadHeader();
        }

        private XElement? Load(string part)
        {
            var entry = _zip.GetEntry(part) ?? _zip.Entries.FirstOrDefault(e => e.FullName.Equals(part, StringComparison.OrdinalIgnoreCase));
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

        private List<string> _sections = [];

        private void ReadManifest()
        {
            var hpf = Load("Contents/content.hpf");
            var items = hpf?.Descendants().Where(e => e.Name.LocalName == "item").ToList() ?? [];
            foreach (var item in items)
            {
                if (Attr(item, "id") is { } id && Attr(item, "href") is { } href) _binItems[id] = href.TrimStart('/');
            }

            foreach (var itemref in hpf?.Descendants().Where(e => e.Name.LocalName == "itemref") ?? [])
            {
                if (Attr(itemref, "idref") is { } idref && _binItems.TryGetValue(idref, out var href) && href.Contains("section", StringComparison.OrdinalIgnoreCase))
                {
                    _sections.Add(href);
                }
            }

            if (_sections.Count == 0)
            {
                _sections = _zip.Entries
                    .Select(e => e.FullName)
                    .Where(n => n.StartsWith("Contents/section", StringComparison.OrdinalIgnoreCase) && n.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(n => int.TryParse(new string(n.Where(char.IsDigit).ToArray()), out var k) ? k : 0)
                    .ToList();
            }
        }

        private void ReadHeader()
        {
            var head = Load("Contents/header.xml");
            if (head is null) return;

            // Fonts per language: id → face.
            var fonts = new Dictionary<(string Lang, string Id), string>();
            foreach (var face in head.Descendants().Where(e => e.Name.LocalName == "fontface"))
            {
                string lang = Attr(face, "lang") ?? "HANGUL";
                foreach (var font in Kids(face, "font"))
                {
                    if (Attr(font, "id") is { } id && Attr(font, "face") is { } name) fonts[(lang, id)] = name;
                }
            }

            foreach (var cp in head.Descendants().Where(e => e.Name.LocalName == "charPr"))
            {
                if (Attr(cp, "id") is not { } id) continue;
                var fontRef = Kid(cp, "fontRef");
                string hangul = fonts.TryGetValue(("HANGUL", Attr(fontRef, "hangul") ?? "0"), out var h) ? h : "Malgun Gothic";
                string latin = fonts.TryGetValue(("LATIN", Attr(fontRef, "latin") ?? "0"), out var l) ? l : hangul;
                string? underline = Attr(Kid(cp, "underline"), "type");
                string? strike = Attr(Kid(cp, "strikeout"), "shape");
                _chars[id] = new CharShape(
                    Size: Math.Max(1, Num(Attr(cp, "height"), 1000) / 100.0),
                    Bold: Kid(cp, "bold") is not null,
                    Italic: Kid(cp, "italic") is not null,
                    Underline: underline is not null && underline != "NONE",
                    Strike: strike is not null && strike != "NONE",
                    Color: ParseColor(Attr(cp, "textColor")) ?? Color.FromArgb(255, 0, 0, 0),
                    Hangul: Font(hangul),
                    Latin: Font(latin),
                    Baseline: Kid(cp, "supscript") is not null ? 0.3 : Kid(cp, "subscript") is not null ? -0.2 : 0);
            }

            foreach (var pp in head.Descendants().Where(e => e.Name.LocalName == "paraPr"))
            {
                if (Attr(pp, "id") is not { } id) continue;

                // Margin and line spacing may sit inside <hp:switch>; prefer the <hp:default> branch.
                XElement Scope(string local)
                {
                    var direct = Kid(pp, local);
                    if (direct is not null) return direct;
                    var sw = Kid(pp, "switch");
                    return Kid(Kid(sw, "default"), local) ?? Kid(Kid(sw, "case"), local) ?? new XElement(local);
                }

                var margin = Scope("margin");
                var lineSpacing = Scope("lineSpacing");
                double MarginValue(string local) => Pt(Attr(Kid(margin, local), "value"));
                string? type = Attr(lineSpacing, "type");
                _paras[id] = new ParaShape(
                    Align: Attr(Kid(pp, "align"), "horizontal") switch
                    {
                        "CENTER" => TextAlign.Center,
                        "RIGHT" => TextAlign.Right,
                        "JUSTIFY" or "DISTRIBUTE" or "DISTRIBUTE_SPACE" => TextAlign.Justify,
                        _ => TextAlign.Left,
                    },
                    Left: MarginValue("left"),
                    Indent: MarginValue("intent"),
                    Before: MarginValue("prev"),
                    After: MarginValue("next"),
                    LineSpacing: type is null or "PERCENT" ? Num(Attr(lineSpacing, "value"), 160) / 100.0 : Pt(Attr(lineSpacing, "value")),
                    LineIsPercent: type is null or "PERCENT");
            }

            foreach (var bf in head.Descendants().Where(e => e.Name.LocalName == "borderFill"))
            {
                if (Attr(bf, "id") is not { } id) continue;
                var brush = bf.Descendants().FirstOrDefault(e => e.Name.LocalName == "winBrush");
                if (ParseColor(Attr(brush, "faceColor")) is { } c) _fills[id] = c;
                _borders[id] = new CellBorders
                {
                    Left = Border(Kid(bf, "leftBorder")),
                    Right = Border(Kid(bf, "rightBorder")),
                    Top = Border(Kid(bf, "topBorder")),
                    Bottom = Border(Kid(bf, "bottomBorder")),
                };
            }

            foreach (var st in head.Descendants().Where(e => e.Name.LocalName == "style"))
            {
                if (Attr(st, "id") is { } id) _styles[id] = (Attr(st, "paraPrIDRef") ?? "0", Attr(st, "charPrIDRef") ?? "0");
            }
        }

        /// <summary>&lt;hh:leftBorder type="SOLID" width="0.12 mm" color="#000000"/&gt;; NONE is no line.</summary>
        private static BorderLine? Border(XElement? e)
        {
            string? type = Attr(e, "type");
            if (e is null || type is null or "NONE") return null;
            string width = Attr(e, "width") ?? "0.12 mm";
            double mm = Num(new string(width.TakeWhile(ch => char.IsDigit(ch) || ch == '.').ToArray()), 0.12);
            return new BorderLine(ParseColor(Attr(e, "color")) ?? Color.FromArgb(255, 0, 0, 0), Math.Max(0.5, mm * 72 / 25.4), type is "DASH" or "DOT" or "DASH_DOT" or "DASH_DOT_DOT" or "LONG_DASH" or "CIRCLE");
        }

        private static string Font(string face) => face switch
        {
            // Hancom fonts most PCs don't have: close stand-ins that ship with Windows.
            "함초롬바탕" or "함초롬돋움" or "한컴바탕" or "HY신명조" or "신명조" or "바탕" => face.Contains("돋움") ? "Malgun Gothic" : "Batang",
            "한컴돋움" or "HY중고딕" or "중고딕" or "돋움" or "굴림" => "Malgun Gothic",
            _ => face,
        };

        public FlowDocument Build()
        {
            foreach (var part in _sections)
            {
                var sec = Load(part);
                if (sec is null) continue;
                if (_doc.Blocks.Count > 0) _doc.Blocks.Add(new FlowPageBreak());
                foreach (var p in Kids(sec, "p")) ReadParagraph(p, _doc.Blocks, inTable: false);
            }

            if (_endnotes.Count > 0)
            {
                _doc.Blocks.Add(new FlowParagraph(new TextParagraph { EmptySize = 10 }));
                _doc.Blocks.AddRange(_endnotes);
            }

            return _doc;
        }

        private void ReadParagraph(XElement p, List<FlowBlock> blocks, bool inTable)
        {
            string paraId = Attr(p, "paraPrIDRef") ?? (Attr(p, "styleIDRef") is { } sid && _styles.TryGetValue(sid, out var st) ? st.ParaPr : "0");
            var shape = _paras.TryGetValue(paraId, out var ps) ? ps : new ParaShape(TextAlign.Left, 0, 0, 0, 0, 1.6, true);
            var para = NewParagraph(shape, inTable);
            bool pageBreak = Attr(p, "pageBreak") == "1";
            if (Attr(p, "columnBreak") == "1" && !inTable) blocks.Add(new FlowColumnBreak());
            double maxSize = 0;
            List<TextParagraph>? notes = null;

            void Flush()
            {
                if (para.Runs.Count == 0) return;
                blocks.Add(new FlowParagraph(para) { PageBreakBefore = pageBreak, Footnotes = notes });
                notes = null;
                pageBreak = false;
                para = NewParagraph(shape, inTable);
                para.SpaceBefore = 0;
            }

            foreach (var run in Kids(p, "run"))
            {
                string charId = Attr(run, "charPrIDRef") ?? "0";
                var cs = _chars.TryGetValue(charId, out var c) ? c : new CharShape(10, false, false, false, false, Color.FromArgb(255, 0, 0, 0), "Malgun Gothic", "Malgun Gothic", 0);
                maxSize = Math.Max(maxSize, cs.Size);
                var proto = new TextRun
                {
                    Text = string.Empty,
                    Size = cs.Size,
                    Bold = cs.Bold,
                    Italic = cs.Italic,
                    Underline = cs.Underline,
                    Strike = cs.Strike,
                    Color = cs.Color,
                    FontFamily = cs.Latin,
                    EastAsianFontFamily = cs.Hangul,
                    Baseline = cs.Baseline,
                };
                para.EmptySize = cs.Size;

                foreach (var child in run.Elements())
                {
                    switch (child.Name.LocalName)
                    {
                        case "secPr":
                            ReadPage(child);
                            break;
                        case "t":
                            foreach (var node in child.Nodes())
                            {
                                if (node is XText text) para.Runs.Add(proto.WithText(text.Value));
                                else if (node is XElement e)
                                {
                                    if (e.Name.LocalName == "tab") para.Runs.Add(proto.WithText("    "));
                                    else if (e.Name.LocalName == "lineBreak") para.Runs.Add(proto.WithText("\n"));
                                    else if (e.Value.Length > 0) para.Runs.Add(proto.WithText(e.Value));
                                }
                            }

                            break;
                        case "ctrl":
                            foreach (var ctrl in child.Elements()) ReadControl(ctrl, proto, para, blocks, inTable, ref notes);
                            break;
                        case "tbl":
                            Flush();
                            blocks.Add(ReadTable(child));
                            break;
                        case "pic":
                            Flush();
                            AddPicture(child, shape.Align, blocks);
                            break;
                        case "rect" or "ellipse" when Kid(child, "drawText") is not null:
                            Flush();
                            AddTextBox(child, shape.Align, blocks);
                            break;
                        case "rect" or "ellipse" or "polygon" or "container":
                            // Text boxes: show their text in place.
                            foreach (var sub in child.Descendants().Where(e => e.Name.LocalName == "drawText"))
                            {
                                Flush();
                                foreach (var inner in Kid(sub, "subList")?.Elements().Where(e => e.Name.LocalName == "p") ?? [])
                                {
                                    ReadParagraph(inner, blocks, inTable);
                                }
                            }

                            break;
                    }
                }
            }

            if (!shape.LineIsPercent && maxSize > 0) para.LineSpacing = Math.Clamp(shape.LineSpacing / (maxSize * 1.2), 0.5, 4);
            bool hadObject = Kids(p, "run").Any(r => r.Elements().Any(e => e.Name.LocalName is "tbl" or "pic" or "rect" or "ellipse" or "polygon" or "container"));
            if (para.Runs.Count > 0 || !hadObject)
            {
                blocks.Add(new FlowParagraph(para) { PageBreakBefore = pageBreak, Footnotes = notes });
            }
            else if (notes is not null && blocks.LastOrDefault(b => b is FlowParagraph) is FlowParagraph last)
            {
                (last.Footnotes ??= []).AddRange(notes);
            }
        }

        private static TextRun Superscript(TextRun proto, string text) => new()
        {
            Text = text,
            Size = proto.Size,
            Bold = proto.Bold,
            Italic = proto.Italic,
            Color = proto.Color,
            FontFamily = proto.FontFamily,
            EastAsianFontFamily = proto.EastAsianFontFamily,
            Baseline = 0.3,
        };

        /// <summary>Paragraphs of a header, footer or note body (tables inside are skipped).</summary>
        private List<TextParagraph> SubParagraphs(XElement owner)
        {
            var inner = new List<FlowBlock>();
            foreach (var p in Kid(owner, "subList")?.Elements().Where(e => e.Name.LocalName == "p") ?? [])
            {
                ReadParagraph(p, inner, inTable: true);
            }

            return inner.OfType<FlowParagraph>().Select(fp => fp.Paragraph).ToList();
        }

        /// <summary>Controls inside a run: columns, header/footer, page number, notes and auto numbers.</summary>
        private void ReadControl(XElement ctrl, TextRun proto, TextParagraph para, List<FlowBlock> blocks, bool inTable, ref List<TextParagraph>? notes)
        {
            switch (ctrl.Name.LocalName)
            {
                case "colPr" when !inTable:
                    blocks.Add(new FlowColumns { Count = Math.Max(1, (int)Num(Attr(ctrl, "colCount"), 1)), Gap = Pt(Attr(ctrl, "sameGap"), 22.7) });
                    break;
                case "header" or "footer":
                {
                    string apply = Attr(ctrl, "applyPageType") ?? "BOTH";
                    var target = ctrl.Name.LocalName == "header" ? _doc.Header : _doc.Footer;
                    if (apply == "EVEN" || target.Count > 0) break;
                    target.AddRange(SubParagraphs(ctrl));
                    break;
                }

                case "pageNum":
                {
                    _doc.PageNumber = Attr(ctrl, "pos") switch
                    {
                        "TOP_LEFT" => PageNumberPosition.TopLeft,
                        "TOP_CENTER" => PageNumberPosition.TopCenter,
                        "TOP_RIGHT" or "OUTSIDE_TOP" => PageNumberPosition.TopRight,
                        "BOTTOM_LEFT" => PageNumberPosition.BottomLeft,
                        "BOTTOM_CENTER" => PageNumberPosition.BottomCenter,
                        "BOTTOM_RIGHT" or "OUTSIDE_BOTTOM" => PageNumberPosition.BottomRight,
                        _ => PageNumberPosition.None,
                    };
                    string side = Attr(ctrl, "sideChar") ?? string.Empty;
                    _doc.PageNumberFormat = side.Length > 0 ? $"{side} {{0}} {side}" : "{0}";
                    break;
                }

                case "footNote" or "endNote":
                {
                    int number = ++_noteNumber;
                    para.Runs.Add(Superscript(proto, number.ToString(CultureInfo.InvariantCulture)));
                    int saved = _currentNote;
                    _currentNote = number;
                    var body = SubParagraphs(ctrl);
                    _currentNote = saved;
                    foreach (var np in body)
                    {
                        for (int i = 0; i < np.Runs.Count; i++)
                        {
                            if (np.Runs[i].Size > 9) np.Runs[i] = Resize(np.Runs[i], Math.Max(8, np.Runs[i].Size * 0.9));
                        }
                    }

                    if (body.Count > 0 && !body[0].Runs.Any(r => r.Text.Contains(number.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)))
                    {
                        body[0].Runs.Insert(0, Superscript(proto, number.ToString(CultureInfo.InvariantCulture)));
                    }

                    if (ctrl.Name.LocalName == "footNote") (notes ??= []).AddRange(body);
                    else _endnotes.AddRange(body.Select(b => (FlowBlock)new FlowParagraph(b)));
                    break;
                }

                case "autoNum":
                    switch (Attr(ctrl, "numType"))
                    {
                        case "PAGE":
                            para.Runs.Add(proto.WithText(FlowTokens.Page));
                            break;
                        case "TOTAL_PAGE":
                            para.Runs.Add(proto.WithText(FlowTokens.TotalPages));
                            break;
                        case "FOOTNOTE" or "ENDNOTE" when _currentNote > 0:
                            para.Runs.Add(Superscript(proto, _currentNote.ToString(CultureInfo.InvariantCulture)));
                            break;
                    }

                    break;
            }
        }

        private static TextRun Resize(TextRun r, double size) => new()
        {
            Text = r.Text,
            Size = size,
            Bold = r.Bold,
            Italic = r.Italic,
            Underline = r.Underline,
            Strike = r.Strike,
            Color = r.Color,
            FontFamily = r.FontFamily,
            EastAsianFontFamily = r.EastAsianFontFamily,
            Baseline = r.Baseline,
        };

        /// <summary>Where an object sits: inline in the text, or floating relative to the paper, page or paragraph.</summary>
        private (bool Floating, bool Behind, FlowAnchor V, FlowAnchor H, double X, double Y, TextAlign Align) Position(XElement obj, TextAlign paragraphAlign)
        {
            var pos = Kid(obj, "pos");
            bool inline = Attr(pos, "treatAsChar") == "1";
            string wrap = Attr(obj, "textWrap") ?? "TOP_AND_BOTTOM";
            bool floating = !inline && wrap is "BEHIND_TEXT" or "IN_FRONT_OF_TEXT";
            static FlowAnchor Anchor(string? v) => v switch { "PAPER" => FlowAnchor.Paper, "PAGE" => FlowAnchor.Page, _ => FlowAnchor.Paragraph };
            var align = inline ? paragraphAlign : Attr(pos, "horzAlign") switch
            {
                "CENTER" => TextAlign.Center,
                "RIGHT" or "OUTSIDE" => TextAlign.Right,
                _ => TextAlign.Left,
            };
            return (floating, wrap == "BEHIND_TEXT", Anchor(Attr(pos, "vertRelTo")), Anchor(Attr(pos, "horzRelTo")), inline ? 0 : Pt(Attr(pos, "horzOffset")), inline ? 0 : Pt(Attr(pos, "vertOffset")), align);
        }

        private void AddTextBox(XElement shape, TextAlign align, List<FlowBlock> blocks)
        {
            var size = Kid(shape, "sz") ?? Kid(shape, "curSz");
            double w = Pt(Attr(size, "width"), 100), h = Pt(Attr(size, "height"), 40);
            var drawText = Kid(shape, "drawText")!;
            var margin = Kid(drawText, "textMargin");
            var body = new TextBody
            {
                InsetLeft = Pt(Attr(margin, "left"), 2.8),
                InsetRight = Pt(Attr(margin, "right"), 2.8),
                InsetTop = Pt(Attr(margin, "top"), 1.4),
                InsetBottom = Pt(Attr(margin, "bottom"), 1.4),
                Anchor = Attr(Kid(drawText, "subList"), "vertAlign") switch { "CENTER" => TextAnchor.Middle, "BOTTOM" => TextAnchor.Bottom, _ => TextAnchor.Top },
            };
            body.Paragraphs.AddRange(SubParagraphs(drawText));
            var line = Kid(shape, "lineShape");
            bool hasLine = line is not null && Attr(line, "style") is not (null or "NONE");
            var brush = shape.Descendants().FirstOrDefault(e => e.Name.LocalName == "winBrush");
            var p = Position(shape, align);
            blocks.Add(new FlowBox
            {
                Text = body,
                Fill = ParseColor(Attr(brush, "faceColor")),
                Line = hasLine ? ParseColor(Attr(line, "color")) ?? Color.FromArgb(255, 0, 0, 0) : null,
                LineWidth = hasLine ? Math.Max(0.5, Pt(Attr(line, "width"), 0.33)) : 0,
                Width = w,
                Height = h,
                Floating = p.Floating,
                Behind = p.Behind,
                VerticalAnchor = p.V,
                HorizontalAnchor = p.H,
                X = p.X,
                Y = p.Y,
                Align = p.Align,
            });
        }

        private static TextParagraph NewParagraph(ParaShape shape, bool inTable) => new()
        {
            Align = shape.Align,
            MarginLeft = Math.Max(0, shape.Left),
            Indent = shape.Indent,
            SpaceBefore = shape.Before,
            SpaceAfter = inTable ? Math.Min(shape.After, 2) : shape.After,
            // Hangul's 160% is about Word's single spacing plus a little: DirectWrite's 1.0 is ~120% of the font size.
            LineSpacing = shape.LineIsPercent ? Math.Clamp(shape.LineSpacing / 1.2, 0.6, 4) : 1,
        };

        private void ReadPage(XElement secPr)
        {
            if (_pageSet) return;
            var pagePr = Kid(secPr, "pagePr");
            if (pagePr is null) return;
            double w = Pt(Attr(pagePr, "width"), 595.3), h = Pt(Attr(pagePr, "height"), 841.9);
            if (Attr(pagePr, "landscape") == "NARROWLY" && w < h) (w, h) = (h, w);
            _doc.PageWidth = w;
            _doc.PageHeight = h;
            var m = Kid(pagePr, "margin");
            if (m is not null)
            {
                _doc.MarginLeft = Pt(Attr(m, "left"), 85);
                _doc.MarginRight = Pt(Attr(m, "right"), 85);
                _doc.MarginTop = Pt(Attr(m, "top"), 56.7) + Pt(Attr(m, "header"), 0);
                _doc.MarginBottom = Pt(Attr(m, "bottom"), 42.5) + Pt(Attr(m, "footer"), 0);
                _doc.HeaderTop = Pt(Attr(m, "top"), 56.7);
                _doc.FooterBottom = Pt(Attr(m, "bottom"), 42.5);
            }

            _pageSet = true;
        }

        private void AddPicture(XElement pic, TextAlign align, List<FlowBlock> blocks)
        {
            var img = pic.Descendants().FirstOrDefault(e => e.Name.LocalName == "img");
            if (Attr(img, "binaryItemIDRef") is not { } id || !_binItems.TryGetValue(id, out var href)) return;
            var size = Kid(pic, "curSz") ?? Kid(pic, "sz") ?? Kid(pic, "orgSz");
            double w = Pt(Attr(size, "width"), 100), h = Pt(Attr(size, "height"), 100);
            if (w <= 0 || h <= 0) return;
            var p = Position(pic, align);
            if (p.Floating)
            {
                blocks.Add(new FlowBox { MediaPath = href, Width = w, Height = h, Floating = true, Behind = p.Behind, VerticalAnchor = p.V, HorizontalAnchor = p.H, X = p.X, Y = p.Y, Align = p.Align });
                return;
            }

            blocks.Add(new FlowImage { MediaPath = href, Width = w, Height = h, Align = p.Align });
        }

        private FlowTable ReadTable(XElement tbl)
        {
            var table = new FlowTable();
            var rows = Kids(tbl, "tr").ToList();
            int colCount = (int)Num(Attr(tbl, "colCnt"));

            // Column widths from the first row whose cells don't span.
            var widths = new double[Math.Max(colCount, 1)];
            foreach (var tr in rows)
            {
                foreach (var tc in Kids(tr, "tc"))
                {
                    int col = (int)Num(Attr(Kid(tc, "cellAddr"), "colAddr"));
                    int span = Math.Max(1, (int)Num(Attr(Kid(tc, "cellSpan"), "colSpan"), 1));
                    double w = Pt(Attr(Kid(tc, "cellSz"), "width"));
                    if (span == 1 && col < widths.Length && widths[col] == 0) widths[col] = w;
                }
            }

            double fallback = widths.Where(w => w > 0).DefaultIfEmpty(Pt(Attr(Kid(tbl, "sz"), "width"), 400) / widths.Length).Average();
            table.Columns.AddRange(widths.Select(w => w > 0 ? w : fallback));

            // Cells covered by a row span don't appear in later rows; fill them as merged.
            var covered = new HashSet<(int Row, int Col)>();
            for (int r = 0; r < rows.Count; r++)
            {
                var row = new FlowRow { MinHeight = 0 };
                var byCol = new SortedDictionary<int, FlowCell>();
                foreach (var tc in Kids(rows[r], "tc"))
                {
                    int col = (int)Num(Attr(Kid(tc, "cellAddr"), "colAddr"));
                    int colSpan = Math.Max(1, (int)Num(Attr(Kid(tc, "cellSpan"), "colSpan"), 1));
                    int rowSpan = Math.Max(1, (int)Num(Attr(Kid(tc, "cellSpan"), "rowSpan"), 1));
                    var subList = Kid(tc, "subList");
                    var cell = new FlowCell
                    {
                        GridSpan = colSpan,
                        RowSpan = rowSpan,
                        Fill = Attr(tc, "borderFillIDRef") is { } bf && _fills.TryGetValue(bf, out var fill) ? fill : null,
                        Borders = Attr(tc, "borderFillIDRef") is { } bb && _borders.TryGetValue(bb, out var borders) ? borders : null,
                        Anchor = Attr(subList, "vertAlign") switch { "CENTER" => TextAnchor.Middle, "BOTTOM" => TextAnchor.Bottom, _ => TextAnchor.Top },
                    };
                    var inner = new List<FlowBlock>();
                    foreach (var p in Kids(subList, "p")) ReadParagraph(p, inner, inTable: true);
                    foreach (var b in inner)
                    {
                        if (b is FlowParagraph fp) cell.Paragraphs.Add(fp.Paragraph);
                        else if (b is FlowTable nested)
                        {
                            foreach (var nrow in nested.Rows)
                            {
                                var line = new TextParagraph();
                                foreach (var ncell in nrow.Cells)
                                {
                                    foreach (var np in ncell.Paragraphs) line.Runs.AddRange(np.Runs.Select(x => x.WithText(x.Text + " ")));
                                }

                                cell.Paragraphs.Add(line);
                            }
                        }
                    }

                    for (int k = 1; k < rowSpan; k++)
                    {
                        for (int cc = 0; cc < colSpan; cc++) covered.Add((r + k, col + cc));
                    }

                    byCol[col] = cell;
                    row.MinHeight = Math.Max(row.MinHeight, rowSpan == 1 ? Pt(Attr(Kid(tc, "cellSz"), "height")) : 0);
                }

                // Lay cells out in column order with merged placeholders where a span from above covers.
                for (int col = 0; col < table.Columns.Count;)
                {
                    if (byCol.TryGetValue(col, out var cell))
                    {
                        row.Cells.Add(cell);
                        col += cell.GridSpan;
                    }
                    else
                    {
                        row.Cells.Add(new FlowCell { Merged = covered.Contains((r, col)) });
                        col++;
                    }
                }

                table.Rows.Add(row);
            }

            return table;
        }
    }
}
