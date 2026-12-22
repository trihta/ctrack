namespace Ctrack.ReceiptAgent;

/// <summary>From a photo or a PDF to a result: prepares the pictures, asks the model, joins the pages, and settles the date.</summary>
public static class ReceiptReader
{
    private const int UsualDays = 31; // people scan receipts soon

    public static async Task<ReceiptResult> ReadAsync(IReceiptModel model, byte[] image, string contentType, int maxSide, DateOnly today, CancellationToken ct,
        TextWriter? log = null)
    {
        var pages = contentType == PdfPages.ContentType
            ? await PdfPages.ReadAsync(image, maxSide, log, ct)
            : [ImagePrep.Prepare(image, contentType, maxSide, log: log)];
        var results = new List<ReceiptResult>();
        foreach (var page in pages) results.Add(await model.ReadAsync(page.Jpeg, page.Text, ct));

        // The date from a page with a fiscal code; otherwise the first likely one, or any, and the doubt check looks at that page.
        var dated = results.FindIndex(r => Likely(r.PurchasedOn, today));
        if (dated < 0) dated = Math.Max(0, results.FindIndex(r => r.PurchasedOn is not null));
        var withCode = pages.FirstOrDefault(p => p.Code is not null);
        return Join(results) with { PurchasedOn = await DateAsync(model, withCode ?? pages[dated], results[dated].PurchasedOn, today, ct) };
    }

    /// <summary>
    /// The pages of one receipt as one result: the store from the first page that names one, the total from the last page
    /// that shows one (earlier ones carry a subtotal forward), and all lines in order. The date is left to the caller.
    /// </summary>
    internal static ReceiptResult Join(IReadOnlyList<ReceiptResult> pages, TextWriter? log = null)
    {
        if (pages.Count == 1) return pages[0];
        var total = pages.LastOrDefault(p => p.TotalMinor is not (null or 0))?.TotalMinor ?? pages.LastOrDefault(p => p.TotalMinor is not null)?.TotalMinor;
        List<ResultLine> all = [.. pages.SelectMany(p => p.Lines)], lines = [];
        foreach (var page in pages)
        {
            // Lines that a page repeats from the end of the one before (or a whole second copy) count once.
            var repeated = Enumerable.Range(0, Math.Min(lines.Count, page.Lines.Count) + 1)
                .Last(n => lines.TakeLast(n).SequenceEqual(page.Lines.Take(n)));
            lines.AddRange(page.Lines.Skip(repeated));
        }
        // Unless the same item was really bought again: then the sum is right only with all of them.
        if (lines.Count < all.Count && all.Sum(l => (decimal)l.TotalMinor) == total) lines = all;
        return new ReceiptResult(pages.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.Store))?.Store, null, total,
            pages.FirstOrDefault(p => p.Currency is not null)?.Currency, lines);
    }

    /// <summary>
    /// The fiscal code's date if there is one. Otherwise the model's; when that is doubtful it is asked once more, and
    /// only a likely answer replaces the first. The app warns about a doubtful date that stays.
    /// </summary>
    public static async Task<DateOnly?> DateAsync(IReceiptModel model, PreparedPhoto photo, DateOnly? read, DateOnly today, CancellationToken ct)
    {
        if (photo.Code is { } code) return DateOnly.FromDateTime(code.IssuedAt);
        if (Likely(read, today)) return read;
        try
        {
            var second = await model.ReadDateAsync(photo.Jpeg, ct);
            return Likely(second, today) ? second : read;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return read; // the receipt itself was read: a failed second question must not lose it
        }
    }

    private static bool Likely(DateOnly? date, DateOnly today) => date is { } d && d <= today && d >= today.AddDays(-UsualDays);
}
