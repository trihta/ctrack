using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using OpenCvSharp;

namespace Ctrack.ReceiptAgent;

/// <summary>A PDF that can't be read. The message is one of a few fixed ones and says nothing about what is in the file.</summary>
public sealed class UnreadablePdfException(string message) : NotSupportedException(message);

/// <summary>The pages of a PDF, prepared for the model. The file is opened by <see cref="PdfWorker"/> in another process.</summary>
public static class PdfPages
{
    public const string ContentType = "application/pdf";

    internal const string Damaged = "The PDF is damaged and could not be opened.",
        Protected = "The PDF is protected with a password; upload one without it.",
        TooManyPages = "The PDF has more than 5 pages; upload only the pages of the receipt.",
        Empty = "The PDF has no page with anything on it.",
        TooSlow = "The PDF took too long to open; upload a photo of the receipt instead.";

    /// <summary>For the whole file, without what the agent does with the pages itself. An ordinary page takes less than a second.</summary>
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    private static (string Program, string[] Arguments)? _program;

    /// <summary>This program opens PDFs itself, by being started once more (see <see cref="PdfWorker.Run"/>).</summary>
    internal static void RememberProgram()
    {
        if (Environment.ProcessPath is not { } path) return;
        // Not published, but started as "dotnet ctrack-agent.dll": the second start needs the .dll too.
        _program = IsDotnet(path) ? (path, [Path.GetFullPath(Environment.GetCommandLineArgs()[0])]) : (path, []);
    }

    private static bool IsDotnet(string path) => Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// At most 5 pages, without empty ones, in their order. A page is straight and evenly lit: only its fiscal code is looked
    /// for, and it is shrunk. Throws <see cref="UnreadablePdfException"/> when the file can't be read as a whole.
    /// </summary>
    public static Task<IReadOnlyList<PreparedPhoto>> ReadAsync(byte[] pdf, int maxSide, TextWriter? log, CancellationToken ct, TimeSpan? limit = null) =>
        ReadAsync(pdf, page => ImagePrep.PreparePage(page, maxSide, log), ct, limit ?? Limit);

    internal static async Task<IReadOnlyList<PreparedPhoto>> ReadAsync(byte[] pdf, Func<Mat, PreparedPhoto> prepare, CancellationToken ct, TimeSpan limit)
    {
        // Tests call this from a program that isn't the agent's.
        var (program, arguments) = _program ?? ("dotnet", [Path.Combine(AppContext.BaseDirectory, "ctrack-agent.dll")]);
        var info = new ProcessStartInfo(program, [.. arguments, PdfWorker.Argument])
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        using var process = Process.Start(info) ?? throw new InvalidOperationException("The PDF reader could not be started.");
        if (OperatingSystem.IsWindows()) EndWithParent.Add(process);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(limit);
        var waiting = Stopwatch.StartNew();
        try
        {
            // Ending the process is what ends the waiting below: its pipes close.
            using var ending = stop.Token.Register(() => Kill(process));
            var sending = SendAsync(process, pdf);
            var ignoring = process.StandardError.BaseStream.CopyToAsync(Stream.Null, CancellationToken.None); // a crash can be loud
            var pages = await ReceiveAsync(process.StandardOutput.BaseStream, OwnWork);
            if (pages is null) Kill(process); // it may be waiting for its nonsense to be read
            await Task.WhenAll(sending, ignoring, process.WaitForExitAsync(CancellationToken.None));

            ct.ThrowIfCancellationRequested();
            if (process.ExitCode == PdfWorker.Done && pages is not null)
                return pages.Count > 0 ? pages : throw new UnreadablePdfException(Empty);
            throw Problem(process.ExitCode, tooSlow: stop.IsCancellationRequested);
        }
        finally { Kill(process); }

        // The clock stands still: a slow computer that prepares five pages is not the file's fault.
        PreparedPhoto? OwnWork(byte[] grey, int width, int height, string text)
        {
            waiting.Stop();
            stop.CancelAfter(Timeout.InfiniteTimeSpan);
            try { return Prepare(grey, width, height, text, prepare); }
            finally
            {
                var left = limit - waiting.Elapsed;
                stop.CancelAfter(left > TimeSpan.Zero ? left : TimeSpan.Zero);
                waiting.Start();
            }
        }
    }

