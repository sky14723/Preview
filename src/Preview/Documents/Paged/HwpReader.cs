using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using Preview.Documents.Slides;
using Windows.UI;

namespace Preview.Documents.Paged;

/// <summary>
/// Reads a Hangul 5.0 binary document (.hwp) into a <see cref="FlowDocument"/>, the same model the
/// .hwpx reader fills: character and paragraph shapes, page size and margins, columns, header and
/// footer, page numbers, footnotes, tables (spans, fills, borders), pictures and text boxes.
/// Encrypted and distribution-only documents are refused so the caller can fall back.
/// </summary>
public static class HwpReader
{
    public static bool CanOpen(string path) => Path.GetExtension(path).Equals(".hwp", StringComparison.OrdinalIgnoreCase);

    // Record tags (HWPTAG_BEGIN = 0x10).
    private const int TagIdMappings = 0x10 + 1;
    private const int TagBinData = 0x10 + 2;
    private const int TagFaceName = 0x10 + 3;
    private const int TagBorderFill = 0x10 + 4;
    private const int TagCharShape = 0x10 + 5;
    private const int TagParaShape = 0x10 + 9;
    private const int TagParaHeader = 0x10 + 50;
    private const int TagParaText = 0x10 + 51;
    private const int TagParaCharShape = 0x10 + 52;
    private const int TagCtrlHeader = 0x10 + 55;
    private const int TagListHeader = 0x10 + 56;
    private const int TagPageDef = 0x10 + 57;
    private const int TagTable = 0x10 + 61;
    private const int TagShapePicture = 0x10 + 69;

    private readonly record struct Rec(int Tag, int Level, byte[] Data);

    private sealed record CharShape(double Size, bool Bold, bool Italic, bool Underline, bool Strike, Color Color, string Hangul, string Latin, double Baseline);

    private sealed record ParaShape(TextAlign Align, double Left, double Indent, double Before, double After, int LineType, double LineValue, bool PageBreakBefore);

    public static (FlowDocument Flow, Func<string, byte[]?> Media) Read(string path)
    {
        var cfb = new CompoundFile(File.ReadAllBytes(path));
        byte[] header = cfb.ReadStream("FileHeader") ?? throw new InvalidDataException("한글 문서가 아니에요.");
        if (header.Length < 40 || !Encoding.ASCII.GetString(header, 0, 17).StartsWith("HWP Document File", StringComparison.Ordinal))
        {
            throw new InvalidDataException("한글 5.0 문서가 아니에요.");
        }

        uint props = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(36));
        if ((props & 2) != 0 || (props & 4) != 0) throw new NotSupportedException("암호가 걸렸거나 배포용 문서예요.");
        bool compressed = (props & 1) != 0;

