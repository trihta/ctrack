using System.Security.Cryptography;
using Ctrack.Core;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.WebUtilities;
using Npgsql;

namespace Ctrack.Admin.Pages;

/// <summary>A method as its card shows it.</summary>
/// <param name="Key">The row's id, or the kind's name while there is no row: "google", "entra", "local", "oidc" (a new one).</param>
/// <param name="FromServer">As the server's .env says; nobody has saved it here yet.</param>
/// <param name="HasSecret">Stored here, or in .env for the same client.</param>
public sealed record MethodCard(string Key, Guid? Id, SignInKind Kind, string Name, int Position, bool On, bool FromServer, Dictionary<string, string> Settings, bool HasSecret, MethodRow? Row)
{
    public string? Problem => Kind.Problem(Settings, HasSecret);
    /// <summary>People can sign in with it.</summary>
    public bool Works => On && Problem is null;
}

/// <summary>
/// The ways to sign in to Talerino, who may join, and invitations. The cards and fields come from the list of kinds in the code
/// (<see cref="SignInKind.All"/>), so a new kind needs nothing here.
/// </summary>
public class SignInModel(AdminData data, IConfiguration config) : PageModel
{
    public List<MethodCard> Cards { get; private set; } = [];
    public JoinSettings Join { get; private set; } = new(null, null);
    public List<InvitationRow> Invitations { get; private set; } = [];
    /// <summary>The card whose fields are shown although it is off.</summary>
    public string? Open { get; private set; }
    /// <summary>The card that is asked about before it is switched off, and how many people would be shut out.</summary>
    public (string Key, long People)? Ask { get; private set; }
    public string? Error { get; private set; }
    public string? Said { get; private set; }
    public string? InviteLink { get; private set; }
    public string InviteFor { get; private set; } = "";

    public bool CanSeal => SealedBox.IsPublicKey(config["SignIn:PublicKey"]);
    public bool PasswordsReady => CanSeal && config["SignIn:PasswordKeySet"] == "true";
    public string? Domain => config["SignIn:Domain"] is { Length: > 0 } d ? d : null;
    public bool ServerOpen => bool.TryParse(config["SignIn:OpenRegistration"], out var open) && open;
    public string ServerAddresses => config["SignIn:AllowedEmails"] ?? "";

    public string Callback(MethodCard c) => $"https://{Domain ?? "your-domain"}/auth/callback/{(c.Kind.Several ? c.Id is { } id ? $"{c.Kind.Id}-{id:N}" : $"{c.Kind.Id}-..." : c.Kind.Id)}";

    private async Task LoadAsync()
    {
        var rows = await data.MethodsAsync();
        Cards = [.. rows.Select(r => new MethodCard(r.Id.ToString(), r.Id, r.Kind, r.Name, r.Position, r.Enabled, false, r.Settings,
            r.HasSecret || Server(r.Kind) is { Secret: true } s && s.Settings["clientId"] == r.Settings.GetValueOrDefault("clientId"), r))];
        foreach (var kind in SignInKind.All.Where(k => !k.Several && rows.All(r => r.Kind != k)))
            Cards.Add(Server(kind) is { } s ? new MethodCard(kind.Id, null, kind, kind.Name, kind.Position, true, true, s.Settings, s.Secret, null)
                : new MethodCard(kind.Id, null, kind, kind.Name, kind.Position, false, false, [], false, null));
        Cards = [.. Cards.OrderBy(c => c.Position).ThenBy(c => c.Name, StringComparer.Ordinal)];
        foreach (var kind in SignInKind.All.Where(k => k.Several)) Cards.Add(new MethodCard(kind.Id, null, kind, kind.Name, kind.Position, false, false, [], false, null));
        Join = await data.JoinAsync();
        Invitations = await data.InvitationsAsync();
        if (Cards.Any(c => c.Row is { Testing: true, TestRequestedAt: { } at } && at > DateTime.UtcNow.AddMinutes(-1))) ViewData["Refresh"] = "3";
    }

