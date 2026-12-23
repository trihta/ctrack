using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Ctrack.Admin.Pages;

public class IndexModel(AdminData data) : PageModel
{
    public bool DatabaseOk { get; private set; }
    /// <summary>Computers whose backup needs a look.</summary>
    public List<BackupAgentRow> BackupProblems { get; private set; } = [];
    public DateOnly? RatesUntil { get; private set; }
    public List<CountRow> Jobs { get; private set; } = [];
    public List<IntegrationRow> Integrations { get; private set; } = [];
    public List<UserRow> Users { get; private set; } = [];

    public long UserCount { get; private set; }
    /// <summary>The page of the user list, from 1.</summary>
    public int Number { get; private set; } = 1;

    public async Task OnGetAsync(int number)
    {
        DatabaseOk = await data.DatabaseOkAsync();
        if (!DatabaseOk) return;
        BackupProblems = [.. (await data.BackupAgentsAsync()).Where(a => a.Problem is not null && !a.Paused)];
        RatesUntil = await data.RatesUntilAsync();
        Jobs = await data.JobCountsAsync();
        Integrations = await data.IntegrationsAsync();
        Number = Math.Clamp(number, 1, 100_000);
        (Users, UserCount) = await data.UsersAsync(Number);
    }

    public async Task<IActionResult> OnPostStatusAsync(Guid id, string status, int number)
    {
        await data.SetUserStatusAsync(id, status, User.Identity?.Name ?? "unknown");
        return RedirectToPage(number > 1 ? new { number } : null);
    }
}
