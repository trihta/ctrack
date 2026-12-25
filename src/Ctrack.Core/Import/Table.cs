using System.Text;

namespace Ctrack.Core.Import;

/// <summary>A file that can't be read, with a sentence for the person who chose it.</summary>
public sealed class ImportException(string message) : Exception(message);

public enum CellKind : byte { Text, Number, Date, YesNo }

/// <summary>One cell. A number is written with a point, a date as yyyy-MM-dd, yes and no as 1 and 0; a text is as it stands in the file.</summary>
public readonly record struct Cell(string Text, CellKind Kind = CellKind.Text)
{
    public bool Empty => Text.Length == 0;
}

/// <summary>A column of an exported table.</summary>
public sealed record OutColumn(string Title, bool Money = false);

public static class ImportLimits
{
    public const int Bytes = 10 << 20;
    public const int Rows = 20_000;
    public const int Columns = 200;
    /// <summary>How much an Excel file may grow when it is unpacked.</summary>
    public const long Unpacked = 100L << 20;
    public const int CellText = 32_767;

    internal static ImportException TooManyRows() => new($"The file has more than {Rows:N0} rows. Split it into smaller files.".Replace(",", " "));
}

/// <summary>Text of a file whose encoding nobody tells: Unicode when it is, otherwise what Windows uses in Central Europe.</summary>
public static class FileText
{
    static FileText() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static string Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes is [0xEF, 0xBB, 0xBF, ..]) return Encoding.UTF8.GetString(bytes[3..]);
        if (bytes is [0xFF, 0xFE, ..]) return Encoding.Unicode.GetString(bytes[2..]);
        if (bytes is [0xFE, 0xFF, ..]) return Encoding.BigEndianUnicode.GetString(bytes[2..]);
        try { return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes); }
        catch (DecoderFallbackException) { return Encoding.GetEncoding(1250).GetString(bytes); }
    }

    // The letters from U+00C0 to U+017F without marks. A table, because the containers carry no Unicode data (InvariantGlobalization).
    private const string Bare = "aaaaaaaceeeeiiiidnoooooxouuuuypsaaaaaaaceeeeiiiidnooooo ouuuuypy" +
        "aaaaaaccccccccddddeeeeeeeeeegggggggghhhhiiiiiiiiiiiijjkkkllllllllllnnnnnnnnnoooooooorrrrrrssssssssttttttuuuuuuuuuuuuwwyyyzzzzzzs";

    /// <summary>For comparing headings and names: small letters without marks, and only letters and digits.</summary>
    public static string Key(string text)
    {
        var key = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            var c = ch is >= '\u00C0' and < '\u0180' ? Bare[ch - 0xC0] : char.ToLowerInvariant(ch);
            if (char.IsLetterOrDigit(c)) key.Append(c);
        }
        return key.ToString();
    }
}
