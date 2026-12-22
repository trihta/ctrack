namespace Ctrack.ReceiptAgent;

public sealed class UnreadablePdfException(string message) : NotSupportedException(message);

/// <summary>Not written yet.</summary>
public static class PdfPages
{
    public const string ContentType = "application/pdf";

    internal const string Damaged = "The PDF is damaged and could not be opened.",
        Protected = "The PDF is protected with a password; upload one without it.",
        TooManyPages = "The PDF has more than 5 pages; upload only the pages of the receipt.",
        Empty = "The PDF has no page with anything on it.",
        TooSlow = "The PDF took too long to open; upload a photo of the receipt instead.";

    public static Task<IReadOnlyList<PreparedPhoto>> ReadAsync(byte[] pdf, int maxSide, TextWriter? log, CancellationToken ct, TimeSpan? limit = null) =>
        throw new NotSupportedException("PDF receipts are not supported by the local agent yet; upload a photo instead.");
    internal static bool Usable(string text) => false;
}

internal static class PdfWorker
{
    internal static (int Width, int Height)? PixelSize(double width, double height) => null;
}
