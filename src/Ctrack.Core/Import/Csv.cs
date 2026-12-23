using System.Globalization;
using System.Text;

namespace Ctrack.Core.Import;

public static class Csv
{
    private static readonly char[] Separators = [';', ',', '\t', '|'];

    public static List<Cell[]> Read(string text)
    {
        // Excel writes the separator into the first line when told to.
        char? named = null;
        if (text.StartsWith("sep=", StringComparison.OrdinalIgnoreCase) && text.Length > 4) { named = text[4]; text = text[(text.IndexOf('\n') + 1)..]; }
        var separator = named ?? Guess(text);
        var rows = new List<Cell[]>();
        foreach (var fields in Split(text, separator, int.MaxValue))
        {
            if (fields.All(f => f.Length == 0)) continue;
            if (rows.Count > ImportLimits.Rows + 100) throw ImportLimits.TooManyRows();
            rows.Add([.. fields.Take(ImportLimits.Columns).Select(f => new Cell(Plain(f)))]);
        }
        return rows;
    }

    /// <summary>The apostrophe that keeps a spreadsheet from taking a text for a formula goes again.</summary>
    private static string Plain(string field)
    {
        var f = field.Trim();
        if (f.Length > ImportLimits.CellText) f = f[..ImportLimits.CellText];
        return f is ['\'', '=' or '+' or '-' or '@' or '\t' or '\r', ..] ? f[1..].Trim() : f;
    }

    /// <summary>The separator that gives the most lines the same number of fields, more than one.</summary>
    private static char Guess(string text)
    {
        var (best, most) = (';', 0);
        foreach (var s in Separators)
        {
            var counts = Split(text, s, 60).Where(f => f.Count > 1).GroupBy(f => f.Count).ToList();
            var score = counts.Count == 0 ? 0 : counts.Max(g => g.Count() * 100 + Math.Min(g.Key, 50));
            if (score > most) (best, most) = (s, score);
        }
        return best;
    }

    private static IEnumerable<List<string>> Split(string text, char separator, int most)
    {
        var fields = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c != '"') field.Append(c);
                else if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else quoted = false;
            }
            else if (c == '"' && IsBlank(field)) { field.Clear(); quoted = true; }
            else if (c == separator) { fields.Add(field.ToString()); field.Clear(); }
            else if (c is '\n' or '\r')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                fields.Add(field.ToString());
                field.Clear();
                yield return fields;
                if (--most <= 0) yield break;
                fields = [];
            }
            else field.Append(c);
        }
        if (field.Length > 0 || fields.Count > 0) { fields.Add(field.ToString()); yield return fields; }
    }

    private static bool IsBlank(StringBuilder s)
    {
        for (var i = 0; i < s.Length; i++) if (s[i] != ' ') return false;
        return true;
    }

    /// <summary>With the separator and the decimal sign the person's spreadsheet expects, and a byte order mark, so that č, š and ž are right in Excel.</summary>
    public static byte[] Write(IReadOnlyList<OutColumn> columns, IEnumerable<object?[]> rows, bool decimalComma)
    {
        var separator = decimalComma ? ';' : ',';
        var csv = new StringBuilder("\uFEFF");
        csv.AppendJoin(separator, columns.Select(c => Quote(c.Title))).Append("\r\n");
        foreach (var row in rows) csv.AppendJoin(separator, row.Select((v, i) => Quote(Text(v, columns[i].Money)))).Append("\r\n");
        return Encoding.UTF8.GetBytes(csv.ToString());

        string Text(object? value, bool money) => value switch
        {
            null => "",
            bool b => b ? "Yes" : "No",
            decimal d => decimalComma ? Number(d, money).Replace('.', ',') : Number(d, money),
            DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            // A text that starts like a formula would be run by a spreadsheet; the apostrophe makes it text.
            string s => s.Length > 0 && "=+-@\t\r".Contains(s[0]) ? "'" + s : s,
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? "",
        };
        string Quote(string text) => text.AsSpan().IndexOfAny(['"', separator, '\n', '\r']) >= 0 ? $"\"{text.Replace("\"", "\"\"")}\"" : text;
    }

    internal static string Number(decimal d, bool money) => d.ToString(money ? "0.00##" : "0.####", CultureInfo.InvariantCulture);
}
