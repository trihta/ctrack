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

    /// <summary>
    /// Null when the row is no such calculation, no unit (or one at both numbers) tells the quantity, or the numbers
    /// don't multiply to the line total: then one was misread or the row belongs to another item.
    /// </summary>
    public static decimal? Quantity(string? row, long totalMinor)
    {
        if (row is null || Product().Match(row) is not { Success: true } m) return null;
        var (first, second) = (Units.Contains(m.Groups["ua"].Value), Units.Contains(m.Groups["ub"].Value));
        if (first == second) return null;
        if (Number(m.Groups["a"].Value) is not { } a || Number(m.Groups["b"].Value) is not { } b) return null;
        try
        {
            // Weights and prices are printed rounded: each may be off by half of its last decimal, and the total by a cent.
            var tolerance = .01m + a.Value * b.HalfStep + b.Value * a.HalfStep;
            if (Math.Abs(a.Value * b.Value - Math.Abs(totalMinor) / 100m) > tolerance) return null;
        }
        catch (OverflowException) { return null; } // numbers no receipt has
        var quantity = first ? a.Value : b.Value;
        return quantity > 0 ? quantity : null;
    }

    /// <summary>The number, and half of its last decimal; a whole number is exact.</summary>
    private static (decimal Value, decimal HalfStep)? Number(string text)
    {
        if (!decimal.TryParse(text.Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)) return null;
        var halfStep = value.Scale == 0 ? 0 : .5m;
        for (var i = 0; i < value.Scale; i++) halfStep /= 10;
        return (value, halfStep);
    }
}
