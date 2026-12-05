namespace Preview.Viewer;

/// <summary>
/// Camera RAW support without a RAW codec: almost every RAW file carries a full-size
/// JPEG made by the camera. This finds the largest one and the RAW's orientation.
/// </summary>
public static class RawPreview
{
    public static readonly string[] Extensions =
    [
        ".dng", ".cr2", ".cr3", ".crw", ".nef", ".nrw", ".arw", ".srf", ".sr2", ".orf", ".rw2", ".raf",
        ".pef", ".srw", ".x3f", ".3fr", ".iiq", ".rwl", ".erf", ".mrw", ".kdc", ".dcr", ".mef", ".mos",
    ];

    private static readonly HashSet<string> s_extensions = new(Extensions, StringComparer.OrdinalIgnoreCase);

    public static bool IsRaw(string path) => s_extensions.Contains(Path.GetExtension(path));

    /// <summary>The largest embedded JPEG, or null.</summary>
    public static byte[]? ExtractJpeg(byte[] data)
    {
        int bestStart = -1, bestLength = 0;
        for (int i = 0; i + 3 < data.Length; i++)
        {
            if (data[i] != 0xFF || data[i + 1] != 0xD8 || data[i + 2] != 0xFF) continue;
            int end = FindJpegEnd(data, i);
            if (end > i && end - i > bestLength)
            {
                bestStart = i;
                bestLength = end - i;
            }

            if (end > i) i = end - 1; // skip the JPEG we just measured (thumbnails live inside EXIF of bigger ones too)
        }

        return bestStart < 0 || bestLength < 1024 ? null : data.AsSpan(bestStart, bestLength).ToArray();
    }

    /// <summary>Walks JPEG segments from SOI to EOI; returns the index after EOI, or -1.</summary>
    private static int FindJpegEnd(byte[] d, int start)
    {
        int i = start + 2;
        while (i + 4 <= d.Length)
        {
            if (d[i] != 0xFF) return -1;
            byte marker = d[i + 1];
            if (marker == 0xFF) { i++; continue; }
            if (marker == 0xD9) return i + 2;
            if (marker is >= 0xD0 and <= 0xD7 or 0x01) { i += 2; continue; }
            int len = (d[i + 2] << 8) | d[i + 3];
            if (len < 2) return -1;
            i += 2 + len;
            if (marker == 0xDA)
            {
                // Entropy-coded data: runs until a marker that isn't stuffing or a restart.
                while (i + 1 < d.Length)
                {
                    if (d[i] == 0xFF && d[i + 1] != 0x00 && d[i + 1] is not (>= 0xD0 and <= 0xD7)) break;
                    i++;
                }
            }
        }

        return -1;
    }

    /// <summary>EXIF orientation (1–8) from a TIFF-based RAW's first IFD, or 1.</summary>
    public static int ReadOrientation(byte[] d)
    {
        try
        {
            if (d.Length < 16) return 1;
            bool le = d[0] == 'I' && d[1] == 'I';
            bool be = d[0] == 'M' && d[1] == 'M';
            if (!le && !be) return 1;
            int U16(int o) => le ? d[o] | (d[o + 1] << 8) : (d[o] << 8) | d[o + 1];
            int U32(int o) => le ? d[o] | (d[o + 1] << 8) | (d[o + 2] << 16) | (d[o + 3] << 24) : (d[o] << 24) | (d[o + 1] << 16) | (d[o + 2] << 8) | d[o + 3];
            int ifd = U32(4);
            if (ifd <= 0 || ifd + 2 > d.Length) return 1;
            int count = U16(ifd);
            for (int k = 0; k < count; k++)
            {
                int e = ifd + 2 + k * 12;
                if (e + 12 > d.Length) break;
                if (U16(e) == 0x0112)
                {
                    int v = U16(e + 8);
                    return v is >= 1 and <= 8 ? v : 1;
                }
            }
        }
        catch (IndexOutOfRangeException)
        {
        }

        return 1;
    }
}
