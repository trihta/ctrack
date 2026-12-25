using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Npgsql;

namespace Ctrack.Admin.Pages;

/// <summary>Default settings for all users. A user's own choice always wins.</summary>
public class SettingsModel(AdminData data) : PageModel
{
    public static readonly (string Id, string Name)[] Formats =
    [
        ("browser", "Browser setting"), ("sl-SI", "Slovenian"), ("de-DE", "German"), ("hr-HR", "Croatian"), ("it-IT", "Italian"),
        ("en-GB", "English (UK)"), ("en-US", "English (US)"),
    ];

    /// <summary>The languages of the app, as in web/src/languages.ts.</summary>
    public static readonly (string Id, string Name)[] Languages = [("en", "English"), ("sl", "Slovenščina"), ("browser", "Browser setting")];

    public List<CurrencyRow> Currencies { get; private set; } = [];
    [BindProperty] public string Currency { get; set; } = "";
    [BindProperty] public string Visibility { get; set; } = "";
    [BindProperty] public bool LedgerShowsAll { get; set; }
    [BindProperty] public string Locale { get; set; } = "";
    [BindProperty] public string Language { get; set; } = "en";
    [BindProperty] public bool LanguageForced { get; set; }
    public string? Error { get; private set; }
    public bool Saved { get; private set; }

    public async Task OnGetAsync(bool saved = false)
    {
        Saved = saved;
        Currencies = await data.CurrenciesAsync();
        (Currency, Visibility, LedgerShowsAll, Locale, Language, LanguageForced) = await data.SettingsAsync();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        Currencies = await data.CurrenciesAsync();
        if (Currencies.All(c => c.Code != Currency) || Formats.All(f => f.Id != Locale) || Languages.All(l => l.Id != Language) || Visibility is not ("by_account" or "account" or "amount_only"))
        {
            Error = "Select a value from each list.";
            return Page();
        }
        try
        {
            await data.SaveSettingsAsync(new SystemSettings(Currency, Visibility, LedgerShowsAll, Locale, Language, LanguageForced), User.Identity?.Name ?? "unknown");
        }
        catch (PostgresException)
        {
            Error = "The settings could not be saved.";
            return Page();
        }
        return RedirectToPage(new { saved = true });
    }
}
