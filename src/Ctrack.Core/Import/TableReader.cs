using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Ctrack.Core.Import;

public enum FieldType { Text, Date, Money, Number, YesNo, Choice }

/// <param name="Names">Other headings it goes by, in English and Slovenian, apart from the title.</param>
/// <param name="Choices">For a choice: the value as it is stored, then how it can be written; the first of these is how Talerino writes it.</param>
public sealed record Field(string Key, string Title, FieldType Type = FieldType.Text, bool Required = false, string[]? Names = null, (string Value, string[] Words)[]? Choices = null, int Most = 300)
{
    /// <summary>How a stored value is written in an exported file.</summary>
    public string? Word(string? value) => Choices?.FirstOrDefault(c => c.Value == value).Words?[0] ?? value;
}

/// <summary>What the person has said about a file, or said the last time for one with the same headings.</summary>
/// <param name="Columns">Which column holds a field; -1: none.</param>
/// <param name="Dates">dmy, mdy or ymd.</param>
/// <param name="Decimal">"," or ".".</param>
public sealed record TableChoice(Dictionary<string, int>? Columns = null, string? Dates = null, string? Decimal = null);

/// <summary>Something the file doesn't say: the same text can mean two things.</summary>
public sealed record Question(string Kind, string Example, string[][] Answers);

public sealed record TableRow(int Line, Dictionary<string, object?> Values, string? Problem);

/// <param name="Headings">The headings as in the file, with an example from the first rows.</param>
/// <param name="Layout">The same for every file with these headings.</param>
public sealed record TableResult(string[][] Headings, TableChoice Choice, Question[] Questions, List<TableRow> Rows, string Layout);

/// <summary>From the cells of a CSV or Excel file to typed values: finds the headings, which column is what, and how days and amounts are written.</summary>
public static partial class TableReader
{
    public static List<Cell[]> Cells(byte[] file)
    {
        if (file.Length > ImportLimits.Bytes) throw new ImportException("The file is too large. The maximum size is 10 MB.");
        if (file is [(byte)'P', (byte)'K', ..]) return Xlsx.Read(file);
        if (file is [0xD0, 0xCF, 0x11, 0xE0, ..]) throw new ImportException("This file uses the old Excel format (.xls) or is password-protected. Save it as .xlsx without a password and try again.");
        if (file is [(byte)'%', (byte)'P', (byte)'D', (byte)'F', ..]) throw new ImportException("PDF files cannot be imported. Download the file from your bank in the format CAMT.053, MT940, OFX or CSV.");
        if (file.AsSpan(0, Math.Min(file.Length, 2000)).Count((byte)0) > 0 && file is not ([0xFF, 0xFE, ..] or [0xFE, 0xFF, ..])) throw new ImportException("This file type is not supported. Supported types: Excel (.xlsx) and CSV; for the ledger also bank files.");
        return Csv.Read(FileText.Decode(file));
    }

