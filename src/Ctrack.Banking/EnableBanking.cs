using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Ctrack.Plugins;

namespace Ctrack.Banking;

/// <summary>Why the bank or the service between didn't do it. One of a few fixed words: their own texts can name people and accounts.</summary>
public sealed class BankException(string reason) : Exception(reason)
{
    public const string Application = "application", Expired = "expired", Busy = "busy", Bank = "bank", Refused = "refused", Unreachable = "unreachable", Period = "period", Amounts = "amounts";
    public string Reason => Message;
}

public sealed record Bank(string Name, string Country, int Days);
/// <summary>
/// The Enable Banking API, reading only: this program has no code that could start a payment, and asks for balances and transactions only.
/// It talks to one fixed host, follows no redirects, and writes no text of an answer into the log. https://enablebanking.com/docs/api/reference/
/// </summary>
public sealed partial class EnableBanking(HttpClient http, TimeProvider clock, Action<string> log)
{
    public const string Host = "api.enablebanking.com";
    private const int MostPages = 500, MostLines = 50_000;

    private sealed record Application(string? Kid, bool Active, string[]? RedirectUrls);
    private sealed record Aspsps([property: JsonPropertyName("aspsps")] List<Aspsp>? List);
    private sealed record Aspsp(string? Name, string? Country, long? MaximumConsentValidity, string[]? PsuTypes);
    private sealed record Start(string? Url);
    private sealed record Session(string? SessionId, List<Account?>? Accounts, Access? Access);
    private sealed record Access(DateTimeOffset? ValidUntil);
    private sealed record Account(string? Uid, string? IdentificationHash, AccountId? AccountId, string? Name, string? Details, string? Product, string? Currency);
    private sealed record AccountId(string? Iban);
    private sealed record Page(List<Transaction?>? Transactions, string? ContinuationKey);
    private sealed record Transaction(string? EntryReference, Money? TransactionAmount, Party? Creditor, AccountId? CreditorAccount, Party? Debtor, AccountId? DebtorAccount,
        string? CreditDebitIndicator, string? Status, DateOnly? BookingDate, DateOnly? ValueDate, DateOnly? TransactionDate, string[]? RemittanceInformation);
    private sealed record Money(string? Currency, string? Amount);
    private sealed record Party(string? Name);
    private sealed record Balances([property: JsonPropertyName("balances")] List<BalanceRow?>? List);
    private sealed record BalanceRow(Money? BalanceAmount, string? BalanceType, DateOnly? ReferenceDate = null);

    private static readonly JsonSerializerOptions Snake = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    [GeneratedRegex("^[A-Z_]{3,60}$")] private static partial Regex Code { get; }

    /// <summary>Whether the application is there, and may send people back to this address.</summary>
    public async Task<(bool Active, bool Returns)> ApplicationAsync(Contents c, string returnTo)
    {
        var a = await SendAsync<Application>(c, HttpMethod.Get, "/application");
        return (a.Active, a.RedirectUrls?.Contains(returnTo, StringComparer.Ordinal) == true);
    }

    public async Task<List<Bank>> BanksAsync(Contents c, string country)
    {
        var all = await SendAsync<Aspsps>(c, HttpMethod.Get, $"/aspsps?country={Uri.EscapeDataString(country)}&psu_type=personal&service=AIS");
        return [.. (all.List ?? []).Where(b => b is { Name.Length: > 0 and <= 200, Country.Length: 2 }).Select(b => new Bank(b.Name!, b.Country!, Days(b))).OrderBy(b => b.Name, StringComparer.OrdinalIgnoreCase)];
    }

    private static int Days(Aspsp b) => (int)Math.Clamp((b.MaximumConsentValidity ?? 90 * 86_400L) / 86_400, 1, 180);

    /// <summary>The address where the person approves it. It must be the service's own: the browser is sent there.</summary>
    public async Task<string> StartAsync(Contents c, Bank bank, string returnTo, string state, string language)
    {
        // A little less than allowed: the service counts from its own clock.
        var until = clock.GetUtcNow().AddDays(bank.Days).AddMinutes(-10);
        var answer = await SendAsync<Start>(c, HttpMethod.Post, "/auth", new
        {
            access = new { balances = true, transactions = true, valid_until = until.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture) },
            aspsp = new { name = bank.Name, country = bank.Country }, state, redirect_url = returnTo, psu_type = "personal", language,
        });
        if (Uri.TryCreate(answer.Url, UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps && url.IsDefaultPort && url.UserInfo.Length == 0
            && (url.Host == "enablebanking.com" || url.Host.EndsWith(".enablebanking.com", StringComparison.Ordinal) || url.Host.EndsWith(".tilisy.com", StringComparison.Ordinal))) return url.AbsoluteUri;
        log("The address for the approval is not Enable Banking's own; it was not used");
        throw new BankException(BankException.Refused);
    }

