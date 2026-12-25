using System.Net.Http.Json;
using System.Text.Json;

namespace Ctrack.Core;

/// <summary>The plugin or the bank said no. One of a few fixed words, never a text of the bank's.</summary>
public sealed class BankPluginException(string reason) : Exception(reason)
{
    /// <summary>application, inactive, return-address, state, no-accounts, expired, busy, bank, refused, unreachable (the bank's side), gone (no box, or it doesn't open), missing (no plugin), away (the person's computer is off).</summary>
    public string Reason => Message;
}

/// <param name="Computer">The person whose own computer has the box (BankRelay); null: the plugin on the server.</param>
public sealed record BankBox(Guid Id, byte[] Part, Guid? Computer = null);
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
public sealed class BankPlugin(HttpClient? http, BankRelay? relay = null)
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private sealed record Refusal(string? Error);
    private sealed record Box([property: System.Text.Json.Serialization.JsonPropertyName("box")] Guid Id);
    private sealed record Address(string Url);
    private sealed record Linked(List<BankAccount> Accounts);

    public static BankPlugin At(string? address, BankRelay? relay) => new(string.IsNullOrWhiteSpace(address) ? null : new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
        { BaseAddress = new Uri(address), Timeout = TimeSpan.FromMinutes(10), MaxResponseContentBufferSize = 64 << 20 }, relay);

    public async Task<bool> IsThereAsync(CancellationToken ct = default)
    {
        if (http is null) return false;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(3));
        try { using var r = await http.GetAsync("/health", limit.Token); return r.IsSuccessStatusCode; }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested) { return false; }
    }

    public async Task<Guid> CreateAsync(byte[] part, CancellationToken ct) => (Read<Box>(await PostAsync("/v1/boxes", JsonSerializer.SerializeToElement(new { part }, Web), ct)))!.Id;
    public async Task<BankStatus> StatusAsync(BankBox b, CancellationToken ct) => (await AskAsync<BankStatus>(b, "status", new {  }, ct))!;
    public Task ApplicationAsync(BankBox b, string applicationId, string returnTo, CancellationToken ct) => AskAsync<JsonElement?>(b, "application", new { applicationId, returnTo }, ct);
    public async Task<List<BankChoice>> BanksAsync(BankBox b, string country, CancellationToken ct) => (await AskAsync<List<BankChoice>>(b, "banks", new { country }, ct))!;
    public async Task<string> StartAsync(BankBox b, string bank, string country, string returnTo, string language, CancellationToken ct) =>
        (await AskAsync<Address>(b, "start", new { bank, country, returnTo, language }, ct))!.Url;
    public async Task<List<BankAccount>> FinishAsync(BankBox b, string code, string state, CancellationToken ct) => (await AskAsync<Linked>(b, "finish", new { code, state }, ct))!.Accounts;
    public async Task<BankReading> ReadAsync(BankBox b, string account, DateOnly from, CancellationToken ct) => (await AskAsync<BankReading>(b, "read", new { account, from }, ct))!;
    public Task ForgetAsync(BankBox b, string account, CancellationToken ct) => AskAsync<JsonElement?>(b, "forget", new { account }, ct);
    public Task DeleteAsync(BankBox b, CancellationToken ct) => AskAsync<JsonElement?>(b, "delete", new {  }, ct);

    private async Task<T?> AskAsync<T>(BankBox b, string what, object body, CancellationToken ct)
    {
        var json = JsonSerializer.SerializeToNode(body, Web)!.AsObject();
        if (b.Computer is { } person) return Read<T>(await (relay ?? throw new BankPluginException("missing")).AskAsync(person, what, json.ToJsonString(), ct));
        json["part"] = Convert.ToBase64String(b.Part);
        return Read<T>(await PostAsync($"/v1/boxes/{b.Id}/{what}", json, ct));
    }

    private async Task<(int Status, string Text)> PostAsync(string path, object body, CancellationToken ct)
    {
        if (http is null) throw new BankPluginException("missing");
        try
        {
            using var response = await http.PostAsJsonAsync(path, body, Web, ct);
            return ((int)response.StatusCode, await response.Content.ReadAsStringAsync(ct));
        }
        catch (Exception e) when (e is HttpRequestException or IOException || (e is OperationCanceledException && !ct.IsCancellationRequested)) { throw new BankPluginException("missing"); }
    }

    private static T? Read<T>((int Status, string Text) answer)
    {
        try
        {
            if (answer.Status is >= 200 and < 300) return answer.Text.Length == 0 ? default : JsonSerializer.Deserialize<T>(answer.Text, Web);
            throw new BankPluginException(JsonSerializer.Deserialize<Refusal>(answer.Text, Web)?.Error is { Length: > 0 and < 40 } reason ? reason : "failed");
        }
        catch (JsonException) { throw new BankPluginException("failed"); }
    }
}
