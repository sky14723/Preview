using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;
using Preview.Documents.Slides;
using Windows.UI;

namespace Preview.Documents.Paged;

/// <summary>
/// Reads a Word (.docx) file into a <see cref="FlowDocument"/>: paragraphs with styles,
/// fonts, colors, alignment, spacing, lists, tables, inline pictures and page breaks.
/// Also headers, footers (with page numbers), footnotes/endnotes, table borders and pictures
/// floating in front of or behind the text. Text boxes are left out.
/// </summary>
public static class DocxReader
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace Wp = "http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace Pic = "http://schemas.openxmlformats.org/drawingml/2006/picture";
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace V = "urn:schemas-microsoft-com:vml";
    private static readonly XNamespace Mc = "http://schemas.openxmlformats.org/markup-compatibility/2006";

    public static bool CanOpen(string path) => Path.GetExtension(path).ToLowerInvariant() is ".docx" or ".docm" or ".dotx";

    public static (FlowDocument Flow, ZipArchive Zip) Read(string path)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        try
        {
            var reader = new Reader(zip);
            return (reader.Build(), zip);
        }
        catch
        {
            zip.Dispose();
            throw;
        }
    }

    public static byte[]? ReadMedia(ZipArchive zip, string part)
    {
        if (zip.GetEntry(part) is not { } entry || entry.Length > 64 * 1024 * 1024) return null;
        using var s = entry.Open();
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    private sealed class Reader
    {
        private readonly ZipArchive _zip;
        private readonly Dictionary<string, string> _rels = new(StringComparer.Ordinal);
        private readonly Dictionary<string, XElement> _styles = new(StringComparer.Ordinal);
        private readonly Dictionary<string, XElement> _abstractNums = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (string AbstractId, XElement Num)> _nums = new(StringComparer.Ordinal);
        private readonly Dictionary<(string, int), int> _counters = [];
        private XElement? _defaultPPr, _defaultRPr;
        private string _minorFont = "Calibri", _majorFont = "Calibri", _minorEa = "Malgun Gothic", _majorEa = "Malgun Gothic";
        private readonly FlowDocument _doc = new();
        private Dictionary<string, string> _partRels;
        private readonly Dictionary<string, XElement> _footnotes = new(StringComparer.Ordinal);
        private readonly Dictionary<string, XElement> _endnotes = new(StringComparer.Ordinal);
        private readonly List<FlowBlock> _endnoteBlocks = [];
        private List<TextParagraph>? _pendingNotes;
        private int _noteNumber;
        private int _currentNote;

        // Complex fields (PAGE, NUMPAGES) inside a paragraph: 0 none, 1 reading the instruction, 2 result.
        private int _fieldState;
        private readonly System.Text.StringBuilder _fieldInstr = new();
        private bool _fieldReplaced;

        public Reader(ZipArchive zip)
        {
            _zip = zip;
            foreach (var kv in LoadRels("word/document.xml")) _rels[kv.Key] = kv.Value;
            _partRels = _rels;

            foreach (var (part, map, name) in new[] { ("word/footnotes.xml", _footnotes, "footnote"), ("word/endnotes.xml", _endnotes, "endnote") })
            {
                foreach (var n in Load(part)?.Elements(W + name) ?? [])
                {
                    if (n.Attribute(W + "id")?.Value is { } id && n.Attribute(W + "type") is null) map[id] = n;
                }
            }

            if (Load("word/styles.xml") is { } styles)
            {
                _defaultPPr = styles.Element(W + "docDefaults")?.Element(W + "pPrDefault")?.Element(W + "pPr");
                _defaultRPr = styles.Element(W + "docDefaults")?.Element(W + "rPrDefault")?.Element(W + "rPr");
                foreach (var s in styles.Elements(W + "style"))
                {
                    if (s.Attribute(W + "styleId")?.Value is { } id) _styles[id] = s;
                }
            }

            if (Load("word/numbering.xml") is { } numbering)
            {
                foreach (var a in numbering.Elements(W + "abstractNum"))
                {
                    if (a.Attribute(W + "abstractNumId")?.Value is { } id) _abstractNums[id] = a;
                }

                foreach (var n in numbering.Elements(W + "num"))
                {
                    if (n.Attribute(W + "numId")?.Value is { } id && n.Element(W + "abstractNumId")?.Attribute(W + "val")?.Value is { } aid) _nums[id] = (aid, n);
                }
            }

            if (Load("word/theme/theme1.xml") is { } theme)
            {
                var fonts = theme.Descendants(A + "fontScheme").FirstOrDefault();
                string? F(string group, string script) => fonts?.Element(A + group)?.Element(A + script)?.Attribute("typeface")?.Value is { Length: > 0 } v ? v : null;
                string? Hang(string group) => fonts?.Element(A + group)?.Elements(A + "font").FirstOrDefault(f => f.Attribute("script")?.Value == "Hang")?.Attribute("typeface")?.Value;
                _minorFont = F("minorFont", "latin") ?? _minorFont;
                _majorFont = F("majorFont", "latin") ?? _majorFont;
                _minorEa = F("minorFont", "ea") ?? Hang("minorFont") ?? _minorEa;
                _majorEa = F("majorFont", "ea") ?? Hang("majorFont") ?? _majorEa;
            }
        }

        /// <summary>Relationships of a part (word/header1.xml → word/_rels/header1.xml.rels), as zip paths.</summary>
        private Dictionary<string, string> LoadRels(string part)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            string dir = Path.GetDirectoryName(part)?.Replace('\\', '/') ?? "word";
            if (Load($"{dir}/_rels/{Path.GetFileName(part)}.rels") is { } rels)
            {
                foreach (var r in rels.Elements(Rel + "Relationship"))
                {
                    if (r.Attribute("Id")?.Value is { } id && r.Attribute("Target")?.Value is { } t && r.Attribute("TargetMode")?.Value != "External")
                    {
                        map[id] = t.StartsWith('/') ? t.TrimStart('/') : dir + "/" + t;
                    }
                }
            }

            return map;
        }

        private XElement? Load(string part)
        {
            if (_zip.GetEntry(part) is not { } e) return null;
            try
            {
                using var s = e.Open();
                return XDocument.Load(s).Root;
            }
            catch (System.Xml.XmlException)
            {
                return null;
            }
        }

        public FlowDocument Build()
        {
            var body = Load("word/document.xml")?.Element(W + "body") ?? throw new InvalidDataException("document.xml이 없어요.");
            if ((body.Element(W + "sectPr") ?? body.Descendants(W + "sectPr").FirstOrDefault()) is { } sect) ReadSection(sect);
            ReadBlocks(body, _doc.Blocks, inTable: false);
            if (_endnoteBlocks.Count > 0)
            {
                _doc.Blocks.Add(new FlowParagraph(new TextParagraph { EmptySize = 10 }));
                _doc.Blocks.AddRange(_endnoteBlocks);
            }

            return _doc;
        }

        private void ReadSection(XElement sect)
        {
            if (sect.Element(W + "pgSz") is { } size)
            {
                _doc.PageWidth = Twips(size.Attribute(W + "w"), _doc.PageWidth * 20);
                _doc.PageHeight = Twips(size.Attribute(W + "h"), _doc.PageHeight * 20);
            }

            if (sect.Element(W + "pgMar") is { } m)
            {
                _doc.MarginLeft = Twips(m.Attribute(W + "left"), 1440);
                _doc.MarginRight = Twips(m.Attribute(W + "right"), 1440);
                _doc.MarginTop = Math.Abs(Twips(m.Attribute(W + "top"), 1440));
                _doc.MarginBottom = Math.Abs(Twips(m.Attribute(W + "bottom"), 1440));
                _doc.HeaderTop = Twips(m.Attribute(W + "header"), 708);
                _doc.FooterBottom = Twips(m.Attribute(W + "footer"), 708);
            }

            ReadHeaderFooter(sect, "headerReference", _doc.Header);
            ReadHeaderFooter(sect, "footerReference", _doc.Footer);
        }

        /// <summary>The "default" header or footer part (first-page and even-page variants are skipped).</summary>
        private void ReadHeaderFooter(XElement sect, string reference, List<TextParagraph> target)
        {
            var refs = sect.Elements(W + reference).ToList();
            var chosen = refs.FirstOrDefault(r => r.Attribute(W + "type")?.Value is null or "default") ?? refs.FirstOrDefault();
            if (chosen?.Attribute(R + "id")?.Value is not { } rid || !_rels.TryGetValue(rid, out var part) || Load(part) is not { } root) return;

            var saved = _partRels;
            _partRels = LoadRels(part);
            try
            {
                var blocks = new List<FlowBlock>();
                ReadBlocks(root, blocks, inTable: true);
                foreach (var b in blocks)
                {
                    if (b is FlowParagraph fp) target.Add(fp.Paragraph);
                    else if (b is FlowTable t)
                    {
                        // A layout table in a header (logo | title | date): its text on one line.
                        foreach (var row in t.Rows)
                        {
                            var line = new TextParagraph { EmptySize = 10 };
                            foreach (var cell in row.Cells)
                            {
                                foreach (var cp in cell.Paragraphs) line.Runs.AddRange(cp.Runs.Select(r => r.WithText(r.Text + "    ")));
                            }

                            target.Add(line);
                        }
                    }
                }

                // Drop trailing empty lines Word keeps in every header.
                while (target.Count > 0 && target[^1].Runs.All(r => r.Text.Trim().Length == 0)) target.RemoveAt(target.Count - 1);
            }
            finally
            {
                _partRels = saved;
            }
        }

        private void ReadBlocks(XElement container, List<FlowBlock> blocks, bool inTable)
        {
            foreach (var el in container.Elements())
            {
                if (el.Name == W + "p") ReadParagraph(el, blocks, inTable);
                else if (el.Name == W + "tbl") blocks.Add(ReadTable(el));
                else if (el.Name == W + "sdt") ReadBlocks(el.Element(W + "sdtContent") ?? el, blocks, inTable);
                else if (el.Name == W + "customXml") ReadBlocks(el, blocks, inTable);
            }
        }

        // ---- Paragraphs --------------------------------------------------------

        private void ReadParagraph(XElement p, List<FlowBlock> blocks, bool inTable)
        {
            var pPr = p.Element(W + "pPr");
            string? styleId = pPr?.Element(W + "pStyle")?.Attribute(W + "val")?.Value ?? DefaultStyle("paragraph");
            var pChain = PropChain(styleId, "pPr", pPr);
            var rChainBase = PropChain(styleId, "rPr", null);

            XElement? P(string name) => pChain.Select(x => x.Element(W + name)).FirstOrDefault(e => e is not null);

            var para = new TextParagraph();
            para.Align = P("jc")?.Attribute(W + "val")?.Value switch
            {
                "center" => TextAlign.Center,
                "right" or "end" => TextAlign.Right,
                "both" or "distribute" => TextAlign.Justify,
                _ => TextAlign.Left,
            };

            var spacing = pChain.Select(x => x.Element(W + "spacing")).Where(e => e is not null).ToList();
            string? SpacingAttr(string name) => spacing.Select(s => s!.Attribute(W + name)?.Value).FirstOrDefault(v => v is not null);
            para.SpaceBefore = Twips(SpacingAttr("before"));
            para.SpaceAfter = Twips(SpacingAttr("after"));
            if (SpacingAttr("beforeAutospacing") is "1" or "true") para.SpaceBefore = 14;
            if (SpacingAttr("afterAutospacing") is "1" or "true") para.SpaceAfter = 14;
            if (inTable) para.SpaceAfter = Math.Min(para.SpaceAfter, 2);

            double? exactLine = null;
            if (double.TryParse(SpacingAttr("line"), NumberStyles.Float, CultureInfo.InvariantCulture, out var line) && line > 0)
            {
                if ((SpacingAttr("lineRule") ?? "auto") == "auto") para.LineSpacing = Math.Clamp(line / 240.0, 0.5, 4);
                else exactLine = line / 20.0;
            }

            var ind = pChain.Select(x => x.Element(W + "ind")).Where(e => e is not null).ToList();
            string? IndAttr(params string[] names) => names.Select(n => ind.Select(i => i!.Attribute(W + n)?.Value).FirstOrDefault(v => v is not null)).FirstOrDefault(v => v is not null);
            para.MarginLeft = Math.Max(0, Twips(IndAttr("left", "start")));
            double hanging = Twips(IndAttr("hanging"));
            double firstLine = Twips(IndAttr("firstLine"));
            para.Indent = hanging > 0 ? -hanging : firstLine;

            // Runs
            int pageBreaks = 0;
            _fieldState = 0;
            _fieldReplaced = false;
            foreach (var run in RunsOf(p))
            {
                if (run.Name == W + "r") ReadRun(run, rChainBase, para, blocks, ref pageBreaks);
                else if (run.Name == W + "fldSimple" && FieldToken(run.Attribute(W + "instr")?.Value) is { } token)
                {
                    var first = run.Descendants(W + "r").FirstOrDefault();
                    para.Runs.Add(RunProps(rChainBase, first?.Element(W + "rPr"), out _).WithText(token));
                }
            }

            // Lists
            var numPr = P("numPr");
            if (numPr?.Element(W + "numId")?.Attribute(W + "val")?.Value is { } numId && numId != "0")
            {
                int level = int.TryParse(numPr.Element(W + "ilvl")?.Attribute(W + "val")?.Value, out var l) ? l : 0;
                if (ListLabel(numId, level, out var label, out var levelInd) && para.Runs.Any(r => r.Text.Trim().Length > 0))
                {
                    var first = para.Runs.First(r => r.Text.Length > 0);
                    para.Bullet = label;
                    para.BulletColor = first.Color;
                    para.BulletSize = first.Size;
                    if (levelInd is not null && IndAttr("left", "start") is null)
                    {
                        para.MarginLeft = Twips(levelInd.Attribute(W + "left")?.Value ?? levelInd.Attribute(W + "start")?.Value);
                        para.Indent = -Twips(levelInd.Attribute(W + "hanging")?.Value);
                    }

                    if (para.Indent == 0) para.Indent = -Math.Min(18, para.MarginLeft);
                }
            }

            // Empty paragraph height follows its mark's font size.
            var markRPr = pPr?.Element(W + "rPr");
            para.EmptySize = RunProps(rChainBase, markRPr, out _).Size;
            if (exactLine is { } exact && para.Runs.Count > 0)
            {
                double size = para.Runs.Max(r => r.Size);
                para.LineSpacing = Math.Clamp(exact / (size * 1.2), 0.5, 4);
            }

            bool breakBefore = P("pageBreakBefore") is { } pb && pb.Attribute(W + "val")?.Value is not ("0" or "false");
            if (para.Runs.Count == 0 && pageBreaks > 0)
            {
                return; // the break was already added; skip the empty line
            }

            blocks.Add(new FlowParagraph(para) { PageBreakBefore = breakBefore, Footnotes = _pendingNotes });
            _pendingNotes = null;
        }

        private static string? FieldToken(string? instr)
        {
            string word = (instr ?? string.Empty).Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.ToUpperInvariant() ?? string.Empty;
            return word switch
            {
                "PAGE" => FlowTokens.Page,
                "NUMPAGES" or "SECTIONPAGES" => FlowTokens.TotalPages,
                _ => null,
            };
        }

        private static IEnumerable<XElement> RunsOf(XElement p)
        {
            foreach (var el in p.Elements())
            {
                if (el.Name == W + "r") yield return el;
                else if (el.Name == W + "fldSimple" && FieldToken(el.Attribute(W + "instr")?.Value) is not null) yield return el;
                else if (el.Name == W + "hyperlink" || el.Name == W + "smartTag" || el.Name == W + "ins" || el.Name == W + "fldSimple" || el.Name == W + "customXml")
                {
                    foreach (var r in RunsOf(el)) yield return r;
                }
                else if (el.Name == W + "sdt" && el.Element(W + "sdtContent") is { } c)
                {
                    foreach (var r in RunsOf(c)) yield return r;
                }
            }
        }

        private void ReadRun(XElement r, List<XElement> styleChain, TextParagraph para, List<FlowBlock> blocks, ref int pageBreaks)
        {
            var rPr = r.Element(W + "rPr");
            var runStyle = rPr?.Element(W + "rStyle")?.Attribute(W + "val")?.Value;
            var chain = runStyle is null ? styleChain : [.. PropChain(runStyle, "rPr", null), .. styleChain];
            var proto = RunProps(chain, rPr, out bool hidden);
            if (hidden) return;

            foreach (var c in r.Elements())
            {
                switch (c.Name.LocalName)
                {
                    case "fldChar":
                        switch (c.Attribute(W + "fldCharType")?.Value)
                        {
                            case "begin":
                                _fieldState = 1;
                                _fieldInstr.Clear();
                                _fieldReplaced = false;
                                break;
                            case "separate":
                                _fieldState = 2;
                                if (FieldToken(_fieldInstr.ToString()) is { } token)
                                {
                                    para.Runs.Add(proto.WithText(token));
                                    _fieldReplaced = true;
                                }

                                break;
                            case "end":
                                _fieldState = 0;
                                _fieldReplaced = false;
                                break;
                        }

                        break;
                    case "instrText":
                        if (_fieldState == 1) _fieldInstr.Append(c.Value);
                        break;
                    case "t" when _fieldReplaced:
                        break;
                    case "t":
                        para.Runs.Add(proto.WithText(c.Value));
                        break;
                    case "footnoteReference" or "endnoteReference":
                        AddNote(c, proto, para);
                        break;
                    case "footnoteRef" or "endnoteRef" when _currentNote > 0:
                        para.Runs.Add(Superscript(proto, _currentNote.ToString(CultureInfo.InvariantCulture)));
                        break;
                    case "tab":
                        para.Runs.Add(proto.WithText("    "));
                        break;
                    case "br" when c.Attribute(W + "type")?.Value == "page":
                        // Close the paragraph so far, break the page, continue.
                        if (para.Runs.Count > 0)
                        {
                            var before = para.CloneEmpty();
                            before.Runs.AddRange(para.Runs);
                            blocks.Add(new FlowParagraph(before));
                            para.Runs.Clear();
                        }

                        blocks.Add(new FlowPageBreak());
                        pageBreaks++;
                        break;
                    case "br" or "cr":
                        para.Runs.Add(proto.WithText("\n"));
                        break;
                    case "noBreakHyphen":
                        para.Runs.Add(proto.WithText("-"));
                        break;
                    case "sym" when c.Attribute(W + "char")?.Value is { } hex && int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var code):
                        para.Runs.Add(proto.WithText(code is >= 0xF000 and <= 0xF0FF ? "•" : char.ConvertFromUtf32(code)));
                        break;
                    case "drawing":
                        AddDrawing(c, para, blocks);
                        break;
                    case "pict":
                        AddVml(c, para, blocks);
                        break;
                    case "AlternateContent":
                        if (c.Element(Mc + "Choice")?.Descendants(W + "drawing").FirstOrDefault() is { } d) AddDrawing(d, para, blocks);
                        break;
                }
            }
        }

        private static TextRun Superscript(TextRun proto, string text) => new()
        {
            Text = text,
            Size = proto.Size,
            Bold = proto.Bold,
            Color = proto.Color,
            FontFamily = proto.FontFamily,
            EastAsianFontFamily = proto.EastAsianFontFamily,
            Baseline = 0.3,
        };

        /// <summary>A footnote mark in the text; the note itself goes to the bottom of the page (endnotes to the end).</summary>
        private void AddNote(XElement reference, TextRun proto, TextParagraph para)
        {
            bool foot = reference.Name.LocalName == "footnoteReference";
            if (reference.Attribute(W + "id")?.Value is not { } id || !(foot ? _footnotes : _endnotes).TryGetValue(id, out var note)) return;
            int number = ++_noteNumber;
            para.Runs.Add(Superscript(proto, number.ToString(CultureInfo.InvariantCulture)));

            int saved = _currentNote;
            var savedPending = _pendingNotes;
            var savedRels = _partRels;
            _currentNote = number;
            _pendingNotes = null;
            _partRels = LoadRels(foot ? "word/footnotes.xml" : "word/endnotes.xml");
            var blocks = new List<FlowBlock>();
            try
            {
                ReadBlocks(note, blocks, inTable: true);
            }
            finally
            {
                _currentNote = saved;
                _pendingNotes = savedPending;
                _partRels = savedRels;
            }

            var paragraphs = blocks.OfType<FlowParagraph>().Select(b => b.Paragraph).ToList();
            if (foot) (_pendingNotes ??= []).AddRange(paragraphs);
            else _endnoteBlocks.AddRange(paragraphs.Select(x => (FlowBlock)new FlowParagraph(x)));
        }

        private void AddDrawing(XElement drawing, TextParagraph para, List<FlowBlock> blocks)
        {
            var holder = drawing.Element(Wp + "inline") ?? drawing.Element(Wp + "anchor");
            var blip = holder?.Descendants(A + "blip").FirstOrDefault();
            if (holder is null || blip?.Attribute(R + "embed")?.Value is not { } rid || !_partRels.TryGetValue(rid, out var target)) return;
            var extent = holder.Element(Wp + "extent");
            double w = PptxDocument.Num(extent?.Attribute("cx")) / PptxDocument.EmuPerPoint;
            double h = PptxDocument.Num(extent?.Attribute("cy")) / PptxDocument.EmuPerPoint;
            if (w <= 0 || h <= 0) return;

            // A picture placed in front of or behind the text sits at its own spot and doesn't push the text.
            if (holder.Name == Wp + "anchor" && (holder.Element(Wp + "wrapNone") is not null || holder.Attribute("behindDoc")?.Value == "1"))
            {
                static FlowAnchor Rel(string? v) => v switch { "page" => FlowAnchor.Paper, "margin" or "column" => FlowAnchor.Page, _ => FlowAnchor.Paragraph };
                var posH = holder.Element(Wp + "positionH");
                var posV = holder.Element(Wp + "positionV");
                double Offset(XElement? pos) => PptxDocument.Num(pos?.Element(Wp + "posOffset")?.Value is { } v ? new XAttribute("v", v) : null) / PptxDocument.EmuPerPoint;
                blocks.Add(new FlowBox
                {
                    MediaPath = target,
                    Width = w,
                    Height = h,
                    Floating = true,
                    Behind = holder.Attribute("behindDoc")?.Value == "1",
                    HorizontalAnchor = Rel(posH?.Attribute("relativeFrom")?.Value),
                    VerticalAnchor = Rel(posV?.Attribute("relativeFrom")?.Value),
                    X = Offset(posH),
                    Y = Offset(posV),
                    Align = posH?.Element(Wp + "align")?.Value switch { "center" => TextAlign.Center, "right" => TextAlign.Right, _ => TextAlign.Left },
                });
                return;
            }

            AddImage(target, w, h, para, blocks);
        }

        private void AddVml(XElement pict, TextParagraph para, List<FlowBlock> blocks)
        {
            var imageData = pict.Descendants(V + "imagedata").FirstOrDefault();
            if (imageData?.Attribute(R + "id")?.Value is not { } rid || !_partRels.TryGetValue(rid, out var target)) return;
            string style = imageData.Parent?.Attribute("style")?.Value ?? string.Empty;
            double w = CssPt(style, "width") ?? 200, h = CssPt(style, "height") ?? 150;
            AddImage(target, w, h, para, blocks);
        }

        private static void AddImage(string target, double w, double h, TextParagraph para, List<FlowBlock> blocks)
        {
            // Pictures become their own block; text before them stays above.
            if (para.Runs.Count > 0)
            {
                var before = para.CloneEmpty();
                before.Runs.AddRange(para.Runs);
                before.SpaceAfter = 0;
                blocks.Add(new FlowParagraph(before));
                para.Runs.Clear();
                para.SpaceBefore = 0;
            }

            blocks.Add(new FlowImage { MediaPath = target, Width = w, Height = h, Align = para.Align });
        }

        private static double? CssPt(string style, string name)
        {
            foreach (var part in style.Split(';'))
            {
                var kv = part.Split(':');
                if (kv.Length != 2 || kv[0].Trim() != name) continue;
                string v = kv[1].Trim();
                double factor = v.EndsWith("pt", StringComparison.Ordinal) ? 1 : v.EndsWith("in", StringComparison.Ordinal) ? 72 : v.EndsWith("px", StringComparison.Ordinal) ? 0.75 : 1;
                if (double.TryParse(v.TrimEnd('p', 't', 'i', 'n', 'x'), NumberStyles.Float, CultureInfo.InvariantCulture, out var n)) return n * factor;
            }

            return null;
        }

        /// <summary>Run formatting from the run's own rPr, then its styles, then document defaults.</summary>
        private TextRun RunProps(List<XElement> chain, XElement? rPr, out bool hidden)
        {
            var all = new List<XElement>();
            if (rPr is not null) all.Add(rPr);
            all.AddRange(chain);
            if (_defaultRPr is not null) all.Add(_defaultRPr);

            XElement? E(string name) => all.Select(x => x.Element(W + name)).FirstOrDefault(e => e is not null);
            bool On(string name) => E(name) is { } e && e.Attribute(W + "val")?.Value is not ("0" or "false" or "none");

            hidden = On("vanish") || On("specVanish");
            double size = double.TryParse(E("sz")?.Attribute(W + "val")?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var hp) ? hp / 2 : 10;
            string? colorHex = E("color")?.Attribute(W + "val")?.Value;
            Color color = colorHex is { Length: 6 } && uint.TryParse(colorHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var c)
                ? Color.FromArgb(255, (byte)(c >> 16), (byte)(c >> 8), (byte)c)
                : Color.FromArgb(255, 0, 0, 0);

            var fonts = all.Select(x => x.Element(W + "rFonts")).Where(e => e is not null).ToList();
            string? Font(string attr, string themeAttr)
            {
                foreach (var f in fonts)
                {
                    if (f!.Attribute(W + attr)?.Value is { } v) return v;
                    if (f.Attribute(W + themeAttr)?.Value is { } t)
                    {
                        return t switch
                        {
                            "majorHAnsi" or "majorAscii" => _majorFont,
                            "minorHAnsi" or "minorAscii" => _minorFont,
                            "majorEastAsia" => _majorEa,
                            "minorEastAsia" => _minorEa,
                            _ => _minorFont,
                        };
                    }
                }

                return null;
            }

            string vert = E("vertAlign")?.Attribute(W + "val")?.Value ?? string.Empty;
            return new TextRun
            {
                Text = string.Empty,
                Size = size,
                Bold = On("b"),
                Italic = On("i"),
                Underline = E("u")?.Attribute(W + "val")?.Value is { } u && u != "none",
                Strike = On("strike") || On("dstrike"),
                Color = color,
                FontFamily = Font("ascii", "asciiTheme") ?? _minorFont,
                EastAsianFontFamily = Font("eastAsia", "eastAsiaTheme") ?? _minorEa,
                Baseline = vert == "superscript" ? 0.3 : vert == "subscript" ? -0.2 : 0,
            };
        }

        /// <summary>The paragraph's own props, then its style and the styles it's based on.</summary>
        private List<XElement> PropChain(string? styleId, string kind, XElement? own)
        {
            var chain = new List<XElement>();
            if (own is not null) chain.Add(own);
            var seen = new HashSet<string>();
            while (styleId is not null && seen.Add(styleId) && _styles.TryGetValue(styleId, out var style))
            {
                if (style.Element(W + kind) is { } props) chain.Add(props);
                styleId = style.Element(W + "basedOn")?.Attribute(W + "val")?.Value;
            }

            if (kind == "pPr" && _defaultPPr is not null) chain.Add(_defaultPPr);
            return chain;
        }

        private string? DefaultStyle(string type) =>
            _styles.Values.FirstOrDefault(s => s.Attribute(W + "type")?.Value == type && s.Attribute(W + "default")?.Value is "1" or "true")?.Attribute(W + "styleId")?.Value;

        private bool ListLabel(string numId, int level, out string label, out XElement? ind)
        {
            label = string.Empty;
            ind = null;
            if (!_nums.TryGetValue(numId, out var num) || !_abstractNums.TryGetValue(num.AbstractId, out var abs)) return false;
            var lvl = num.Num.Elements(W + "lvlOverride").FirstOrDefault(o => o.Attribute(W + "ilvl")?.Value == level.ToString(CultureInfo.InvariantCulture))?.Element(W + "lvl")
                ?? abs.Elements(W + "lvl").FirstOrDefault(l => l.Attribute(W + "ilvl")?.Value == level.ToString(CultureInfo.InvariantCulture));
            if (lvl is null) return false;
            ind = lvl.Element(W + "pPr")?.Element(W + "ind");
            string fmt = lvl.Element(W + "numFmt")?.Attribute(W + "val")?.Value ?? "decimal";
            string text = lvl.Element(W + "lvlText")?.Attribute(W + "val")?.Value ?? string.Empty;
            if (fmt == "none") return false;
            if (fmt == "bullet")
            {
                label = text.Length == 0 ? "•" : text[0] switch
                {
                    '\uF0B7' or '·' => "•",
                    '\uF06F' or 'o' => "○",
                    '\uF0A7' or '§' => "■",
                    'Ø' => "➢",
                    'ü' => "✓",
                    _ => text[0] < ' ' || text[0] >= 0xF000 ? "•" : text,
                };
                return true;
            }

            // Advance this level's counter and reset deeper ones.
            int start = int.TryParse(lvl.Element(W + "start")?.Attribute(W + "val")?.Value, out var s) ? s : 1;
            var key = (num.AbstractId, level);
            _counters[key] = _counters.TryGetValue(key, out var n) ? n + 1 : start;
            foreach (var k in _counters.Keys.Where(k => k.Item1 == num.AbstractId && k.Item2 > level).ToList()) _counters.Remove(k);

            label = text;
            for (int i = 0; i <= level; i++)
            {
                int value = _counters.TryGetValue((num.AbstractId, i), out var v) ? v : 1;
                var levelFmt = abs.Elements(W + "lvl").FirstOrDefault(l => l.Attribute(W + "ilvl")?.Value == i.ToString(CultureInfo.InvariantCulture))?.Element(W + "numFmt")?.Attribute(W + "val")?.Value ?? "decimal";
                label = label.Replace($"%{i + 1}", FormatNumber(i == level ? fmt : levelFmt, value));
            }

            return true;
        }

        private static string FormatNumber(string fmt, int n) => fmt switch
        {
            "lowerLetter" => ((char)('a' + (n - 1) % 26)).ToString(),
            "upperLetter" => ((char)('A' + (n - 1) % 26)).ToString(),
            "lowerRoman" => Roman(n).ToLowerInvariant(),
            "upperRoman" => Roman(n),
            "ganada" or "koreanDigital" when n is >= 1 and <= 14 => "가나다라마바사아자차카타파하"[n - 1].ToString(),
            "chosung" when n is >= 1 and <= 14 => "ㄱㄴㄷㄹㅁㅂㅅㅇㅈㅊㅋㅌㅍㅎ"[n - 1].ToString(),
            "decimalEnclosedCircle" when n is >= 1 and <= 20 => ((char)(0x2460 + n - 1)).ToString(),
            _ => n.ToString(CultureInfo.InvariantCulture),
        };

        private static string Roman(int n)
        {
            var map = new (int, string)[] { (1000, "M"), (900, "CM"), (500, "D"), (400, "CD"), (100, "C"), (90, "XC"), (50, "L"), (40, "XL"), (10, "X"), (9, "IX"), (5, "V"), (4, "IV"), (1, "I") };
            var sb = new System.Text.StringBuilder();
            foreach (var (v, s) in map)
            {
                while (n >= v) { sb.Append(s); n -= v; }
            }

            return sb.ToString();
        }

        // ---- Tables -----------------------------------------------------------------

        private FlowTable ReadTable(XElement tbl)
        {
            var table = new FlowTable();
            foreach (var col in tbl.Element(W + "tblGrid")?.Elements(W + "gridCol") ?? [])
            {
                table.Columns.Add(Math.Max(4, Twips(col.Attribute(W + "w"))));
            }

            var styleId = tbl.Element(W + "tblPr")?.Element(W + "tblStyle")?.Attribute(W + "val")?.Value;
            var tblBorders = PropChain(styleId, "tblPr", tbl.Element(W + "tblPr")).Select(x => x.Element(W + "tblBorders")).Where(x => x is not null).ToList();
            (bool Set, BorderLine? Line) TableSide(params string[] names)
            {
                foreach (var b in tblBorders)
                {
                    foreach (var n in names)
                    {
                        if (b!.Element(W + n) is { } e) return (true, Border(e));
                    }
                }

                return (false, null);
            }

            var tTop = TableSide("top");
            var tBottom = TableSide("bottom");
            var tLeft = TableSide("left", "start");
            var tRight = TableSide("right", "end");
            var tInsideH = TableSide("insideH");
            var tInsideV = TableSide("insideV");
            var rowsList = tbl.Elements(W + "tr").ToList();
            int gridCount = Math.Max(1, table.Columns.Count);
            int rowIndex = -1;

            var vMergeStarts = new Dictionary<int, FlowCell>();
            foreach (var tr in rowsList)
            {
                rowIndex++;
                var trPr = tr.Element(W + "trPr");
                var row = new FlowRow { MinHeight = Twips(trPr?.Element(W + "trHeight")?.Attribute(W + "val")) };
                int col = 0;
                foreach (var tc in tr.Elements(W + "tc"))
                {
                    var tcPr = tc.Element(W + "tcPr");
                    int span = int.TryParse(tcPr?.Element(W + "gridSpan")?.Attribute(W + "val")?.Value, out var gs) ? gs : 1;
                    var vMerge = tcPr?.Element(W + "vMerge");
                    bool continues = vMerge is not null && vMerge.Attribute(W + "val")?.Value is null or "continue";
                    string? fillHex = tcPr?.Element(W + "shd")?.Attribute(W + "fill")?.Value;
                    Color? fill = fillHex is { Length: 6 } && uint.TryParse(fillHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var f)
                        ? Color.FromArgb(255, (byte)(f >> 16), (byte)(f >> 8), (byte)f)
                        : null;
                    var tcBorders = tcPr?.Element(W + "tcBorders");
                    BorderLine? Side(string[] own, (bool Set, BorderLine? Line) edge, (bool Set, BorderLine? Line) inside, bool atEdge)
                    {
                        foreach (var n in own)
                        {
                            if (tcBorders?.Element(W + n) is { } e) return Border(e);
                        }

                        return atEdge ? edge.Line : inside.Line;
                    }

                    var cell = new FlowCell
                    {
                        GridSpan = span,
                        Merged = continues,
                        Fill = fill,
                        Borders = new CellBorders
                        {
                            Top = Side(["top"], tTop, tInsideH, rowIndex == 0),
                            Bottom = Side(["bottom"], tBottom, tInsideH, rowIndex == rowsList.Count - 1),
                            Left = Side(["left", "start"], tLeft, tInsideV, col == 0),
                            Right = Side(["right", "end"], tRight, tInsideV, col + span >= gridCount),
                        },
                        Anchor = tcPr?.Element(W + "vAlign")?.Attribute(W + "val")?.Value switch { "center" => TextAnchor.Middle, "bottom" => TextAnchor.Bottom, _ => TextAnchor.Top },
                    };

                    if (continues && vMergeStarts.TryGetValue(col, out var start)) start.RowSpan++;
                    else if (vMerge is not null) vMergeStarts[col] = cell;
                    else vMergeStarts.Remove(col);

                    var inner = new List<FlowBlock>();
                    ReadBlocks(tc, inner, inTable: true);
                    foreach (var b in inner)
                    {
                        if (b is FlowParagraph fp) cell.Paragraphs.Add(fp.Paragraph);
                        else if (b is FlowTable nested)
                        {
                            // Nested tables: flatten their text into lines.
                            foreach (var nrow in nested.Rows)
                            {
                                var line = new TextParagraph();
                                foreach (var ncell in nrow.Cells)
                                {
                                    foreach (var np in ncell.Paragraphs) line.Runs.AddRange(np.Runs.Select(r => r.WithText(r.Text + " ")));
                                }

                                cell.Paragraphs.Add(line);
                            }
                        }
                    }

                    row.Cells.Add(cell);
                    col += span;
                }

                // Pad short rows so columns line up.
                while (col < table.Columns.Count)
                {
                    row.Cells.Add(new FlowCell());
                    col++;
                }

                table.Rows.Add(row);
            }

            if (table.Columns.Count == 0 && table.Rows.Count > 0)
            {
                int n = table.Rows.Max(r => r.Cells.Sum(c => c.GridSpan));
                for (int i = 0; i < n; i++) table.Columns.Add(100);
            }

            return table;
        }
    }

    private static double Twips(XAttribute? a, double fallbackTwips = 0) => Twips(a?.Value, fallbackTwips);

    /// <summary>&lt;w:top w:val="single" w:sz="4" w:color="auto"/&gt;: sz is in eighths of a point; none/nil is no line.</summary>
    private static BorderLine? Border(XElement e)
    {
        string val = e.Attribute(W + "val")?.Value ?? "none";
        if (val is "none" or "nil") return null;
        double size = double.TryParse(e.Attribute(W + "sz")?.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var sz) ? sz / 8 : 0.5;
        string? hex = e.Attribute(W + "color")?.Value;
        var color = hex is { Length: 6 } && uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var c)
            ? Color.FromArgb(255, (byte)(c >> 16), (byte)(c >> 8), (byte)c)
            : Color.FromArgb(255, 0, 0, 0);
        return new BorderLine(color, Math.Max(0.5, size), val is "dashed" or "dotted" or "dotDash" or "dotDotDash" or "dashSmallGap");
    }

    private static double Twips(string? v, double fallbackTwips = 0) =>
        (v is not null && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var t) ? t : fallbackTwips) / 20.0;
}
