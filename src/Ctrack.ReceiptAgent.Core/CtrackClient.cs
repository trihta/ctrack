using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Ctrack.Versions;

namespace Ctrack.ReceiptAgent;

public sealed record AgentJob(Guid ScanId, string ContentType, string Image);
public sealed record ResultLine(string Text, decimal Qty, long TotalMinor);
public sealed record ReceiptResult(string? Store, DateOnly? PurchasedOn, long? TotalMinor, string? Currency, IReadOnlyList<ResultLine> Lines);

public sealed class AgentUnauthorizedException() : Exception("The server rejected this agent's token. Pair it again (ctrack-agent pair ...).");

/// <summary>Talks to the ctrack server's /agent API. Only outgoing HTTPS; nothing listens on this computer.</summary>
public sealed class CtrackClient : IDisposable
{
    /// <summary>The number of this build, like "105", or "dev" (docs/versions.md).</summary>
    public static string Version => Build.Text;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _http;

    public CtrackClient(HttpClient http, string? token)
    {
        _http = http;
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"ctrack-agent/{Version}");
        _http.DefaultRequestHeaders.Add("X-Agent-Version", Version);
        if (!string.IsNullOrEmpty(token)) _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    public static CtrackClient For(string serverUrl, string? token) =>
        new(new HttpClient { BaseAddress = new Uri(serverUrl.TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(60) }, token);

    public void Dispose() => _http.Dispose();

    /// <summary>The oldest server this agent can talk to (compatibility.json; tests set another).</summary>
    public int NeedsServer { get; init; } = Compatibility.Current.Agents[Compatibility.OcrAgent].NeedsServer;

    private Task CheckBuildAsync(HttpResponseMessage response, CancellationToken ct, bool paired = true) =>
        WrongBuildException.ThrowIfAsync(response, Compatibility.OcrAgent, paired, NeedsServer, ct);

    public async Task<(Guid AgentId, string Token)> PairAsync(string code, string? name, CancellationToken ct = default)
    {
        using var response = await _http.PostAsJsonAsync("agent/pair", new { code, name }, Json, ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized) throw new InvalidOperationException("The pairing code is invalid or has expired.");
        await CheckBuildAsync(response, ct, paired: false);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Json, ct);
        return (body.GetProperty("agentId").GetGuid(), body.GetProperty("token").GetString()!);
    }

    /// <summary>Reports status; returns the settings version and the settings managed in the app.</summary>
    /// <exception cref="WrongBuildException">This agent and the server don't fit together.</exception>
    public async Task<(int Version, JsonElement Settings)> HeartbeatAsync(object status, CancellationToken ct = default)
    {
        using var response = await _http.PostAsJsonAsync("agent/heartbeat", status, Json, ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized) throw new AgentUnauthorizedException();
        await CheckBuildAsync(response, ct);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Json, ct);
        return (body.GetProperty("settingsVersion").GetInt32(), body.GetProperty("settings").Clone());
    }

    /// <summary>The next scan to read, or null when there is nothing to do.</summary>
    public async Task<AgentJob?> NextAsync(CancellationToken ct = default)
    {
        using var response = await _http.GetAsync("agent/jobs/next", ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized) throw new AgentUnauthorizedException();
        await CheckBuildAsync(response, ct);
        if (response.StatusCode == HttpStatusCode.NoContent) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<AgentJob>(Json, ct);
    }

    /// <summary>Throws an <see cref="HttpRequestException"/> with the status when the server doesn't take it, also for 409.</summary>
    public async Task SubmitResultAsync(Guid scanId, ReceiptResult result, CancellationToken ct = default)
    {
        using var response = await _http.PostAsJsonAsync($"agent/jobs/{scanId}/result", new
        {
            store = result.Store,
            purchasedOn = result.PurchasedOn,
            totalMinor = result.TotalMinor,
            currency = result.Currency,
            lines = result.Lines.Select(l => new { text = l.Text, qty = l.Qty, totalMinor = l.TotalMinor }),
        }, Json, ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized) throw new AgentUnauthorizedException();
        response.EnsureSuccessStatusCode();
    }

    public async Task SubmitErrorAsync(Guid scanId, string message, CancellationToken ct = default)
    {
        using var response = await _http.PostAsJsonAsync($"agent/jobs/{scanId}/error", new { message }, Json, ct);
        await EnsureAsync(response);
    }

    private static async Task EnsureAsync(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.Unauthorized) throw new AgentUnauthorizedException();
        if (response.StatusCode == HttpStatusCode.Conflict) return; // lease expired and someone else has it: nothing to do
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Server answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }
}
