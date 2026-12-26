using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Ctrack.DockerGate;

public sealed record LogLine(DateTimeOffset At, string Text);
/// <param name="Level">error, warning, info or debug.</param>
public sealed record LogEntry(DateTimeOffset At, string Service, string Level, string Text);

/// <summary>
/// Makes entries of log lines, and takes out what nobody should read there. Talerino itself never logs notes, payees or amounts,
/// but others may quote them: PostgreSQL the statement that failed and the row it was about, .NET the value it could not read,
/// Caddy the address with a search in it. In doubt a line is hidden. This happens here and not in the console, so that whoever
/// got into the console still can't see more.
/// </summary>
public static partial class LogText
{
    public const string Hidden = "(hidden)";
    private const int MaxEntry = 4000;

    // ---------- lines ----------
    [GeneratedRegex(@"^(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d)(\.\d{1,9})?Z$")]
    private static partial Regex TimeFormat();

    // Colours and other terminal commands; then everything that isn't text, and what turns the reading direction around.
    [GeneratedRegex(@"\x1B(?:\[[0-?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\)?|[PX^_][^\x1B]*(?:\x1B\\)?|[ -/]*[0-~])?")]
    private static partial Regex Terminal();

    [GeneratedRegex(@"[\x00-\x08\x0A-\x1F\x7F-\x9F\u200B-\u200F\u2028-\u202E\u2060-\u206F\uFEFF]")]
    private static partial Regex Invisible();

    /// <summary>Docker's time, which has more digits than .NET keeps. Null when it is none, or the year 1 for "never".</summary>
    public static DateTimeOffset? Time(string? text)
    {
        if (text is null || TimeFormat().Match(text) is not { Success: true } m) return null;
        var fraction = m.Groups[2].Value;
        var short7 = m.Groups[1].Value + (fraction.Length > 8 ? fraction[..8] : fraction) + "Z";
        return DateTimeOffset.TryParse(short7, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at) && at.Year > 1 ? at : null;
    }

    public static string Clean(string text) => Invisible().Replace(Terminal().Replace(text, ""), "");

    /// <summary>One line of Docker's log: the time, a space, the text. Null when it isn't one.</summary>
    public static LogLine? Line(string raw)
    {
        var space = raw.IndexOf(' ');
        return space > 0 && Time(raw[..space]) is { } at ? new LogLine(at, Clean(raw[(space + 1)..])) : null;
    }

    public static IEnumerable<LogEntry> Entries(string service, IEnumerable<LogLine> lines) => service switch
    {
        "postgres" => Postgres(service, lines),
        "caddy" => lines.Select(l => Caddy(service, l)),
        _ => DotNet(service, lines),
    };

    // ---------- PostgreSQL ----------
    // "2026-12-23 10:00:00.000 UTC [12] ERROR:  ...". What belongs to a message and could quote contents (DETAIL, CONTEXT,
    // STATEMENT and every further line of them) looks different, so it is hidden without having to know it.
    [GeneratedRegex(@"^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d(?:\.\d+)? \S+ \[\d+\] (LOG|INFO|NOTICE|WARNING|ERROR|FATAL|PANIC):\s+(.*)$")]
    private static partial Regex PostgresLine();

    [GeneratedRegex(@"^duration: [\d.]+ ms")]
    private static partial Regex Duration();

    [GeneratedRegex(@"^(statement|execute|parse|bind|fastpath)\b")]
    private static partial Regex Statement();

    private static IEnumerable<LogEntry> Postgres(string service, IEnumerable<LogLine> lines)
    {
        LogLine? firstHidden = null;
        var hidden = 0;
        LogEntry Skipped() => new(firstHidden!.At, service, "debug", $"({hidden} more line{(hidden == 1 ? "" : "s")} hidden, because people's data can be in there)");
        foreach (var line in lines)
        {
            var m = PostgresLine().Match(line.Text);
            var known = m.Success || line.Text is "PostgreSQL init process complete; ready for start up." or "PostgreSQL Database directory appears to contain a database; Skipping initialization";
            if (!known)
            {
                if (string.IsNullOrWhiteSpace(line.Text)) continue;
                firstHidden ??= line;
                hidden++;
                continue;
            }
            if (hidden > 0) { yield return Skipped(); hidden = 0; firstHidden = null; }
            if (!m.Success) { yield return new LogEntry(line.At, service, "info", line.Text); continue; }
            var level = m.Groups[1].Value switch { "ERROR" or "FATAL" or "PANIC" => "error", "WARNING" => "warning", _ => "info" };
            yield return new LogEntry(line.At, service, level, PostgresMessage(m.Groups[2].Value));
        }
        if (hidden > 0) yield return Skipped();
    }

    private static string PostgresMessage(string message) =>
        Duration().Match(message) is { Success: true } d ? d.Value
        : Statement().IsMatch(message) ? $"statement {Hidden}"
        : Secrets(HideQuoted(message));

