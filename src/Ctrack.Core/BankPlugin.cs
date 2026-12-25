using System.Net.Http.Json;
using System.Text.Json;

namespace Ctrack.Core;

/// <summary>The plugin or the bank said no. One of a few fixed words, never a text of the bank's.</summary>
public sealed class BankPluginException(string reason) : Exception(reason)
{
    /// <summary>application, inactive, return-address, state, no-accounts, expired, busy, bank, refused, unreachable (the bank's side), gone (no box, or it doesn't open), missing (no plugin).</summary>
    public string Reason => Message;
}

public sealed record BankBox(Guid Id, byte[] Part);
public sealed record BankChoice(string Name, string Country, int Days);
public sealed record BankAccount(string Ref, string Bank, string Country, string Name, string Iban, string Currency, DateTimeOffset ValidUntil);
public sealed record BankStatus(string Certificate, string? ApplicationId, List<BankAccount> Accounts);
public sealed record BankLine(string Id, DateOnly On, string Amount, string Currency, bool In, string? Name, string? Iban, string? Text);
public sealed record BankBalance(string Amount, string Currency);
public sealed record BankReading(List<BankLine> Lines, BankBalance? Balance, DateTimeOffset ValidUntil);

/// <summary>
/// Asks the bank plugin (src/Ctrack.BankPlugin), an own container that holds the keys to people's banks. The API uses it to connect, the worker to
/// read. Without it (Bank:Plugin empty, or not running) everything else works. The person's part of the key goes in the body, never in an address.
/// </summary>
public sealed class BankPlugin(HttpClient? http)
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private sealed record Refusal(string? Error);
    private sealed record Box([property: System.Text.Json.Serialization.JsonPropertyName("box")] Guid Id);
    private sealed record Address(string Url);
    private sealed record Linked(List<BankAccount> Accounts);

    public static BankPlugin At(string? address) => new(string.IsNullOrWhiteSpace(address) ? null : new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
        { BaseAddress = new Uri(address), Timeout = TimeSpan.FromMinutes(10), MaxResponseContentBufferSize = 64 << 20 });

    public async Task<bool> IsThereAsync(CancellationToken ct = default)
    {
        if (http is null) return false;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(3));
        try { using var r = await http.GetAsync("/health", limit.Token); return r.IsSuccessStatusCode; }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested) { return false; }
    }

    public async Task<Guid> CreateAsync(byte[] part, CancellationToken ct) => (await SendAsync<Box>("/v1/boxes", new { part }, ct))!.Id;
    public async Task<BankStatus> StatusAsync(BankBox b, CancellationToken ct) => (await SendAsync<BankStatus>(Path(b, "status"), new { b.Part }, ct))!;
    public Task ApplicationAsync(BankBox b, string applicationId, string returnTo, CancellationToken ct) => SendAsync<JsonElement?>(Path(b, "application"), new { b.Part, applicationId, returnTo }, ct);
    public async Task<List<BankChoice>> BanksAsync(BankBox b, string country, CancellationToken ct) => (await SendAsync<List<BankChoice>>(Path(b, "banks"), new { b.Part, country }, ct))!;
    public async Task<string> StartAsync(BankBox b, string bank, string country, string returnTo, string language, CancellationToken ct) =>
        (await SendAsync<Address>(Path(b, "start"), new { b.Part, bank, country, returnTo, language }, ct))!.Url;
    public async Task<List<BankAccount>> FinishAsync(BankBox b, string code, string state, CancellationToken ct) => (await SendAsync<Linked>(Path(b, "finish"), new { b.Part, code, state }, ct))!.Accounts;
    public async Task<BankReading> ReadAsync(BankBox b, string account, DateOnly from, CancellationToken ct) => (await SendAsync<BankReading>(Path(b, "read"), new { b.Part, account, from }, ct))!;
    public Task ForgetAsync(BankBox b, string account, CancellationToken ct) => SendAsync<JsonElement?>(Path(b, "forget"), new { b.Part, account }, ct);
    public Task DeleteAsync(BankBox b, CancellationToken ct) => SendAsync<JsonElement?>(Path(b, "delete"), new { b.Part }, ct);

    private static string Path(BankBox b, string what) => $"/v1/boxes/{b.Id}/{what}";

    private async Task<T?> SendAsync<T>(string path, object body, CancellationToken ct)
    {
        if (http is null) throw new BankPluginException("missing");
        try
        {
            using var response = await http.PostAsJsonAsync(path, body, Web, ct);
            if (response.IsSuccessStatusCode) return response.StatusCode == System.Net.HttpStatusCode.NoContent ? default : await response.Content.ReadFromJsonAsync<T>(Web, ct);
            string? reason = null;
            try { reason = (await response.Content.ReadFromJsonAsync<Refusal>(Web, ct))?.Error; } catch (Exception e) when (e is JsonException or NotSupportedException) { /* said below */ }
            throw new BankPluginException(reason is { Length: > 0 and < 40 } ? reason : "failed");
        }
        catch (Exception e) when (e is HttpRequestException or IOException || (e is OperationCanceledException && !ct.IsCancellationRequested)) { throw new BankPluginException("missing"); }
        catch (JsonException) { throw new BankPluginException("failed"); }
    }
}
