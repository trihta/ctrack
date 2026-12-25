using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Ctrack.Admin.Pages;

/// <summary>Limits for documents, and whether they may be stored before a backup holds them.</summary>
public class FilesModel(AdminData data, IConfiguration config) : PageModel
{
    public FileSettings Settings { get; private set; } = new(0, 0, false, false, 0, 0, 0);
    public bool KeySet => config["Files:KeySet"] == "true";
    public bool Saved { get; private set; }
    public string? Error { get; private set; }

    public async Task OnGetAsync(bool saved = false)
    {
        Saved = saved;
        Settings = await data.FileSettingsAsync();
    }

    public async Task<IActionResult> OnPostAsync(int maxFileMb, int maxPersonMb, bool withoutBackup)
    {
        if (maxFileMb is >= 1 and <= 200 && maxPersonMb is >= 10 and <= 1_000_000)
        {
            await data.SaveFileSettingsAsync(maxFileMb, maxPersonMb, withoutBackup, User.Identity?.Name ?? "unknown");
            return RedirectToPage(new { saved = true });
        }
        Error = "The file size must be 1 to 200 MB and the storage per user 10 to 1,000,000 MB.";
        Settings = await data.FileSettingsAsync();
        return Page();
    }
}