    // ---------- .NET ----------
    [GeneratedRegex(@"^(trce|dbug|info|warn|fail|crit): (.*)$")]
    private static partial Regex DotNetLine();

    /// <summary>Where an exception begins: its type and a colon.</summary>
    [GeneratedRegex(@"(^|\s)[A-Za-z_][\w.`+]*Exception( \(0x[0-9A-Fa-f]+\))?: ")]
    private static partial Regex ExceptionStart();

    [GeneratedRegex(@"^\s*(at [\w.<>`|,+\[\]$]+\(|--- End of )")]
    private static partial Regex Stack();

    // What Npgsql adds about an error of the database, without the parts that quote (Detail, Where, InternalQuery).
    [GeneratedRegex(@"^\s*(Exception data:|(Severity|SqlState|MessageText|Position|SchemaName|TableName|ColumnName|DataTypeName|ConstraintName|File|Line|Routine): )")]
    private static partial Regex ExceptionData();

    // What the migrator and the backup service write without the logger.
    [GeneratedRegex(@"^(applied [\w.]+\.sql|database is up to date|Backup ready, \d+ bytes\.|No backup: \w+\.)$")]
    private static partial Regex Plain();

    private static IEnumerable<LogEntry> DotNet(string service, IEnumerable<LogLine> lines)
    {
        LogEntry? entry = null;
        var text = new StringBuilder();
        bool exception = false, crashed = false;
        LogEntry Finished() => entry! with { Text = text.Length > MaxEntry ? text.ToString(0, MaxEntry) + " ..." : text.ToString() };
        foreach (var line in lines)
        {
            var m = DotNetLine().Match(line.Text);
            var crash = line.Text.StartsWith("Unhandled exception", StringComparison.Ordinal);
            // An entry's further lines are indented. The message of a crash isn't, so there everything belongs to it that isn't known.
            var further = entry is not null && !m.Success && !crash && !Plain().IsMatch(line.Text)
                && (crashed || line.Text.Length == 0 || char.IsWhiteSpace(line.Text[0]));
            if (!further)
            {
                if (entry is not null) yield return Finished();
                entry = new LogEntry(line.At, service, crash ? "error" : m.Groups[1].Value switch { "fail" or "crit" => "error", "warn" => "warning", "trce" or "dbug" => "debug", _ => "info" }, "");
                text.Clear();
                exception = false;
                crashed = crash;
            }
            else if (string.IsNullOrWhiteSpace(line.Text) || text.Length > MaxEntry) continue;
            else text.Append('\n');
            text.Append(DotNetText(m.Success ? m.Groups[2].Value : line.Text.TrimEnd(), ref exception));
        }
        if (entry is not null) yield return Finished();
    }

    /// <param name="exception">
    /// Whether an exception has begun. Its message can quote what somebody typed, over several lines, so from there on only lines
    /// of a known form are shown.
    /// </param>
    private static string DotNetText(string line, ref bool exception)
    {
        if (ExceptionStart().IsMatch(line) && (!exception || line.TrimStart().StartsWith("---> ", StringComparison.Ordinal)))
        {
            exception = true;
            return Secrets(HideQuoted(line));
        }
        if (!exception || Stack().IsMatch(line)) return Secrets(line);
        return ExceptionData().IsMatch(line) ? Secrets(HideQuoted(line)) : $"      {Hidden}";
    }

    // ---------- Caddy ----------
    private static readonly string[] CaddyFields = ["error", "status", "identifier", "domain", "issuer", "ca", "upstream", "remaining"];

    private static LogEntry Caddy(string service, LogLine line)
    {
        try
        {
            using var json = JsonDocument.Parse(line.Text);
            var o = json.RootElement;
            string? Field(JsonElement from, string name) =>
                from.ValueKind == JsonValueKind.Object && from.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.String or JsonValueKind.Number ? v.ToString() : null;
            if (Field(o, "msg") is { } message)
            {
                var text = new StringBuilder(Field(o, "logger") is { } logger ? $"{logger}: {message}" : message);
                foreach (var name in CaddyFields) if (Field(o, name) is { } value) text.Append($"\n      {name}: {value}");
                // Never its headers or the visitor's address.
                if (o.TryGetProperty("request", out var request)) text.Append($"\n      request: {Field(request, "method")} {Field(request, "uri")}");
                var level = Field(o, "level") switch { "error" or "panic" or "fatal" or "dpanic" => "error", "warn" => "warning", "debug" => "debug", _ => "info" };
                var clean = Secrets(Clean2(text.ToString()));
                return new LogEntry(line.At, service, level, clean.Length > MaxEntry ? clean[..MaxEntry] + " ..." : clean);
            }
        }
        // Cut off, or not JSON at all: then nothing tells what is what in it.
        catch (JsonException) { }
        return new LogEntry(line.At, service, "info", line.Text.StartsWith('{') ? "(a line that cannot be read)" : Secrets(line.Text));
    }

