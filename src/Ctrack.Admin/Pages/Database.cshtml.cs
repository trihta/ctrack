using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Npgsql;

namespace Ctrack.Admin.Pages;

/// <summary>How big the database is and what it is doing. Sizes and counts of every table, contents of technical ones only.</summary>
public class DatabaseModel(AdminData data) : PageModel
{
    public DatabaseSize? Size { get; private set; }
    public List<TableRow>? Tables { get; private set; }
    public List<ActivityRow>? Activity { get; private set; }
    /// <summary>"stopped", "over" or null.</summary>
    public string? Result { get; private set; }
    /// <summary>Whether the state of the app's own connections can be seen (docs/operations.md).</summary>
    public bool Limited => Activity?.Exists(a => a is { State: null, Role: "ctrack_app" or "ctrack_worker" }) == true;

    public async Task OnGetAsync(string? result, CancellationToken ct)
    {
        Result = result;
        // Each part by itself: when a table is locked its size can't be measured, and that is when the first part matters.
        Activity = await TryAsync(() => data.ActivityAsync(ct));
        Size = await TryAsync(() => data.DatabaseSizeAsync(ct));
        Tables = await TryAsync(() => data.TablesAsync(ct));
    }

    private static async Task<T?> TryAsync<T>(Func<Task<T>> read) where T : class
    {
        try { return await read(); }
        catch (NpgsqlException) { return null; }
    }

    public async Task<IActionResult> OnPostCancelAsync(int pid, long started) =>
        RedirectToPage(new { result = await data.CancelQueryAsync(pid, started, User.Identity?.Name ?? "unknown") ? "stopped" : "over" });

    public static string Bytes(long bytes) => bytes switch
    {
        >= 1_000_000_000 => $"{bytes / 1e9:0.0} GB",
        >= 1_000_000 => $"{bytes / 1e6:0.0} MB",
        _ => $"{bytes / 1e3:0} KB",
    };

    public static string Who(string role) => role switch
    {
        "ctrack_app" => "App", "ctrack_worker" => "Background work", "ctrack_admin" => "Admin console", "ctrack_owner" => "Database update", "postgres" => "Backup or server", _ => role,
    };

    public static string State(ActivityRow a) => a switch
    {
        { BlockedBy.Length: > 0 } => $"waits for {string.Join(", ", a.BlockedBy)}",
        { State: null } => "not shown",
        { State: "active", Wait: "Lock" } => "waiting for another connection",
        { State: "active" } => "working",
        { State: "idle" } => "free",
        { State: "idle in transaction" or "idle in transaction (aborted)" } => "transaction open, waiting for its service",
        _ => a.State,
    };

    public static string For(int? seconds) => seconds switch
    {
        null => "",
        < 120 => $"{seconds} s",
        < 7200 => $"{seconds / 60} min",
        _ => $"{seconds / 3600} h",
    };
}
