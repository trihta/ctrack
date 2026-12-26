using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Ctrack.Plugins;

/// <summary>One text in every language of the app.</summary>
public sealed record Words(string En, string Sl);

/// <param name="Why">What would happen if somebody else got at it. The admin reads this before installing.</param>
public sealed record OwnStorage(Words Why);

/// <summary>A page of the plugin, at one of the places there are.</summary>
/// <param name="Place">The part of the menu it stands under, from <see cref="Plugin.Places"/>. "settings": opened from the page Plugins, so that the menu stays short.</param>
/// <param name="Kinds">The records it gets with every question, and may write.</param>
/// <param name="Shared">A community can have it too: Talerino shows the choice, and keeps the data apart.</param>
public sealed record PluginPage(string Id, Words Title, string Place, string[] Kinds, bool Shared = false);

/// <summary>
/// plugin.json: what a plugin is and the limit of what it may do. docs/plugins.md
/// </summary>
/// <param name="Contract">The version of the interface between Talerino and the plugin.</param>
/// <param name="RunsOn">"server", "computer" (a person's own), or both: then each person chooses.</param>
/// <param name="May">What it may read of a person and add for them, from <see cref="Plugin.Rights"/>.</param>
/// <param name="Hosts">Whom it talks to outside. Empty: nobody, and it gets no way out.</param>
/// <param name="Storage">Null, as it should be: Talerino keeps its data. Else a reason for storage of its own.</param>
/// <param name="ToTry">Shown as something to try out, not for daily use.</param>
public sealed record Plugin(int Contract, string Id, Words Name, Words About, string[] RunsOn, string[] May, string[] Hosts, PluginPage[] Pages, OwnStorage? Storage = null, bool ToTry = false)
{
    public const int CurrentContract = 1;

    /// <summary>Everything there is to allow. Something new is added here for all plugins, with a text in the app and in the console.</summary>
    public static readonly IReadOnlyDictionary<string, string> Rights = new Dictionary<string, string>
    {
        ["read:accounts"] = "View the names and currencies of your accounts",
        ["add:entries"] = "Record payments in the accounts you select",
        ["add:dates"] = "Show dates in your calendar",
    };

    public static readonly string[] Places = ["overview", "finance", "receipts", "inventory", "projects", "documents", "communities", "settings"];

    /// <summary>The service in the stack file.</summary>
    [JsonIgnore] public string Service => "plugin-" + Id;

    /// <summary>What is wrong with the description, or null.</summary>
    public string? Problem()
    {
        if (Contract != CurrentContract) return $"contract is {Contract}, not {CurrentContract}";
        if (Id is null || !Regex.IsMatch(Id, "^[a-z][a-z0-9]{1,29}$")) return "id: 2 to 30 small letters and digits";
        if (Bad(Name, 40)) return "name: in every language, up to 40 characters";
        if (Bad(About, 300)) return "about: in every language, up to 300 characters";
        if (RunsOn is not { Length: 1 or 2 } || RunsOn.Distinct().Count() != RunsOn.Length || RunsOn.Any(r => r is not ("server" or "computer"))) return "runsOn: server, computer or both";
        if (May is null || May.Distinct().Count() != May.Length) return "may: a list without repeats";
        if (May.FirstOrDefault(m => !Rights.ContainsKey(m)) is { } unknown) return $"may: there is no right \"{unknown}\"";
        if (Hosts is null || Hosts.Any(h => !Regex.IsMatch(h, @"^[a-z0-9-]+(\.[a-z0-9-]+)+$"))) return "hosts: names like api.example.com";
        if (Pages is null || Pages.Length > 5 || Pages.Any(x => x is null) || Pages.Select(x => x.Id).Distinct().Count() != Pages.Length) return "pages: up to 5, each with an id of its own";
        foreach (var page in Pages)
            if (page.Id is null || !Regex.IsMatch(page.Id, "^[a-z][a-z0-9]{0,29}$") || Bad(page.Title, 30) || !Places.Contains(page.Place) || page.Kinds is not { Length: <= 10 } || page.Kinds.Any(k => k is null || k == Record.DateKind || !Check.Name.IsMatch(k)))
                return $"page {page.Id}: id, title, place and kinds";
        if (May.Contains("add:entries") && Pages.Length == 0) return "a plugin that enters payments needs a page to bind them on";
        if (Storage is not null && Bad(Storage.Why, 300)) return "storage: say why, in every language";
        return null;
    }

    private static bool Bad(Words? w, int most) => w is null || new[] { w.En, w.Sl }.Any(x => string.IsNullOrWhiteSpace(x) || x.Length > most);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    /// <summary>Throws for anything that isn't right: a wrong description must not get as far as a server.</summary>
    public static Plugin Parse(string json)
    {
        Plugin p;
        try { p = JsonSerializer.Deserialize<Plugin>(json, Json) ?? throw new InvalidDataException("plugin.json is empty"); }
        catch (JsonException e) { throw new InvalidDataException($"plugin.json cannot be read: {e.Message}"); }
        return p.Problem() is { } problem ? throw new InvalidDataException($"plugin.json: {problem}") : p;
    }

    /// <summary>The plugins of this release, by name.</summary>
    public static readonly IReadOnlyList<Plugin> All = Load();

    public static Plugin? Find(string? id) => All.FirstOrDefault(p => p.Id == id);

    private static List<Plugin> Load()
    {
        var here = typeof(Plugin).Assembly;
        return [.. here.GetManifestResourceNames().Where(n => n.StartsWith("plugin:", StringComparison.Ordinal)).Select(n =>
        {
            using var reader = new StreamReader(here.GetManifestResourceStream(n)!);
            return Parse(reader.ReadToEnd());
        }).OrderBy(p => p.Name.En, StringComparer.OrdinalIgnoreCase)];
    }
}
