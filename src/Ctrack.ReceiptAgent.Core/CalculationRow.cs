using System.Globalization;
using System.Text.RegularExpressions;

namespace Ctrack.ReceiptAgent;

/// <summary>
/// The quantity in a printed row like "4.65 * 2.00 KOS = 9.30" (price x quantity) or "1,234 kg x 1,99" (quantity x
/// price). A small model copies such a row well but mixes the two numbers up; the unit tells which is the quantity.
/// </summary>
public static partial class CalculationRow
{
    [GeneratedRegex(@"(?<a>\d+(?:[.,]\d+)?)\s*(?<ua>[\p{L}]*)\.?\s*[*x×]\s*(?<b>\d+(?:[.,]\d+)?)\s*(?<ub>[\p{L}]*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Product();

    private static readonly HashSet<string> Units = new(["KOS", "KOM", "KG", "DAG", "G", "L", "LIT", "DL", "ML", "M", "M2", "KPL", "PAR"], StringComparer.OrdinalIgnoreCase);

    /// <summary>Null when the row is no such calculation, or no unit (or one at both numbers) tells the quantity.</summary>
    public static decimal? Quantity(string? row)
    {
        if (row is null || Product().Match(row) is not { Success: true } m) return null;
        var (first, second) = (Units.Contains(m.Groups["ua"].Value), Units.Contains(m.Groups["ub"].Value));
        if (first == second) return null;
        var number = m.Groups[first ? "a" : "b"].Value.Replace(',', '.');
        return decimal.TryParse(number, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var quantity) && quantity > 0 ? quantity : null;
    }
}
