using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Ctrack.Plugins;

// ---------- what a page can be made of (docs/plugins.md). Talerino draws it: web/src/pages/PluginPage.tsx. Texts are plain, never HTML. ----------

/// <summary>One value; exactly one of text, money, number, date or moment. Talerino writes it the way the person likes it.</summary>
/// <param name="Tone">Null, "muted", "good", "warn" or "bad".</param>
public sealed record Value(string? Text = null, long? Minor = null, string? Currency = null, decimal? Number = null, string? Unit = null, DateOnly? Date = null, DateTimeOffset? At = null, string? Tone = null)
{
    public static implicit operator Value(string text) => new(text);
    public static Value Money(long minor, string currency) => new(Minor: minor, Currency: currency);
    public static Value Of(decimal number, string? unit = null) => new(Number: number, Unit: unit);
    public static Value Day(DateOnly day) => new(Date: day);
}

/// <summary>A button. Exactly one of: ask the plugin (Do), open one of the page's forms (Form), or a link to one of its hosts.</summary>
/// <param name="Values">Go along with Do, or fill the form.</param>
/// <param name="Confirm">The question before it happens.</param>
/// <param name="Tone">Null, "main" or "danger".</param>
public sealed record Act(string Label, string? Do = null, string? Form = null, string? Link = null, string? Confirm = null, string? Tone = null, Dictionary<string, string>? Values = null);
public sealed record Choice(string Value, string Label);
/// <param name="Kind">text, long, number, money, date, choice or check. Money arrives in cents, a number with a point, a date as 2027-01-31, a check as "true" or "".</param>
public sealed record Field(string Name, string Label, string Kind = "text", string? Value = null, bool Required = false, string? Help = null, List<Choice>? Choices = null);
/// <summary>Opens beside the page (the whole screen on a phone), like every form of Talerino.</summary>
public sealed record Form(string Id, string Title, string Submit, string Do, List<Field> Fields, string? Text = null);
public sealed record Fact(string Label, Value Value);
public sealed record Card(string Title, List<Value>? Lines = null, string? Chip = null, string? ChipTone = null, List<Act>? Actions = null);
public sealed record Row(List<Value> Cells, List<Act>? Actions = null);
public sealed record Bar(string Label, Value Value);
/// <param name="Kind">text, facts, cards, table, bars, actions, copy (a text to copy), file (a small text file to download, called Name) or steps (numbered, each made of blocks).</param>
/// <param name="Empty">What stands there when a list has nothing in it.</param>
public sealed record Block(string Kind, string? Title = null, string? Text = null, string? Tone = null, List<Fact>? Facts = null, List<Card>? Cards = null, List<string>? Columns = null, List<Row>? Rows = null,
    List<Bar>? Bars = null, List<Act>? Actions = null, List<List<Block>>? Steps = null, string? Empty = null, string? Name = null);
/// <param name="Main">The button in the top right corner.</param>
public sealed record PageView(string Title, List<Block> Blocks, Act? Main = null, List<Form>? Forms = null);

// ---------- a question and its answer ----------

/// <summary>A piece of the plugin's data, which Talerino keeps.</summary>
public sealed record Record(string Kind, string Key, JsonElement Value)
{
    /// <summary>Kept for the calendar: {"on": "2027-01-31", "title": "..."}. Needs the right add:dates.</summary>
    public const string DateKind = "date";
    public static Record Of(string kind, string key, object value) => new(kind, key, JsonSerializer.SerializeToElement(value, Wire.Json));
    public static Record DateOf(string key, DateOnly on, string title) => Of(DateKind, key, new { on, title });
}
public sealed record RecordName(string Kind, string Key);

/// <summary>What Talerino asks. Not who asks: a plugin never learns that.</summary>
/// <param name="Do">Null: only show the page. Otherwise what was pressed.</param>
/// <param name="Records">Those of the kinds the page names in plugin.json, of the person or of the community that is shown.</param>
/// <param name="MayEdit">False for somebody who only looks on.</param>
/// <param name="Address">Of this page. A plugin that sends the person elsewhere has them come back here; what stands behind "?" then arrives as the deed "back".</param>
/// <param name="Storage">Only for a plugin with storage of its own that runs on the server.</param>
/// <param name="Read">Not a page but a source to read; Forget: a source nobody needs any more; End: the person removes everything.</param>
public sealed record Ask(string Page, string Language, DateOnly Today, bool MayEdit, List<Record> Records, string? Do = null, Dictionary<string, string>? Values = null,
    string? Address = null, Storage? Storage = null, ReadAsk? Read = null, string? Forget = null, bool End = false)
{
    /// <summary>What the person came back with from somewhere else.</summary>
    public const string Back = "back";
    public string Text(string name) => Values?.GetValueOrDefault(name)?.Trim() ?? "";
}

