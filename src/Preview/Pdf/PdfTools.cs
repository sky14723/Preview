using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace Preview.Pdf;

/// <summary>
/// PDF tools with PDFium: merge files, take pages out, rotate pages, and make a PDF from pictures.
/// Always writes a new file; the originals are never changed.
/// </summary>
public static class PdfTools
{
    public enum PageSize { Picture, A4 }

    /// <summary>All pages of <paramref name="files"/>, in order, into <paramref name="output"/>.</summary>
    public static Task MergeAsync(IReadOnlyList<string> files, string output) => Task.Run(() =>
    {
        lock (PdfDocument.Gate)
        {
            PdfDocument.EnsureLibrary();
            nint dest = Pdfium.FPDF_CreateNewDocument();
            try
            {
                int count = 0;
                foreach (string file in files)
                {
                    nint src = Load(file);
                    try
                    {
                        int pages = Pdfium.FPDF_GetPageCount(src);
                        if (Pdfium.FPDF_ImportPages(dest, src, null, count) == 0) throw new InvalidDataException($"{Path.GetFileName(file)}의 쪽을 가져오지 못했어요.");
                        count += pages;
                    }
                    finally
                    {
                        Pdfium.FPDF_CloseDocument(src);
                    }
                }

                Save(dest, output);
            }
            finally
            {
                Pdfium.FPDF_CloseDocument(dest);
            }
        }
    });

    /// <summary>Number of pages, for checking a page range before running.</summary>
    public static Task<int> PageCountAsync(string file) => Task.Run(() =>
    {
        lock (PdfDocument.Gate)
        {
            PdfDocument.EnsureLibrary();
            nint doc = Load(file);
            try
            {
                return Pdfium.FPDF_GetPageCount(doc);
            }
            finally
            {
                Pdfium.FPDF_CloseDocument(doc);
            }
        }
    });

    /// <summary>
    /// Reads "1-3, 5, 8-" style page numbers (1-based). Empty means every page.
    /// Returns 0-based indexes, or null with a reason when the text is wrong.
    /// </summary>
    public static List<int>? ParseRange(string text, int pageCount, out string? problem)
    {
        problem = null;
        var pages = new List<int>();
        text = text.Replace(" ", string.Empty).Replace('~', '-');
        if (text.Length == 0) return Enumerable.Range(0, pageCount).ToList();
        foreach (string part in text.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] ends = part.Split('-');
            if (ends.Length > 2 || !int.TryParse(ends[0].Length == 0 ? "1" : ends[0], out int from)
                || !int.TryParse(ends.Length == 1 ? ends[0] : ends[1].Length == 0 ? pageCount.ToString() : ends[1], out int to))
            {
                problem = $"'{part}'을(를) 알아볼 수 없어요. 예: 1-3, 5";
                return null;
            }

            if (from < 1 || to > pageCount || from > to)
            {
                problem = $"쪽 번호는 1부터 {pageCount}까지예요. ('{part}')";
                return null;
            }

            for (int p = from; p <= to; p++) pages.Add(p - 1);
        }