    /// <summary>What .env has for this kind. The secret itself doesn't come to this container.</summary>
    private (Dictionary<string, string> Settings, bool Secret)? Server(SignInKind kind)
    {
        var s = config.GetSection($"SignIn:Server:{kind.Id}");
        if (string.IsNullOrWhiteSpace(s["ClientId"])) return null;
        var settings = new Dictionary<string, string> { ["clientId"] = s["ClientId"]!.Trim() };
        if (kind is EntraKind)
        {
            settings["tenant"] = string.IsNullOrWhiteSpace(s["TenantId"]) ? "common" : s["TenantId"]!.Trim();
            settings["tenants"] = (s["AllowedTenantIds"] ?? "").Trim();
        }
        return (settings, s["SecretSet"] == "true");
    }

    private string Me => User.Identity?.Name ?? "unknown";

    public async Task OnGetAsync(string? open, string? said)
    {
        await LoadAsync();
        Open = Cards.FirstOrDefault(c => c.Key == open)?.Key;
        Said = said switch
        {
            "saved" => "Saved. It takes effect within a few seconds.", "on" => "Turned on.", "off" => "Turned off. The settings and existing connections are kept.", "removed" => "Removed.",
            "join" => "The registration settings have been saved.", "withdrawn" => "The invitation has been withdrawn.", _ => null,
        };
    }

    private async Task<IActionResult> NoAsync(string error, string? open = null)
    {
        await LoadAsync();
        (Error, Open) = (error, open);
        return Page();
    }

    private IActionResult Done(string said, string? open = null) => RedirectToPage(new { said, open });

    public async Task<IActionResult> OnPostSaveAsync(string key, string? name, int? position, bool on)
    {
        await LoadAsync();
        if (Cards.FirstOrDefault(c => c.Key == key) is not { } card) return NotFound();
        var kind = card.Kind;
        var settings = new Dictionary<string, string>();
        string? typed = null;
        foreach (var f in kind.Fields)
        {
            var value = Request.Form[$"f_{f.Id}"].ToString().Trim();
            if (f.Secret) typed = value.Length > 0 ? value : null;
            else if (f.Fixed && card.Id is not null) settings[f.Id] = card.Settings.GetValueOrDefault(f.Id, "");
            else settings[f.Id] = value.Length > 0 ? value : f.Default;
        }
        // What was typed stays on the page when something is wrong, except the secret.
        IActionResult Wrong(string error)
        {
            Cards[Cards.IndexOf(card)] = card with { Settings = settings, Name = name ?? card.Name };
            (Error, Open) = (error, key);
            return Page();
        }

        name = (name ?? "").Trim();
        if (name.Length is 0 or > 60 || name.Any(char.IsControl)) return Wrong("The name on the button must have 1 to 60 characters.");
        if (typed?.Length > 1000) return Wrong("The secret is too long.");
        byte[]? secret = null;
        var keep = false;
        if (kind is OpenIdKind open)
        {
            var sameUse = card.Id is not null && open.SecretPurpose(settings) == open.SecretPurpose(card.Settings);
            var inServer = Server(kind) is { Secret: true } s && s.Settings["clientId"] == settings["clientId"];
            if (typed is not null)
            {
                if (!CanSeal) return Wrong("Secrets cannot be stored because the server has no encryption key. The next release creates one automatically (docs/auth.md).");
                secret = SealedBox.Seal(config["SignIn:PublicKey"]!, typed, open.SecretPurpose(settings));
            }
            else keep = sameUse && card.Row!.HasSecret;
            if (kind.Problem(settings, true) is { } wrong) return Wrong(wrong);
            if (secret is null && !keep && !inServer) return Wrong(card.HasSecret ? "The stored secret belongs to a different client ID. Enter the secret for this client." : "Enter the client secret.");
        }
        else
        {
            if (kind.Problem(settings, true) is { } wrong) return Wrong(wrong);
            if (!PasswordsReady) return Wrong("The server has no encryption key for passwords. The next release creates one automatically (docs/auth.md).");
        }
        try { await data.SaveMethodAsync(card.Id, kind, name, Math.Clamp(position ?? card.Position, 0, 1000), on || card.On, settings, secret, keep, Me); }
        catch (PostgresException e) when (e.SqlState == PgErrors.UniqueViolation) { return Wrong("A method with this issuer already exists."); }
        return Done("saved");
    }

