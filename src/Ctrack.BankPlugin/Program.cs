using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using Ctrack.BankPlugin;

// Holds people's keys to their banks and reads their accounts through Enable Banking. cTrack asks; this program can ask cTrack nothing: it
// shares no network with the database and knows no names, only numbers of boxes. Every question about a box carries the person's part of its
// key, in the body, never in the address. docs/bank-plugin.md
var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning).AddFilter("System.Net.Http", LogLevel.Warning);
builder.WebHost.ConfigureKestrel(k => { k.Limits.MaxRequestBodySize = 16 << 10; k.AddServerHeader = false; });
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(sp =>
{
    var config = sp.GetRequiredService<IConfiguration>().GetSection("Bank");
    return new Vault(config["Folder"] ?? "/data/bank", Vault.ReadKey(config["KeyFile"] ?? "/run/secrets/bank_key"));
});
builder.Services.AddSingleton(_ => new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(15), PooledConnectionLifetime = TimeSpan.FromMinutes(10) })
    { Timeout = TimeSpan.FromSeconds(90), MaxResponseContentBufferSize = 20 << 20 });
builder.Services.AddSingleton<EnableBanking>();

var app = builder.Build();
app.Services.GetRequiredService<Vault>(); // without its key it doesn't start

app.Use(async (ctx, next) =>
{
    try { await next(ctx); }
    catch (NoBoxException) { await SayAsync(ctx, StatusCodes.Status404NotFound, "gone"); }
    catch (BankException e) { await SayAsync(ctx, StatusCodes.Status409Conflict, e.Reason); }
    catch (Exception e) when (e is not BadHttpRequestException && !ctx.RequestAborted.IsCancellationRequested)
    {
        app.Logger.LogError("Failed: {Kind}", e.GetType().Name); // not its text: it could hold what was being read
        await SayAsync(ctx, StatusCodes.Status500InternalServerError, "failed");
    }
});

app.MapGet("/health", () => Results.Ok(new { status = "ok", plugin = "enable-banking", contract = 1 }));

// A new key pair. The private half is made here and has no way out: no address below gives it.
app.MapPost("/v1/boxes", async (PartBody b, Vault vault, TimeProvider clock) =>
{
    using var rsa = RSA.Create(4096);
    var now = clock.GetUtcNow();
    using var certificate = new CertificateRequest("CN=cTrack bank connection", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(now.AddDays(-1), now.AddYears(10));
    var contents = new Contents { PrivateKey = rsa.ExportPkcs8PrivateKey(), Certificate = certificate.ExportCertificatePem() + "\n" };
    try { return Results.Ok(new { box = await vault.CreateAsync(Part(b.Part), contents) }); }
    finally { CryptographicOperations.ZeroMemory(contents.PrivateKey); }
});

var box = app.MapGroup("/v1/boxes/{id:guid}");

box.MapPost("/status", (Guid id, PartBody b, Vault vault) => vault.UseAsync(id, Part(b.Part), c =>
    Task.FromResult((Results.Ok(new { certificate = c.Certificate, applicationId = c.ApplicationId, accounts = c.Accounts.Select(Shown) }), false))));

box.MapPost("/application", (Guid id, ApplicationBody b, Vault vault, EnableBanking bank) => vault.UseAsync(id, Part(b.Part), async c =>
{
    if (!Guid.TryParse(b.ApplicationId, out var application)) return (Say(BankException.Application), false);
    var before = c.ApplicationId;
    c.ApplicationId = application.ToString();
    var (active, returns) = await bank.ApplicationAsync(c, b.ReturnTo ?? "");
    if (!returns) return (Say("return-address"), false);
    if (!active) return (Say("inactive"), false);
    if (before is not null && before != c.ApplicationId) c.Accounts.Clear(); // they belong to the other one
    return (Results.NoContent(), true);
}));

box.MapPost("/banks", (Guid id, BanksBody b, Vault vault, EnableBanking bank) => vault.UseAsync(id, Part(b.Part), async c =>
    (Checks.Country.IsMatch(b.Country ?? "") ? Results.Ok(await bank.BanksAsync(c, b.Country!)) : Results.BadRequest(), false)));

box.MapPost("/start", (Guid id, StartBody b, Vault vault, EnableBanking bank, TimeProvider clock) => vault.UseAsync(id, Part(b.Part), async c =>
{
    if (!Checks.Country.IsMatch(b.Country ?? "")) return (Results.BadRequest(), false);
    // Only a bank from their list, with the time it allows.
    if ((await bank.BanksAsync(c, b.Country!)).Find(x => x.Name == b.Bank) is not { } chosen) return (Say(BankException.Refused), false);
    var state = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    var url = await bank.StartAsync(c, chosen, b.ReturnTo ?? "", state, b.Language == "sl" ? "sl" : "en");
    c.Pending = new Pending { State = state, Bank = chosen.Name, Country = chosen.Country, Until = clock.GetUtcNow().AddMinutes(30) };
    return (Results.Ok(new { url }), true);
}));

// Back from the bank. The state ties it to the one approval this person started: nobody can make somebody take a foreign bank account.
box.MapPost("/finish", async (Guid id, FinishBody b, Vault vault, EnableBanking bank, TimeProvider clock) =>
{
    var part = Part(b.Part);
    var pending = await vault.UseAsync(id, part, c =>
    {
        var p = c.Pending;
        var right = p is not null && p.Until > clock.GetUtcNow() && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(p.State), Encoding.UTF8.GetBytes(b.State ?? ""));
        if (right) c.Pending = null; // once, also when the rest fails
        return Task.FromResult((right ? p : null, right));
    });
    if (pending is null || b.Code is not { Length: > 0 and <= 2000 }) return Say("state");
    return await vault.UseAsync(id, part, async c =>
    {
        var got = await bank.FinishAsync(c, b.Code, pending);
        if (got.Count == 0) return (Say("no-accounts"), false);
        var before = c.Accounts.Select(a => a.Session).ToHashSet();
        c.Accounts.RemoveAll(a => got.Exists(g => g.Ref == a.Ref));
        c.Accounts.AddRange(got);
        foreach (var session in before.Except(c.Accounts.Select(a => a.Session))) await bank.EndAsync(c, session);
        return (Results.Ok(new { accounts = got.Select(Shown) }), true);
    });
});

