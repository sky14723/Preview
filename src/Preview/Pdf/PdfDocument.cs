using Windows.Foundation;

namespace Preview.Pdf;

public sealed class PdfPasswordException(string message) : Exception(message);

/// <summary>One search hit: the page and its highlight rectangles, in points (top-left origin, as displayed).</summary>
public sealed record PdfMatch(int Page, IReadOnlyList<Rect> Rects);

/// <summary>An open PDF. All PDFium calls go through one lock because PDFium is not thread-safe.</summary>
public sealed class PdfDocument : IDisposable
{
    /// <summary>Global PDFium lock.</summary>
    public static readonly object Gate = new();

    private static bool s_initialized;
    private nint _doc;

    private PdfDocument(nint doc, Size[] pageSizes)
    {
        _doc = doc;
        PageSizes = pageSizes;
    }

    /// <summary>Page sizes in points (1/72 inch), already rotated as displayed.</summary>
    public IReadOnlyList<Size> PageSizes { get; }

    public int PageCount => PageSizes.Count;

    public static Task<PdfDocument> OpenAsync(string path, string? password = null) => Task.Run(() =>
    {
        lock (Gate)
        {
            if (!s_initialized)
            {
                Pdfium.FPDF_InitLibrary();
                s_initialized = true;
            }

            nint doc = Pdfium.FPDF_LoadDocument(path, password);
            if (doc == 0)
            {
                uint error = Pdfium.FPDF_GetLastError();
                if (error == Pdfium.FPDF_ERR_PASSWORD)
                {
                    throw new PdfPasswordException(password is null ? "암호가 필요한 PDF예요." : "암호가 맞지 않아요.");
                }

                throw new InvalidDataException(error switch
                {
                    2 => "파일을 찾을 수 없거나 열 수 없어요.",
                    3 => "PDF 형식이 아니거나 손상된 파일이에요.",
                    5 => "지원하지 않는 보안 방식이에요.",
                    _ => $"PDF를 열 수 없어요. (오류 {error})",
                });
            }

            int count = Pdfium.FPDF_GetPageCount(doc);
            var sizes = new Size[Math.Max(0, count)];
            for (int i = 0; i < sizes.Length; i++)
            {
                sizes[i] = Pdfium.FPDF_GetPageSizeByIndexF(doc, i, out var s) != 0
                    ? new Size(s.Width, s.Height)
                    : new Size(612, 792);
            }

            return new PdfDocument(doc, sizes);
        }
    });

    /// <summary>Renders a page into a BGRA buffer (white background) and paints search highlights on it.</summary>
    public unsafe byte[] RenderPage(int index, int width, int height, IReadOnlyList<Rect>? highlights, IReadOnlyList<Rect>? current)
    {
        byte[] pixels = GC.AllocateUninitializedArray<byte>(width * height * 4);
        lock (Gate)
        {
            ObjectDisposedException.ThrowIf(_doc == 0, this);
            nint page = Pdfium.FPDF_LoadPage(_doc, index);
            if (page == 0) throw new InvalidDataException($"{index + 1}쪽을 읽을 수 없어요.");
            try
            {
                fixed (byte* p = pixels)
                {
                    nint bitmap = Pdfium.FPDFBitmap_CreateEx(width, height, Pdfium.FPDFBitmap_BGRA, (nint)p, width * 4);
                    Pdfium.FPDFBitmap_FillRect(bitmap, 0, 0, width, height, 0xFFFFFFFF);
                    Pdfium.FPDF_RenderPageBitmap(bitmap, page, 0, 0, width, height, 0, Pdfium.FPDF_ANNOT);
                    Pdfium.FPDFBitmap_Destroy(bitmap);
                }
            }
            finally
            {
                Pdfium.FPDF_ClosePage(page);
            }
        }

        var size = PageSizes[index];
        double sx = width / size.Width, sy = height / size.Height;
        if (highlights is not null)
        {
            foreach (var r in highlights) Blend(pixels, width, height, r, sx, sy, 0, 220, 255, 0.40);
        }

        if (current is not null)
        {
            foreach (var r in current) Blend(pixels, width, height, r, sx, sy, 0, 120, 255, 0.55);
        }

        // PDFium leaves alpha as rendered; force opaque so it displays the same as premultiplied BGRA.
        for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
        return pixels;
    }

