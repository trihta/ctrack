using System.Globalization;
using System.Text.Json;
using Ctrack.PluginKit;
using Ctrack.Plugins;

namespace Ctrack.Example;

/// <summary>
/// The pattern for a plugin (docs/plugins.md): a small list of things with a day and what they cost. It shows a form, a table, bars, facts,
/// data that cTrack keeps, and dates in the calendar.
/// </summary>
public sealed class ExamplePlugin : IPlugin
{
    private const string Kind = "thing";
    private sealed record Thing(string Name, DateOnly On, long? Minor = null);
    public string Id => "example";

    public Task<Answer> AnswerAsync(Ask ask, CancellationToken ct) => Task.FromResult(ask.Do switch
    {
        null => new Answer(Page(ask)),
        // What comes back is what the browser sent: never taken as it is.
        "save" or "delete" when ask.Text("key") is var key && (key.Length > 0 || ask.Do == "delete") && !ask.Records.Exists(r => r.Kind == Kind && r.Key == key) =>
            new Answer(Problem: L(ask, "This one isn't there any more.", "Tega ni več.")),
        "save" => Save(ask),
        "delete" => new Answer(Say: L(ask, "Deleted.", "Izbrisano."), Delete: [new(Kind, ask.Text("key")), new(Record.DateKind, ask.Text("key"))]),
        _ => new Answer(Problem: L(ask, "This isn't something the example can do.", "Tega primer ne zna.")),
    });

    private static string L(Ask ask, string en, string sl) => ask.Language == "sl" ? sl : en;

    private static Answer Save(Ask ask)
    {
        var name = ask.Text("name");
        if (name.Length is 0 or > 100) return new(Problem: L(ask, "Give it a name of up to 100 characters", "Vnesite ime z največ 100 znaki"));
        if (!DateOnly.TryParseExact(ask.Text("on"), "yyyy-MM-dd", out var on)) return new(Problem: L(ask, "Choose a day", "Izberite dan"));
        var key = ask.Text("key") is { Length: > 0 } old ? old : Guid.NewGuid().ToString("N");
        long? minor = long.TryParse(ask.Text("cost"), NumberStyles.None, CultureInfo.InvariantCulture, out var m) ? m : null;
        return new(Say: L(ask, "Saved. It is in your calendar too.", "Shranjeno. Je tudi v vašem koledarju."), Put: [Record.Of(Kind, key, new Thing(name, on, minor)), Record.DateOf(key, on, name)]);
    }

    private static PageView Page(Ask ask)
    {
        var things = ask.Records.Where(r => r.Kind == Kind).Select(r => (r.Key, Thing: r.Value.Deserialize<Thing>(Wire.Json)!)).OrderBy(x => x.Thing.On).ToList();
        var next = things.Find(x => x.Thing.On >= ask.Today).Thing;
        var months = things.Where(x => x.Thing.Minor is not null).GroupBy(x => x.Thing.On.ToString("yyyy-MM", CultureInfo.InvariantCulture)).Select(g => new Bar(g.Key, Value.Money(g.Sum(x => x.Thing.Minor!.Value), "EUR"))).TakeLast(12).ToList();
        var blocks = new List<Block>
        {
            new("text", Text: L(ask, "A plugin made this page out of cTrack's own parts. Try it, then remove it.", "To stran je vtičnik sestavil iz delov cTracka. Preizkusite ga in ga nato odstranite."), Tone: "muted"),
            new("facts", Facts:
            [
                new(L(ask, "Things", "Stvari"), Value.Of(things.Count)),
                new(L(ask, "Next", "Naslednja"), next is null ? new Value("—", Tone: "muted") : Value.Day(next.On)),
                new(L(ask, "Together", "Skupaj"), Value.Money(things.Sum(x => x.Thing.Minor ?? 0), "EUR")),
            ]),
            new("table", Title: L(ask, "List", "Seznam"), Columns: [L(ask, "Name", "Ime"), L(ask, "Day", "Dan"), L(ask, "Cost", "Strošek")],
                Rows: [.. things.Select(x => new Row([x.Thing.Name, Value.Day(x.Thing.On), x.Thing.Minor is { } c ? Value.Money(c, "EUR") : new Value("—", Tone: "muted")], !ask.MayEdit ? null :
                [
                    new(L(ask, "Edit", "Uredi"), Form: "thing", Values: new() { ["key"] = x.Key, ["name"] = x.Thing.Name, ["on"] = x.Thing.On.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ["cost"] = x.Thing.Minor?.ToString(CultureInfo.InvariantCulture) ?? "" }),
                    new(L(ask, "Delete", "Izbriši"), Do: "delete", Confirm: L(ask, $"Delete {x.Thing.Name}?", $"Izbrišem {x.Thing.Name}?"), Tone: "danger", Values: new() { ["key"] = x.Key }),
                ]))], Empty: L(ask, "Nothing yet. Add the first one with the button above.", "Tu še ni ničesar. Prvo dodajte z gumbom zgoraj.")),
        };
        if (months.Count > 0) blocks.Add(new("bars", Title: L(ask, "Cost by month", "Strošek po mesecih"), Bars: months));
        var form = new Form("thing", L(ask, "Thing", "Stvar"), L(ask, "Save", "Shrani"), "save",
        [
            new("name", L(ask, "Name", "Ime"), Required: true), new("on", L(ask, "Day", "Dan"), "date", ask.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), Required: true),
            new("cost", L(ask, "Cost", "Strošek"), "money", Help: L(ask, "Can stay empty.", "Lahko ostane prazno.")),
        ]);
        return new(L(ask, "Example", "Primer"), blocks, ask.MayEdit ? new Act(L(ask, "New thing", "Nova stvar"), Form: "thing", Tone: "main") : null, ask.MayEdit ? [form] : null);
    }
}
