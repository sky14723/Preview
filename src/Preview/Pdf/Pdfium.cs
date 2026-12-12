using System.Runtime.InteropServices;

namespace Preview.Pdf;

/// <summary>P/Invoke surface for PDFium (the PDF engine used by Chrome). Not thread-safe: callers serialize with <see cref="PdfDocument.Gate"/>.</summary>
internal static partial class Pdfium
{
    private const string Lib = "pdfium";

    public const int FPDF_ANNOT = 0x01;
    public const int FPDFBitmap_BGRA = 4;
    public const uint FPDF_ERR_PASSWORD = 4;

    [StructLayout(LayoutKind.Sequential)]
    public struct FsSizeF
    {
        public float Width;
        public float Height;
    }

    [LibraryImport(Lib)]
    public static partial void FPDF_InitLibrary();

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial nint FPDF_LoadDocument(string filePath, string? password);

    [LibraryImport(Lib)]
    public static partial uint FPDF_GetLastError();

    [LibraryImport(Lib)]
    public static partial void FPDF_CloseDocument(nint document);

    [LibraryImport(Lib)]
    public static partial int FPDF_GetPageCount(nint document);

    [LibraryImport(Lib)]
    public static partial int FPDF_GetPageSizeByIndexF(nint document, int pageIndex, out FsSizeF size);

    [LibraryImport(Lib)]
    public static partial nint FPDF_LoadPage(nint document, int pageIndex);

    [LibraryImport(Lib)]
    public static partial void FPDF_ClosePage(nint page);

    [LibraryImport(Lib)]
    public static partial float FPDF_GetPageWidthF(nint page);

    [LibraryImport(Lib)]
    public static partial float FPDF_GetPageHeightF(nint page);

    [LibraryImport(Lib)]
    public static partial void FPDF_RenderPageBitmap(nint bitmap, nint page, int startX, int startY, int sizeX, int sizeY, int rotate, int flags);

    [LibraryImport(Lib)]
    public static partial int FPDF_PageToDevice(nint page, int startX, int startY, int sizeX, int sizeY, int rotate, double pageX, double pageY, out int deviceX, out int deviceY);

    [LibraryImport(Lib)]
    public static partial nint FPDFBitmap_CreateEx(int width, int height, int format, nint firstScan, int stride);

    [LibraryImport(Lib)]
    public static partial int FPDFBitmap_FillRect(nint bitmap, int left, int top, int width, int height, uint color);

    [LibraryImport(Lib)]
    public static partial void FPDFBitmap_Destroy(nint bitmap);

    [LibraryImport(Lib)]
    public static partial nint FPDFText_LoadPage(nint page);

    [LibraryImport(Lib)]
    public static partial void FPDFText_ClosePage(nint textPage);

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf16)]
    public static partial nint FPDFText_FindStart(nint textPage, string findWhat, uint flags, int startIndex);

    [LibraryImport(Lib)]
    public static partial int FPDFText_FindNext(nint handle);

    [LibraryImport(Lib)]
    public static partial int FPDFText_GetSchResultIndex(nint handle);

    [LibraryImport(Lib)]
    public static partial int FPDFText_GetSchCount(nint handle);

    [LibraryImport(Lib)]
    public static partial void FPDFText_FindClose(nint handle);

    [LibraryImport(Lib)]
    public static partial int FPDFText_CountRects(nint textPage, int startIndex, int count);

    [LibraryImport(Lib)]
    public static partial int FPDFText_GetRect(nint textPage, int rectIndex, out double left, out double top, out double right, out double bottom);

    // ---- Outline (bookmarks) and text ----------------------------------------------------

    [LibraryImport(Lib)]
    public static partial nint FPDFBookmark_GetFirstChild(nint document, nint bookmark);

    [LibraryImport(Lib)]
    public static partial nint FPDFBookmark_GetNextSibling(nint document, nint bookmark);

    [LibraryImport(Lib)]
    public static unsafe partial uint FPDFBookmark_GetTitle(nint bookmark, void* buffer, uint bufferLength);

    [LibraryImport(Lib)]
    public static partial nint FPDFBookmark_GetDest(nint document, nint bookmark);

    [LibraryImport(Lib)]
    public static partial nint FPDFBookmark_GetAction(nint bookmark);

    [LibraryImport(Lib)]
    public static partial nint FPDFAction_GetDest(nint document, nint action);

    [LibraryImport(Lib)]
    public static partial int FPDFDest_GetDestPageIndex(nint document, nint dest);

    [LibraryImport(Lib)]
    public static partial int FPDFText_CountChars(nint textPage);

    [LibraryImport(Lib)]
    public static unsafe partial int FPDFText_GetText(nint textPage, int startIndex, int count, ushort* result);

    [LibraryImport(Lib)]
    public static unsafe partial int FPDFText_GetBoundedText(nint textPage, double left, double top, double right, double bottom, ushort* buffer, int bufferLength);

    [LibraryImport(Lib)]
    public static partial int FPDF_DeviceToPage(nint page, int startX, int startY, int sizeX, int sizeY, int rotate, int deviceX, int deviceY, out double pageX, out double pageY);

    // ---- Editing (PDF tools: merge, extract, rotate, pictures to PDF) ----

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct FileWrite
    {
        public int Version;
        public delegate* unmanaged[Cdecl]<FileWrite*, void*, uint, int> WriteBlock;

        /// <summary>Not part of PDFium's struct: our GCHandle to the output stream, read back in the callback.</summary>
        public nint Stream;
    }

    [StructLayout(LayoutKind.Sequential)]
    public unsafe struct PdfFileAccess
    {
        public uint FileLength;
        public delegate* unmanaged[Cdecl]<void*, uint, byte*, uint, int> GetBlock;
        public void* Param;
    }

    public const uint FPDF_NO_INCREMENTAL = 2;

    [LibraryImport(Lib)]
    public static partial nint FPDF_CreateNewDocument();

    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial int FPDF_ImportPages(nint destDocument, nint sourceDocument, string? pageRange, int index);

    [LibraryImport(Lib)]
    public static unsafe partial int FPDF_SaveAsCopy(nint document, FileWrite* fileWrite, uint flags);

    [LibraryImport(Lib)]
    public static partial int FPDFPage_GetRotation(nint page);

    [LibraryImport(Lib)]
    public static partial void FPDFPage_SetRotation(nint page, int rotate);

    [LibraryImport(Lib)]
    public static partial nint FPDFPage_New(nint document, int pageIndex, double width, double height);

    [LibraryImport(Lib)]
    public static partial nint FPDFPageObj_NewImageObj(nint document);

    [LibraryImport(Lib)]
    public static unsafe partial int FPDFImageObj_LoadJpegFileInline(nint* pages, int count, nint imageObject, PdfFileAccess* file);

    [LibraryImport(Lib)]
    public static partial int FPDFImageObj_SetMatrix(nint imageObject, double a, double b, double c, double d, double e, double f);

    [LibraryImport(Lib)]
    public static partial void FPDFPage_InsertObject(nint page, nint pageObject);

    [LibraryImport(Lib)]
    public static partial int FPDFPage_GenerateContent(nint page);

    [LibraryImport(Lib)]
    public static partial void FPDFPageObj_Destroy(nint pageObject);
}
