using System.Buffers.Binary;
using System.IO.Compression;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Preview.Viewer;

/// <summary>
/// Photoshop files (.psd, .psb) without Photoshop: Windows has no codec for them, but they carry the
/// whole picture already flattened ("merged image data") after the layers. This reads that picture.
/// Files saved with "Maximize compatibility" off may have a blank one.
/// </summary>
public static class Psd
{
    public static readonly string[] Extensions = [".psd", ".psb"];

    private static readonly HashSet<string> s_extensions = new(Extensions, StringComparer.OrdinalIgnoreCase);

    /// <summary>Bigger than this (about 11000 x 11000) is refused rather than eating all memory.</summary>
    private const long MaxPixels = 120_000_000;

    public static bool IsPsd(string path) => s_extensions.Contains(Path.GetExtension(path));

    /// <summary>The flattened picture as a BMP in memory, so the usual WIC code can read it.</summary>
    public static async Task<IRandomAccessStream> ToBitmapStreamAsync(byte[] data)
    {
        var (pixels, width, height, alpha) = await Task.Run(() => Decode(data));
        var stream = new InMemoryRandomAccessStream();
        var props = new BitmapPropertySet();
        if (alpha) props.Add("EnableV5Header32bppBGRA", new BitmapTypedValue(true, Windows.Foundation.PropertyType.Boolean));
        var encoder = props.Count > 0
            ? await BitmapEncoder.CreateAsync(BitmapEncoder.BmpEncoderId, stream, props)
            : await BitmapEncoder.CreateAsync(BitmapEncoder.BmpEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, alpha ? BitmapAlphaMode.Straight : BitmapAlphaMode.Ignore, (uint)width, (uint)height, 96, 96, pixels);
        await encoder.FlushAsync();
        stream.Seek(0);
        return stream;
    }

    /// <summary>Decodes the merged picture to BGRA (straight alpha).</summary>
    public static (byte[] Pixels, int Width, int Height, bool HasAlpha) Decode(byte[] d)
    {
        var r = new Reader(d);
        if (r.U32() != 0x38425053) throw new InvalidDataException("Photoshop 파일이 아니에요.");
        int version = r.U16();
        bool big = version == 2;
        if (version is not 1 and not 2) throw new InvalidDataException("모르는 Photoshop 파일 버전이에요.");
        r.Skip(6);
        int channels = r.U16();
        int height = (int)r.U32();
        int width = (int)r.U32();
        int depth = r.U16();
        int mode = r.U16();
        if (width <= 0 || height <= 0 || channels <= 0) throw new InvalidDataException("그림 크기가 잘못됐어요.");
        if ((long)width * height > MaxPixels) throw new NotSupportedException($"그림이 너무 커서 열 수 없어요. ({width} x {height})");
        if (depth is not 1 and not 8 and not 16 and not 32) throw new NotSupportedException($"{depth}비트 Photoshop 파일은 아직 열 수 없어요.");

        // Color mode data: the palette of an indexed picture.
        int paletteLength = (int)r.U32();
        byte[]? palette = paletteLength >= 768 ? d.AsSpan(r.Pos, 768).ToArray() : null;
        r.Skip(paletteLength);

        // Image resources: not needed.
        r.Skip(r.U32());

        // Layer and mask information: only to learn whether the merged picture has transparency
        // (a negative layer count means its first extra channel is the transparency).
        long layerSection = big ? (long)r.U64() : r.U32();
        int afterLayers = checked((int)(r.Pos + layerSection));
        bool transparency = false;
        if (layerSection > 0)
        {
            long layerInfo = big ? (long)r.U64() : r.U32();
            if (layerInfo >= 2) transparency = (short)r.U16() < 0;
        }

        r.Pos = afterLayers;

        int compression = r.U16();
        int bytesPerSample = depth == 1 ? 0 : depth / 8;
        int rowBytes = depth == 1 ? (width + 7) / 8 : width * bytesPerSample;

        // Only the channels we use are kept; the rest (saved selections, spot colors) are skipped.
        int colorChannels = mode switch
        {
            3 or 9 => 3, // RGB, Lab
            4 => 4,      // CMYK
            _ => 1,      // bitmap, gray, indexed, duotone, multichannel
        };
        colorChannels = Math.Min(colorChannels, channels);
        bool alpha = transparency && channels > colorChannels;
        int wanted = colorChannels + (alpha ? 1 : 0);

        var planes = new byte[wanted][];
        switch (compression)
        {
            case 0:
                for (int c = 0; c < channels; c++)
                {
                    if (c < wanted) planes[c] = d.AsSpan(r.Pos, rowBytes * height).ToArray();
                    r.Skip((long)rowBytes * height);
                }

                break;

            case 1:
            {
                // PackBits: first every row's compressed length, then the rows.
                int countSize = big ? 4 : 2;
                int counts = r.Pos;
                long dataStart = r.Pos + (long)countSize * channels * height;
                int pos = checked((int)dataStart);
                for (int c = 0; c < channels; c++)
                {
                    byte[]? plane = c < wanted ? new byte[rowBytes * height] : null;
                    for (int y = 0; y < height; y++)
                    {
                        int at = counts + ((c * height) + y) * countSize;
                        int length = big ? (int)BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(at)) : BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(at));
                        if (plane is not null) UnpackBits(d.AsSpan(pos, length), plane.AsSpan(y * rowBytes, rowBytes));
                        pos += length;
                    }

                    if (plane is not null) planes[c] = plane;
                }

                break;
            }