    /// <summary>JSON can carry escaped control characters that weren't there before it was read.</summary>
    private static string Clean2(string text) => string.Join('\n', text.Split('\n').Select(Clean));

    // ---------- taking things out ----------
    // Names of tables and the like are quoted too, and are what an error is about.
    [GeneratedRegex("\\b(constraint|relation|table|column|function|schema|role|user|database|index|type|policy|parameter|sequence|trigger|extension) \"[A-Za-z_][A-Za-z0-9_.]*\"")]
    private static partial Regex Named();

    [GeneratedRegex("(?<![A-Za-z0-9])'")]
    private static partial Regex OpeningApostrophe();

    [GeneratedRegex(@"\?[^\s""'<>\\?]*=[^\s""'<>\\]*")]
    private static partial Regex QueryString();

    [GeneratedRegex(@"\b(password|pwd|secret|token|api[-_]?key|authorization|cookie|set-cookie)\b(""?\s*[:=]\s*""?)(?:(?:Bearer|Basic)\s+)?[^\s,""']+", RegexOptions.IgnoreCase)]
    private static partial Regex Secret();

    // "https://name:password@host". The password can have an @ or a slash in it, so up to the last @ of the word.
    [GeneratedRegex(@"://[^\s/:@]*:[^\s""'<>]*@")]
    private static partial Regex UserInAddress();

    [GeneratedRegex(@"\bctr[ab]_[A-Za-z0-9_-]+")]
    private static partial Regex Token();

    [GeneratedRegex(@"[\p{L}\p{N}._%+-]+(?:@|%40)[\p{L}\p{N}-]+(?:\.[\p{L}\p{N}-]+)+", RegexOptions.IgnoreCase)]
    private static partial Regex Email();

    // Capitals, together or in groups of four, as banks write it.
    [GeneratedRegex(@"\b[A-Z]{2}\d{2}(?:[A-Z0-9]{11,30}|(?: [A-Z0-9]{4}){2,7}(?: [A-Z0-9]{1,3})?)\b")]
    private static partial Regex Iban();

    // A number as a part of an address: a barcode says what someone buys.
    [GeneratedRegex(@"(?<=/)\d{8,14}(?![\w-])")]
    private static partial Regex Barcode();

    [GeneratedRegex(@"(?<![\w.:-]|Version=)(?:\d{1,3}(?:\.\d{1,3}){3}(?!\w|\.\d)|(?:[0-9A-Fa-f]{0,4}:){2,7}[0-9A-Fa-f]{0,4}(?![\w:]|\.\d))")]
    private static partial Regex Address();

    /// <summary>A visitor's address goes. The server's own networks stay: they say which service didn't answer.</summary>
    private static string HideVisitor(Match m)
    {
        if (!IPAddress.TryParse(m.Value, out var ip)) return m.Value;   // a time, for example
        var b = ip.GetAddressBytes();
        var own = IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)
            || (b.Length == 4 ? b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and < 32) || (b[0] == 192 && b[1] == 168)
                              : ip.IsIPv6LinkLocal || ip.IsIPv6UniqueLocal);
        return own ? m.Value : Hidden;
    }

    /// <summary>
    /// Hides quoted values, but not the names of tables, columns and constraints. A value can have quotes in it as well, so
    /// everything from the first one to the last quote of the line goes.
    /// </summary>
    public static string HideQuoted(string text)
    {
        var from = 0;
        var kept = new StringBuilder();
        while (true)
        {
            var quote = text.IndexOf('"', from);
            var apostrophe = OpeningApostrophe().Match(text, from);
            var first = quote < 0 ? (apostrophe.Success ? apostrophe.Index : -1) : apostrophe.Success ? Math.Min(quote, apostrophe.Index) : quote;
            if (first < 0) return kept.Append(text, from, text.Length - from).ToString();
            var name = Named().Match(text, from);
            if (name.Success && name.Index < first && first < name.Index + name.Length)
            {
                kept.Append(text, from, name.Index + name.Length - from);
                from = name.Index + name.Length;
                continue;
            }
            var last = Math.Max(text.LastIndexOf('"'), text.LastIndexOf('\''));
            kept.Append(text, from, first - from).Append(Hidden);
            // Without a closing quote the value goes on to the end.
            return last > first ? kept.Append(text, last + 1, text.Length - last - 1).ToString() : kept.ToString();
        }
    }

    /// <summary>What comes after the "?" of an address (a search, a sign-in code), passwords, tokens, and what tells who someone is or what they buy.</summary>
    public static string Secrets(string text)
    {
        text = UserInAddress().Replace(QueryString().Replace(text, "?" + Hidden), "://" + Hidden + "@");
        text = Token().Replace(Secret().Replace(text, "$1$2" + Hidden), Hidden);
        text = Iban().Replace(Email().Replace(text, Hidden), Hidden);
        return Address().Replace(Barcode().Replace(text, Hidden), HideVisitor);
    }
}