    public async Task<IActionResult> OnPostSwitchAsync(string key, bool on, bool sure)
    {
        await LoadAsync();
        if (Cards.FirstOrDefault(c => c.Key == key) is not { } card || card.Kind.Several && card.Id is null) return NotFound();
        if (on)
        {
            // Not complete yet: show what is missing.
            if (card.Id is null || card.Problem is not null || card.Kind is LocalKind && !PasswordsReady) return RedirectToPage(new { open = key });
            await data.SwitchMethodAsync(card.Id.Value, true, Me);
            return Done("on");
        }
        var left = Cards.Where(c => c.Key != key && c.Works).ToList();
        if (left.Count == 0) return await NoAsync("This is the only sign-in method and cannot be turned off. Set up another method first.");
        var (people, locked) = await data.LockedOutAsync([.. left.Select(c => c.Kind.Provider(c.Settings)).OfType<string>()]);
        if (people > 0 && locked == people) return await NoAsync("This is the only sign-in method of all users. Users must first add another method in their profile.");
        if (locked > 0 && !sure) { Ask = (key, locked); return Page(); }
        // From .env so far: from now on it stands here, switched off.
        try
        {
            if (card.Id is { } id) await data.SwitchMethodAsync(id, false, Me);
            else await data.SaveMethodAsync(null, card.Kind, card.Name, card.Position, false, card.Settings, null, false, Me);
        }
        // Somebody else has switched off another one at the same moment; the database lets only one of them.
        catch (PostgresException e) when (e.ConstraintName == "sign_in_methods_last") { return await NoAsync("This is the only sign-in method and cannot be turned off. Set up another method first."); }
        return Done("off");
    }

    public async Task<IActionResult> OnPostRemoveAsync(Guid id)
    {
        await data.RemoveMethodAsync(id, Me);
        return Done("removed");
    }

    public async Task<IActionResult> OnPostTestAsync(Guid id)
    {
        await data.TestMethodAsync(id, Me);
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostJoinAsync(string mode, string? addresses)
    {
        var list = (addresses ?? "").Split([',', ';', ' ', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (list.Any(a => a.Length > 320 || a.IndexOf('@') is <= 0 || a.EndsWith('@')) || list.Length > 1000) return await NoAsync("Enter email addresses, one per line.");
        await data.SaveJoinAsync(mode switch { "open" => new JoinSettings(true, list), "list" => new JoinSettings(false, list), _ => new JoinSettings(null, null) }, Me);
        return Done("join");
    }

    public async Task<IActionResult> OnPostInviteAsync(string? email, string? name)
    {
        (email, name) = ((email ?? "").Trim().ToLowerInvariant(), (name ?? "").Trim());
        if (email.Length is < 3 or > 320 || email.IndexOf('@') is <= 0 || email.EndsWith('@') || email.Any(ch => char.IsWhiteSpace(ch) || char.IsControl(ch))) return await NoAsync("Enter an email address.");
        if (name.Length > 200 || name.Any(char.IsControl)) return await NoAsync("The name is too long.");
        if (Domain is null) return await NoAsync("The server's domain is not known here (CTRACK_DOMAIN in .env).");
        await LoadAsync();
        if (!Cards.Any(c => c.Kind is LocalKind && c.Works) || !PasswordsReady) return await NoAsync("Turn on password sign-in first.");
        var token = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        if (!await data.InviteAsync(PairingCode.Hash(token), email, name, Me)) return await NoAsync("An account with a password already exists for this address.");
        await LoadAsync();
        // After the #: browsers keep that part to themselves, so it reaches no log.
        (InviteLink, InviteFor) = ($"https://{Domain}/welcome#{token}", email);
        return Page();
    }

    public async Task<IActionResult> OnPostWithdrawAsync(Guid id)
    {
        await data.WithdrawAsync(id, Me);
        return Done("withdrawn");
    }
}
