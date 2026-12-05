using System.Text;

namespace Preview.Text;

public sealed record TextContent(string Text, string EncodingName, bool Truncated, long FileSize)
{
    /// <summary>Encoding to save with, so an edited file keeps its original encoding (and BOM).</summary>
    public Encoding SaveEncoding { get; init; } = new UTF8Encoding(false);
}

/// <summary>Reads a text file and works out its encoding: BOM, then strict UTF-8, then Korean CP949 (EUC-KR).</summary>
public static class TextLoader
{
    /// <summary>Larger files are shown partially; a TextBox becomes sluggish beyond this.</summary>
    public const int MaxBytes = 8 * 1024 * 1024;

    static TextLoader()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public static async Task<TextContent> LoadAsync(string path)
    {
        long size = new FileInfo(path).Length;
        int toRead = (int)Math.Min(size, MaxBytes);
        byte[] bytes = new byte[toRead];
        await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, useAsync: true))
        {
            int read = 0;
            while (read < toRead)
            {
                int n = await stream.ReadAsync(bytes.AsMemory(read, toRead - read));
                if (n == 0) break;
                read += n;
            }

            if (read < toRead) Array.Resize(ref bytes, read);
        }

        bool truncated = size > bytes.Length;
        var (text, name) = Decode(bytes, truncated);
        Encoding save = name switch
        {
            "UTF-8 (BOM)" => new UTF8Encoding(true),
            "UTF-16 LE" => new UnicodeEncoding(false, true),
            "UTF-16 BE" => new UnicodeEncoding(true, true),
            "EUC-KR (CP949)" => Encoding.GetEncoding(949),
            _ => new UTF8Encoding(false),
        };
        return new TextContent(text, name, truncated, size) { SaveEncoding = save };
    }

    private static (string Text, string Name) Decode(byte[] bytes, bool truncated)
    {
        ReadOnlySpan<byte> span = bytes;
        if (span.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF])) return (Encoding.UTF8.GetString(span[3..]), "UTF-8 (BOM)");
        if (span.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE])) return (Encoding.Unicode.GetString(span[2..(2 + ((span.Length - 2) & ~1))]), "UTF-16 LE");
        if (span.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF])) return (Encoding.BigEndianUnicode.GetString(span[2..(2 + ((span.Length - 2) & ~1))]), "UTF-16 BE");

        var strictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        // If we cut the file, the last character may be split; try dropping up to 3 trailing bytes.
        for (int trim = 0; trim <= (truncated ? 3 : 0) && trim < span.Length + 1; trim++)
        {
            try
            {
                return (strictUtf8.GetString(span[..(span.Length - trim)]), "UTF-8");
            }
            catch (DecoderFallbackException)
            {
            }
        }

        return (Encoding.GetEncoding(949).GetString(span), "EUC-KR (CP949)");
    }
}