    public static TableResult Read(List<Cell[]> cells, IReadOnlyList<Field> fields, Func<string, TableChoice?>? remembered = null, TableChoice? said = null)
    {
        if (cells.Count == 0) throw new ImportException("The file is empty.");
        var names = fields.Select(f => new HashSet<string>((f.Names ?? []).Append(f.Title).Select(FileText.Key))).ToArray();
        // Banks write the account and the period above the table: the headings are where the most of them are known.
        var (at, best) = (0, 0);
        for (var i = 0; i < Math.Min(cells.Count, 40); i++)
        {
            var known = names.Count(n => cells[i].Any(c => c.Kind == CellKind.Text && n.Contains(FileText.Key(c.Text))));
            if (known > best) (at, best) = (i, known);
        }
        if (best == 0) at = Math.Max(0, cells.Take(40).ToList().FindIndex(r => r.Count(c => !c.Empty) == cells.Take(40).Max(x => x.Count(c => !c.Empty))));
        var head = cells[at];
        var data = cells.Skip(at + 1).ToList();
        if (data.Count == 0) throw new ImportException("This file contains no rows below the headings.");
        if (data.Count > ImportLimits.Rows) throw ImportLimits.TooManyRows();
        var width = Math.Max(head.Length, data.Take(200).Max(r => r.Length));
        var layout = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', head.Select(c => FileText.Key(c.Text))))));
        var before = said ?? remembered?.Invoke(layout);

        var columns = new Dictionary<string, int>();
        var guess = Guess(head, names, fields);
        foreach (var f in fields)
        {
            var column = before?.Columns?.TryGetValue(f.Key, out var c) == true ? c : guess.GetValueOrDefault(f.Key, -1);
            columns[f.Key] = column >= 0 && column < width ? column : -1;
        }

        IEnumerable<Cell> Of(FieldType type) => fields.Where(f => f.Type == type && columns[f.Key] >= 0).SelectMany(f => data.Select(r => At(r, columns[f.Key])));
        var questions = new List<Question>();
        var dates = DateOrder([.. Of(FieldType.Date)], before?.Dates, questions);
        var sign = DecimalSign([.. Of(FieldType.Money), .. Of(FieldType.Number)], before?.Decimal, questions);

        var rows = new List<TableRow>(data.Count);
        for (var i = 0; i < data.Count; i++)
        {
            var values = new Dictionary<string, object?>();
            string? problem = null;
            foreach (var f in fields)
            {
                var cell = columns[f.Key] < 0 ? new Cell("") : At(data[i], columns[f.Key]);
                if (cell.Empty) { values[f.Key] = null; continue; }
                values[f.Key] = Value(f, cell, dates, sign, ref problem);
            }
            if (values.Values.All(v => v is null) && problem is null) continue;
            foreach (var f in fields) if (f.Required && values[f.Key] is null) problem ??= $"{f.Title} is missing";
            rows.Add(new(at + i + 2, values, problem));
        }
        var headings = Enumerable.Range(0, width).Select(i => new[]
        {
            i < head.Length && !head[i].Empty ? Short(head[i].Text) : $"Column {i + 1}", Short(data.Take(50).Select(r => At(r, i).Text).FirstOrDefault(t => t.Length > 0) ?? ""),
        }).ToArray();
        return new(headings, new(columns, dates, sign), [.. questions], rows, layout);
    }

    private static Cell At(Cell[] row, int column) => column < row.Length ? row[column] : new("");
    private static string Short(string text) => text.Length > 60 ? text[..60] : text;

    /// <summary>First headings that are the same, then those that begin with a known one or hold it. A column is used once.</summary>
    private static Dictionary<string, int> Guess(Cell[] head, HashSet<string>[] names, IReadOnlyList<Field> fields)
    {
        var keys = head.Select(c => FileText.Key(c.Text)).ToArray();
        var found = new Dictionary<string, int>();
        var used = new HashSet<int>();
        foreach (var same in new Func<string, string, bool>[] { (k, n) => k == n, (k, n) => n.Length >= 4 && k.StartsWith(n, StringComparison.Ordinal), (k, n) => n.Length >= 5 && k.Contains(n, StringComparison.Ordinal) })
            for (var f = 0; f < fields.Count; f++)
            {
                if (found.ContainsKey(fields[f].Key)) continue;
                for (var i = 0; i < keys.Length; i++)
                    if (keys[i].Length > 0 && !used.Contains(i) && names[f].Any(n => same(keys[i], n))) { found[fields[f].Key] = i; used.Add(i); break; }
            }
        return found;
    }

    private static object? Value(Field f, Cell cell, string dates, string sign, ref string? problem)
    {
        switch (f.Type)
        {
            case FieldType.Date:
                if (Date(cell, dates) is { } day) return day;
                break;
            case FieldType.Money or FieldType.Number:
                if (Number(cell, sign) is { } number)
                {
                    if (Math.Abs(number) <= 1_000_000_000_000m) return f.Type == FieldType.Money ? Math.Round(number, 2, MidpointRounding.AwayFromZero) : number;
                    problem ??= $"{f.Title} is too large";
                    return null;
                }
                break;
            case FieldType.YesNo:
                switch (FileText.Key(cell.Text))
                {
                    case "1" or "yes" or "y" or "true" or "da" or "d" or "x" or "ja": return true;
                    case "0" or "no" or "n" or "false" or "ne" or "nein": return false;
                }
                break;
            case FieldType.Choice:
                var key = FileText.Key(cell.Text);
                foreach (var (value, words) in f.Choices!)
                    if (FileText.Key(value) == key || words.Any(w => FileText.Key(w) == key)) return value;
                break;
            default:
                if (cell.Text.Length <= f.Most) return string.Concat(cell.Text.Where(c => !char.IsControl(c) || c is '\n' or '\t'));
                problem ??= $"{f.Title} is too long";
                return null;
        }
        problem ??= $"{f.Title}: \"{Short(cell.Text)}\" cannot be read";
        return null;
    }