    /// <summary>The accounts the person chose at the bank.</summary>
    public async Task<List<LinkedAccount>> FinishAsync(Contents c, string code, Pending pending)
    {
        var s = await SendAsync<Session>(c, HttpMethod.Post, "/sessions", new { code });
        if (s.SessionId is not { Length: > 0 and <= 200 } session) throw new BankException(BankException.Refused);
        return [.. (s.Accounts ?? []).Where(a => a is { Uid.Length: > 0 and <= 200, IdentificationHash.Length: > 0 and <= 300 }).Select(a => new LinkedAccount
        {
            Ref = a!.IdentificationHash!, Uid = a.Uid!, Session = session, ValidUntil = s.Access?.ValidUntil ?? clock.GetUtcNow().AddDays(90), Bank = pending.Bank, Country = pending.Country,
            Name = Cut(a.Name ?? a.Details ?? a.Product, 100) ?? "", Iban = Cut(a.AccountId?.Iban, 34) ?? "", Currency = Cut(a.Currency, 3) ?? "",
        }).DistinctBy(a => a.Ref)];
    }

    /// <summary>Ends the access at the bank too. It ends by itself anyway, so a failure is no reason to stop. False: it isn't known to have ended.</summary>
    public async Task<bool> EndAsync(Contents c, string session)
    {
        try { await SendAsync<JsonElement>(c, HttpMethod.Delete, $"/sessions/{Uri.EscapeDataString(session)}"); return true; }
        catch (BankException e) when (e.Reason == BankException.Expired) { return true; }
        catch (BankException e) { log($"An approval could not be ended at the service: {e.Reason}"); return false; }
    }

    /// <summary>
    /// What the bank has booked, and until which day. Nothing else: an available or expected amount has card payments in it that aren't among the lines
    /// yet, so the opening balance would be set wrongly. ISO 20022: ITBD is booked up to now, CLBD at the end of a day.
    /// A closing balance that doesn't say of which day is left out: guessed, yesterday's would be compared with today's payments.
    /// </summary>
    /// <param name="newest">The day of the newest line that was read.</param>
    public async Task<Balance?> BalanceAsync(Contents c, LinkedAccount a, DateOnly? newest)
    {
        var rows = (await SendAsync<Balances>(c, HttpMethod.Get, $"/accounts/{Uri.EscapeDataString(a.Uid)}/balances")).List ?? [];
        BalanceRow? Of(string type) => rows.Where(r => r?.BalanceType == type && (type != "CLBD" || r.ReferenceDate is not null) && r.BalanceAmount is { Amount: not null, Currency.Length: 3 }).MaxBy(r => r!.ReferenceDate);
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        // Where the bank's day has begun already, its lines tell.
        var now = newest > today ? newest.Value : today;
        if ((Of("ITBD") ?? Of("CLBD")) is not { } row || Minor(row.BalanceAmount!.Amount!) is not { } minor) return null;
        return new Balance(minor, row.BalanceAmount.Currency!, row.BalanceType == "CLBD" && row.ReferenceDate is { } day ? day : now);
    }

    public async Task<List<Line>> LinesAsync(Contents c, LinkedAccount a, DateOnly from)
    {
        try { return await LinesAsync(c, a, from, ""); }
        // The bank doesn't go back that far (often 90 days): then as far as it does.
        catch (BankException e) when (e.Reason == BankException.Period) { return await LinesAsync(c, a, from, "&strategy=longest"); }
    }

    private async Task<List<Line>> LinesAsync(Contents c, LinkedAccount a, DateOnly from, string strategy)
    {
        var lines = new List<Line>();
        var seen = new Dictionary<string, int>();
        var path = $"/accounts/{Uri.EscapeDataString(a.Uid)}/transactions?date_from={from:yyyy-MM-dd}{strategy}";
        string? next = null;
        for (var page = 0; page < MostPages; page++)
        {
            var got = await SendAsync<Page>(c, HttpMethod.Get, next is null ? path : $"{path}&continuation_key={Uri.EscapeDataString(next)}");
            foreach (var t in got.Transactions ?? [])
                if (t is not null && Read(t, seen) is { } line && line.On >= from) lines.Add(line);
            if (lines.Count > MostLines) throw new BankException(BankException.Bank);
            // An empty page can still have a next one.
            if (string.IsNullOrEmpty(got.ContinuationKey)) return lines;
            next = got.ContinuationKey;
        }
        throw new BankException(BankException.Bank);
    }

