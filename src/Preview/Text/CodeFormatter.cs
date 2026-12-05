using System.Text;
using System.Text.Json;
using System.Xml;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Preview.Text;

/// <summary>
/// XML and JSON shown like a code editor: tidy indentation and colors for tags, attributes,
/// values, comments, keys, strings and numbers. The text stays selectable.
/// </summary>
public static class CodeFormatter
{
    /// <summary>Above this the colored view gets slow; such files are only re-indented.</summary>
    public const int MaxColoredChars = 400_000;

    private enum Token { Plain, Punctuation, Name, AttrName, AttrValue, Comment, Text, Key, String, Number, Keyword }

    public static bool CanFormat(string path) => Path.GetExtension(path).ToLowerInvariant() is
        ".xml" or ".xaml" or ".csproj" or ".props" or ".targets" or ".config" or ".svg" or ".resx" or ".plist" or ".xsd" or ".xsl" or ".xslt"
        or ".json" or ".jsonc" or ".geojson";

    public static bool IsJson(string path) => Path.GetExtension(path).ToLowerInvariant() is ".json" or ".jsonc" or ".geojson";

    /// <summary>Re-indents the document. Returns the original text if it doesn't parse.</summary>
    public static (string Text, string? Error) Indent(string text, bool json)
    {
        try
        {
            return (json ? IndentJson(text) : IndentXml(text), null);
        }
        catch (Exception ex)
        {
            return (text, ex.Message);
        }
    }

