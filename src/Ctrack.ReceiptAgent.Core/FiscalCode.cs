using System.Globalization;

namespace Ctrack.ReceiptAgent;

/// <summary>
/// The record in the QR code of a Slovenian fiscal receipt (FURS technical documentation 2.9, chapter 11), 60 digits:
/// ZOI as a decimal number (39), the issuer's tax number (8), date and time yyMMddHHmmss (12), control digit (1).
/// </summary>
public sealed record FiscalCode(string Zoi, string TaxNumber, DateTime IssuedAt)
{
    /// <summary>Null when the text is anything else: another kind of code, a wrong control digit, an impossible date.</summary>
    public static FiscalCode? Parse(string? text)
    {
        if (text is not { Length: 60 } || !text.All(char.IsAsciiDigit)) return null;
        if (text[..59].Sum(c => c - '0') % 10 != text[59] - '0') return null;
        if (!UInt128.TryParse(text.AsSpan(0, 39), NumberStyles.None, CultureInfo.InvariantCulture, out var zoi)) return null;
        // "20" in front: a two-digit year alone would be read as 1930 to 2029.
        if (!DateTime.TryParseExact("20" + text[47..59], "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
            return null;
        return new FiscalCode(zoi.ToString("x32", CultureInfo.InvariantCulture), text[39..47], at);
    }
}
