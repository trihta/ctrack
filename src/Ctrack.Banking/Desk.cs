using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Ctrack.Banking;

/// <summary>What cTrack can ask with: everything is optional, each question uses its own.</summary>
public sealed record Ask(string? ApplicationId = null, string? ReturnTo = null, string? Country = null, string? Bank = null, string? Language = null, string? Code = null, string? State = null,
    string? Account = null, DateOnly? From = null);
/// <param name="Status">As in HTTP: 200, 204, or a refusal with {"error": one of a few fixed words}.</param>
public sealed record Reply(int Status, object? Body = null);

/// <summary>
/// Answers cTrack's questions about one person's box. This is all there is: nothing here gives a key out, starts a payment or asks cTrack
/// anything. The questions come over the server's inner network (Ctrack.BankPlugin) or are fetched by the person's computer (Ctrack.BankAgent).
/// </summary>
/// <param name="returnsHere">Whether people may be sent back to this address after the approval.</param>
/// <param name="log">Gets fixed texts only.</param>
public sealed partial class Desk(Vault vault, EnableBanking bank, TimeProvider clock, Action<string> log, Func<string, bool>? returnsHere = null)
{
    [GeneratedRegex("^[A-Z]{2}$")] private static partial Regex Country { get; }
    private static readonly Reply Done = new(204), Wrong = new(400, new { error = "wrong" });
    private static Reply Say(string error) => new(409, new { error });

    /// <summary>A new key pair. The private half is made here and has no way out.</summary>
    public async Task<Guid> CreateAsync(byte[] part)
    {
        using var rsa = RSA.Create(4096);
        var now = clock.GetUtcNow();
        using var certificate = new CertificateRequest("CN=cTrack bank connection", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(now.AddDays(-1), now.AddYears(10));
        var contents = new Contents { PrivateKey = rsa.ExportPkcs8PrivateKey(), Certificate = certificate.ExportCertificatePem() + "\n" };
        try { return await vault.CreateAsync(part, contents); }
        finally { CryptographicOperations.ZeroMemory(contents.PrivateKey); }
    }

    public async Task<Reply> AnswerAsync(Guid id, byte[] part, string what, Ask a)
    {
        try
        {
            return what switch
            {
                "status" => await vault.UseAsync(id, part, c => Task.FromResult((new Reply(200, new { certificate = c.Certificate, applicationId = c.ApplicationId, accounts = c.Accounts.Select(Shown) }), false))),
                "application" => await vault.UseAsync(id, part, c => ApplicationAsync(c, a)),
                "banks" => await vault.UseAsync(id, part, async c => (Country.IsMatch(a.Country ?? "") ? new Reply(200, await bank.BanksAsync(c, a.Country!)) : Wrong, false)),
                "start" => await vault.UseAsync(id, part, c => StartAsync(c, a)),
                "finish" => await FinishAsync(id, part, a),
                "read" => await vault.UseAsync(id, part, c => ReadAsync(c, a)),
                "forget" => await vault.UseAsync(id, part, c => ForgetAsync(c, a)),
                "delete" => await DeleteAsync(id, part),
                _ => Wrong,
            };
        }
        catch (NoBoxException) { return new(404, new { error = "gone" }); }
        catch (BankException e) { return Say(e.Reason); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log($"A question failed: {e.GetType().Name}"); // not its text: it could hold what was being read
            return new(500, new { error = "failed" });
        }
    }

    private bool Here(string? address) => address is { Length: > 0 and <= 500 } && (returnsHere is null || returnsHere(address));

    private async Task<(Reply, bool)> ApplicationAsync(Contents c, Ask a)
    {
        if (!Guid.TryParse(a.ApplicationId, out var application)) return (Say(BankException.Application), false);
        if (!Here(a.ReturnTo)) return (Say("return-address"), false);
        var before = c.ApplicationId;
        c.ApplicationId = application.ToString();
        var (active, returns) = await bank.ApplicationAsync(c, a.ReturnTo!);
        if (!returns) return (Say("return-address"), false);
        if (!active) return (Say("inactive"), false);
        if (before is not null && before != c.ApplicationId) c.Accounts.Clear(); // they belong to the other one
        return (Done, true);
    }

    private async Task<(Reply, bool)> StartAsync(Contents c, Ask a)
    {
        if (!Country.IsMatch(a.Country ?? "")) return (Wrong, false);
        if (!Here(a.ReturnTo)) return (Say("return-address"), false);
        // Only a bank from their list, with the time it allows.
        if ((await bank.BanksAsync(c, a.Country!)).Find(x => x.Name == a.Bank) is not { } chosen) return (Say(BankException.Refused), false);
        var state = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var url = await bank.StartAsync(c, chosen, a.ReturnTo!, state, a.Language == "sl" ? "sl" : "en");
        c.Pending = new Pending { State = state, Bank = chosen.Name, Country = chosen.Country, Until = clock.GetUtcNow().AddMinutes(30) };
        return (new(200, new { url }), true);
    }

    /// <summary>Back from the bank. The state ties it to the one approval this person started: nobody can make somebody take a foreign bank account.</summary>
    private async Task<Reply> FinishAsync(Guid id, byte[] part, Ask a)
    {
        var pending = await vault.UseAsync(id, part, c =>
        {
            var p = c.Pending;
            var right = p is not null && p.Until > clock.GetUtcNow() && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(p.State), Encoding.UTF8.GetBytes(a.State ?? ""));
            if (right) c.Pending = null; // once, also when the rest fails
            return Task.FromResult((right ? p : null, right));
        });
        if (pending is null || a.Code is not { Length: > 0 and <= 2000 }) return Say("state");
        return await vault.UseAsync(id, part, async c =>
        {
            var got = await bank.FinishAsync(c, a.Code, pending);
            if (got.Count == 0) return (Say("no-accounts"), false);
            var before = c.Accounts.Select(x => x.Session).ToHashSet();
            c.Accounts.RemoveAll(x => got.Exists(g => g.Ref == x.Ref));
            c.Accounts.AddRange(got);
            foreach (var session in before.Except(c.Accounts.Select(x => x.Session))) await bank.EndAsync(c, session);
            return (new Reply(200, new { accounts = got.Select(Shown) }), true);
        });
    }

