using System.Runtime.InteropServices;

namespace Ctrack.ReceiptAgent;

/// <summary>
/// The few functions of PDFium that are needed. Only <see cref="PdfWorker"/> calls them, in a process of its own and on one
/// thread: PDFium is not thread-safe. Forms, scripts and embedded files are never opened, and this build has no JavaScript.
/// </summary>
internal static class Pdfium
{
    private const string Library = "pdfium";

    public const uint PasswordError = 4;
    public const int Bgrx = 3;
    /// <summary>Stamps and other notes are drawn too; only the pictures in use are kept in memory.</summary>
    public const int Annotations = 0x01, LimitedImageCache = 0x200;
    public const int Invisible = 3;

    [DllImport(Library)] public static extern void FPDF_InitLibrary();
    [DllImport(Library)] public static extern IntPtr FPDF_LoadMemDocument64(IntPtr file, nuint size, IntPtr password);
    [DllImport(Library)] public static extern uint FPDF_GetLastError(); // unsigned long: only the lower half is used
    [DllImport(Library)] public static extern int FPDF_GetPageCount(IntPtr document);
    [DllImport(Library)] public static extern void FPDF_CloseDocument(IntPtr document);

    [DllImport(Library)] public static extern IntPtr FPDF_LoadPage(IntPtr document, int index);
    /// <summary>In points (1/72 inch), as the page is shown (after /Rotate).</summary>
    [DllImport(Library)] public static extern float FPDF_GetPageWidthF(IntPtr page);
    [DllImport(Library)] public static extern float FPDF_GetPageHeightF(IntPtr page);
    [DllImport(Library)] public static extern void FPDF_ClosePage(IntPtr page);

    [DllImport(Library)] public static extern IntPtr FPDFBitmap_CreateEx(int width, int height, int format, IntPtr buffer, int stride);
    /// <summary>The return type changed from void to int over time; it isn't needed.</summary>
    [DllImport(Library)] public static extern void FPDFBitmap_FillRect(IntPtr bitmap, int left, int top, int width, int height, nuint colour);
    [DllImport(Library)] public static extern IntPtr FPDFBitmap_GetBuffer(IntPtr bitmap);
    [DllImport(Library)] public static extern int FPDFBitmap_GetStride(IntPtr bitmap);
    [DllImport(Library)] public static extern void FPDFBitmap_Destroy(IntPtr bitmap);
    [DllImport(Library)] public static extern void FPDF_RenderPageBitmap(IntPtr bitmap, IntPtr page, int x, int y, int width, int height, int rotate, int flags);

    [DllImport(Library)] public static extern IntPtr FPDFText_LoadPage(IntPtr page);
    [DllImport(Library)] public static extern int FPDFText_CountChars(IntPtr text);
    [DllImport(Library)] public static extern uint FPDFText_GetUnicode(IntPtr text, int index);
    [DllImport(Library)] public static extern IntPtr FPDFText_GetTextObject(IntPtr text, int index);
    [DllImport(Library)] public static extern int FPDFTextObj_GetTextRenderMode(IntPtr textObject);
    [DllImport(Library)] public static extern void FPDFText_ClosePage(IntPtr text);
}