    /// <summary>Only what is booked. Without a reference of the bank's, what the line says is its name: the second equal one on a day gets a number.</summary>
    private static Line? Read(Transaction t, Dictionary<string, int> seen)
    {
        if (t.Status is not (null or "BOOK") || (t.BookingDate ?? t.ValueDate ?? t.TransactionDate) is not { } on) return null;
        if (t.TransactionAmount is not { Amount: { } text, Currency: { Length: 3 } currency }) return null;
        // Left out or rounded, the account would never add up again, and nobody would know why.
        if (Minor(text) is not { } minor) throw new BankException(BankException.Amounts);
        if (minor == 0) return null;
        var arrived = t.CreditDebitIndicator switch { "CRDT" => true, "DBIT" => false, _ => minor > 0 };
        var name = Cut(arrived ? t.Debtor?.Name : t.Creditor?.Name, 300);
        var iban = Cut((arrived ? t.DebtorAccount : t.CreditorAccount)?.Iban, 34);
        var about = Cut(string.Join(" ", (t.RemittanceInformation ?? []).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim())), 2000);
        var size = Math.Abs(minor);
        var says = "~" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", on.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), size, currency, arrived, name, iban, about))))[..32];
        var id = t.EntryReference is { Length: > 0 and <= 200 } own ? own : says;
        // Some banks give one reference to several lines, such as a payment and its fee, in any order and not always at once. So the name always says
        // which of them it is.
        if (id != says) id = $"{id[..Math.Min(id.Length, 150)]}~{(arrived ? "+" : "-")}{size}{currency}";
        var n = seen[id] = seen.GetValueOrDefault(id) + 1;
        return new Line(n == 1 ? id : $"{id}#{n}", on, size, currency, arrived, name, iban, about);
    }

    /// <summary>In cents. Banks write a point, and no sign or one. Null: not an amount, or one that hundredths can't hold, like 1.235 dinars.</summary>
    private static long? Minor(string text) =>
        decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) && Math.Abs(amount) < 1_000_000_000_000m && amount * 100 == Math.Truncate(amount * 100)
            ? (long)(amount * 100) : null;

    /// <summary>The way out: no redirects, no cookies.</summary>
    public static HttpClient Way() => new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(15), PooledConnectionLifetime = TimeSpan.FromMinutes(10) })
        { Timeout = TimeSpan.FromSeconds(90), MaxResponseContentBufferSize = 20 << 20 };

    private static string? Cut(string? text, int most) => string.IsNullOrWhiteSpace(text) ? null : text.Trim() is var x && x.Length > most ? x[..most] : x;

    /// <summary>Signed for five minutes, by the person's own key, and never given to anybody else.</summary>
    internal static string Token(Contents c, DateTimeOffset now)
    {
        static string Part(object o) => Base64Url(JsonSerializer.SerializeToUtf8Bytes(o));
        var text = $"{Part(new { typ = "JWT", alg = "RS256", kid = c.ApplicationId })}.{Part(new { iss = "enablebanking.com", aud = Host, iat = now.ToUnixTimeSeconds(), exp = now.AddMinutes(5).ToUnixTimeSeconds() })}";
        using var rsa = RSA.Create();
        rsa.ImportPkcs8PrivateKey(c.PrivateKey, out _);
        return $"{text}.{Base64Url(rsa.SignData(Encoding.ASCII.GetBytes(text), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))}";
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private async Task<T> SendAsync<T>(Contents c, HttpMethod method, string path, object? body = null)
    {
        if (c.ApplicationId is null) throw new BankException(BankException.Application);
        using var request = new HttpRequestMessage(method, $"https://{Host}{path}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token(c, clock.GetUtcNow()));
        if (body is not null) request.Content = JsonContent.Create(body);
        try
        {
            using var response = await http.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            if (response.IsSuccessStatusCode) return JsonSerializer.Deserialize<T>(text, Snake) ?? throw new JsonException();
            throw new BankException(Reason(response.StatusCode, text));
        }
        catch (JsonException) { log("An answer of Enable Banking could not be read"); throw new BankException(BankException.Bank); }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException)
        {
            log($"Enable Banking cannot be reached: {e.GetType().Name}");
            throw new BankException(BankException.Unreachable);
        }
    }

    private string Reason(HttpStatusCode status, string text)
    {
        var code = "";
        try
        {
            using var json = JsonDocument.Parse(text);
            if (json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String && Code.IsMatch(e.GetString()!)) code = e.GetString()!;
        }
        catch (JsonException) { /* not theirs */ }
        log($"Enable Banking said {(int)status} {code}");
        return code switch
        {
            "EXPIRED_SESSION" or "CLOSED_SESSION" or "REVOKED_SESSION" or "SESSION_DOES_NOT_EXIST" or "WRONG_SESSION_STATUS" or "ASPSP_PSU_ACTION_REQUIRED" => BankException.Expired,
            "ASPSP_RATE_LIMIT_EXCEEDED" => BankException.Busy,
            "WRONG_TRANSACTIONS_PERIOD" => BankException.Period,
            "ASPSP_ERROR" or "ASPSP_TIMEOUT" => BankException.Bank,
            _ when status == HttpStatusCode.TooManyRequests => BankException.Busy,
            _ when code == "" && status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => BankException.Application,
            "UNAUTHORIZED_ACCESS" => BankException.Application,
            _ when (int)status >= 500 || status == HttpStatusCode.RequestTimeout => BankException.Bank,
            _ => BankException.Refused,
        };
    }
}