    private async Task<(Reply, bool)> ReadAsync(Contents c, Ask a)
    {
        if (a.From is not { } from) return (Wrong, false);
        if (c.Accounts.Find(x => x.Ref == a.Account) is not { } account || account.ValidUntil <= clock.GetUtcNow()) return (Say(BankException.Expired), false);
        // The balance after the lines: what is booked in between shows as a difference once, and not as a line that is missing for good.
        var lines = await bank.LinesAsync(c, account, from);
        Balance? balance = null;
        try { balance = await bank.BalanceAsync(c, account); }
        catch (BankException e) { log($"No balance: {e.Reason}"); }
        return (new(200, new { lines, balance, validUntil = account.ValidUntil }), false);
    }

    private async Task<(Reply, bool)> ForgetAsync(Contents c, Ask a)
    {
        if (c.Accounts.Find(x => x.Ref == a.Account) is not { } gone) return (Done, false);
        c.Accounts.Remove(gone);
        if (!c.Accounts.Exists(x => x.Session == gone.Session)) await bank.EndAsync(c, gone.Session);
        return (Done, true);
    }

    private async Task<Reply> DeleteAsync(Guid id, byte[] part)
    {
        await vault.UseAsync(id, part, async c =>
        {
            foreach (var session in c.Accounts.Select(x => x.Session).Distinct()) await bank.EndAsync(c, session);
            return (true, false);
        });
        await vault.DeleteAsync(id, part);
        return Done;
    }

    /// <summary>The end of the account number is enough to know which one it is.</summary>
    private static object Shown(LinkedAccount a) => new { a.Ref, a.Bank, a.Country, a.Name, iban = a.Iban.Length > 8 ? $"{a.Iban[..4]} … {a.Iban[^4..]}" : "", a.Currency, a.ValidUntil };

    /// <summary>The same way out for both programs: no redirects, no cookies.</summary>
    public static HttpClient Way() => new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(15), PooledConnectionLifetime = TimeSpan.FromMinutes(10) })
        { Timeout = TimeSpan.FromSeconds(90), MaxResponseContentBufferSize = 20 << 20 };

    public static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
}