    // ---------- days ----------
    [GeneratedRegex(@"^(\d{1,4})\s*[./\- ]\s*(\d{1,2})\s*[./\- ]\s*(\d{1,4})\.?(?:[T ,].*)?$", RegexOptions.CultureInvariant, 200)]
    private static partial Regex Parts();
    [GeneratedRegex(@"^(\d{8})(?:\d{4,6}.*)?$", RegexOptions.CultureInvariant, 200)]
    private static partial Regex Digits();

    /// <summary>In which order days are written here. When all of them can be read both ways, that is a question; until it is answered, the day comes first.</summary>
    private static string DateOrder(List<Cell> cells, string? said, List<Question> questions)
    {
        var texts = cells.Where(c => c is { Empty: false, Kind: CellKind.Text }).Select(c => c.Text).Distinct().ToList();
        if (texts.Count == 0) return said ?? "dmy";
        int Fit(string order) => texts.Count(t => Date(new(t), order) is not null);
        var fits = new[] { "dmy", "ymd", "mdy" }.Select(o => (Order: o, Count: Fit(o))).OrderByDescending(x => x.Count).ToList(); // stable: the day first when equal
        // With points it is always the day first.
        var both = texts.FirstOrDefault(t => !t.Contains('.') && Date(new(t), "dmy") is { } a && Date(new(t), "mdy") is { } b && a != b);
        if (both is not null && fits[0].Order is "dmy" or "mdy" && Fit("dmy") == Fit("mdy") && both is not null)
            questions.Add(new("dates", both, [["dmy", Said(both, "dmy")], ["mdy", Said(both, "mdy")]]));
        return said is "dmy" or "mdy" or "ymd" ? said : fits[0].Order;

        static string Said(string text, string order) => Date(new(text), order)!.Value.ToString("d MMMM yyyy", CultureInfo.InvariantCulture);
    }