    private static string IndentXml(string text)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, IgnoreWhitespace = true };
        using var reader = XmlReader.Create(new StringReader(text), settings);
        var sb = new StringBuilder(text.Length + text.Length / 4);
        var writerSettings = new XmlWriterSettings
        {
            Indent = true,
            IndentChars = "  ",
            NewLineChars = "\n",
            NewLineHandling = NewLineHandling.Replace,
            OmitXmlDeclaration = !text.TrimStart().StartsWith("<?xml", StringComparison.Ordinal),
            ConformanceLevel = ConformanceLevel.Auto,
        };
        using (var writer = XmlWriter.Create(sb, writerSettings))
        {
            writer.WriteNode(reader, defattr: true);
        }

        string result = sb.ToString();
        // XmlWriter writes encoding="utf-16" for a StringBuilder; keep what the file said.
        int declEnd = result.StartsWith("<?xml", StringComparison.Ordinal) ? result.IndexOf("?>", StringComparison.Ordinal) : -1;
        if (declEnd > 0)
        {
            int origEnd = text.IndexOf("?>", StringComparison.Ordinal);
            if (origEnd > 0) result = text[..(origEnd + 2)].Trim() + result[(declEnd + 2)..];
        }

        return result;
    }

    private static string IndentJson(string text)
    {
        var options = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
        using var doc = JsonDocument.Parse(text, options);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            doc.WriteTo(writer);
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>Builds a colored, selectable view of already indented text.</summary>
    public static RichTextBlock Colorize(string text, bool json, bool dark, FontFamily font, double fontSize)
    {
        var block = new RichTextBlock
        {
            FontFamily = font,
            FontSize = fontSize,
            IsTextSelectionEnabled = true,
            TextWrapping = TextWrapping.NoWrap,
        };
        var paragraph = new Paragraph();
        block.Blocks.Add(paragraph);

        var brushes = new Dictionary<Token, Brush?>();
        Brush? BrushFor(Token token)
        {
            if (brushes.TryGetValue(token, out var b)) return b;
            Color? c = token switch
            {
                Token.Punctuation => dark ? Rgb(0x80, 0x80, 0x80) : Rgb(0x80, 0x00, 0x00),
                Token.Name => dark ? Rgb(0x56, 0x9C, 0xD6) : Rgb(0xA3, 0x15, 0x15),
                Token.AttrName => dark ? Rgb(0x9C, 0xDC, 0xFE) : Rgb(0xE5, 0x00, 0x00),
                Token.AttrValue => dark ? Rgb(0xCE, 0x91, 0x78) : Rgb(0x00, 0x00, 0xFF),
                Token.Comment => dark ? Rgb(0x6A, 0x99, 0x55) : Rgb(0x00, 0x80, 0x00),
                Token.Key => dark ? Rgb(0x9C, 0xDC, 0xFE) : Rgb(0x04, 0x51, 0xA5),
                Token.String => dark ? Rgb(0xCE, 0x91, 0x78) : Rgb(0xA3, 0x15, 0x15),
                Token.Number => dark ? Rgb(0xB5, 0xCE, 0xA8) : Rgb(0x09, 0x86, 0x58),
                Token.Keyword => dark ? Rgb(0x56, 0x9C, 0xD6) : Rgb(0x00, 0x00, 0xFF),
                _ => null,
            };
            b = c is { } color ? new SolidColorBrush(color) : null;
            brushes[token] = b;
            return b;
        }

        void Emit(string s, Token token)
        {
            if (s.Length == 0) return;
            // RichTextBlock wants explicit line breaks.
            int start = 0;
            while (true)
            {
                int nl = s.IndexOf('\n', start);
                string part = (nl < 0 ? s[start..] : s[start..nl]).TrimEnd('\r');
                if (part.Length > 0)
                {
                    var run = new Run { Text = part };
                    if (BrushFor(token) is { } brush) run.Foreground = brush;
                    paragraph.Inlines.Add(run);
                }

                if (nl < 0) break;
                paragraph.Inlines.Add(new LineBreak());
                start = nl + 1;
            }
        }

        if (json) TokenizeJson(text, Emit);
        else TokenizeXml(text, Emit);
        return block;
    }

    private static Color Rgb(byte r, byte g, byte b) => ColorHelper.FromArgb(255, r, g, b);

    private static void TokenizeXml(string s, Action<string, Token> emit)
    {
        int i = 0;
        while (i < s.Length)
        {
            if (s[i] != '<')
            {
                int next = s.IndexOf('<', i);
                if (next < 0) next = s.Length;
                emit(s[i..next], Token.Text);
                i = next;
                continue;
            }

            if (s.AsSpan(i).StartsWith("<!--"))
            {
                int end = s.IndexOf("-->", i + 4, StringComparison.Ordinal);
                end = end < 0 ? s.Length : end + 3;
                emit(s[i..end], Token.Comment);
                i = end;
                continue;
            }

            if (s.AsSpan(i).StartsWith("<![CDATA["))
            {
                int end = s.IndexOf("]]>", i, StringComparison.Ordinal);
                end = end < 0 ? s.Length : end + 3;
                emit("<![CDATA[", Token.Punctuation);
                emit(s[(i + 9)..Math.Max(i + 9, end - 3)], Token.Text);
                if (end - 3 > i + 9) emit("]]>", Token.Punctuation);
                i = end;
                continue;
            }

            // A tag: punctuation, name, attributes.
            int j = i + 1;
            while (j < s.Length && s[j] is '/' or '?' or '!') j++;
            emit(s[i..j], Token.Punctuation);
            int nameStart = j;
            while (j < s.Length && !char.IsWhiteSpace(s[j]) && s[j] is not ('>' or '/' or '?')) j++;
            emit(s[nameStart..j], Token.Name);

            while (j < s.Length && s[j] != '>')
            {
                char c = s[j];
                if (char.IsWhiteSpace(c))
                {
                    int ws = j;
                    while (j < s.Length && char.IsWhiteSpace(s[j])) j++;
                    emit(s[ws..j], Token.Plain);
                }
                else if (c is '"' or '\'')
                {
                    int end = s.IndexOf(c, j + 1);
                    end = end < 0 ? s.Length : end + 1;
                    emit(s[j..end], Token.AttrValue);
                    j = end;
                }
                else if (c is '=' or '/' or '?')
                {
                    emit(c.ToString(), Token.Punctuation);
                    j++;
                }
                else
                {
                    int a = j;
                    while (j < s.Length && !char.IsWhiteSpace(s[j]) && s[j] is not ('=' or '>' or '/' or '"' or '\'')) j++;
                    emit(s[a..j], Token.AttrName);
                }
            }

            if (j < s.Length)
            {
                emit(">", Token.Punctuation);
                j++;
            }

            i = j;
        }
    }

    private static void TokenizeJson(string s, Action<string, Token> emit)
    {
        int i = 0;
        while (i < s.Length)
        {
            char c = s[i];
            if (c == '"')
            {
                int j = i + 1;
                while (j < s.Length && s[j] != '"')
                {
                    if (s[j] == '\\') j++;
                    j++;
                }

                j = Math.Min(s.Length, j + 1);
                // A string followed by ':' is a key.
                int k = j;
                while (k < s.Length && s[k] is ' ' or '\t') k++;
                emit(s[i..j], k < s.Length && s[k] == ':' ? Token.Key : Token.String);
                i = j;
            }
            else if (c == '-' || char.IsDigit(c))
            {
                int j = i + 1;
                while (j < s.Length && (char.IsDigit(s[j]) || s[j] is '.' or 'e' or 'E' or '+' or '-')) j++;
                emit(s[i..j], Token.Number);
                i = j;
            }
            else if (char.IsLetter(c))
            {
                int j = i;
                while (j < s.Length && char.IsLetter(s[j])) j++;
                emit(s[i..j], Token.Keyword);
                i = j;
            }
            else if (c is '/' && i + 1 < s.Length && s[i + 1] is '/' or '*')
            {
                int end = s[i + 1] == '/' ? s.IndexOf('\n', i) : s.IndexOf("*/", i + 2, StringComparison.Ordinal) + 2;
                if (end <= i) end = s.Length;
                emit(s[i..end], Token.Comment);
                i = end;
            }
            else
            {
                int j = i;
                while (j < s.Length && s[j] is not ('"' or '-' or '/') && !char.IsLetterOrDigit(s[j])) j++;
                if (j == i) j++;
                emit(s[i..j], Token.Punctuation);
                i = j;
            }
        }
    }
}
