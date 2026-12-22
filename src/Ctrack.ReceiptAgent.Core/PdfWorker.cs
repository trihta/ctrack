using System.Runtime.InteropServices;
using System.Text;

namespace Ctrack.ReceiptAgent;

/// <summary>
/// Opens a PDF in a process of its own, a second start of this program that ends with the document. PDFs come from other
/// people (shared agents), and PDFium, like most native libraries, ends its process when memory runs out; there is also no
/// way to interrupt it. So a hostile file costs only this process: it limits its own memory and computing time, and
/// <see cref="PdfPages"/> ends it when it takes too long.
/// <para>The file comes in on the standard input. Out go the number of pages and, for each: width, height, bytes of text
/// (32 bits each), the picture (one grey byte per pixel) and the text (UTF-8). The exit code says what is wrong with a file.</para>
/// </summary>
public static class PdfWorker
{
    internal const string Argument = "read-pdf-pages";

    /// <summary>Exit codes.</summary>
    internal const int Done = 0, Damaged = 20, Protected = 21, TooManyPages = 22, NoPages = 23, NoPdfium = 24, NoLimit = 25;

    internal const int MaxPages = 5;
    internal const int MaxSide = 4000;
    /// <summary>More text than this doesn't fit the model's context anyway.</summary>
    internal const int MaxText = 20_000;
    private const double DotsPerInch = 200, PointsPerInch = 72;

    private const ulong MaxMemory = 1536UL * 1024 * 1024;
    private const int MaxCpuSeconds = 120; // in case the agent, which looks at the clock, is gone

    /// <summary>
    /// To be called first by every program that reads receipts: null for an ordinary start, and the exit code when this
    /// start was the one that opens a PDF.
    /// </summary>
    public static int? Run(string[] args)
    {
        if (args is not [Argument])
        {
            PdfPages.RememberProgram();
            return null;
        }
        using var input = Console.OpenStandardInput();
        using var output = Console.OpenStandardOutput();
        return Open(input, output, LimitItself);
    }

    /// <param name="limit">Sets the limits; false when the memory can't be limited. Then the file is not even read.</param>
    internal static int Open(Stream input, Stream output, Func<bool> limit)
    {
        try
        {
            if (!limit()) return NoLimit;
            using var buffered = new BufferedStream(output, 1 << 16);
            using var file = new MemoryStream();
            input.CopyTo(file);
            return Read(file.ToArray(), buffered);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return NoPdfium; // this program's fault, not the file's
        }
        catch (Exception) // nothing about the file is told, not even in a crash message
        {
            return Damaged;
        }
    }

    private static int Read(byte[] file, Stream output)
    {
        Pdfium.FPDF_InitLibrary();
        var pinned = GCHandle.Alloc(file, GCHandleType.Pinned); // PDFium reads from it until the document is closed
        var document = IntPtr.Zero;
        try
        {
            document = Pdfium.FPDF_LoadMemDocument64(pinned.AddrOfPinnedObject(), (nuint)file.Length, IntPtr.Zero);
            if (document == IntPtr.Zero) return Pdfium.FPDF_GetLastError() == Pdfium.PasswordError ? Protected : Damaged;
            var count = Pdfium.FPDF_GetPageCount(document);
            if (count <= 0) return NoPages;
            if (count > MaxPages) return TooManyPages;
            using var writer = new BinaryWriter(output);
            writer.Write(count);
            for (var i = 0; i < count; i++)
                if (!WritePage(document, i, writer)) return Damaged;
            return Done;
        }
        finally
        {
            if (document != IntPtr.Zero) Pdfium.FPDF_CloseDocument(document);
            pinned.Free();
        }
    }

    private static bool WritePage(IntPtr document, int index, BinaryWriter writer)
    {
        var page = Pdfium.FPDF_LoadPage(document, index);
        if (page == IntPtr.Zero) return false;
        try
        {
            if (PixelSize(Pdfium.FPDF_GetPageWidthF(page), Pdfium.FPDF_GetPageHeightF(page)) is not { } size) return false;
            var text = Encoding.UTF8.GetBytes(Text(page));
            writer.Write(size.Width);
            writer.Write(size.Height);
            writer.Write(text.Length);
            if (!WritePicture(page, size.Width, size.Height, writer)) return false;
            writer.Write(text);
            return true;
        }
        finally { Pdfium.FPDF_ClosePage(page); }
    }

    /// <summary>The size of a page's picture: 200 dots per inch, less for pages longer than 20 inches. Null for a page without a size.</summary>
    internal static (int Width, int Height)? PixelSize(double width, double height)
    {
        if (!(width > 0 && height > 0 && double.IsFinite(width) && double.IsFinite(height))) return null;
        var scale = Math.Min(DotsPerInch / PointsPerInch, MaxSide / Math.Max(width, height));
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }

    private static bool WritePicture(IntPtr page, int width, int height, BinaryWriter writer)
    {
        var bitmap = Pdfium.FPDFBitmap_CreateEx(width, height, Pdfium.Bgrx, IntPtr.Zero, 0);
        if (bitmap == IntPtr.Zero) return false;
        try
        {
            Pdfium.FPDFBitmap_FillRect(bitmap, 0, 0, width, height, 0xFFFFFFFF);
            Pdfium.FPDF_RenderPageBitmap(bitmap, page, 0, 0, width, height, 0, Pdfium.Annotations | Pdfium.LimitedImageCache);
            var (buffer, stride) = (Pdfium.FPDFBitmap_GetBuffer(bitmap), Pdfium.FPDFBitmap_GetStride(bitmap));
            var (row, grey) = (new byte[width * 4], new byte[width]);
            for (var y = 0; y < height; y++)
            {
                Marshal.Copy(buffer + y * stride, row, 0, row.Length);
                for (var x = 0; x < width; x++) grey[x] = (byte)((29 * row[4 * x] + 150 * row[4 * x + 1] + 77 * row[4 * x + 2]) >> 8);
                writer.Write(grey);
            }
            return true;
        }
        finally { Pdfium.FPDFBitmap_Destroy(bitmap); }
    }

    /// <summary>
    /// The text of the page in the order it stands in the file, without text in the "invisible" mode: scanners write the
    /// guesses of their text recognition that way behind the picture. Text hidden otherwise (white, covered, tiny) is not
    /// noticed, so the model may be shown words that the person doesn't see.
    /// </summary>
    private static string Text(IntPtr page)
    {
        var text = Pdfium.FPDFText_LoadPage(page);
        if (text == IntPtr.Zero) return "";
        try
        {
            var count = Pdfium.FPDFText_CountChars(text);
            if (count > MaxText) return "";
            var result = new StringBuilder();
            for (var i = 0; i < count; i++)
            {
                var character = Pdfium.FPDFText_GetUnicode(text, i);
                var part = Pdfium.FPDFText_GetTextObject(text, i); // none for the spaces and line ends PDFium adds
                if (part != IntPtr.Zero && Pdfium.FPDFTextObj_GetTextRenderMode(part) == Pdfium.Invisible) continue;
                if (character == '\n') result.Append('\n');
                else if (character is >= ' ' and < 0xFFFE && !char.IsControl((char)character)) result.Append((char)character);
                else if (character is > 0xFFFF and <= 0x10FFFF) result.Append(char.ConvertFromUtf32((int)character));
            }
            return result.ToString().Trim();
        }
        finally { Pdfium.FPDFText_ClosePage(text); }
    }

    // ---------- limits ----------

    /// <summary>
    /// False when the memory can't be limited: the agent then doesn't open PDFs. The other limits are left out where they
    /// can't be set; <see cref="PdfPages"/> still looks at the clock.
    /// </summary>
    private static bool LimitItself()
    {
        if (OperatingSystem.IsWindows())
        {
            const uint failCriticalErrors = 1, noGeneralFaultBox = 2;
            SetErrorMode(failCriticalErrors | noGeneralFaultBox); // no window and no error report (with the receipt in it) after a crash
            return WindowsJob.LimitThisProcess(MaxMemory, TimeSpan.FromSeconds(MaxCpuSeconds));
        }
        if (OperatingSystem.IsLinux())
        {
            const int cpu = 0, data = 2, core = 4;
            _ = Limit(cpu, MaxCpuSeconds);
            _ = Limit(core, 0); // no memory image with the receipt in it after a crash
            return Limit(data, MaxMemory); // memory it could write to; not its addresses, of which .NET reserves far more than it uses
        }
        return false;

        static bool Limit(int resource, ulong value)
        {
            if (getrlimit(resource, out var limit) != 0) return false;
            value = Math.Min(value, limit.Maximum); // a stricter hard limit from outside stays; a soft one is raised to ours
            limit = new ResourceLimit { Current = value, Maximum = value };
            return setrlimit(resource, in limit) == 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ResourceLimit { public ulong Current, Maximum; }

    [DllImport("libc")]
    private static extern int getrlimit(int resource, out ResourceLimit limit);

    [DllImport("libc")]
    private static extern int setrlimit(int resource, in ResourceLimit limit);

    [DllImport("kernel32.dll")]
    private static extern uint SetErrorMode(uint mode);
}