box.MapPost("/read", (Guid id, ReadBody b, Vault vault, EnableBanking bank, TimeProvider clock) => vault.UseAsync(id, Part(b.Part), async c =>
{
    if (c.Accounts.Find(a => a.Ref == b.Account) is not { } account || account.ValidUntil <= clock.GetUtcNow()) return (Say(BankException.Expired), false);
    // The balance after the lines: what is booked in between shows as a difference once, and not as a line that is missing for good.
    var lines = await bank.LinesAsync(c, account, b.From);
    Balance? balance = null;
    try { balance = await bank.BalanceAsync(c, account); }
    catch (BankException e) { app.Logger.LogInformation("No balance: {Reason}", e.Reason); }
    return (Results.Ok(new { lines, balance, validUntil = account.ValidUntil }), false);
}));

box.MapPost("/forget", (Guid id, ForgetBody b, Vault vault, EnableBanking bank) => vault.UseAsync(id, Part(b.Part), async c =>
{
    if (c.Accounts.Find(a => a.Ref == b.Account) is not { } gone) return (Results.NoContent(), false);
    c.Accounts.Remove(gone);
    if (!c.Accounts.Exists(a => a.Session == gone.Session)) await bank.EndAsync(c, gone.Session);
    return (Results.NoContent(), true);
}));

box.MapPost("/delete", async (Guid id, PartBody b, Vault vault, EnableBanking bank) =>
{
    var part = Part(b.Part);
    await vault.UseAsync(id, part, async c =>
    {
        foreach (var session in c.Accounts.Select(a => a.Session).Distinct()) await bank.EndAsync(c, session);
        return (true, false);
    });
    await vault.DeleteAsync(id, part);
    return Results.NoContent();
});

await app.RunAsync();

static IResult Say(string error) => Results.Json(new { error }, statusCode: StatusCodes.Status409Conflict);
static async Task SayAsync(HttpContext ctx, int status, string error)
{
    if (ctx.Response.HasStarted) return;
    ctx.Response.StatusCode = status;
    await ctx.Response.WriteAsJsonAsync(new { error });
}
static byte[] Part(string? text)
{
    try { return Convert.FromBase64String(text ?? "") is { Length: Vault.KeySize } part ? part : throw new NoBoxException(); }
    catch (FormatException) { throw new NoBoxException(); }
}
// The end of the account number is enough to know which one it is.
static object Shown(LinkedAccount a) => new { a.Ref, a.Bank, a.Country, a.Name, iban = a.Iban.Length > 8 ? $"{a.Iban[..4]} … {a.Iban[^4..]}" : "", a.Currency, a.ValidUntil };

internal static partial class Checks
{
    [GeneratedRegex("^[A-Z]{2}$")] public static partial Regex Country { get; }
}

public sealed record PartBody(string? Part);
public sealed record ApplicationBody(string? Part, string? ApplicationId, string? ReturnTo);
public sealed record BanksBody(string? Part, string? Country);
public sealed record StartBody(string? Part, string? Bank, string? Country, string? ReturnTo, string? Language);
public sealed record FinishBody(string? Part, string? Code, string? State);
public sealed record ReadBody(string? Part, string? Account, DateOnly From);
public sealed record ForgetBody(string? Part, string? Account);