/// <summary>To a question for the page: Page. To something pressed: what to keep and delete, and a word about it; the page is asked for again then.</summary>
/// <param name="Problem">Nothing was done, and why. Shown where the person typed.</param>
/// <param name="Go">Send the person to one of the plugin's hosts.</param>
/// <param name="Sources">Real accounts the plugin can read now. The person binds each to an account here, on a part of the page that Talerino draws. Needs the right add:entries.</param>
/// <param name="Lines">To Read: what the source has booked. Trouble: why it couldn't be read, from <see cref="Check.Troubles"/>.</param>
public sealed record Answer(PageView? Page = null, string? Say = null, string? Problem = null, List<Record>? Put = null, List<RecordName>? Delete = null, string? Go = null,
    List<Source>? Sources = null, List<Line>? Lines = null, Balance? Balance = null, DateTimeOffset? ValidUntil = null, string? Trouble = null);

/// <summary>The number of the person's box and their part of what opens it. The other part is the plugin's own.</summary>
public sealed record Storage(Guid Box, byte[] Part);
public sealed record ReadAsk(string Source, DateOnly From);
/// <param name="Ref">The plugin's name for it, the same every time.</param>
/// <param name="Name">Who has it, such as the bank.</param>
/// <param name="Number">Shortened: enough to tell which one it is.</param>
/// <param name="Currency">Null when it isn't known.</param>
public sealed record Source(string Ref, string Name, string? Number = null, string? Currency = null, DateTimeOffset? ValidUntil = null);
/// <param name="Id">The same whenever the source is read again: so nothing is entered twice.</param>
/// <param name="Minor">In cents, above zero.</param>
/// <param name="In">Whether the money arrived.</param>
public sealed record Line(string Id, DateOnly On, long Minor, string Currency, bool In, string? Name = null, string? Iban = null, string? Text = null);
/// <summary>Only what is booked: expected or available amounts would make the ledger wrong.</summary>
/// <param name="On">The last day whose payments are in it.</param>
public sealed record Balance(long Minor, string Currency, DateOnly On);

/// <summary>What a plugin does. It gets everything it needs with the question and keeps nothing between two of them, apart from storage of its own.</summary>
public interface IPlugin
{
    string Id { get; }
    Task<Answer> AnswerAsync(Ask ask, CancellationToken ct);
}

public static class Wire
{
    /// <summary>For both sides. What nobody knows is refused, so that a mistake shows at once.</summary>
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, MaxDepth = 24,
        RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true, NumberHandling = JsonNumberHandling.Strict,
    };

    /// <summary>For a program on somebody's computer reading a question: the server can be newer and say more than it knows.</summary>
    public static readonly JsonSerializerOptions Newer = new(Json) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip };
}

/// <summary>Whether an answer keeps to what the plugin's description allows. Nothing that fails here is shown or saved.</summary>
public static partial class Check
{
    public const int MostRecordBytes = 20_000, MostPut = 2_000;
    private static readonly string[] Tones = ["muted", "good", "warn", "bad"], FieldKinds = ["text", "long", "number", "money", "date", "choice", "check"];

    /// <summary>expired: the person has to allow it again. gone: it can't be opened any more. busy: asked too often. The rest is tried again by itself.</summary>
    public static readonly string[] Troubles = ["expired", "gone", "busy", "refused", "unreachable", "amounts", "failed"];
    private const int MostLines = 50_000;

    [GeneratedRegex("^[A-Za-z0-9 ._-]{1,60}[.](pem|txt|csv|ics|json)$")] private static partial Regex FileName { get; }
    [GeneratedRegex("^[a-z][a-zA-Z0-9-]{0,39}$")] public static partial Regex Name { get; }
    [GeneratedRegex("^[A-Za-z0-9:._-]{1,100}$")] public static partial Regex Key { get; }