            case 2:
            case 3:
            {
                // Zip (rare for the merged picture): one deflate stream holding every channel.
                using var input = new ZLibStream(new MemoryStream(d, r.Pos, d.Length - r.Pos), CompressionMode.Decompress);
                for (int c = 0; c < wanted; c++)
                {
                    var plane = new byte[rowBytes * height];
                    input.ReadExactly(plane);
                    if (compression == 3) Unpredict(plane, width, height, bytesPerSample);
                    planes[c] = plane;
                }

                break;
            }

            default:
                throw new NotSupportedException("이 Photoshop 파일의 압축 방식은 아직 열 수 없어요.");
        }

        var p8 = planes.Select(p => depth == 1 ? p : To8Bit(p, width * height, depth)).ToArray();
        var output = new byte[width * height * 4];
        for (int i = 0, o = 0; i < width * height; i++, o += 4)
        {
            byte rr, gg, bb;
            switch (mode)
            {
                case 0:
                {
                    // Bitmap: 1 bit per pixel, 1 = black.
                    int x = i % width, y = i / width;
                    bool black = (p8[0][(y * rowBytes) + (x >> 3)] & (0x80 >> (x & 7))) != 0;
                    rr = gg = bb = black ? (byte)0 : (byte)255;
                    break;
                }

                case 2 when palette is not null:
                {
                    int index = p8[0][i];
                    rr = palette[index];
                    gg = palette[256 + index];
                    bb = palette[512 + index];
                    break;
                }

                case 3 when colorChannels == 3:
                    rr = p8[0][i];
                    gg = p8[1][i];
                    bb = p8[2][i];
                    break;

                case 4 when colorChannels == 4:
                {
                    // Photoshop stores CMYK inverted (255 = no ink).
                    int k = p8[3][i];
                    rr = (byte)(p8[0][i] * k / 255);
                    gg = (byte)(p8[1][i] * k / 255);
                    bb = (byte)(p8[2][i] * k / 255);
                    break;
                }

                case 9 when colorChannels == 3:
                    (rr, gg, bb) = LabToRgb(p8[0][i], p8[1][i], p8[2][i]);
                    break;

                default:
                    rr = gg = bb = p8[0][i];
                    break;
            }

            byte a = alpha ? p8[colorChannels][i] : (byte)255;
            if (a is > 0 and < 255)
            {
                // The merged picture is matted against white; take the white back out.
                rr = Unmatte(rr, a);
                gg = Unmatte(gg, a);
                bb = Unmatte(bb, a);
            }

            output[o] = bb;
            output[o + 1] = gg;
            output[o + 2] = rr;
            output[o + 3] = a;
        }

        return (output, width, height, alpha);
    }

    private static byte Unmatte(byte c, byte a) => (byte)Math.Clamp((c - (255 - a)) * 255 / a, 0, 255);

    private static void UnpackBits(ReadOnlySpan<byte> src, Span<byte> dst)
    {
        int s = 0, o = 0;
        while (s < src.Length && o < dst.Length)
        {
            int n = (sbyte)src[s++];
            if (n >= 0)
            {
                int count = Math.Min(n + 1, Math.Min(dst.Length - o, src.Length - s));
                src.Slice(s, count).CopyTo(dst[o..]);
                s += n + 1;
                o += count;
            }
            else if (n != -128 && s < src.Length)
            {
                int count = Math.Min(1 - n, dst.Length - o);
                dst.Slice(o, count).Fill(src[s++]);
                o += count;
            }
        }
    }

    /// <summary>Undoes the "zip with prediction" row deltas (8 and 16 bit).</summary>
    private static void Unpredict(byte[] plane, int width, int height, int bytesPerSample)
    {
        if (bytesPerSample == 1)
        {
            for (int y = 0; y < height; y++)
            {
                int row = y * width;
                for (int x = 1; x < width; x++) plane[row + x] += plane[row + x - 1];
            }
        }
        else if (bytesPerSample == 2)
        {
            for (int y = 0; y < height; y++)
            {
                var row = plane.AsSpan(y * width * 2, width * 2);
                ushort previous = BinaryPrimitives.ReadUInt16BigEndian(row);
                for (int x = 1; x < width; x++)
                {
                    previous = (ushort)(previous + BinaryPrimitives.ReadUInt16BigEndian(row[(x * 2)..]));
                    BinaryPrimitives.WriteUInt16BigEndian(row[(x * 2)..], previous);
                }
            }
        }
        else
        {
            throw new NotSupportedException("32비트 압축 Photoshop 파일은 아직 열 수 없어요.");
        }
    }

    private static byte[] To8Bit(byte[] plane, int count, int depth)
    {
        if (depth == 8) return plane;
        var result = new byte[count];
        if (depth == 16)
        {
            for (int i = 0; i < count; i++) result[i] = plane[i * 2]; // the high byte
        }
        else
        {
            // 32-bit is linear light: bring it back to the usual gamma.
            for (int i = 0; i < count; i++)
            {
                float v = BinaryPrimitives.ReadSingleBigEndian(plane.AsSpan(i * 4));
                result[i] = (byte)Math.Clamp(Math.Pow(Math.Clamp(v, 0f, 1f), 1 / 2.2) * 255 + 0.5, 0, 255);
            }
        }

        return result;
    }

    private static (byte R, byte G, byte B) LabToRgb(byte l8, byte a8, byte b8)
    {
        double l = l8 * 100.0 / 255, a = a8 - 128.0, b = b8 - 128.0;
        double fy = (l + 16) / 116, fx = fy + (a / 500), fz = fy - (b / 200);
        static double F(double t) => t > 6.0 / 29 ? t * t * t : 3 * (6.0 / 29) * (6.0 / 29) * (t - (4.0 / 29));
        double x = 0.95047 * F(fx), y = F(fy), z = 1.08883 * F(fz);
        double rl = (3.2406 * x) - (1.5372 * y) - (0.4986 * z);
        double gl = (-0.9689 * x) + (1.8758 * y) + (0.0415 * z);
        double bl = (0.0557 * x) - (0.2040 * y) + (1.0570 * z);
        static byte G(double c) => (byte)Math.Clamp(Math.Round(255 * (c <= 0.0031308 ? 12.92 * c : (1.055 * Math.Pow(c, 1 / 2.4)) - 0.055)), 0, 255);
        return (G(rl), G(gl), G(bl));
    }

    private sealed class Reader(byte[] data)
    {
        public int Pos;

        public int U16()
        {
            int v = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(Pos));
            Pos += 2;
            return v;
        }

        public uint U32()
        {
            uint v = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(Pos));
            Pos += 4;
            return v;
        }

        public ulong U64()
        {
            ulong v = BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(Pos));
            Pos += 8;
            return v;
        }

        public void Skip(long count) => Pos = checked((int)(Pos + count));
    }
}