    /// <summary>What an exit code means. Only what is wrong with the file is told as such; the rest is a failed reading.</summary>
    internal static Exception Problem(int exitCode, bool tooSlow) => exitCode switch
    {
        PdfWorker.NoPdfium => new InvalidOperationException("PDFium could not be loaded."),
        PdfWorker.NoLimit => new InvalidOperationException("The memory for opening PDFs could not be limited."),
        PdfWorker.Protected => new UnreadablePdfException(Protected),
        PdfWorker.TooManyPages => new UnreadablePdfException(TooManyPages),
        PdfWorker.NoPages => new UnreadablePdfException(Empty),
        PdfWorker.Damaged => new UnreadablePdfException(Damaged),
        _ => new UnreadablePdfException(tooSlow ? TooSlow : Damaged), // ended by us, by its limits, or it crashed
    };

    private static void Kill(Process process)
    {
        try { process.Kill(); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { } // it has ended
    }

    private static async Task SendAsync(Process process, byte[] pdf)
    {
        try
        {
            await process.StandardInput.BaseStream.WriteAsync(pdf);
            process.StandardInput.Close();
        }
        catch (IOException) { } // it has ended without reading everything; its exit code says why
    }

    /// <summary>
    /// Null when the answer breaks off or makes no sense: the process has had a hostile file in its hands, so nothing it says
    /// is taken for granted. Each page is prepared as it comes, so there is never more than one in memory at full size.
    /// </summary>
    private static async Task<List<PreparedPhoto>?> ReceiveAsync(Stream from, Func<byte[], int, int, string, PreparedPhoto?> prepare)
    {
        var pages = new List<PreparedPhoto>();
        try
        {
            var count = (await NumbersAsync(1))[0];
            if (count is < 1 or > PdfWorker.MaxPages) return null;
            for (var i = 0; i < count; i++)
            {
                var (width, height, length) = await NumbersAsync(3) is [var w, var h, var l] ? (w, h, l) : default;
                if (width is < 1 or > PdfWorker.MaxSide || height is < 1 or > PdfWorker.MaxSide || length is < 0 or > PdfWorker.MaxText * 4) return null;
                var grey = await BytesAsync(width * height);
                var text = Encoding.UTF8.GetString(await BytesAsync(length));
                if (prepare(grey, width, height, text) is { } page) pages.Add(page);
            }
            return pages;
        }
        catch (Exception ex) when (ex is EndOfStreamException or IOException) { return null; }

        async Task<int[]> NumbersAsync(int count)
        {
            var bytes = await BytesAsync(count * 4);
            return [.. Enumerable.Range(0, count).Select(i => BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(i * 4)))];
        }

        async Task<byte[]> BytesAsync(int count)
        {
            var bytes = new byte[count];
            await from.ReadExactlyAsync(bytes);
            return bytes;
        }
    }

    /// <summary>Null for an empty page: the model would invent something.</summary>
    private static PreparedPhoto? Prepare(byte[] grey, int width, int height, string text, Func<Mat, PreparedPhoto> prepare)
    {
        if (grey.Max() - grey.Min() < 16) return null;
        using var page = new Mat(height, width, MatType.CV_8UC1);
        Marshal.Copy(grey, 0, page.Data, grey.Length); // a new Mat has no gaps between its rows
        using var colour = new Mat();
        Cv2.CvtColor(page, colour, ColorConversionCodes.GRAY2BGR);
        return prepare(colour) with { Text = Usable(text) ? text : null };
    }

    /// <summary>
    /// Whether the text is worth showing to the model: words and amounts, not only a page number, and not the nonsense that
    /// comes from fonts which don't say what their characters mean.
    /// </summary>
    internal static bool Usable(string text)
    {
        var (good, strange, digits) = (0, 0, 0);
        foreach (var c in text)
        {
            if (char.IsDigit(c)) digits++;
            if (char.IsLetterOrDigit(c)) good++;
            else if (c == '\uFFFD' || char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.PrivateUse or System.Globalization.UnicodeCategory.OtherNotAssigned) strange++;
        }
        return good >= 30 && digits >= 5 && strange * 20 <= good;
    }
}
