using Ctrack.Core;
using Ctrack.Versions;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Npgsql;

namespace Ctrack.Admin.Pages;

/// <summary>Which builds are in use and which work together (docs/versions.md). How many computers, never whose.</summary>
public class VersionsModel(AdminData data) : PageModel
{
    public sealed record InUse(string Build, long Computers, Fit Fit);
    public sealed record Row(AgentRule Rule, int? Newest, List<InUse> Builds);

    public string? DatabaseHas { get; private set; }
    public static string ServerKnows => Schema.Newest;
    /// <summary>After going back to an earlier release.</summary>
    public bool DatabaseIsNewer => string.CompareOrdinal(DatabaseHas, ServerKnows) > 0;
    /// <summary>False when the database didn't answer.</summary>
    public bool Known { get; private set; }
    public List<Row> Rows { get; private set; } = [];

    public async Task OnGetAsync()
    {
        List<AgentBuildRow> used = [];
        try
        {
            DatabaseHas = await data.NewestMigrationAsync();
            used = await data.AgentBuildsAsync();
            Known = true;
        }
        catch (NpgsqlException) { }
        foreach (var (agent, rule) in Compatibility.Current.Agents)
        {
            var newest = Build.NewestPublished(agent);
            Rows.Add(new Row(rule, newest, [.. used.Where(u => u.Agent == agent).Select(u => new InUse(Build.Name(u.Version), u.Computers, rule.Judge(u.Version, newest)))]));
        }
    }
}
