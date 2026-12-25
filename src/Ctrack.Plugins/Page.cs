using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Ctrack.Plugins;

// ---------- what a page can be made of (docs/plugins.md). cTrack draws it: web/src/pages/PluginPage.tsx. Texts are plain, never HTML. ----------

/// <summary>One value; exactly one of text, money, number, date or moment. cTrack writes it the way the person likes it.</summary>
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
/// <summary>Opens beside the page (the whole screen on a phone), like every form of cTrack.</summary>
public sealed record Form(string Id, string Title, string Submit, string Do, List<Field> Fields, string? Text = null);
public sealed record Fact(string Label, Value Value);
public sealed record Card(string Title, List<Value>? Lines = null, string? Chip = null, string? ChipTone = null, List<Act>? Actions = null);
public sealed record Row(List<Value> Cells, List<Act>? Actions = null);
public sealed record Bar(string Label, Value Value);
/// <param name="Kind">text, facts, cards, table, bars, actions, copy (a text to copy) or steps (numbered, each made of blocks).</param>
/// <param name="Empty">What stands there when a list has nothing in it.</param>
public sealed record Block(string Kind, string? Title = null, string? Text = null, string? Tone = null, List<Fact>? Facts = null, List<Card>? Cards = null, List<string>? Columns = null, List<Row>? Rows = null,
    List<Bar>? Bars = null, List<Act>? Actions = null, List<List<Block>>? Steps = null, string? Empty = null);
/// <param name="Main">The button in the top right corner.</param>
public sealed record PageView(string Title, List<Block> Blocks, Act? Main = null, List<Form>? Forms = null);

// ---------- a question and its answer ----------

/// <summary>A piece of the plugin's data, which cTrack keeps.</summary>
public sealed record Record(string Kind, string Key, JsonElement Value)
{
    /// <summary>Kept for the calendar: {"on": "2027-01-31", "title": "..."}. Needs the right add:dates.</summary>
    public const string DateKind = "date";
    public static Record Of(string kind, string key, object value) => new(kind, key, JsonSerializer.SerializeToElement(value, Wire.Json));
    public static Record DateOf(string key, DateOnly on, string title) => Of(DateKind, key, new { on, title });
}
public sealed record RecordName(string Kind, string Key);

/// <summary>What cTrack asks. Not who asks: a plugin never learns that.</summary>
/// <param name="Do">Null: only show the page. Otherwise what was pressed.</param>
/// <param name="Records">Those of the kinds the page names in plugin.json, of the person or of the community that is shown.</param>
/// <param name="MayEdit">False for somebody who only looks on.</param>
public sealed record Ask(string Page, string Language, DateOnly Today, bool MayEdit, List<Record> Records, string? Do = null, Dictionary<string, string>? Values = null)
{
    public string Text(string name) => Values?.GetValueOrDefault(name)?.Trim() ?? "";
}

/// <summary>To a question for the page: Page. To something pressed: what to keep and delete, and a word about it; the page is asked for again then.</summary>
/// <param name="Problem">Nothing was done, and why. Shown where the person typed.</param>
/// <param name="Go">Send the person to one of the plugin's hosts.</param>
public sealed record Answer(PageView? Page = null, string? Say = null, string? Problem = null, List<Record>? Put = null, List<RecordName>? Delete = null, string? Go = null);

public static class Wire
{
    /// <summary>For both sides. What nobody knows is refused, so that a mistake shows at once.</summary>
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull, MaxDepth = 24,
        RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true, NumberHandling = JsonNumberHandling.Strict,
    };
}

/// <summary>Whether an answer keeps to what the plugin's description allows. Nothing that fails here is shown or saved.</summary>
public static partial class Check
{
    public const int MostRecordBytes = 20_000, MostPut = 2_000;
    private static readonly string[] Tones = ["muted", "good", "warn", "bad"], FieldKinds = ["text", "long", "number", "money", "date", "choice", "check"];

    [GeneratedRegex("^[a-z][a-zA-Z0-9-]{0,39}$")] public static partial Regex Name { get; }
    [GeneratedRegex("^[A-Za-z0-9:._-]{1,100}$")] public static partial Regex Key { get; }

    /// <summary>https, one of the plugin's hosts or below it, nothing odd.</summary>
    public static bool MayLink(Plugin p, string? address) => address is { Length: <= 2000 } && Uri.TryCreate(address, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && u.IsDefaultPort && u.UserInfo.Length == 0
        && p.Hosts.Any(h => u.Host == h || u.Host.EndsWith("." + h, StringComparison.Ordinal));

    /// <summary>What is wrong with it, without quoting it; or null.</summary>
    public static string? Problem(Plugin p, Ask q, Answer a)
    {
        if (Long(a.Say, 300) || Long(a.Problem, 500)) return "a word that is too long";
        if (q.Do is null) return a.Page is null ? "no page" : a.Put is { Count: > 0 } || a.Delete is { Count: > 0 } || a.Go is not null ? "a page that wants to change something" : Problem(p, a.Page);
        if (a.Page is not null) return "a page where a deed was asked for";
        if (a.Go is not null && !MayLink(p, a.Go)) return "a way to somewhere it doesn't name";
        if (a.Problem is not null && (a.Put is { Count: > 0 } || a.Delete is { Count: > 0 })) return "a problem and a change";
        if (a.Put?.Count > MostPut || a.Delete?.Count > MostPut) return "too many records at once";
        if (a.Delete?.Any(d => !Name.IsMatch(d.Kind) || !Key.IsMatch(d.Key)) == true) return "a record's name";
        var kinds = p.Pages.SelectMany(x => x.Kinds).ToHashSet();
        foreach (var r in a.Put ?? [])
        {
            if (!Key.IsMatch(r.Key)) return "a record's key";
            if (r.Value.ValueKind != JsonValueKind.Object || r.Value.GetRawText().Length > MostRecordBytes || r.Value.GetRawText().Contains("\\u0000")) return "a record's contents";
            if (r.Kind == Record.DateKind)
            {
                if (!p.May.Contains("add:dates")) return "a date without the right to add dates";
                if (r.Value.EnumerateObject().Count() != 2 || !r.Value.TryGetProperty("on", out var on) || on.ValueKind != JsonValueKind.String || !DateOnly.TryParseExact(on.GetString(), "yyyy-MM-dd", out _)
                    || !r.Value.TryGetProperty("title", out var title) || title.ValueKind != JsonValueKind.String || Bad(title.GetString(), 200)) return "a date that isn't one";
            }
            else if (!kinds.Contains(r.Kind)) return "a kind of record that no page names";
        }
        return null;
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
                if (!Name.IsMatch(x.Name) || Bad(x.Label, 200) || !FieldKinds.Contains(x.Kind) || Long(x.Value, 10_000) || Long(x.Help, 500) || (x.Kind == "choice") != (x.Choices is not null) || x.Choices?.Count > 1000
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
            if (!ok) return "a part it can't draw";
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
