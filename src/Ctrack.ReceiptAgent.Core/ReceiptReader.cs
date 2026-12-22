namespace Ctrack.ReceiptAgent;

/// <summary>From a photo to a result: prepares the picture, asks the model, and settles the date.</summary>
public static class ReceiptReader
{
    private const int UsualDays = 31; // people scan receipts soon

    public static async Task<ReceiptResult> ReadAsync(IReceiptModel model, byte[] image, string contentType, int maxSide, DateOnly today, CancellationToken ct,
        TextWriter? log = null)
    {
        var photo = ImagePrep.Prepare(image, contentType, maxSide, log: log);
        var result = await model.ReadAsync(photo.Jpeg, ct);
        return result with { PurchasedOn = await DateAsync(model, photo, result.PurchasedOn, today, ct) };
    }

    /// <summary>
    /// The fiscal code's date if there is one. Otherwise the model's; when that is doubtful it is asked once more, and
    /// only a likely answer replaces the first. The app warns about a doubtful date that stays.
    /// </summary>
    public static async Task<DateOnly?> DateAsync(IReceiptModel model, PreparedPhoto photo, DateOnly? read, DateOnly today, CancellationToken ct)
    {
        if (photo.Code is { } code) return DateOnly.FromDateTime(code.IssuedAt);
        if (Likely(read)) return read;
        try
        {
            var second = await model.ReadDateAsync(photo.Jpeg, ct);
            return Likely(second) ? second : read;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return read; // the receipt itself was read: a failed second question must not lose it
        }

        bool Likely(DateOnly? date) => date is { } d && d <= today && d >= today.AddDays(-UsualDays);
    }
}
