using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Ctrack.Versions;

namespace Ctrack.BackupAgent;

public sealed class TokenRefusedException() : Exception("The server refused this computer's token: it was disconnected in Talerino. Pair it again (ctrack-backup pair …).");

/// <summary>Talks to /agent/backup on the Talerino server. Only outgoing HTTPS; nothing listens on this computer.</summary>
public sealed class BackupClient : IDisposable
{
    /// <summary>The number of this build, like "106", or "dev" (docs/versions.md).</summary>
    public static string Version => Build.Text;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _http;

    public BackupClient(HttpClient http, string? token)
    {
        _http = http;
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"ctrack-backup/{Version}");
        _http.DefaultRequestHeaders.Add("X-Agent-Version", Version);
        if (!string.IsNullOrEmpty(token)) _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    // No redirects: the token goes to the paired address only. No limit on the whole download, see SaveAsync.
    public static BackupClient For(string serverUrl, string? token) => new(new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        { BaseAddress = new Uri(serverUrl.TrimEnd('/') + "/"), Timeout = Timeout.InfiniteTimeSpan }, token);

    public void Dispose() => _http.Dispose();

    /// <summary>The oldest server this program can talk to (compatibility.json; tests set another).</summary>
    public int NeedsServer { get; init; } = Compatibility.Current.Agents[Compatibility.BackupAgent].NeedsServer;

    public async Task<string> PairAsync(string code, string name, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Post, "agent/backup/pair", new { code, name }, ct, refusedIsCode: true);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Json, ct)).GetProperty("token").GetString()!;
    }

    public async Task<BackupSettings> HeartbeatAsync(object status, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Post, "agent/backup/heartbeat", status, ct);
        return (await response.Content.ReadFromJsonAsync<BackupSettings>(Json, ct))!;
    }

    /// <summary>"ready", "waiting" or "failed".</summary>
    public async Task<string> PrepareAsync(CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Post, "agent/backup/prepare", new { }, ct);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Json, ct)).GetProperty("state").GetString()!;
    }

    public async Task ReportAsync(long? bytes, int? copies, string? error, CancellationToken ct) =>
        (await SendAsync(HttpMethod.Post, "agent/backup/runs", new { bytes, copies, error }, ct)).Dispose();

    /// <summary>The headers of the download; its content is still to be read. Making a user's copy can take the server minutes.</summary>
    public Task<HttpResponseMessage> DownloadAsync(CancellationToken ct) => SendAsync(HttpMethod.Get, "agent/backup/download", null, ct, TimeSpan.FromMinutes(30), headersOnly: true);

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct, TimeSpan? limit = null, bool refusedIsCode = false, bool headersOnly = false)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stop.CancelAfter(limit ?? TimeSpan.FromSeconds(60));
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body, options: Json);
        HttpResponseMessage response;
        try { response = await _http.SendAsync(request, headersOnly ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, stop.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new HttpRequestException("The server did not answer in time."); }
        try { await WrongBuildException.ThrowIfAsync(response, Compatibility.BackupAgent, paired: !refusedIsCode, NeedsServer, ct); }
        catch { response.Dispose(); throw; }
        if (response.IsSuccessStatusCode) return response;
        using (response)
        {
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                throw refusedIsCode ? new InvalidOperationException("The pairing code is invalid or has expired.") : new TokenRefusedException();
            throw new HttpRequestException($"The server answered {(int)response.StatusCode}.", null, response.StatusCode);
        }
    }
}