        var reader = new Reader(cfb, compressed);
        var flow = reader.Build();
        return (flow, reader.ReadMedia);
    }

    private static byte[] Inflate(byte[] data)
    {
        using var input = new MemoryStream(data);
        using var deflate = new DeflateStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        deflate.CopyTo(output);
        return output.ToArray();
    }

    private static List<Rec> Records(byte[] data)
    {
        var list = new List<Rec>();
        int pos = 0;
        while (pos + 4 <= data.Length)
        {
            uint h = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos));
            pos += 4;
            int tag = (int)(h & 0x3FF);
            int level = (int)((h >> 10) & 0x3FF);
            int size = (int)(h >> 20);
            if (size == 0xFFF)
            {
                if (pos + 4 > data.Length) break;
                size = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos));
                pos += 4;
            }

            if (size < 0 || pos + size > data.Length) break;
            list.Add(new Rec(tag, level, data.AsSpan(pos, size).ToArray()));
            pos += size;
        }

        return list;
    }

    private static int I32(byte[] d, int at) => at + 4 <= d.Length ? BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(at)) : 0;

    private static uint U32(byte[] d, int at) => at + 4 <= d.Length ? BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(at)) : 0;

    private static ushort U16(byte[] d, int at) => at + 2 <= d.Length ? BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(at)) : (ushort)0;

    private static byte U8(byte[] d, int at) => at < d.Length ? d[at] : (byte)0;

    /// <summary>COLORREF is 0x00BBGGRR.</summary>
    private static Color ColorRef(uint c) => Color.FromArgb(255, (byte)c, (byte)(c >> 8), (byte)(c >> 16));

    /// <summary>HWPUNIT (1/7200 inch) to points.</summary>
    private static double Pt(long v) => v / 100.0;

    private static string ChId(uint v) => new([(char)(v >> 24), (char)((v >> 16) & 0xFF), (char)((v >> 8) & 0xFF), (char)(v & 0xFF)]);

    /// <summary>A length-prefixed UTF-16 string (WORD count, then WCHARs).</summary>
    private static string Bstr(byte[] d, int at, out int next)
    {
        int len = U16(d, at);
        int start = at + 2;
        int bytes = Math.Min(len * 2, Math.Max(0, d.Length - start));
        next = start + (len * 2);
        return bytes <= 0 ? string.Empty : Encoding.Unicode.GetString(d, start, bytes);
    }

    private static readonly CharShape s_defaultChar = new(10, false, false, false, false, Color.FromArgb(255, 0, 0, 0), "Malgun Gothic", "Malgun Gothic", 0);

    private static readonly double[] s_borderWidthsMm = [0.1, 0.12, 0.15, 0.2, 0.25, 0.3, 0.4, 0.5, 0.6, 0.7, 1.0, 1.5, 2.0, 3.0, 4.0, 5.0];

    private sealed class Reader
    {
        private readonly CompoundFile _cfb;
        private readonly bool _compressed;
        private readonly FlowDocument _doc = new();
        private readonly List<List<string>> _fonts = [[], [], [], [], [], [], []];
        private readonly List<CharShape> _chars = [];
        private readonly List<ParaShape> _paras = [];
        private readonly List<(Color? Fill, CellBorders Borders)> _borderFills = [];
        private readonly Dictionary<int, (string Stream, bool? Compressed)> _bins = [];
        private readonly List<FlowBlock> _endnotes = [];
        private bool _pageSet;
        private int _noteNumber;
        private int _currentNote;

        public Reader(CompoundFile cfb, bool compressed)
        {
            _cfb = cfb;
            _compressed = compressed;
            ReadDocInfo();
        }

        private byte[] Stream(string name)
        {
            byte[] data = _cfb.ReadStream(name) ?? [];
            return _compressed ? Inflate(data) : data;
        }

        public byte[]? ReadMedia(string name)
        {
            byte[]? data = _cfb.ReadStream(name);
            if (data is null) return null;
            var entry = _bins.Values.FirstOrDefault(b => b.Stream == name);
            bool packed = entry.Compressed ?? _compressed;
            if (!packed) return data;
            try
            {
                return Inflate(data);
            }
            catch (InvalidDataException)
            {
                return data;
            }
        }

        // ---- DocInfo ------------------------------------------------------------

        private void ReadDocInfo()
        {
            var records = Records(Stream("DocInfo"));
            int[] fontCounts = new int[7];
            int fontIndex = 0;
            int binIndex = 0;
            foreach (var rec in records)
            {
                var d = rec.Data;
                switch (rec.Tag)
                {
                    case TagIdMappings:
                        for (int i = 0; i < 7; i++) fontCounts[i] = I32(d, 4 + (i * 4));
                        break;

                    case TagBinData:
                    {
                        binIndex++;
                        ushort flags = U16(d, 0);
                        int storage = flags & 0xF;
                        if (storage is 1 or 2)
                        {
                            int id = U16(d, 2);
                            string ext = storage == 1 ? Bstr(d, 4, out _) : "OLE";
                            int compression = (flags >> 4) & 0x3;
                            _bins[id == 0 ? binIndex : id] = ($"BinData/BIN{(id == 0 ? binIndex : id):X4}.{ext}", compression switch { 1 => true, 2 => false, _ => null });
                        }

                        break;
                    }

                    case TagFaceName:
                    {
                        string name = Bstr(d, 1, out _);
                        int lang = 0, seen = 0;
                        while (lang < 6 && fontIndex >= seen + fontCounts[lang])
                        {
                            seen += fontCounts[lang];
                            lang++;
                        }

                        _fonts[lang].Add(name);
                        fontIndex++;
                        break;
                    }

                    case TagBorderFill:
                        _borderFills.Add(ReadBorderFill(d));
                        break;

                    case TagCharShape:
                        _chars.Add(ReadCharShape(d));
                        break;

                    case TagParaShape:
                        _paras.Add(ReadParaShape(d));
                        break;
                }
            }
        }

        private static (Color? Fill, CellBorders Borders) ReadBorderFill(byte[] d)
        {
            BorderLine? Side(int at)
            {
                int type = U8(d, at) & 0x1F;
                if (type == 0) return null;
                int w = U8(d, at + 1);
                double mm = w < s_borderWidthsMm.Length ? s_borderWidthsMm[w] : 0.12;
                return new BorderLine(ColorRef(U32(d, at + 2)), Math.Max(0.5, mm * 72 / 25.4), type is >= 2 and <= 7);
            }

            // UINT16 props, then left, right, top, bottom, diagonal: each type, width, COLORREF.
            var borders = new CellBorders { Left = Side(2), Right = Side(8), Top = Side(14), Bottom = Side(20) };
            Color? fill = null;
            const int fillAt = 2 + (5 * 6);
            uint fillType = U32(d, fillAt);
            if ((fillType & 1) != 0)
            {
                uint back = U32(d, fillAt + 4);
                if ((back & 0xFF000000) == 0) fill = ColorRef(back);
            }

            return (fill, borders);
        }

        private CharShape ReadCharShape(byte[] d)
        {
            // WORD[7] font ids, UINT8[7] ratio, INT8[7] spacing, UINT8[7] relative size, INT8[7] position,
            // INT32 base size, UINT32 props, INT8[2] shadow gap, COLORREF text color, ...
            int hangulId = U16(d, 0), latinId = U16(d, 2);
            int relative = U8(d, 14 + 7 + 7);
            if (relative == 0) relative = 100;
            double size = I32(d, 42) / 100.0 * relative / 100.0;
            uint props = U32(d, 46);
            string hangul = hangulId < _fonts[0].Count ? _fonts[0][hangulId] : "Malgun Gothic";
            string latin = latinId < _fonts[1].Count ? _fonts[1][latinId] : hangul;
            int underline = (int)((props >> 2) & 3);
            return new CharShape(
                Size: Math.Max(1, size),
                Bold: (props & 2) != 0,
                Italic: (props & 1) != 0,
                Underline: underline == 1,
                Strike: ((props >> 18) & 7) != 0 || underline == 2,
                Color: ColorRef(U32(d, 52)),
                Hangul: Font(hangul),
                Latin: Font(latin),
                Baseline: (props & (1u << 15)) != 0 ? 0.3 : (props & (1u << 16)) != 0 ? -0.2 : 0);
        }

        private static ParaShape ReadParaShape(byte[] d)
        {
            uint props = U32(d, 0);
            var align = ((props >> 2) & 7) switch
            {
                1 => TextAlign.Left,
                2 => TextAlign.Right,
                3 => TextAlign.Center,
                _ => TextAlign.Justify,
            };

            // Margins and indent are stored doubled.
            int lineType = (int)(props & 3);
            int lineValue = I32(d, 24);
            if (d.Length >= 54)
            {
                lineType = (int)(U32(d, 46) & 0x1F);
                lineValue = I32(d, 50);
            }

            return new ParaShape(
                align,
                Pt(I32(d, 4)) / 2,
                Pt(I32(d, 12)) / 2,
                Pt(I32(d, 16)) / 2,
                Pt(I32(d, 20)) / 2,
                lineType,
                lineValue,
                (props & (1u << 19)) != 0);
        }

        private static string Font(string face) => face switch
        {
            "함초롬바탕" or "한컴바탕" or "HY신명조" or "신명조" or "바탕" or "휴먼명조" => "Batang",
            "함초롬돋움" or "한컴돋움" or "HY중고딕" or "중고딕" or "돋움" or "굴림" or "맑은 고딕" or "휴먼고딕" => "Malgun Gothic",
            "" => "Malgun Gothic",
            _ => face,
        };

        // ---- Body ---------------------------------------------------------------

        public FlowDocument Build()
        {
            var sections = _cfb.StreamNames
                .Where(n => n.StartsWith("BodyText/Section", StringComparison.Ordinal))
                .Select(n => (Name: n, Index: int.TryParse(n["BodyText/Section".Length..], out int k) ? k : 0))
                .OrderBy(x => x.Index)
                .Select(x => x.Name)
                .ToList();

            foreach (string name in sections)
            {
                var recs = Records(Stream(name));
                if (_doc.Blocks.Count > 0) _doc.Blocks.Add(new FlowPageBreak());
                ReadParagraphs(recs, 0, recs.Count, 0, _doc.Blocks, inTable: false);
            }

            if (_endnotes.Count > 0)
            {
                _doc.Blocks.Add(new FlowParagraph(new TextParagraph { EmptySize = 10 }));
                _doc.Blocks.AddRange(_endnotes);
            }

            return _doc;
        }

        /// <summary>End of the subtree that starts at <paramref name="index"/> (the first later record at the same or a lower level).</summary>
        private static int SubtreeEnd(List<Rec> recs, int index, int end)
        {
            int level = recs[index].Level;
            int i = index + 1;
            while (i < end && recs[i].Level > level) i++;
            return i;
        }

        private void ReadParagraphs(List<Rec> recs, int start, int end, int level, List<FlowBlock> blocks, bool inTable)
        {
            for (int i = start; i < end; i++)
            {
                if (recs[i].Tag != TagParaHeader || recs[i].Level != level) continue;
                int stop = SubtreeEnd(recs, i, end);
                ReadParagraph(recs, i, stop, blocks, inTable);
                i = stop - 1;
            }
        }

        private void ReadParagraph(List<Rec> recs, int index, int end, List<FlowBlock> blocks, bool inTable)
        {
            var head = recs[index].Data;
            int level = recs[index].Level;
            int shapeId = U16(head, 8);
            byte split = U8(head, 11);
            var shape = shapeId < _paras.Count ? _paras[shapeId] : new ParaShape(TextAlign.Left, 0, 0, 0, 0, 0, 160, false);

            byte[]? text = null;
            var charShapes = new List<(int Pos, int Id)>();
            var controls = new List<(int Start, int End)>();
            for (int i = index + 1; i < end; i++)
            {
                if (recs[i].Level != level + 1) continue;
                switch (recs[i].Tag)
                {
                    case TagParaText:
                        text = recs[i].Data;
                        break;
                    case TagParaCharShape:
                        for (int k = 0; k + 8 <= recs[i].Data.Length; k += 8) charShapes.Add(((int)U32(recs[i].Data, k), (int)U32(recs[i].Data, k + 4)));
                        break;
                    case TagCtrlHeader:
                        controls.Add((i, SubtreeEnd(recs, i, end)));
                        break;
                }
            }

            if (charShapes.Count == 0) charShapes.Add((0, 0));

            bool pageBreak = (split & 0x04) != 0 || shape.PageBreakBefore;
            if ((split & 0x08) != 0 && !inTable) blocks.Add(new FlowColumnBreak());
            var para = NewParagraph(shape, inTable);
            List<TextParagraph>? notes = null;
            double maxSize = 0;
            int nextControl = 0;

            CharShape ShapeAt(int pos)
            {
                int id = charShapes[0].Id;
                foreach (var (p, sid) in charShapes)
                {
                    if (p > pos) break;
                    id = sid;
                }

                return id < _chars.Count ? _chars[id] : s_defaultChar;
            }

            var sb = new StringBuilder();
            CharShape? runShape = null;

            void FlushRun()
            {
                if (sb.Length == 0 || runShape is null) return;
                para.Runs.Add(Run(runShape, sb.ToString()));
                sb.Clear();
            }

            void Emit(string s, int pos)
            {
                var cs = ShapeAt(pos);
                maxSize = Math.Max(maxSize, cs.Size);
                if (!ReferenceEquals(cs, runShape))
                {
                    FlushRun();
                    runShape = cs;
                }

                sb.Append(s);
            }

            void FlushParagraph()
            {
                FlushRun();
                if (para.Runs.Count == 0) return;
                blocks.Add(new FlowParagraph(para) { PageBreakBefore = pageBreak, Footnotes = notes });
                notes = null;
                pageBreak = false;
                para = NewParagraph(shape, inTable);
                para.SpaceBefore = 0;
            }

            bool hadObject = false;
            int count = text is null ? 0 : text.Length / 2;
            int ci = 0;
            while (ci < count)
            {
                char c = (char)U16(text!, ci * 2);
                if (c >= 32)
                {
                    Emit(c.ToString(), ci);
                    ci++;
                    continue;
                }

                switch (c)
                {
                    case (char)10:
                        Emit("\n", ci);
                        ci++;
                        break;
                    case (char)24:
                        Emit("-", ci);
                        ci++;
                        break;
                    case (char)30:
                        Emit(" ", ci);
                        ci++;
                        break;
                    case (char)31:
                        Emit(" ", ci);
                        ci++;
                        break;
                    case (char)9:
                        Emit("    ", ci);
                        ci += 8;
                        break;
                    case (char)4 or (char)5 or (char)6 or (char)7 or (char)8 or (char)19 or (char)20:
                        ci += 8;
                        break;
                    case (char)1 or (char)2 or (char)3 or (char)11 or (char)12 or (char)14 or (char)15 or (char)16 or (char)17 or (char)18 or (char)21 or (char)22 or (char)23:
                    {
                        if (nextControl < controls.Count)
                        {
                            var (cs, ce) = controls[nextControl++];
                            var proto = ShapeAt(ci);
                            string id = ChId(U32(recs[cs].Data, 0));
                            switch (id)
                            {
                                case "tbl ":
                                    FlushParagraph();
                                    blocks.Add(ReadTable(recs, cs, ce));
                                    hadObject = true;
                                    break;
                                case "gso ":
                                    FlushParagraph();
                                    ReadShape(recs, cs, ce, shape.Align, blocks, inTable);
                                    hadObject = true;
                                    break;
                                case "fn  " or "en  ":
                                {
                                    FlushRun();
                                    int number = ++_noteNumber;
                                    para.Runs.Add(Superscript(proto, number.ToString(CultureInfo.InvariantCulture)));
                                    int saved = _currentNote;
                                    _currentNote = number;
                                    var body = ListParagraphs(recs, cs, ce);
                                    _currentNote = saved;
                                    foreach (var np in body)
                                    {
                                        for (int k = 0; k < np.Runs.Count; k++)
                                        {
                                            if (np.Runs[k].Size > 9) np.Runs[k] = Resize(np.Runs[k], Math.Max(8, np.Runs[k].Size * 0.9));
                                        }
                                    }

                                    if (id == "fn  ") (notes ??= []).AddRange(body);
                                    else _endnotes.AddRange(body.Select(b => (FlowBlock)new FlowParagraph(b)));
                                    break;
                                }

                                case "atno":
                                {
                                    uint kind = U32(recs[cs].Data, 4) & 0xF;
                                    FlushRun();
                                    if (kind == 0) para.Runs.Add(Run(proto, FlowTokens.Page));
                                    else if (kind is 1 or 2 && _currentNote > 0) para.Runs.Add(Superscript(proto, _currentNote.ToString(CultureInfo.InvariantCulture)));
                                    else if (kind is 1 or 2) para.Runs.Add(Superscript(proto, _noteNumber.ToString(CultureInfo.InvariantCulture)));
                                    break;
                                }

                                default:
                                    ReadControl(recs, cs, ce, id, inTable, blocks);
                                    break;
                            }
                        }

                        ci += 8;
                        break;
                    }

                    default:
                        ci++;
                        break;
                }
            }

            FlushRun();
            if (shape.LineType != 0 && maxSize > 0)
            {
                // 1 fixed height, 2 extra space between lines only, 3 at least.
                double single = maxSize * 1.2, value = Pt((long)shape.LineValue);
                para.LineSpacing = shape.LineType switch
                {
                    2 => Math.Clamp((single + value) / single, 0.5, 4),
                    3 => Math.Clamp(Math.Max(1, value / single), 0.5, 4),
                    _ => Math.Clamp(value / single, 0.5, 4),
                };
            }
            if (para.Runs.Count == 0) para.EmptySize = ShapeAt(0).Size;
            if (para.Runs.Count > 0 || !hadObject)
            {
                blocks.Add(new FlowParagraph(para) { PageBreakBefore = pageBreak, Footnotes = notes });
            }
            else if (notes is not null && blocks.LastOrDefault(b => b is FlowParagraph) is FlowParagraph last)
            {
                (last.Footnotes ??= []).AddRange(notes);
            }
        }

        private static TextParagraph NewParagraph(ParaShape shape, bool inTable) => new()
        {
            Align = shape.Align,
            MarginLeft = Math.Max(0, shape.Left),
            Indent = shape.Indent,
            SpaceBefore = shape.Before,
            SpaceAfter = inTable ? Math.Min(shape.After, 2) : shape.After,
            LineSpacing = shape.LineType == 0 ? Math.Clamp(shape.LineValue / 100.0 / 1.2, 0.6, 4) : 1,
            EmptySize = 10,
        };

        private static TextRun Run(CharShape cs, string text) => new()
        {
            Text = text,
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

        private static TextRun Superscript(CharShape cs, string text) => new()
        {
            Text = text,
            Size = cs.Size,
            Bold = cs.Bold,
            Color = cs.Color,
            FontFamily = cs.Latin,
            EastAsianFontFamily = cs.Hangul,
            Baseline = 0.3,
        };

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

        /// <summary>Paragraphs of a control's list (header, footer, note): those right under it, after its LIST_HEADER.</summary>
        private List<TextParagraph> ListParagraphs(List<Rec> recs, int ctrl, int end)
        {
            var inner = new List<FlowBlock>();
            ReadParagraphs(recs, ctrl + 1, end, recs[ctrl].Level + 1, inner, inTable: true);
            return inner.OfType<FlowParagraph>().Select(fp => fp.Paragraph).ToList();
        }

        private void ReadControl(List<Rec> recs, int ctrl, int end, string id, bool inTable, List<FlowBlock> blocks)
        {
            var d = recs[ctrl].Data;
            switch (id)
            {
                case "secd":
                    for (int i = ctrl + 1; i < end; i++)
                    {
                        if (recs[i].Tag == TagPageDef)
                        {
                            ReadPage(recs[i].Data);
                            break;
                        }
                    }

                    break;

                case "cold" when !inTable:
                {
                    ushort flags = U16(d, 4);
                    int columns = Math.Max(1, (flags >> 2) & 0xFF);
                    blocks.Add(new FlowColumns { Count = columns, Gap = Pt(U16(d, 6)) });
                    break;
                }

                case "head" or "foot":
                {
                    uint places = U32(d, 4) & 3;
                    var target = id == "head" ? _doc.Header : _doc.Footer;
                    if (places == 1 || target.Count > 0) break;
                    target.AddRange(ListParagraphs(recs, ctrl, end));
                    break;
                }

                case "pgnp":
                {
                    uint flags = U32(d, 4);
                    _doc.PageNumber = ((flags >> 8) & 0xF) switch
                    {
                        1 => PageNumberPosition.TopLeft,
                        2 => PageNumberPosition.TopCenter,
                        3 or 7 or 9 => PageNumberPosition.TopRight,
                        4 => PageNumberPosition.BottomLeft,
                        5 => PageNumberPosition.BottomCenter,
                        6 or 8 or 10 => PageNumberPosition.BottomRight,
                        _ => PageNumberPosition.None,
                    };

                    // WCHAR user symbol, prefix, suffix, dash.
                    char dash = (char)U16(d, 14);
                    _doc.PageNumberFormat = dash >= 32 ? $"{dash} {{0}} {dash}" : "{0}";
                    break;
                }
            }
        }

        private void ReadPage(byte[] d)
        {
            if (_pageSet) return;
            double w = Pt(U32(d, 0)), h = Pt(U32(d, 4));
            if (w <= 0 || h <= 0) return;
            if ((U32(d, 36) & 1) != 0 && w < h) (w, h) = (h, w);
            _doc.PageWidth = w;
            _doc.PageHeight = h;
            _doc.MarginLeft = Pt(U32(d, 8)) + Pt(U32(d, 32));
            _doc.MarginRight = Pt(U32(d, 12));
            _doc.HeaderTop = Pt(U32(d, 16));
            _doc.MarginTop = Pt(U32(d, 16)) + Pt(U32(d, 24));
            _doc.FooterBottom = Pt(U32(d, 20));
            _doc.MarginBottom = Pt(U32(d, 20)) + Pt(U32(d, 28));
            _pageSet = true;
        }

        // ---- Objects ------------------------------------------------------------

        /// <summary>The common object header after the control id: flags, offsets, size.</summary>
        private static (bool Floating, bool Behind, FlowAnchor V, FlowAnchor H, double X, double Y, double W, double Ht, TextAlign Align) Common(byte[] d, TextAlign paragraphAlign)
        {
            uint flags = U32(d, 4);
            bool inline = (flags & 1) != 0;
            int flow = (int)((flags >> 21) & 7);
            static FlowAnchor V(uint v) => v switch { 0 => FlowAnchor.Paper, 1 => FlowAnchor.Page, _ => FlowAnchor.Paragraph };
            static FlowAnchor H(uint v) => v switch { 0 => FlowAnchor.Paper, 1 => FlowAnchor.Page, _ => FlowAnchor.Paragraph };
            var align = inline ? paragraphAlign : ((flags >> 10) & 7) switch
            {
                1 => TextAlign.Center,
                2 or 4 => TextAlign.Right,
                _ => TextAlign.Left,
            };
            return (
                !inline && flow is 2 or 3,
                flow == 2,
                V((flags >> 3) & 3),
                H((flags >> 8) & 3),
                inline ? 0 : Pt(I32(d, 12)),
                inline ? 0 : Pt(I32(d, 8)),
                Pt(U32(d, 16)),
                Pt(U32(d, 20)),
                align);
        }

        private void ReadShape(List<Rec> recs, int ctrl, int end, TextAlign paragraphAlign, List<FlowBlock> blocks, bool inTable)
        {
            var c = Common(recs[ctrl].Data, paragraphAlign);
            if (c.W <= 0 || c.Ht <= 0) return;

            int picture = -1;
            var lists = new List<int>();
            for (int i = ctrl + 1; i < end; i++)
            {
                if (recs[i].Tag == TagShapePicture && picture < 0) picture = i;
                else if (recs[i].Tag == TagListHeader) lists.Add(i);
            }

            if (picture >= 0)
            {
                // Border line (12 bytes), image rect (32), crop (16), padding (8), then brightness, contrast, effect, BinData id.
                int binId = U16(recs[picture].Data, 71);
                if (!_bins.TryGetValue(binId, out var bin)) return;
                if (c.Floating)
                {
                    blocks.Add(new FlowBox { MediaPath = bin.Stream, Width = c.W, Height = c.Ht, Floating = true, Behind = c.Behind, VerticalAnchor = c.V, HorizontalAnchor = c.H, X = c.X, Y = c.Y, Align = c.Align });
                }
                else
                {
                    blocks.Add(new FlowImage { MediaPath = bin.Stream, Width = c.W, Height = c.Ht, Align = c.Align });
                }

                return;
            }

            if (lists.Count == 0) return;

            if (lists.Count > 1 || inTable)
            {
                // Grouped text boxes: show their text in place.
                foreach (int li in lists)
                {
                    int stop = SubtreeEnd(recs, li, end);
                    int next = lists.FirstOrDefault(x => x > li, end);
                    ReadParagraphs(recs, li + 1, Math.Max(stop, next), recs[li].Level, blocks, inTable);
                }

                return;
            }

            // A single text box: its paragraphs follow the LIST_HEADER at the same level.
            var body = new TextBody { InsetLeft = 2.8, InsetRight = 2.8, InsetTop = 1.4, InsetBottom = 1.4 };
            var inner = new List<FlowBlock>();
            ReadParagraphs(recs, lists[0] + 1, end, recs[lists[0]].Level, inner, inTable: true);
            body.Paragraphs.AddRange(inner.OfType<FlowParagraph>().Select(fp => fp.Paragraph));
            blocks.Add(new FlowBox
            {
                Text = body,
                Width = c.W,
                Height = c.Ht,
                Floating = c.Floating,
                Behind = c.Behind,
                VerticalAnchor = c.V,
                HorizontalAnchor = c.H,
                X = c.X,
                Y = c.Y,
                Align = c.Align,
            });
        }

        private FlowTable ReadTable(List<Rec> recs, int ctrl, int end)
        {
            var table = new FlowTable();
            int cols = 0, rows = 0;
            var cells = new List<(int Col, int Row, int ColSpan, int RowSpan, double W, double H, int BorderFill, int VAlign, int Start, int Stop)>();
            var headers = new List<int>();
            for (int i = ctrl + 1; i < end; i++)
            {
                if (recs[i].Level != recs[ctrl].Level + 1) continue;
                if (recs[i].Tag == TagTable)
                {
                    rows = U16(recs[i].Data, 4);
                    cols = U16(recs[i].Data, 6);
                }
                else if (recs[i].Tag == TagListHeader)
                {
                    headers.Add(i);
                }
            }

            for (int h = 0; h < headers.Count; h++)
            {
                int at = headers[h];
                int stop = h + 1 < headers.Count ? headers[h + 1] : end;
                var d = recs[at].Data;

                // UINT16 paragraphs, UINT16 ?, UINT32 flags, then the cell: col, row, colspan, rowspan, width, height, padding[4], borderfill.
                cells.Add((U16(d, 8), U16(d, 10), Math.Max(1, (int)U16(d, 12)), Math.Max(1, (int)U16(d, 14)), Pt(U32(d, 16)), Pt(U32(d, 20)), U16(d, 32), (int)((U32(d, 4) >> 5) & 3), at + 1, stop));
            }

            if (cols <= 0) cols = cells.Count == 0 ? 1 : cells.Max(x => x.Col + x.ColSpan);
            if (rows <= 0) rows = cells.Count == 0 ? 0 : cells.Max(x => x.Row + x.RowSpan);

            var widths = new double[cols];
            foreach (var cell in cells.Where(x => x.ColSpan == 1 && x.Col < cols))
            {
                if (widths[cell.Col] == 0) widths[cell.Col] = cell.W;
            }

            // Columns only covered by spans: share the span's width.
            foreach (var cell in cells.Where(x => x.ColSpan > 1 && x.Col < cols))
            {
                var missing = Enumerable.Range(cell.Col, Math.Min(cell.ColSpan, cols - cell.Col)).Where(k => widths[k] == 0).ToList();
                double known = Enumerable.Range(cell.Col, Math.Min(cell.ColSpan, cols - cell.Col)).Sum(k => widths[k]);
                foreach (int k in missing) widths[k] = Math.Max(5, (cell.W - known) / missing.Count);
            }

            double fallback = widths.Where(w => w > 0).DefaultIfEmpty(60).Average();
            table.Columns.AddRange(widths.Select(w => w > 0 ? w : fallback));

            var covered = new HashSet<(int Row, int Col)>();
            foreach (var cell in cells)
            {
                for (int r = 0; r < cell.RowSpan; r++)
                {
                    for (int k = 0; k < cell.ColSpan; k++)
                    {
                        if (r > 0 || k > 0) covered.Add((cell.Row + r, cell.Col + k));
                    }
                }
            }

            int level = recs[ctrl].Level + 1;
            for (int r = 0; r < rows; r++)
            {
                var row = new FlowRow();
                var byCol = cells.Where(x => x.Row == r).ToDictionary(x => x.Col);
                for (int col = 0; col < cols;)
                {
                    if (byCol.TryGetValue(col, out var src))
                    {
                        var bf = src.BorderFill - 1;
                        var cell = new FlowCell
                        {
                            GridSpan = src.ColSpan,
                            RowSpan = src.RowSpan,
                            Fill = bf >= 0 && bf < _borderFills.Count ? _borderFills[bf].Fill : null,
                            Borders = bf >= 0 && bf < _borderFills.Count ? _borderFills[bf].Borders : null,
                            Anchor = src.VAlign switch { 1 => TextAnchor.Middle, 2 => TextAnchor.Bottom, _ => TextAnchor.Top },
                        };
                        var inner = new List<FlowBlock>();
                        ReadParagraphs(recs, src.Start, src.Stop, level, inner, inTable: true);
                        foreach (var b in inner)
                        {
                            if (b is FlowParagraph fp) cell.Paragraphs.Add(fp.Paragraph);
                            else if (b is FlowTable nested) cell.Paragraphs.AddRange(Flatten(nested));
                        }

                        if (src.RowSpan == 1) row.MinHeight = Math.Max(row.MinHeight, src.H);
                        row.Cells.Add(cell);
                        col += src.ColSpan;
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

        /// <summary>A table inside a cell becomes one line per row.</summary>
        private static IEnumerable<TextParagraph> Flatten(FlowTable nested)
        {
            foreach (var nrow in nested.Rows)
            {
                var line = new TextParagraph { EmptySize = 10 };
                foreach (var ncell in nrow.Cells)
                {
                    foreach (var np in ncell.Paragraphs) line.Runs.AddRange(np.Runs.Select(x => x.WithText(x.Text + " ")));
                }

                yield return line;
            }
        }
    }
}