        return pages;
    }

    /// <summary>Some pages (0-based <paramref name="pages"/>, in that order) into a new file.</summary>
    public static Task ExtractAsync(string file, IReadOnlyList<int> pages, string output) => Task.Run(() =>
    {
        lock (PdfDocument.Gate)
        {
            PdfDocument.EnsureLibrary();
            nint src = Load(file);
            nint dest = Pdfium.FPDF_CreateNewDocument();
            try
            {
                Import(dest, src, pages);
                Save(dest, output);
            }
            finally
            {
                Pdfium.FPDF_CloseDocument(dest);
                Pdfium.FPDF_CloseDocument(src);
            }
        }
    });

    /// <summary>Every page as its own file in <paramref name="folder"/>. Returns the files written.</summary>
    public static Task<List<string>> SplitAsync(string file, string folder, IProgress<double>? progress, CancellationToken token) => Task.Run(() =>
    {
        var written = new List<string>();
        string name = Path.GetFileNameWithoutExtension(file);
        lock (PdfDocument.Gate)
        {
            PdfDocument.EnsureLibrary();
            nint src = Load(file);
            try
            {
                int count = Pdfium.FPDF_GetPageCount(src);
                int digits = Math.Max(2, count.ToString().Length);
                for (int i = 0; i < count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    nint dest = Pdfium.FPDF_CreateNewDocument();
                    try
                    {
                        Import(dest, src, [i]);
                        string output = Unique(Path.Combine(folder, $"{name} - {(i + 1).ToString().PadLeft(digits, '0')}쪽.pdf"));
                        Save(dest, output);
                        written.Add(output);
                    }
                    finally
                    {
                        Pdfium.FPDF_CloseDocument(dest);
                    }

                    progress?.Report((i + 1) / (double)count);
                }
            }
            finally
            {
                Pdfium.FPDF_CloseDocument(src);
            }
        }

        return written;
    });

    /// <summary>Turns <paramref name="pages"/> (0-based) by <paramref name="quarterTurns"/> clockwise and saves a copy.</summary>
    public static Task RotateAsync(string file, IReadOnlyList<int> pages, int quarterTurns, string output) => Task.Run(() =>
    {
        lock (PdfDocument.Gate)
        {
            PdfDocument.EnsureLibrary();
            nint doc = Load(file);
            try
            {
                foreach (int index in pages.Distinct())
                {
                    nint page = Pdfium.FPDF_LoadPage(doc, index);
                    if (page == 0) throw new InvalidDataException($"{index + 1}쪽을 읽을 수 없어요.");
                    try
                    {
                        int rotation = (((Pdfium.FPDFPage_GetRotation(page) + quarterTurns) % 4) + 4) % 4;
                        Pdfium.FPDFPage_SetRotation(page, rotation);
                    }
                    finally
                    {
                        Pdfium.FPDF_ClosePage(page);
                    }
                }

                Save(doc, output);
            }
            finally
            {
                Pdfium.FPDF_CloseDocument(doc);
            }
        }
    });

    /// <summary>One page per picture (JPEG inside, quality 90), sized like the picture or fitted on A4.</summary>
    public static async Task PicturesAsync(IReadOnlyList<string> pictures, PageSize size, string output, IProgress<double>? progress, CancellationToken token)
    {
        // Decode and JPEG-encode outside the lock; PDFium only gets the finished JPEG bytes.
        var jpegs = new List<(byte[] Data, uint Width, uint Height)>();
        for (int i = 0; i < pictures.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            jpegs.Add(await ToJpegAsync(pictures[i]));
            progress?.Report((i + 1) / (double)(pictures.Count + 1));
        }

        await Task.Run(() =>
        {
            lock (PdfDocument.Gate)
            {
                PdfDocument.EnsureLibrary();
                nint doc = Pdfium.FPDF_CreateNewDocument();
                try
                {
                    for (int i = 0; i < jpegs.Count; i++)
                    {
                        var (data, w, h) = jpegs[i];

                        // Pictures are taken as 96 DPI: 1 pixel = 0.75 pt.
                        double imageW = w * 0.75, imageH = h * 0.75;
                        double pageW = imageW, pageH = imageH, drawW = imageW, drawH = imageH, x = 0, y = 0;
                        if (size == PageSize.A4)
                        {
                            bool landscape = w > h;
                            pageW = landscape ? 842 : 595;
                            pageH = landscape ? 595 : 842;
                            const double margin = 28; // about 1 cm
                            double scale = Math.Min((pageW - (2 * margin)) / imageW, (pageH - (2 * margin)) / imageH);
                            drawW = imageW * scale;
                            drawH = imageH * scale;
                            x = (pageW - drawW) / 2;
                            y = (pageH - drawH) / 2;
                        }

                        nint page = Pdfium.FPDFPage_New(doc, i, pageW, pageH);
                        if (page == 0) throw new InvalidOperationException("쪽을 만들지 못했어요.");
                        try
                        {
                            nint image = Pdfium.FPDFPageObj_NewImageObj(doc);
                            if (!LoadJpeg(page, image, data))
                            {
                                Pdfium.FPDFPageObj_Destroy(image);
                                throw new InvalidDataException($"{Path.GetFileName(pictures[i])}을(를) PDF에 넣지 못했어요.");
                            }

                            Pdfium.FPDFImageObj_SetMatrix(image, drawW, 0, 0, drawH, x, y);
                            Pdfium.FPDFPage_InsertObject(page, image);
                            Pdfium.FPDFPage_GenerateContent(page);
                        }
                        finally
                        {
                            Pdfium.FPDF_ClosePage(page);
                        }
                    }

                    Save(doc, output);
                }
                finally
                {
                    Pdfium.FPDF_CloseDocument(doc);
                }
            }
        }, token);
        progress?.Report(1);
    }

    private static async Task<(byte[] Data, uint Width, uint Height)> ToJpegAsync(string path)
    {
        using var input = await Viewer.ImageLoader.OpenStreamAsync(path);
        var decoder = await BitmapDecoder.CreateAsync(input);
        var transform = new BitmapTransform();
        var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
        byte[] bgra = pixels.DetachPixelData();
        uint w = decoder.OrientedPixelWidth, h = decoder.OrientedPixelHeight;

        // JPEG has no transparency: put transparent parts on white.
        for (int i = 0; i < bgra.Length; i += 4)
        {
            int a = bgra[i + 3];
            if (a == 255) continue;
            bgra[i] = (byte)((bgra[i] * a + 255 * (255 - a)) / 255);
            bgra[i + 1] = (byte)((bgra[i + 1] * a + 255 * (255 - a)) / 255);
            bgra[i + 2] = (byte)((bgra[i + 2] * a + 255 * (255 - a)) / 255);
            bgra[i + 3] = 255;
        }

        using var output = new InMemoryRandomAccessStream();
        var props = new BitmapPropertySet { ["ImageQuality"] = new BitmapTypedValue(0.9f, Windows.Foundation.PropertyType.Single) };
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, output, props);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, w, h, 96, 96, bgra);
        await encoder.FlushAsync();
        var data = new byte[output.Size];
        using (var reader = new DataReader(output.GetInputStreamAt(0)))
        {
            await reader.LoadAsync((uint)output.Size);
            reader.ReadBytes(data);
        }

        return (data, w, h);
    }

    private static nint Load(string file)
    {
        nint doc = Pdfium.FPDF_LoadDocument(file, null);
        if (doc != 0) return doc;
        uint error = Pdfium.FPDF_GetLastError();
        throw new InvalidDataException(error == Pdfium.FPDF_ERR_PASSWORD
            ? $"{Path.GetFileName(file)}은(는) 암호가 걸려 있어서 쓸 수 없어요."
            : $"{Path.GetFileName(file)}을(를) 열 수 없어요. (오류 {error})");
    }

    private static void Import(nint dest, nint src, IReadOnlyList<int> pages)
    {
        // PDFium wants 1-based "1,3,5-7"; consecutive runs are written as ranges.
        var parts = new List<string>();
        for (int i = 0; i < pages.Count;)
        {
            int start = pages[i], end = start;
            while (i + 1 < pages.Count && pages[i + 1] == end + 1) end = pages[++i];
            parts.Add(start == end ? $"{start + 1}" : $"{start + 1}-{end + 1}");
            i++;
        }

        if (Pdfium.FPDF_ImportPages(dest, src, string.Join(',', parts), Pdfium.FPDF_GetPageCount(dest)) == 0)
        {
            throw new InvalidDataException("쪽을 가져오지 못했어요.");
        }
    }

    private static unsafe void Save(nint doc, string output)
    {
        string temp = output + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write))
        {
            var handle = GCHandle.Alloc(stream);
            try
            {
                var writer = new Pdfium.FileWrite { Version = 1, WriteBlock = &WriteBlock, Stream = GCHandle.ToIntPtr(handle) };
                if (Pdfium.FPDF_SaveAsCopy(doc, &writer, Pdfium.FPDF_NO_INCREMENTAL) == 0) throw new IOException("PDF를 저장하지 못했어요.");
            }
            finally
            {
                handle.Free();
            }
        }

        File.Move(temp, output, overwrite: true);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int WriteBlock(Pdfium.FileWrite* self, void* data, uint size)
    {
        try
        {
            var stream = (Stream)GCHandle.FromIntPtr(self->Stream).Target!;
            stream.Write(new ReadOnlySpan<byte>(data, (int)size));
            return 1;
        }
        catch
        {
            return 0;
        }
    }

    private static unsafe bool LoadJpeg(nint page, nint image, byte[] data)
    {
        fixed (byte* bytes = data)
        {
            var access = new Pdfium.PdfFileAccess { FileLength = (uint)data.Length, GetBlock = &GetBlock, Param = bytes };
            nint pageHandle = page;
            return Pdfium.FPDFImageObj_LoadJpegFileInline(&pageHandle, 1, image, &access) != 0;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int GetBlock(void* param, uint position, byte* buffer, uint size)
    {
        // Param points at the JPEG bytes, pinned for as long as LoadJpeg runs (the "Inline" load copies them).
        System.Buffer.MemoryCopy((byte*)param + position, buffer, size, size);
        return 1;
    }

    public static string Unique(string path)
    {
        if (!File.Exists(path)) return path;
        string dir = Path.GetDirectoryName(path)!, name = Path.GetFileNameWithoutExtension(path), ext = Path.GetExtension(path);
        for (int i = 2; ; i++)
        {
            string candidate = Path.Combine(dir, $"{name} ({i}){ext}");
            if (!File.Exists(candidate)) return candidate;
        }
    }
}
