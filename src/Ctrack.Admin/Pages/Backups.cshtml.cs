using System.Globalization;
using Ctrack.Core;
using Ctrack.Versions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Npgsql;

namespace Ctrack.Admin.Pages;

/// <summary>The server's own backup: which computer fetches it, where to, when, and how it went. Never its content.</summary>
public class BackupsModel(AdminData data, IConfiguration config) : PageModel
{
    public List<BackupAgentRow> Agents { get; private set; } = [];
    public bool KeySet => config["Backups:KeySet"] == "true";
    public bool Saved { get; private set; }
    public string? Error { get; private set; }
    public string? Code { get; private set; }
    public string? ServerProblem { get; private set; }
    /// <summary>What to do about the program on that computer, or null.</summary>
    public static string? Hint(BackupAgentRow a) => Compatibility.Current.Hint(Compatibility.BackupAgent, a.Version, Build.NewestPublished(Compatibility.BackupAgent));
    private string AdminName => User.Identity?.Name ?? "unknown";

    public async Task OnGetAsync(bool saved = false)
    {
        Saved = saved;
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        Agents = await data.BackupAgentsAsync();
        ServerProblem = KeySet ? await data.SystemBackupProblemAsync() : null;
    }

    public async Task<IActionResult> OnPostPairAsync(string? name)
    {
        var code = PairingCode.New();
        await data.AddBackupPairingAsync(PairingCode.Hash(PairingCode.Normalize(code)), name?.Trim() is { Length: > 0 and <= 100 } n ? n : null, AdminName);
        Code = code;
        await LoadAsync();
        Response.Headers.CacheControl = "no-store";
        return Page();
    }

    public async Task<IActionResult> OnPostSaveAsync(Guid id, string? name, string? folder, string every, string at, int keepLast, int keepMonths, bool paused)
    {
        folder = string.IsNullOrWhiteSpace(folder) ? null : folder.Trim();
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 100) Error = "Enter a name.";
        else if (folder is not null && !BackupFolder.IsValid(folder)) Error = @"Enter the complete folder path, e.g. D:\Backups or /srv/backups.";
        else if (!TimeOnly.TryParseExact(at, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)) Error = "Enter the time as HH:mm.";
        else
        {
            try
            {
                if (!await data.SaveBackupAgentAsync(id, name.Trim(), folder, every, time, keepLast, keepMonths, paused, AdminName)) return NotFound();
                return RedirectToPage(new { saved = true });
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation) { Error = "Keep 3 to 365 copies, and 0 to 120 months."; }
        }
        await LoadAsync();
        return Page();
    }

    public async Task<IActionResult> OnPostNowAsync(Guid id) =>
        await data.TouchBackupAgentAsync(id, "requested_at", "backup.now", AdminName) ? RedirectToPage() : NotFound();

    public async Task<IActionResult> OnPostRevokeAsync(Guid id) =>
        await data.TouchBackupAgentAsync(id, "revoked_at", "backup.revoke", AdminName) ? RedirectToPage() : NotFound();
}
