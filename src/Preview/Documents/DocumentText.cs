using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace Preview.Documents;

/// <summary>
/// Pulls plain text out of documents without any Office / Hancom software:
/// .docx, .pptx, .xlsx (Office Open XML), .hwpx (OWPML) and .hwp (HWP 5.0).
/// Used when no Windows preview handler is installed for the type.
/// </summary>
public static partial class DocumentText
{
    private const int MaxChars = 4_000_000;
    private const int MaxRowsPerSheet = 5_000;

    public static bool CanExtract(string path) => Path.GetExtension(path).ToLowerInvariant() is
        ".docx" or ".docm" or ".dotx" or ".pptx" or ".pptm" or ".ppsx" or ".xlsx" or ".xlsm" or ".hwpx" or ".hwp";

    public static string Extract(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".docx" or ".docm" or ".dotx" => FromZip(path, zip => XmlText(zip, "word/document.xml")),
            ".pptx" or ".pptm" or ".ppsx" => FromZip(path, Slides),
            ".xlsx" or ".xlsm" => FromZip(path, Sheets),
            ".hwpx" => FromZip(path, HwpxSections),
            ".hwp" => Hwp(path),
            _ => throw new NotSupportedException("이 형식은 텍스트를 뽑을 수 없어요."),
        };
    }

    // ---- Office Open XML / OWPML -----------------------------------------

    private static string FromZip(string path, Func<ZipArchive, string> read)
    {
        using var zip = ZipFile.OpenRead(path);
        return read(zip);
    }

    private static IEnumerable<ZipArchiveEntry> Numbered(ZipArchive zip, Regex pattern) =>
        zip.Entries
            .Select(e => (Entry: e, Match: pattern.Match(e.FullName)))
            .Where(x => x.Match.Success)
            .OrderBy(x => int.Parse(x.Match.Groups[1].Value))
            .Select(x => x.Entry);

    private static string Slides(ZipArchive zip)
    {
        var sb = new StringBuilder();
        int n = 0;
        foreach (var entry in Numbered(zip, SlidePattern()))
        {
            sb.Append("──────── 슬라이드 ").Append(++n).AppendLine(" ────────");
            using var s = entry.Open();
            AppendXmlText(s, sb, "p", "t", "tab", "br");
            sb.AppendLine();
            if (sb.Length > MaxChars) break;
        }

        return sb.ToString();
    }

    private static string HwpxSections(ZipArchive zip)
    {
        var sb = new StringBuilder();
        foreach (var entry in Numbered(zip, HwpxSectionPattern()))
        {
            using var s = entry.Open();
            AppendXmlText(s, sb, "p", "t", "tab", "lineBreak");
            if (sb.Length > MaxChars) break;
        }

        return sb.ToString();
    }

    private static string XmlText(ZipArchive zip, string entryName)
    {
        var entry = zip.GetEntry(entryName) ?? throw new InvalidDataException("문서 본문을 찾을 수 없어요.");
        var sb = new StringBuilder();
        using var s = entry.Open();
        AppendXmlText(s, sb, "p", "t", "tab", "br");
        return sb.ToString();
    }

    /// <summary>Collects text inside &lt;t&gt; elements, newline at the end of each paragraph.</summary>
    private static void AppendXmlText(Stream stream, StringBuilder sb, string paragraph, string text, string tab, string lineBreak)
    {
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, IgnoreComments = true });
        int inText = 0;
        while (reader.Read() && sb.Length < MaxChars)
        {
            switch (reader.NodeType)
            {
                case XmlNodeType.Element when reader.LocalName == text:
                    if (!reader.IsEmptyElement) inText++;
                    break;
                case XmlNodeType.Element when reader.LocalName == tab:
                    sb.Append('\t');
                    break;
                case XmlNodeType.Element when reader.LocalName == lineBreak:
                    sb.Append('\n');
                    break;
                case XmlNodeType.EndElement when reader.LocalName == text:
                    if (inText > 0) inText--;
                    break;
                case XmlNodeType.EndElement when reader.LocalName == paragraph:
                    sb.Append('\n');
                    break;
                case XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace when inText > 0:
                    sb.Append(reader.Value);
                    break;
            }
        }
    }

    private static string Sheets(ZipArchive zip)
    {
        var shared = new List<string>();
        if (zip.GetEntry("xl/sharedStrings.xml") is { } sst)
        {
            using var s = sst.Open();
            using var reader = XmlReader.Create(s, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            StringBuilder? current = null;
            int inT = 0;
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "si") current = new StringBuilder();
                else if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "t" && !reader.IsEmptyElement) inT++;
                else if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "t") inT = Math.Max(0, inT - 1);
                else if (reader.NodeType is XmlNodeType.Text or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace && inT > 0) current?.Append(reader.Value);
                else if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "si" && current is not null) shared.Add(current.ToString());
            }
        }

        var names = new List<string>();
        if (zip.GetEntry("xl/workbook.xml") is { } wb)
        {
            using var s = wb.Open();
            using var reader = XmlReader.Create(s, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "sheet") names.Add(reader.GetAttribute("name") ?? string.Empty);
            }
        }

        var sb = new StringBuilder();
        int index = 0;
        foreach (var entry in Numbered(zip, SheetPattern()))
        {
            string title = index < names.Count ? names[index] : $"시트 {index + 1}";
            index++;
            sb.Append("──────── ").Append(title).AppendLine(" ────────");
            using var s = entry.Open();
            using var reader = XmlReader.Create(s, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            int rows = 0;
            string? type = null;
            bool firstCell = true;
            bool inValue = false;
            var value = new StringBuilder();
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element)
                {
                    switch (reader.LocalName)
                    {
                        case "row":
                            firstCell = true;
                            break;
                        case "c":
                            type = reader.GetAttribute("t");
                            value.Clear();
                            break;
                        case "v" or "t" when !reader.IsEmptyElement:
                            inValue = true;
                            break;
                    }
                }
                else if (reader.NodeType == XmlNodeType.EndElement)
                {
                    switch (reader.LocalName)
                    {
                        case "v" or "t":
                            inValue = false;
                            break;
                        case "c":
                            if (!firstCell) sb.Append('\t');
                            firstCell = false;
                            string v = value.ToString();
                            if (type == "s" && int.TryParse(v, out int i) && i >= 0 && i < shared.Count) v = shared[i];
                            sb.Append(v.Replace('\n', ' '));
                            break;
                        case "row":
                            sb.Append('\n');
                            rows++;
                            break;
                    }
                }
                else if (inValue && reader.NodeType is XmlNodeType.Text or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace)
                {
                    value.Append(reader.Value);
                }

                if (rows >= MaxRowsPerSheet)
                {
                    sb.AppendLine($"… (앞 {MaxRowsPerSheet:N0}행만 표시)");
                    break;
                }
            }

            sb.AppendLine();
            if (sb.Length > MaxChars) break;
        }

        return sb.ToString();
    }

    [GeneratedRegex(@"^ppt/slides/slide(\d+)\.xml$", RegexOptions.IgnoreCase)]
    private static partial Regex SlidePattern();

    [GeneratedRegex(@"^xl/worksheets/sheet(\d+)\.xml$", RegexOptions.IgnoreCase)]
    private static partial Regex SheetPattern();

    [GeneratedRegex(@"^Contents/section(\d+)\.xml$", RegexOptions.IgnoreCase)]
    private static partial Regex HwpxSectionPattern();

    [GeneratedRegex(@"^BodyText/Section(\d+)$", RegexOptions.IgnoreCase)]
    private static partial Regex HwpSectionPattern();

    // ---- HWP 5.0 (binary) --------------------------------------------------

    private const int HwpTagParaText = 0x10 + 51;

    private static string Hwp(string path)
    {
        var cfb = new CompoundFile(File.ReadAllBytes(path));
        byte[] header = cfb.ReadStream("FileHeader") ?? throw new InvalidDataException("한글 문서가 아니에요.");
        if (header.Length < 40 || !Encoding.ASCII.GetString(header, 0, 17).StartsWith("HWP Document File", StringComparison.Ordinal))
        {
            throw new InvalidDataException("한글 5.0 문서가 아니에요.");
        }

        uint props = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(36));
        bool compressed = (props & 1) != 0;
        bool encrypted = (props & 2) != 0;
        bool distribution = (props & 4) != 0;

        if (encrypted || distribution)
        {
            // The body is encrypted; the preview text stream is the most we can show.
            string note = encrypted ? "(암호가 걸린 문서라 앞부분 미리보기 텍스트만 보여요)" : "(배포용 문서라 앞부분 미리보기 텍스트만 보여요)";
            return note + "\n\n" + PreviewText(cfb);
        }

        var sb = new StringBuilder();
        var sections = cfb.StreamNames
            .Select(n => (Name: n, Match: HwpSectionPattern().Match(n)))
            .Where(x => x.Match.Success)
            .OrderBy(x => int.Parse(x.Match.Groups[1].Value))
            .Select(x => x.Name);

        foreach (string name in sections)
        {
            byte[] data = cfb.ReadStream(name) ?? [];
            if (compressed) data = Inflate(data);
            AppendHwpRecords(data, sb);
            if (sb.Length > MaxChars) break;
        }

        return sb.Length > 0 ? sb.ToString() : PreviewText(cfb);
    }

    private static string PreviewText(CompoundFile cfb)
    {
        byte[]? prv = cfb.ReadStream("PrvText");
        return prv is null ? string.Empty : Encoding.Unicode.GetString(prv, 0, prv.Length & ~1).TrimEnd('\0');
    }

    private static byte[] Inflate(byte[] data)
    {
        using var input = new MemoryStream(data);
        using var deflate = new DeflateStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        deflate.CopyTo(output);
        return output.ToArray();
    }

    private static void AppendHwpRecords(byte[] data, StringBuilder sb)
    {
        int pos = 0;
        while (pos + 4 <= data.Length)
        {
            uint h = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos));
            pos += 4;
            int tag = (int)(h & 0x3FF);
            int size = (int)(h >> 20);
            if (size == 0xFFF)
            {
                if (pos + 4 > data.Length) break;
                size = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos));
                pos += 4;
            }

            if (size < 0 || pos + size > data.Length) break;
            if (tag == HwpTagParaText) AppendParaText(data.AsSpan(pos, size), sb);
            pos += size;
        }
    }

    /// <summary>
    /// Paragraph text is UTF-16 with embedded control codes (HWP 5.0 spec, table 6):
    /// "char" controls take 1 WCHAR, "inline" and "extended" controls take 8.
    /// </summary>
    private static void AppendParaText(ReadOnlySpan<byte> bytes, StringBuilder sb)
    {
        int count = bytes.Length / 2;
        int i = 0;
        while (i < count)
        {
            char c = (char)BinaryPrimitives.ReadUInt16LittleEndian(bytes[(i * 2)..]);
            if (c >= 32)
            {
                sb.Append(c);
                i++;
                continue;
            }

            switch (c)
            {
                case '\0' or (char)13 or (char)25 or (char)26 or (char)27 or (char)28 or (char)29:
                    i++;
                    break;
                case (char)10:
                    sb.Append('\n');
                    i++;
                    break;
                case (char)24:
                    sb.Append('-');
                    i++;
                    break;
                case (char)30 or (char)31:
                    sb.Append(' ');
                    i++;
                    break;
                case (char)9:
                    sb.Append('\t');
                    i += 8;
                    break;
                default:
                    i += 8;
                    break;
            }
        }

        sb.Append('\n');
    }
}