    private static DateOnly? Date(Cell cell, string order)
    {
        if (cell.Kind == CellKind.Date) return DateOnly.TryParseExact(cell.Text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var ready) ? ready : null;
        int y, m, d;
        if (Parts().Match(cell.Text) is { Success: true } p)
        {
            var (a, b, c) = (int.Parse(p.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(p.Groups[2].Value, CultureInfo.InvariantCulture), int.Parse(p.Groups[3].Value, CultureInfo.InvariantCulture));
            // Four digits are a year wherever they stand.
            if (p.Groups[1].Length >= 3) (y, m, d) = (a, b, c);
            else if (order == "ymd" && p.Groups[3].Length <= 2) (y, m, d) = (a, b, c);
            else if (order == "mdy") (m, d, y) = (a, b, c);
            else (d, m, y) = (a, b, c);
        }
        else if (Digits().Match(cell.Text) is { Success: true } n)
        {
            var t = n.Groups[1].Value;
            (y, m, d) = order == "ymd" || t.StartsWith("20", StringComparison.Ordinal) || t.StartsWith("19", StringComparison.Ordinal) ? (Num(t[..4]), Num(t[4..6]), Num(t[6..])) : (Num(t[4..]), Num(t[2..4]), Num(t[..2]));
        }
        else return null;
        if (y < 100) y += 2000;
        return y is >= 1970 and <= 2200 && m is >= 1 and <= 12 && d >= 1 && d <= DateTime.DaysInMonth(y, m) ? new DateOnly(y, m, d) : null;

        static int Num(string s) => int.Parse(s, CultureInfo.InvariantCulture);
    }

    // ---------- numbers ----------
    /// <summary>
    /// Which sign stands before the cents, judged by all the numbers: the last of two different signs; one that isn't followed by exactly three
    /// digits. When only numbers like 1.234 are there, that is a question.
    /// </summary>
    private static string DecimalSign(List<Cell> cells, string? said, List<Question> questions)
    {
        var (comma, point) = (0, 0);
        string? unclear = null;
        foreach (var c in cells)
        {
            if (c.Empty || c.Kind != CellKind.Text || !Amount().IsMatch(c.Text)) continue;
            var t = Bare(c.Text, out _);
            var (lastComma, lastPoint) = (t.LastIndexOf(','), t.LastIndexOf('.'));
            if (lastComma < 0 && lastPoint < 0) continue;
            if (lastComma >= 0 && lastPoint >= 0) { if (lastComma > lastPoint) comma++; else point++; continue; }
            var (at, sign) = lastComma >= 0 ? (lastComma, ',') : (lastPoint, '.');
            // Twice the same sign can only part thousands, so the other one is for the cents.
            if (t.IndexOf(sign) != at) { if (sign == ',') point++; else comma++; }
            else if (t.Length - at - 1 != 3 || t.TrimStart('0')[0] == sign || at > 3) { if (sign == ',') comma++; else point++; }
            else if (Number(c, ",") is not null && Number(c, ".") is not null) unclear ??= c.Text;
        }
        if (unclear is not null && comma == 0 && point == 0)
        {
            var sign = unclear.Contains(',') ? "," : ".";
            string Read(string s) => Number(new(unclear), s)!.Value.ToString("0.###", CultureInfo.InvariantCulture);
            var other = sign == "," ? "." : ",";
            questions.Add(new("decimal", unclear, [[other, $"{Read(other)}{(other == "," ? ",00" : ".00")}"], [sign, Read(sign).Replace('.', sign[0])]]));
            return said is "," or "." ? said : other; // whole thousands are more common than three decimals
        }
        return said is "," or "." && comma == point ? said : comma >= point && comma + point > 0 ? "," : ".";
    }

    /// <summary>Digits and signs only: without the currency, spaces and apostrophes between thousands, and with a minus wherever it was written.</summary>
    private static string Bare(string text, out bool minus)
    {
        var t = text.Trim();
        minus = false;
        if (t.StartsWith('(') && t.EndsWith(')')) { minus = true; t = t[1..^1]; }
        var bare = new StringBuilder(t.Length);
        foreach (var c in t)
        {
            if (c is '-' or '\u2212' or '\u2013') minus = true;
            else if (char.IsAsciiDigit(c) || c is '.' or ',') bare.Append(c);
        }
        return bare.ToString().TrimEnd('.', ',');
    }

    [GeneratedRegex(@"^[\s(+\-\u2212\u2013]*(?:[A-Za-z€$£¥]{1,3}\.?)?[\s+\-\u2212\u2013]*[\d][\d.,\s\u00A0\u202F'\u2019]*[\s\-\u2212\u2013+]*(?:[A-Za-z€$£¥]{1,3}|,-)?[\s)]*$", RegexOptions.CultureInvariant, 200)]
    private static partial Regex Amount();

    private static decimal? Number(Cell cell, string sign)
    {
        if (cell.Kind == CellKind.Number) return decimal.TryParse(cell.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var ready) ? ready : null;
        if (cell.Kind != CellKind.Text || !Amount().IsMatch(cell.Text)) return null;
        var t = Bare(cell.Text, out var minus);
        var (cents, thousands) = sign == "," ? (',', '.') : ('.', ',');
        var at = t.LastIndexOf(cents);
        if (at >= 0 && t.IndexOf(cents) != at) return null; // twice the sign of the cents
        // What parts thousands has three digits after it, or it isn't that.
        var whole = at < 0 ? t : t[..at];
        var groups = whole.Split(thousands);
        if (groups.Length > 1 && (groups[0].Length is 0 or > 3 || groups.Skip(1).Any(g => g.Length != 3))) return null;
        if (at >= 0 && t[(at + 1)..].Contains(thousands)) return null;
        if (!decimal.TryParse($"{string.Concat(groups)}.{(at < 0 ? "0" : t[(at + 1)..])}", NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number)) return null;
        return minus ? -number : number;
    }
}
