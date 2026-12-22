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
        return Join(results, log) with { PurchasedOn = await DateAsync(model, withCode ?? pages[dated], results[dated].PurchasedOn, today, ct) };
    }

    /// <summary>
    /// The pages of one receipt as one result: the store from the first page that names one, the total from the last page
    /// that shows one (earlier ones carry a subtotal forward), and all lines in order. The date is left to the caller.
    /// </summary>
    internal static ReceiptResult Join(IReadOnlyList<ReceiptResult> pages, TextWriter? log = null)
    {
        if (pages.Count == 1) return pages[0];
        var totalFrom = LastPage(p => p.TotalMinor is not (null or 0));
        if (totalFrom < 0) totalFrom = LastPage(p => p.TotalMinor is not null);
        var total = totalFrom < 0 ? null : pages[totalFrom].TotalMinor;
        // A page that still has lines after the one with the total: that was only a subtotal, and proves nothing.
        var lines = WithoutRepeats(pages, totalFrom >= LastPage(p => p.Lines.Count > 0) ? total : null);
        // Only how many: the log holds nothing of what is on a receipt.
        var dropped = pages.Sum(p => p.Lines.Count) - lines.Count;
        if (dropped > 0) log?.WriteLine($"{DateTime.Now:HH:mm:ss} PDF: repeated lines left out: {dropped}");
        return new ReceiptResult(pages.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.Store))?.Store, null, total,
            pages.FirstOrDefault(p => p.Currency is not null)?.Currency, lines);

        int LastPage(Func<ReceiptResult, bool> has)
        {
            for (var i = pages.Count - 1; i >= 0; i--) if (has(pages[i])) return i;
            return -1;
        }
    }

    /// <summary>More ways than this to leave lines out are no evidence for any of them.</summary>
    private const int MaxWays = 10_000;

    /// <summary>
    /// All lines, without those a page repeats from the end of the one before, and without second copies of a page. Only on
    /// evidence, because a line too many is seen in the review and a missing one isn't: what is left adds up to the total, in
    /// one way only, or a whole page is a second copy.
    /// </summary>
    private static List<ResultLine> WithoutRepeats(IReadOnlyList<ReceiptResult> pages, long? total)
    {
        if (total is not null && Sum(Left(new int[pages.Count])) == total) return Left(new int[pages.Count]);

        // For each page, how many of its first lines may be repeats; 0 is always one of them.
        var copies = pages.Select((_, i) => IsCopy(i)).ToArray();
        var choices = pages.Select((page, i) =>
        {
            var before = pages.Take(i).SelectMany(p => p.Lines).ToList();
            return Enumerable.Range(0, page.Lines.Count + 1)
                .Where(n => n == 0 || n == page.Lines.Count && copies[i] || n <= before.Count && before.TakeLast(n).SequenceEqual(page.Lines.Take(n))).ToArray();
        }).ToArray();

        if (total is not null && choices.Aggregate(1L, (ways, c) => Math.Min(MaxWays + 1, ways * c.Length)) <= MaxWays)
        {
            var right = Ways(0, []).Where(w => Sum(Left(w)) == total).GroupBy(w => w.Sum()).MinBy(g => g.Key)?.Select(Left).ToList();
            if (right is not null && right.All(l => l.SequenceEqual(right[0]))) return right[0];
        }
        return Left([.. pages.Select((p, i) => copies[i] ? p.Lines.Count : 0)]);

        List<ResultLine> Left(int[] repeated) => [.. pages.SelectMany((p, i) => p.Lines.Skip(repeated[i]))];

        static decimal Sum(List<ResultLine> lines) => lines.Sum(l => (decimal)l.TotalMinor);

        IEnumerable<int[]> Ways(int page, int[] chosen) => page == choices.Length
            ? [chosen]
            : choices[page].SelectMany(n => Ways(page + 1, [.. chosen, n]));

        // One line alone, without a total, can as well be the same item bought again.
        bool IsCopy(int i) => pages[i] is { Lines.Count: > 0 } page && (page.Lines.Count > 1 || page.TotalMinor is not (null or 0))
            && pages.Take(i).Any(p => p.TotalMinor == page.TotalMinor && p.Lines.SequenceEqual(page.Lines));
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
