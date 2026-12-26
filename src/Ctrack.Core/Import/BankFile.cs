using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Ctrack.Core.Import;

/// <summary>One line of a bank statement. The amount is negative when money left the account.</summary>
/// <param name="Ref">Names it for good, so that it is imported once: the bank's own reference, or a mark made of what it says.</param>
/// <param name="Reference">What the payer was asked to state, like SI00 or RF.</param>
public sealed record BankRow(string Ref, DateOnly On, long Minor, string? Currency, string? Name, string? Iban, string? Text, string? Reference, bool Pending = false, string? Problem = null);

public sealed record Statement(string Account, string? Currency, DateOnly? ClosingOn, long? ClosingMinor, IReadOnlyList<BankRow> Rows);

public sealed record BankStatements(string Format, IReadOnlyList<Statement> Statements);

/// <summary>
/// Statements as banks give them out: CAMT.052, .053 and .054 (all versions), MT940 and OFX 1 and 2. Only reading; whether something is known
/// already is decided in <see cref="BankMatch"/>.
/// </summary>
public static partial class BankFile
{
    /// <summary>Null: it is none of these, so perhaps a table.</summary>
    public static BankStatements? Read(byte[] file)
    {
        if (file.Length > ImportLimits.Bytes) throw new ImportException("The file is too large. The maximum size is 10 MB.");
        if (file is [(byte)'P', (byte)'K', ..] or [0xD0, 0xCF, ..] or [(byte)'%', (byte)'P', ..]) return null;
        var start = FileText.Decode(file.AsSpan(0, Math.Min(file.Length, 4000)));
        if (start.Contains("OFXHEADER", StringComparison.OrdinalIgnoreCase) || start.Contains("<OFX>", StringComparison.OrdinalIgnoreCase)) return Done("OFX", Ofx(FileText.Decode(file)));
        if (start.TrimStart('\uFEFF', ' ', '\r', '\n', '\t').StartsWith('<')) return Camt(file);
        if (Mt940Start().IsMatch(start)) return Done("MT940", Mt940(FileText.Decode(file)));
        return null;
    }

    private static BankStatements Done(string format, List<Statement> statements)
    {
        if (statements.Sum(s => s.Rows.Count) > ImportLimits.Rows) throw ImportLimits.TooManyRows();
        // A file can hold several statements of one account, one per day.
        var joined = statements.GroupBy(s => s.Account).Select(g =>
        {
            var last = g.Where(s => s.ClosingMinor is not null).OrderBy(s => s.ClosingOn).LastOrDefault();
            return new Statement(g.Key, g.Select(s => s.Currency).FirstOrDefault(c => c is not null), last?.ClosingOn, last?.ClosingMinor, Named([.. g.SelectMany(s => s.Rows)]));
        }).ToList();
        if (joined.Count == 0) throw new ImportException("This file does not contain a statement.");
        return new(format, joined);
    }

    /// <summary>
    /// Every row gets a name that is its own. A bank's reference counts only when no other row of the file has it; otherwise the name is made of the
    /// day, the amount and the text, with a number for those that say the same. The same payment gets the same name in every file.
    /// </summary>
    internal static IReadOnlyList<BankRow> Named(IReadOnlyList<BankRow> rows)
    {
        var often = rows.Where(r => r.Ref.Length > 0).GroupBy(r => r.Ref).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        var seen = new Dictionary<string, int>();
        return [.. rows.Select(r => r.Ref.Length is > 0 and <= 200 && !often.Contains(r.Ref) ? r : r with { Ref = Mark(r.On, r.Minor, $"{r.Ref}|{r.Name}|{r.Iban}|{r.Text}|{r.Reference}", seen) })];
    }