    private static void Blend(byte[] px, int width, int height, Rect r, double sx, double sy, byte b, byte g, byte rr, double alpha)
    {
        int x0 = Math.Clamp((int)Math.Floor(r.X * sx), 0, width);
        int y0 = Math.Clamp((int)Math.Floor(r.Y * sy), 0, height);
        int x1 = Math.Clamp((int)Math.Ceiling((r.X + r.Width) * sx), 0, width);
        int y1 = Math.Clamp((int)Math.Ceiling((r.Y + r.Height) * sy), 0, height);
        double keep = 1 - alpha;
        for (int y = y0; y < y1; y++)
        {
            int row = y * width * 4;
            for (int x = x0; x < x1; x++)
            {
                int i = row + (x * 4);
                px[i] = (byte)((px[i] * keep) + (b * alpha));
                px[i + 1] = (byte)((px[i + 1] * keep) + (g * alpha));
                px[i + 2] = (byte)((px[i + 2] * keep) + (rr * alpha));
            }
        }
    }

    /// <summary>Finds every occurrence of <paramref name="query"/> (case-insensitive), page by page.</summary>
    public List<PdfMatch> Search(string query, CancellationToken token)
    {
        var results = new List<PdfMatch>();
        for (int i = 0; i < PageCount; i++)
        {
            token.ThrowIfCancellationRequested();
            lock (Gate)
            {
                if (_doc == 0) break;
                nint page = Pdfium.FPDF_LoadPage(_doc, i);
                if (page == 0) continue;
                nint text = Pdfium.FPDFText_LoadPage(page);
                try
                {
                    if (text == 0) continue;
                    var size = PageSizes[i];
                    int devW = (int)Math.Round(size.Width * 100), devH = (int)Math.Round(size.Height * 100);
                    nint find = Pdfium.FPDFText_FindStart(text, query, 0, 0);
                    try
                    {
                        while (Pdfium.FPDFText_FindNext(find) != 0)
                        {
                            int start = Pdfium.FPDFText_GetSchResultIndex(find);
                            int count = Pdfium.FPDFText_GetSchCount(find);
                            int n = Pdfium.FPDFText_CountRects(text, start, count);
                            var rects = new List<Rect>(Math.Max(n, 0));
                            for (int k = 0; k < n; k++)
                            {
                                if (Pdfium.FPDFText_GetRect(text, k, out double l, out double t, out double r, out double b) == 0) continue;
                                Pdfium.FPDF_PageToDevice(page, 0, 0, devW, devH, 0, l, t, out int x1, out int y1);
                                Pdfium.FPDF_PageToDevice(page, 0, 0, devW, devH, 0, r, b, out int x2, out int y2);
                                rects.Add(new Rect(Math.Min(x1, x2) / 100.0, Math.Min(y1, y2) / 100.0, Math.Abs(x2 - x1) / 100.0, Math.Abs(y2 - y1) / 100.0));
                            }

                            if (rects.Count > 0) results.Add(new PdfMatch(i, rects));
                        }
                    }
                    finally
                    {
                        Pdfium.FPDFText_FindClose(find);
                    }
                }
                finally
                {
                    if (text != 0) Pdfium.FPDFText_ClosePage(text);
                    Pdfium.FPDF_ClosePage(page);
                }
            }
        }

        return results;
    }

    public void Dispose()
    {
        lock (Gate)
        {
            if (_doc != 0)
            {
                Pdfium.FPDF_CloseDocument(_doc);
                _doc = 0;
            }
        }
    }
}
