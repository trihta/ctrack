using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Npgsql;

namespace Ctrack.Admin.Pages;

/// <summary>Talerino's own containers: how they are doing, and restarting one.</summary>
public class ServicesModel(AdminData data, DockerClient docker) : PageModel
{
    public List<ServiceRow> Services { get; private set; } = [];
    public string? Problem { get; private set; }
    /// <summary>The service whose restart waits for a yes.</summary>
    public ServiceRow? Ask { get; private set; }
    public string? Restarted { get; private set; }
    /// <summary>This console is being restarted: the page opens again by itself.</summary>
    public bool Reconnecting { get; private set; }

    public async Task OnGetAsync(string? ask, string? restarted, CancellationToken ct)
    {
        await LoadAsync(ct);
        Ask = Services.Find(s => s.Service == ask && s.CanRestart);
        if (Services.Exists(s => s.Service == restarted)) Restarted = restarted;
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        try { Services = await docker.ServicesAsync(ct); }
        catch (DockerGateException e) { Problem = e.Message; }
    }

    public async Task<IActionResult> OnPostRestartAsync(string? service, CancellationToken ct)
    {
        await LoadAsync(ct);
        if (Problem is not null) return Page();
        if (Services.Find(s => s.Service == service) is not { CanRestart: true } found) return NotFound();
        var admin = User.Identity?.Name ?? "unknown";
        // Written down first: afterwards the database may be the one that is restarting.
        try { await data.AuditAsync("service.restart", found.Service, admin); }
        catch (NpgsqlException)
        {
            Problem = "The service was not restarted because the database does not respond and the audit log cannot be written. Restart the database on the server (docs/operations.md).";
            return Page();
        }
        try { await docker.RestartAsync(found.Service); }
        catch (DockerGateException e)
        {
            Problem = $"{DockerClient.Name(found.Service)} may not have been restarted. {e.Message}";
            try { await data.AuditAsync("service.restart_failed", found.Service, admin); } catch (NpgsqlException) { /* the first line is there */ }
            await LoadServicesAgainAsync(ct);
            return Page();
        }
        if (found.Service != "admin") return RedirectToPage(new { restarted = found.Service });
        Reconnecting = true;
        return Page();
    }

    private async Task LoadServicesAgainAsync(CancellationToken ct)
    {
        try { Services = await docker.ServicesAsync(ct); }
        catch (DockerGateException) { Services = []; }
    }

    public static (string Text, string Class) State(ServiceRow s) => s switch
    {
        { State: "running", Health: "unhealthy" } => ("running, health check failed", "warn"),
        { State: "running", Health: "starting" } => ("starting", "muted"),
        { State: "running", Health: "healthy" } => ("running, healthy", "ok"),
        { State: "running" } => ("running", "ok"),
        { State: "exited", ExitCode: 0, Service: "migrator" } => ("finished", "ok"),
        { State: "exited" } => ($"stopped (code {s.ExitCode})", "warn"),
        _ => (s.State, "warn"),
    };
}