    /// <param name="seen">How many times each one was given out in this file.</param>
    public static string Mark(DateOnly on, long minor, string text, Dictionary<string, int> seen)
    {
        var what = $"{on:yyyy-MM-dd}|{minor}|{FileText.Key(text)}";
        var n = seen[what] = seen.GetValueOrDefault(what) + 1;
        return "h:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{what}|{n}")))[..40];
    }

    internal static string? Clean(string? text)
    {
        if (text is null) return null;
        var t = string.Concat(string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Where(c => !char.IsControl(c)));
        return t.Length == 0 ? null : t.Length > 1000 ? t[..1000] : t;
    }

    [GeneratedRegex(@"\b([A-Z]{2}\d{2}(?: ?[A-Z0-9]{4}){2,7}(?: ?[A-Z0-9]{1,3})?)\b", RegexOptions.CultureInvariant, 500)]
    private static partial Regex IbanIn();
    [GeneratedRegex(@"\b(SI ?\d{2} ?[0-9][0-9\-]{0,25}|SI ?99|RF ?\d{2} ?[A-Z0-9]{1,21})\b", RegexOptions.CultureInvariant, 500)]
    private static partial Regex ReferenceIn();

    /// <summary>An account number without spaces; null when it can't be one.</summary>
    public static string? Iban(string? text)
    {
        var t = text?.Replace(" ", "").ToUpperInvariant();
        if (t is null || t.Length is < 15 or > 34 || !char.IsAsciiLetterUpper(t[0]) || !char.IsAsciiLetterUpper(t[1]) || !t.All(char.IsAsciiLetterOrDigit)) return null;
        var rest = 0;
        foreach (var c in t[4..] + t[..4]) rest = char.IsAsciiDigit(c) ? (rest * 10 + (c - '0')) % 97 : (rest * 100 + (c - 'A' + 10)) % 97;
        return rest == 1 ? t : null;
    }

    private static string? FindIban(string text) => IbanIn().Matches(text).Select(m => Iban(m.Value)).FirstOrDefault(i => i is not null);
    private static string? FindReference(string? text) => text is null ? null : ReferenceIn().Match(text) is { Success: true } m && Iban(m.Value) is null ? m.Value.Replace(" ", "") : null;

    /// <summary>In hundredths. Null: not an amount, or one that hundredths can't hold.</summary>
    private static long? Minor(string? text, bool comma = false)
    {
        var t = text?.Trim().TrimStart('+') ?? "";
        if (comma || t.Contains(',') && !t.Contains('.')) t = t.Replace(".", "").Replace(',', '.');
        if (t.EndsWith('.')) t += "0";
        return decimal.TryParse(t, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var d) && Math.Abs(d) <= 1_000_000_000_000m && d * 100 == Math.Truncate(d * 100)
            ? (long)(d * 100) : null;
    }

    private static DateOnly? Day(string? text, string format)
    {
        var t = text?.Trim() ?? "";
        return t.Length >= format.Length && DateOnly.TryParseExact(t[..format.Length], format, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && d.Year is >= 1970 and <= 2200 ? d : null;
    }

    // ---------- CAMT ----------
    private static BankStatements? Camt(byte[] file)
    {
        XElement root;
        try
        {
            using var reader = XmlReader.Create(new MemoryStream(file, writable: false), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true, IgnoreProcessingInstructions = true });
            root = XElement.Load(reader);
        }
        catch (XmlException) { throw new ImportException("This file is damaged: it is not valid XML."); }
        var statements = new List<Statement>();
        var kind = "CAMT";
        foreach (var body in root.Elements())
        {
            var (list, name) = body.Name.LocalName switch { "BkToCstmrStmt" => ("Stmt", "CAMT.053"), "BkToCstmrAcctRpt" => ("Rpt", "CAMT.052"), "BkToCstmrDbtCdtNtfctn" => ("Ntfctn", "CAMT.054"), _ => ("", "") };
            if (list.Length == 0) continue;
            kind = name;
            foreach (var s in All(body, list)) statements.Add(CamtStatement(s));
        }
        if (statements.Count == 0) throw new ImportException("This XML file is not a bank statement (CAMT.053).");
        return Done(kind, statements);
    }

    private static IEnumerable<XElement> All(XElement? e, string name) => e?.Elements().Where(x => x.Name.LocalName == name) ?? [];
    /// <summary>The first element at the end of a path like "Acct/Id/IBAN", whatever the version's namespace.</summary>
    private static XElement? One(XElement? e, string path)
    {
        foreach (var name in path.Split('/')) e = All(e, name).FirstOrDefault();
        return e;
    }
    private static string? Str(XElement? e, params string[] paths) => paths.Select(p => Clean(One(e, p)?.Value)).FirstOrDefault(v => v is not null);
    private static DateOnly? CamtDay(XElement? e, string path) => Day(Str(e, $"{path}/Dt", $"{path}/DtTm"), "yyyy-MM-dd");
    private static long? Signed(XElement? e, string path)
    {
        var minor = Minor(Str(e, path));
        return minor is null ? null : Str(e, "CdtDbtInd") == "DBIT" ? -minor : minor;
    }

    private static Statement CamtStatement(XElement s)
    {
        var account = Str(s, "Acct/Id/IBAN", "Acct/Id/Othr/Id") ?? "";
        var currency = Str(s, "Acct/Ccy") ?? One(s, "Bal/Amt")?.Attribute("Ccy")?.Value;
        var closing = All(s, "Bal").Where(b => Str(b, "Tp/CdOrPrtry/Cd") == "CLBD").Select(b => (On: CamtDay(b, "Dt"), Minor: Signed(b, "Amt"))).LastOrDefault();
        var rows = new List<BankRow>();
        foreach (var n in All(s, "Ntry"))
        {
            var minor = Signed(n, "Amt");
            var on = CamtDay(n, "BookgDt") ?? CamtDay(n, "ValDt");
            var ccy = One(n, "Amt")?.Attribute("Ccy")?.Value ?? currency;
            var pending = (Str(n, "Sts/Cd", "Sts") ?? "BOOK") is "PDNG" or "FUTR" or "INFO";
            var extra = Str(n, "AddtlNtryInf");
            var own = Str(n, "AcctSvcrRef") ?? "";
            if (minor is null or 0 || on is null)
            {
                rows.Add(new(own, on ?? default, minor ?? 0, ccy, null, null, extra, null, pending, minor is null ? "The amount cannot be read" : minor == 0 ? "The amount is zero" : "The date is missing"));
                continue;
            }
            var parts = All(n, "NtryDtls").SelectMany(d => All(d, "TxDtls")).ToList();
            // Several payments booked as one: each on its own when the bank says how much each one was.
            var amounts = parts.Select(t => Minor(Str(t, "Amt", "AmtDtls/TxAmt/Amt"))).ToList();
            var split = parts.Count > 1 && amounts.All(a => a > 0) && amounts.Sum() == Math.Abs(minor.Value)
                        && parts.All(t => (One(t, "Amt") ?? One(t, "AmtDtls/TxAmt/Amt"))?.Attribute("Ccy")?.Value == ccy);
            if (!split) rows.Add(CamtRow(parts.Count == 1 ? parts[0] : null, own, minor.Value));
            else for (var i = 0; i < parts.Count; i++) rows.Add(CamtRow(parts[i], own.Length > 0 ? $"{own}/{i + 1}" : "", Math.Sign(minor.Value) * amounts[i]!.Value));

            BankRow CamtRow(XElement? t, string reference, long amount)
            {
                // The other side: who got it, or who sent it. For a payment that came back the bank may keep the sides as they were.
                var (first, second) = amount < 0 ? ("Cdtr", "Dbtr") : ("Dbtr", "Cdtr");
                string? Name(string side) => Str(t, $"RltdPties/{side}/Nm", $"RltdPties/{side}/Pty/Nm", $"RltdPties/{side}/Pty/OrgId/Nm", $"RltdPties/Ultmt{side}/Nm", $"RltdPties/Ultmt{side}/Pty/Nm");
                string? Account(string side) => Iban(Str(t, $"RltdPties/{side}Acct/Id/IBAN", $"RltdPties/{side}Acct/Id/Othr/Id")) is { } i && i != Iban(account) ? i : null;
                var iban = Account(first) ?? Account(second);
                var name = Name(first) ?? (Account(first) is null && Account(second) is not null ? Name(second) : null);
                var said = t is null ? null : Clean(string.Join(' ', All(One(t, "RmtInf"), "Ustrd").Select(u => u.Value)));
                var structured = Str(t, "RmtInf/Strd/CdtrRefInf/Ref");
                var end = Str(t, "Refs/EndToEndId");
                var text = said ?? Str(t, "RmtInf/Strd/AddtlRmtInf", "AddtlTxInf") ?? extra;
                return new(reference.Length > 0 ? reference : Str(t, "Refs/AcctSvcrRef") ?? "", on.Value, amount, ccy, name, iban, text, structured ?? FindReference(end) ?? FindReference(said), pending);
            }
        }
        return new(account, currency, closing.On, closing.On is null ? null : closing.Minor, rows);
    }

    // ---------- MT940 ----------
    [GeneratedRegex(@"(^|\n)\s*:20:.*?(^|\n):(25|28C?|60[FM]):", RegexOptions.CultureInvariant | RegexOptions.Singleline, 500)]
    private static partial Regex Mt940Start();
    [GeneratedRegex(@"^:(\d{2}[A-Z]?):", RegexOptions.CultureInvariant, 200)]
    private static partial Regex Mt940Tag();
    [GeneratedRegex(@"^(\d{6})(\d{4})?(R?[CD]|E[CD])([A-Z])?(\d{1,15}(?:[,.]\d{0,2})?)([A-Z][A-Z0-9]{3})?(.*)$", RegexOptions.CultureInvariant | RegexOptions.Singleline, 200)]
    private static partial Regex Mt940Line();

    private static List<Statement> Mt940(string text)
    {
        var fields = new List<(string Tag, List<string> Lines)>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r', ' ');
            // The envelope some banks leave around it, and the end of a message.
            if (line.StartsWith("{1:", StringComparison.Ordinal) || line.StartsWith("{4:", StringComparison.Ordinal)) line = line.LastIndexOf("{4:", StringComparison.Ordinal) is >= 0 and var from ? line[(from + 3)..] : "";
            if (line is "-" or "-}" or "") { if (line.Length > 0) fields.Add(("end", [])); continue; }
            if (Mt940Tag().Match(line) is { Success: true } m) fields.Add((m.Groups[1].Value, [line[m.Length..]]));
            else if (fields.Count > 0 && fields[^1].Tag != "end") fields[^1].Lines.Add(line);
        }

        var statements = new List<Statement>();
        string account = "", currency = "";
        DateOnly? closingOn = null;
        long? closing = null;
        var rows = new List<BankRow>();
        void Close()
        {
            if (account.Length > 0 || rows.Count > 0) statements.Add(new(account, currency.Length > 0 ? currency : null, closingOn, closing, [.. rows]));
            (account, currency, closingOn, closing) = ("", "", null, null);
            rows.Clear();
        }
        foreach (var (tag, lines) in fields)
        {
            var value = lines.Count > 0 ? lines[0] : "";
            switch (tag)
            {
                case "20": Close(); break;
                case "25":
                    // Some write the currency behind the number, or the bank before it.
                    var number = value.Trim();
                    if (number.Length > 3 && Iban(number) is null && number[^3..].All(char.IsAsciiLetterUpper)) { currency = number[^3..]; number = number[..^3].Trim(); }
                    account = Iban(number) ?? Iban(number[(number.LastIndexOf('/') + 1)..]) ?? number;
                    break;
                case "60F" or "60M": if (value.Length > 10) currency = value[7..10]; break;
                case "62F" or "62M":
                    if (value.Length <= 10) break;
                    currency = value[7..10];
                    closingOn = Day(value[1..7], "yyMMdd");
                    closing = Minor(value[10..], comma: true) is { } c ? value[0] == 'D' ? -c : c : null;
                    break;
                case "61": rows.Add(Mt940Row(value, currency)); break;
                case "86":
                    // Before the first line it says something about the whole statement.
                    if (rows.Count > 0 && rows[^1] is { Text: null, Name: null, Problem: null }) rows[^1] = Mt940Text(rows[^1], lines, Iban(account));
                    break;
            }
        }
        Close();
        return statements;
    }

    private static BankRow Mt940Row(string value, string currency)
    {
        BankRow Wrong(string why) => new("", default, 0, currency, null, null, value.Length > 60 ? value[..60] : value, null, false, why);
        if (Mt940Line().Match(value) is not { Success: true } m) return Wrong("This line cannot be read");
        if (Day(m.Groups[1].Value, "yyMMdd") is not { } on) return Wrong("The date cannot be read");
        // The booking day has no year; it lies near the value day, perhaps across New Year.
        if (m.Groups[2].Success)
            foreach (var year in new[] { on.Year, on.Year - 1, on.Year + 1 })
                if (DateOnly.TryParseExact($"{year}{m.Groups[2].Value}", "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var booked) && Math.Abs(booked.DayNumber - on.DayNumber) < 180) { on = booked; break; }
        if (Minor(m.Groups[5].Value, comma: true) is not ({ } amount and > 0)) return Wrong("The amount cannot be read");
        // RC takes back money that came in, RD gives back money that went out. EC and ED are only expected.
        var mark = m.Groups[3].Value;
        var minus = mark is "D" or "RC" or "ED";
        var rest = m.Groups[7].Value;
        var bank = rest.IndexOf("//", StringComparison.Ordinal) is >= 0 and var at ? rest[(at + 2)..].Trim() : "";
        return new(bank is "NONREF" or "" ? "" : bank, on, minus ? -amount : amount, currency, null, null, null, FindReference(rest), mark[0] == 'E');
    }

    [GeneratedRegex(@"^\s*(\d{3})?([?~^@|\\])(\d{2})", RegexOptions.CultureInvariant, 200)]
    private static partial Regex Coded();
    [GeneratedRegex(@"(EREF|KREF|MREF|CRED|DEBT|COAM|OAMT|SVWZ|ABWA|ABWE|IBAN|BIC|BREF|RREF)\+", RegexOptions.CultureInvariant, 200)]
    private static partial Regex Sepa();
    [GeneratedRegex(@"/(EREF|REMI|NAME|IBAN|BIC|TRTP|CSID|MARF|CNTP|BENM|ORDP|PURP|RTRN|ISDT|ID|ADDR|CdtrRef)/", RegexOptions.CultureInvariant, 200)]
    private static partial Regex Slashes();

    private static BankRow Mt940Text(BankRow row, List<string> lines, string? account)
    {
        string? name = null, iban = null, said, reference = row.Reference;
        var all = string.Concat(lines);
        if (Coded().Match(all) is { Success: true } coded)
        {
            // Numbered pieces: ?20 to ?29 and ?60 to ?63 the purpose, ?31 the account, ?32 and ?33 the name.
            var pieces = new Dictionary<int, string>();
            foreach (var piece in all[coded.Groups[2].Index..].Split(coded.Groups[2].Value, StringSplitOptions.RemoveEmptyEntries))
                if (piece.Length >= 2 && int.TryParse(piece[..2], NumberStyles.None, CultureInfo.InvariantCulture, out var code)) pieces[code] = pieces.GetValueOrDefault(code) + piece[2..];
            var purpose = string.Concat(pieces.Where(p => p.Key is >= 20 and <= 29 or >= 60 and <= 63).OrderBy(p => p.Key).Select(p => p.Value));
            name = Clean($"{pieces.GetValueOrDefault(32)}{pieces.GetValueOrDefault(33)}");
            iban = Iban(pieces.GetValueOrDefault(31));
            var tags = Pieces(purpose, Sepa());
            said = tags.GetValueOrDefault("SVWZ") ?? (tags.Count == 0 ? purpose : tags.GetValueOrDefault(""));
            iban ??= Iban(tags.GetValueOrDefault("IBAN"));
            name ??= Clean(tags.GetValueOrDefault("ABWA") ?? tags.GetValueOrDefault("ABWE"));
            reference = FindReference(tags.GetValueOrDefault("EREF")) ?? FindReference(purpose) ?? reference;
            said = Clean(said) ?? Clean(pieces.GetValueOrDefault(0));
        }
        else if (Pieces(all, Slashes()) is { Count: > 1 } tags)
        {
            name = Clean(tags.GetValueOrDefault("NAME"));
            iban = Iban(tags.GetValueOrDefault("IBAN"));
            if (tags.GetValueOrDefault("CNTP") is { } other && other.Split('/') is [var number, _, var who, ..]) (iban, name) = (Iban(number) ?? iban, Clean(who) ?? name);
            said = Clean((tags.GetValueOrDefault("REMI") ?? "").Replace("USTD//", "").Replace("STRD/CUR/", "").Trim('/'));
            reference = FindReference(tags.GetValueOrDefault("REMI")) ?? FindReference(tags.GetValueOrDefault("EREF")) ?? reference;
        }
        else
        {
            // Free text, a line for each thing, as Slovenian banks often send it. The account and the reference are found by how they look; the
            // first line without either, that isn't only digits, is who it was.
            iban = lines.Select(FindIban).FirstOrDefault(i => i is not null && i != account);
            reference = lines.Select(FindReference).FirstOrDefault(r => r is not null) ?? reference;
            var words = lines.Select(l => l.Trim()).Where(l => l.Length > 0 && FindIban(l) is null && Clean(FindReference(l)) != l.Replace(" ", "") && l.Any(char.IsLetter)).ToList();
            if (words.Count > 1) name = Clean(words[0]);
            said = Clean(string.Join(' ', words.Count > 1 ? words.Skip(1) : words));
        }
        return row with { Name = name, Iban = iban == account ? null : iban, Text = said ?? "", Reference = reference };
    }

    /// <summary>Parts a text at its marks; what stands before the first one has the name "".</summary>
    private static Dictionary<string, string> Pieces(string text, Regex marks)
    {
        var found = marks.Matches(text).ToList();
        var pieces = new Dictionary<string, string>();
        if (found.Count == 0) return pieces;
        if (found[0].Index > 0) pieces[""] = text[..found[0].Index];
        for (var i = 0; i < found.Count; i++)
        {
            var from = found[i].Index + found[i].Length;
            pieces.TryAdd(found[i].Groups[1].Value, text[from..(i + 1 < found.Count ? found[i + 1].Index : text.Length)].Trim());
        }
        return pieces;
    }

    // ---------- OFX ----------
    private sealed class Node(string name)
    {
        public string Name => name;
        public string Value = "";
        public readonly List<Node> Children = [];
        public IEnumerable<Node> All(params string[] names)
        {
            foreach (var c in Children)
            {
                if (names.Contains(c.Name)) yield return c;
                else foreach (var d in c.All(names)) yield return d;
            }
        }
        public string? Get(string of) => All(of).Select(n => Clean(WebUtility.HtmlDecode(n.Value))).FirstOrDefault(v => v is not null);
    }

    [GeneratedRegex(@"<(/?)([A-Za-z0-9_.]{1,40})>([^<]*)", RegexOptions.CultureInvariant, 5000)]
    private static partial Regex OfxTag();

    /// <summary>The same reader for both kinds: version 1 leaves out the closing tags of values, version 2 has them.</summary>
    private static List<Statement> Ofx(string text)
    {
        var body = text.IndexOf("<OFX>", StringComparison.OrdinalIgnoreCase);
        if (body < 0) throw new ImportException("This OFX file is damaged.");
        var root = new Node("");
        var open = new Stack<Node>([root]);
        foreach (Match m in OfxTag().Matches(text, body))
        {
            var name = m.Groups[2].Value.ToUpperInvariant();
            if (m.Groups[1].Length == 0)
            {
                var node = new Node(name) { Value = m.Groups[3].Value.Trim() };
                open.Peek().Children.Add(node);
                if (node.Value.Length == 0)
                {
                    if (open.Count > 60) throw new ImportException("This OFX file is damaged.");
                    open.Push(node);
                }
            }
            // The end of a value that has none on the stack, or of something with values left open in it.
            else if (open.Any(n => n.Name == name)) while (open.Pop().Name != name) { }
        }

        var statements = new List<Statement>();
        foreach (var s in root.All("STMTRS", "CCSTMTRS"))
        {
            var currency = s.Get("CURDEF");
            var rows = new List<BankRow>();
            foreach (var t in s.All("STMTTRN", "STMTTRNP"))
            {
                var (minor, on) = (Minor(t.Get("TRNAMT")), Day(t.Get("DTPOSTED") ?? t.Get("DTTRAN"), "yyyyMMdd"));
                var (name, memo) = (t.Get("NAME") ?? t.Get("PAYEE"), t.Get("MEMO"));
                rows.Add(new(t.Get("FITID") ?? "", on ?? default, minor ?? 0, currency, name, Iban(t.All("BANKACCTTO", "CCACCTTO").FirstOrDefault()?.Get("ACCTID")), memo, FindReference(memo),
                    t.Name == "STMTTRNP", minor is null ? "The amount cannot be read" : minor == 0 ? "The amount is zero" : on is null ? "The date is missing" : null));
            }
            var balance = s.All("LEDGERBAL").FirstOrDefault();
            var number = s.All("BANKACCTFROM", "CCACCTFROM").FirstOrDefault()?.Get("ACCTID") ?? "";
            var closingOn = Day(balance?.Get("DTASOF"), "yyyyMMdd");
            statements.Add(new(Iban(number) ?? number, currency, closingOn, closingOn is null ? null : Minor(balance?.Get("BALAMT")), rows));
        }
        return statements;
    }

    /// <param name="ClosingMinor">What is on the account at the end of the last day.</param>
    public sealed record OfxAccount(string Id, string Currency, bool Card, DateOnly From, DateOnly To, long ClosingMinor, IReadOnlyList<(string Id, DateOnly On, long Minor, string? Name, string? Memo)> Rows);

    public static byte[] WriteOfx(IEnumerable<OfxAccount> accounts, DateTime now)
    {
        static string Amount(long minor) => (minor * 0.01m).ToString("0.00", CultureInfo.InvariantCulture);
        static string E(string text, int most) => Xlsx.Escape(text.Length > most ? text[..most] : text);
        var x = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"no\"?>\n<?OFX OFXHEADER=\"200\" VERSION=\"211\" SECURITY=\"NONE\" OLDFILEUID=\"NONE\" NEWFILEUID=\"NONE\"?>\n");
        const string fine = "<STATUS><CODE>0</CODE><SEVERITY>INFO</SEVERITY></STATUS>";
        var stamp = now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        x.Append($"<OFX><SIGNONMSGSRSV1><SONRS>{fine}<DTSERVER>{stamp}</DTSERVER><LANGUAGE>ENG</LANGUAGE></SONRS></SIGNONMSGSRSV1>");
        foreach (var kind in accounts.GroupBy(a => a.Card).OrderBy(g => g.Key))
        {
            var (set, trn, rs, from) = kind.Key ? ("CREDITCARDMSGSRSV1", "CCSTMTTRNRS", "CCSTMTRS", "CCACCTFROM") : ("BANKMSGSRSV1", "STMTTRNRS", "STMTRS", "BANKACCTFROM");
            x.Append($"<{set}>");
            foreach (var a in kind)
            {
                x.Append($"<{trn}><TRNUID>1</TRNUID>{fine}<{rs}><CURDEF>{a.Currency}</CURDEF><{from}>{(a.Card ? "" : "<BANKID>CTRACK</BANKID>")}<ACCTID>{E(a.Id, 34)}</ACCTID>{(a.Card ? "" : "<ACCTTYPE>CHECKING</ACCTTYPE>")}</{from}>");
                x.Append($"<BANKTRANLIST><DTSTART>{a.From:yyyyMMdd}</DTSTART><DTEND>{a.To:yyyyMMdd}</DTEND>");
                foreach (var r in a.Rows)
                {
                    x.Append($"<STMTTRN><TRNTYPE>{(r.Minor < 0 ? "DEBIT" : "CREDIT")}</TRNTYPE><DTPOSTED>{r.On:yyyyMMdd}</DTPOSTED><TRNAMT>{Amount(r.Minor)}</TRNAMT><FITID>{E(r.Id, 255)}</FITID>");
                    // A name has room for 32 letters; a longer one is whole in the memo.
                    if (r.Name is { Length: > 0 }) x.Append($"<NAME>{E(r.Name, 32)}</NAME>");
                    var memo = string.Join(" - ", new[] { r.Name is { Length: > 32 } ? r.Name : null, r.Memo }.Where(m => !string.IsNullOrEmpty(m)));
                    if (memo.Length > 0) x.Append($"<MEMO>{E(memo, 255)}</MEMO>");
                    x.Append("</STMTTRN>\n");
                }
                x.Append($"</BANKTRANLIST><LEDGERBAL><BALAMT>{Amount(a.ClosingMinor)}</BALAMT><DTASOF>{a.To:yyyyMMdd}</DTASOF></LEDGERBAL></{rs}></{trn}>");
            }
            x.Append($"</{set}>");
        }
        return Encoding.UTF8.GetBytes(x.Append("</OFX>\n").ToString());
    }
}
