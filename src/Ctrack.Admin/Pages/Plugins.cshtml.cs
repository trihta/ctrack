using Ctrack.Plugins;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Ctrack.Admin.Pages;

/// <summary>
/// Installs, switches off and uninstalls plugins. Their containers are on the server already, stopped; the Docker gate starts and stops them.
/// Nothing can be installed that didn't come with this release.
/// </summary>
public class PluginsModel(AdminData data, DockerClient docker) : PageModel
{
    /// <param name="State">"on", "off", "removed" (its data was kept), or null: never installed.</param>
    /// <param name="Container">Null when it isn't there: the stack file is older than this console.</param>
    public sealed record Row(Plugin Plugin, string? State, long People, ServiceRow? Container)
    {
        public bool Installed => State is "on" or "off";
    }

    public List<Row> Rows { get; private set; } = [];
    public string? Problem { get; private set; }
    public string? Said { get; private set; }
    /// <summary>What waits for a yes: "install" or "uninstall" of this one.</summary>
    public (string What, Row Row)? Ask { get; private set; }

    public async Task OnGetAsync(string? ask, string? id, string? done, CancellationToken ct)
    {
        await LoadAsync(ct);
        if (Rows.Find(r => r.Plugin.Id == id) is not { } row) return;
        if (ask == "install" && !row.Installed && row.Container is not null || ask == "uninstall" && row.Installed) Ask = (ask, row);
        Said = done switch
        {
            "install" => $"{row.Plugin.Name.En} is installed. People switch it on for themselves under Settings, Plugins.",
            "off" => $"{row.Plugin.Name.En} is switched off. Nobody can use it until you switch it on again; nothing was deleted.",
            "on" => $"{row.Plugin.Name.En} is switched on again.",
            "uninstall" => $"{row.Plugin.Name.En} was uninstalled.",
            _ => null,
        };
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        List<ServiceRow> services = [];
        try { services = await docker.ServicesAsync(ct); }
        catch (DockerGateException e) { Problem = e.Message; }
        var states = await data.PluginsAsync();
        Rows = [.. Plugin.All.Select(p => new Row(p, states.GetValueOrDefault(p.Id).State, states.GetValueOrDefault(p.Id).People, services.Find(s => s.Service == p.Service)))];
    }

    private string Admin => User.Identity?.Name ?? "unknown";

    /// <summary>For installing and for switching on again. First the container: people must not be offered something that doesn't run.</summary>
    public Task<IActionResult> OnPostOnAsync(string? id, CancellationToken ct) => ChangeAsync(id, ct, async row =>
    {
        await docker.StartPluginAsync(row.Plugin.Id);
        await data.SetPluginAsync(row.Plugin.Id, "on", row.Installed ? "plugin.switch_on" : "plugin.install", Admin);
        return row.Installed ? "on" : "install";
    });

    public Task<IActionResult> OnPostOffAsync(string? id, CancellationToken ct) => ChangeAsync(id, ct, async row =>
    {
        if (!row.Installed) return null;
        await data.SetPluginAsync(row.Plugin.Id, "off", "plugin.switch_off", Admin);
        await docker.StopPluginAsync(row.Plugin.Id);
        return "off";
    });

    /// <param name="what">"keep" or "delete". What it entered into people's accounts stays either way.</param>
    public Task<IActionResult> OnPostUninstallAsync(string? id, [FromForm(Name = "data")] string? what, CancellationToken ct) => ChangeAsync(id, ct, async row =>
    {
        if (!row.Installed || what is not ("keep" or "delete")) return null;
        if (what == "delete") await data.DeletePluginAsync(row.Plugin.Id, Admin);
        else await data.SetPluginAsync(row.Plugin.Id, "removed", "plugin.uninstall", Admin);
        await docker.StopPluginAsync(row.Plugin.Id);
        return "uninstall";
    });

    private async Task<IActionResult> ChangeAsync(string? id, CancellationToken ct, Func<Row, Task<string?>> work)
    {
        await LoadAsync(ct);
        if (Rows.Find(r => r.Plugin.Id == id) is not { } row) return NotFound();
        try { return await work(row) is { } done ? RedirectToPage(new { done, id }) : NotFound(); }
        catch (DockerGateException e)
        {
            await LoadAsync(ct);
            Problem = $"{row.Plugin.Name.En}: {e.Message}";
            return Page();
        }
    }

    public static (string Text, string Class) State(Row r) => r switch
    {
        { State: "on", Container: null } => ("installed, but its container is missing", "warn"),
        { State: "on", Container.State: "running" } => ("on", "ok"),
        { State: "on" } => ("on, but it doesn't run", "warn"),
        { State: "off" } => ("switched off", "muted"),
        { State: "removed" } => ("not installed, its data was kept", "muted"),
        _ => ("not installed", "muted"),
    };
}