    /// <summary>https, one of the plugin's hosts or below it, nothing odd.</summary>
    public static bool MayLink(Plugin p, string? address) => address is { Length: <= 2000 } && Uri.TryCreate(address, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && u.IsDefaultPort && u.UserInfo.Length == 0
        && p.Hosts.Any(h => u.Host == h || u.Host.EndsWith("." + h, StringComparison.Ordinal));

    /// <summary>What is wrong with it, without quoting it; or null.</summary>
    public static string? Problem(Plugin p, Ask q, Answer a)
    {
        if (Long(a.Say, 300) || Long(a.Problem, 500)) return "a word that is too long";
        if (q.Read is null && (a.Lines is not null || a.Balance is not null || a.ValidUntil is not null || a.Trouble is not null)) return "lines nobody asked for";
        var changes = a.Put is { Count: > 0 } || a.Delete is { Count: > 0 } || a.Go is not null || a.Sources is { Count: > 0 };
        if (q.Read is not null) return changes || a.Page is not null ? "more than what it was asked to read" : Problem(p, a);
        if (q.Forget is not null || q.End) return changes || a.Page is not null ? "more than goodbye" : null;
        if (q.Do is null) return a.Page is null ? "no page" : changes ? "a page that wants to change something" : Problem(p, a.Page);
        if (a.Sources is { Count: > 0 } && !p.May.Contains("add:entries")) return "sources without the right to enter payments";
        if (a.Sources?.Count > 200 || a.Sources?.Any(s => Bad(s.Ref, 300) || Bad(s.Name, 200) || Long(s.Number, 60) || s.Currency is not (null or { Length: 3 })) == true) return "a source";
        if (a.Page is not null) return "a page where a deed was asked for";
        if (a.Go is not null && !MayLink(p, a.Go)) return "a way to somewhere it does not name";
        if (a.Problem is not null && (a.Put is { Count: > 0 } || a.Delete is { Count: > 0 })) return "a problem and a change";
        var kinds = p.Pages.SelectMany(x => x.Kinds).ToHashSet();
        if (a.Put?.Count > MostPut || a.Delete?.Count > MostPut) return "too many records at once";
        if (a.Delete?.Any(d => !Key.IsMatch(d.Key) || !(kinds.Contains(d.Kind) || d.Kind == Record.DateKind && p.May.Contains("add:dates"))) == true) return "a record's name";
        foreach (var r in a.Put ?? [])
        {
            if (!Key.IsMatch(r.Key)) return "a record's key";
            if (r.Value.ValueKind != JsonValueKind.Object || r.Value.GetRawText().Length > MostRecordBytes || r.Value.GetRawText().Contains("\\u0000")) return "a record's contents";
            if (r.Kind == Record.DateKind)
            {
                if (!p.May.Contains("add:dates")) return "a date without the right to add dates";
                if (r.Value.EnumerateObject().Count() != 2 || !r.Value.TryGetProperty("on", out var on) || on.ValueKind != JsonValueKind.String || !DateOnly.TryParseExact(on.GetString(), "yyyy-MM-dd", out _)
                    || !r.Value.TryGetProperty("title", out var title) || title.ValueKind != JsonValueKind.String || Bad(title.GetString(), 200)) return "a date that is not one";
            }
            else if (!kinds.Contains(r.Kind)) return "a kind of record that no page names";
        }
        return null;
    }

    /// <summary>What was read from a source.</summary>
    private static string? Problem(Plugin p, Answer a)
    {
        if (!p.May.Contains("add:entries")) return "payments without the right to enter them";
        if (a.Trouble is not null) return Troubles.Contains(a.Trouble) && a.Lines is null ? null : "a trouble that is not one";
        if (a.Lines is not { Count: <= MostLines } lines) return "no lines, or too many";
        if (lines.Any(l => Bad(l.Id, 300) || l.Minor is <= 0 or > 100_000_000_000_000 || l.Currency.Length != 3 || l.On.Year is < 1990 or > 2200 || Long(l.Name, 300) || Long(l.Iban, 34) || Long(l.Text, 2000)
            || new[] { l.Id, l.Name, l.Iban, l.Text }.Any(x => x?.Contains('\0') == true))) return "a line";
        if (lines.Select(l => l.Id).Distinct().Count() != lines.Count) return "two lines of one name";
        return a.Balance is { } b && (b.Currency.Length != 3 || b.On.Year is < 1990 or > 2200) ? "a balance" : null;
    }

    private static bool Bad(string? s, int most) => string.IsNullOrWhiteSpace(s) || s.Length > most;
    private static bool Long(string? s, int most) => s?.Length > most;

    public static string? Problem(Plugin p, PageView v)
    {
        if (Bad(v.Title, 100)) return "a title";
        var forms = v.Forms ?? [];
        if (forms.Count > 20 || forms.Select(f => f.Id).Distinct().Count() != forms.Count) return "its forms";
        foreach (var f in forms)
        {
            if (!Name.IsMatch(f.Id) || !Name.IsMatch(f.Do) || Bad(f.Title, 100) || Bad(f.Submit, 60) || Long(f.Text, 2000) || f.Fields.Count > 40) return "a form";
            if (f.Fields.Select(x => x.Name).Distinct().Count() != f.Fields.Count) return "two fields of one name";
            foreach (var x in f.Fields)
                if (!Name.IsMatch(x.Name) || Bad(x.Label, 200) || !FieldKinds.Contains(x.Kind) || Long(x.Value, 10_000) || Long(x.Help, 500) || (x.Kind == "choice") != (x.Choices is not null) || x.Choices?.Count > 5000
                    || x.Choices?.Any(c => Long(c.Value, 500) || Bad(c.Label, 200)) == true) return "a field";
        }
        var ids = forms.Select(f => f.Id).ToHashSet();
        if (v.Main is not null && Wrong(p, v.Main, ids)) return "its main button";
        return Problem(p, v.Blocks, ids, 0);
    }

    private static string? Problem(Plugin p, List<Block> blocks, HashSet<string> forms, int depth)
    {
        if (blocks.Count > 60 || depth > 1) return "too many parts";
        foreach (var b in blocks)
        {
            if (Long(b.Title, 200) || Long(b.Text, 5000) || Long(b.Empty, 500) || !(b.Tone is null || Tones.Contains(b.Tone))) return "a part's text";
            if (b.Actions is { } acts && (acts.Count > 10 || acts.Any(a => Wrong(p, a, forms)))) return "a part's buttons";
            var ok = b.Kind switch
            {
                "text" or "copy" => b.Text is not null,
                "file" => b.Text is not null && FileName.IsMatch(b.Name ?? ""),
                "facts" => b.Facts is { Count: <= 30 } f && f.All(x => !Bad(x.Label, 200) && !Wrong(x.Value)),
                "cards" => b.Cards is { Count: <= 500 } c && c.All(x => !Bad(x.Title, 200) && !Long(x.Chip, 60) && (x.ChipTone is null || Tones.Contains(x.ChipTone)) && x.Lines is null or { Count: <= 20 }
                    && x.Lines?.Any(Wrong) != true && x.Actions is null or { Count: <= 5 } && x.Actions?.Any(a => Wrong(p, a, forms)) != true),
                "table" => b.Columns is { Count: >= 1 and <= 12 } columns && !columns.Any(x => Long(x, 100)) && b.Rows is { Count: <= 2000 } rows
                    && rows.All(r => r.Cells.Count == columns.Count && !r.Cells.Any(Wrong) && r.Actions is null or { Count: <= 5 } && r.Actions?.Any(a => Wrong(p, a, forms)) != true),
                "bars" => b.Bars is { Count: <= 120 } bars && bars.All(x => !Bad(x.Label, 100) && !Wrong(x.Value) && (x.Value.Minor ?? x.Value.Number) is not null),
                "actions" => b.Actions is { Count: > 0 },
                "steps" => b.Steps is { Count: >= 1 and <= 20 } s && s.All(x => x.Count > 0),
                _ => false,
            };
            if (!ok) return "a part it cannot draw";
            foreach (var step in b.Steps ?? []) if (Problem(p, step, forms, depth + 1) is { } inside) return inside;
        }
        return null;
    }

    private static bool Wrong(Value v) => (v.Text is null ? 0 : 1) + (v.Minor is null ? 0 : 1) + (v.Number is null ? 0 : 1) + (v.Date is null ? 0 : 1) + (v.At is null ? 0 : 1) != 1
        || Long(v.Text, 2000) || Long(v.Unit, 20) || (v.Minor is not null) != (v.Currency is { Length: 3 }) || !(v.Tone is null || Tones.Contains(v.Tone));

    private static bool Wrong(Plugin p, Act a, HashSet<string> forms) => Bad(a.Label, 60) || (a.Do is null ? 0 : 1) + (a.Form is null ? 0 : 1) + (a.Link is null ? 0 : 1) != 1 || Long(a.Confirm, 500)
        || a.Tone is not (null or "main" or "danger") || a.Do is not null && !Name.IsMatch(a.Do) || a.Form is not null && !forms.Contains(a.Form) || a.Link is not null && !MayLink(p, a.Link)
        || a.Values?.Count > 40 || a.Values?.Any(x => !Name.IsMatch(x.Key) || Long(x.Value, 10_000)) == true;
}
