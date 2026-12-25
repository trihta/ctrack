using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Ctrack.Banking;
using Ctrack.Versions;

namespace Ctrack.BankAgent;

/// <summary>The person disconnected this computer in cTrack: the key is of no use any more.</summary>
public sealed class DisconnectedException() : Exception("This computer was disconnected in cTrack.");

public sealed record Question(Guid Id, string What, Ask Body);

/// <summary>Talks to /agent/bank on the cTrack server. Only outgoing HTTPS; nothing listens on this computer.</summary>
public sealed class BankClient : IDisposable
{
    private readonly HttpClient _http;

    public BankClient(HttpClient http, string? token)
    {
        _http = http;
        _http.DefaultRequestHeaders.UserAgent.ParseAdd($"ctrack-bank/{Build.Text}");
        _http.DefaultRequestHeaders.Add("X-Agent-Version", Build.Text);
        if (token is not null) _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    // No redirects: the token goes to the paired address only.
    public static BankClient For(string server, string? token) => new(new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri(server.TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(100) }, token);

    public void Dispose() => _http.Dispose();

    public async Task<string> PairAsync(string code, string name, CancellationToken ct)
    {
        using var response = await _http.PostAsJsonAsync("agent/bank/pair", new { code, name }, Desk.Web, ct);
        await WrongBuildException.ThrowIfAsync(response, Compatibility.BankAgent, paired: false, ct: ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized) throw new InvalidOperationException("The pairing code is invalid or has expired.");
        if (response.StatusCode == HttpStatusCode.NotFound) throw new InvalidOperationException("This server doesn't know ctrack-bank yet. It has to be updated first.");
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Desk.Web, ct)).GetProperty("token").GetString()!;
    }

    /// <summary>Waits at the server for up to half a minute. Null: nothing to do.</summary>
    public async Task<Question?> NextAsync(CancellationToken ct)
    {
        using var response = await _http.PostAsJsonAsync("agent/bank/next", new { }, Desk.Web, ct);
        await WrongBuildException.ThrowIfAsync(response, Compatibility.BankAgent, ct: ct);
        // Only the server's own word for it: a proxy in between that wants a sign-in must not cost somebody the key.
        if (response.StatusCode == HttpStatusCode.Unauthorized && await SaysAsync(response, "disconnected", ct)) throw new DisconnectedException();
        response.EnsureSuccessStatusCode();
        return response.StatusCode == HttpStatusCode.NoContent ? null : await response.Content.ReadFromJsonAsync<Question>(Desk.Web, ct);
    }

    public async Task AnswerAsync(Guid id, Reply reply, CancellationToken ct)
    {
        using var response = await _http.PostAsJsonAsync("agent/bank/answer", new { id, status = reply.Status, answer = reply.Body is null ? null : JsonSerializer.Serialize(reply.Body, Desk.Web) }, Desk.Web, ct);
        response.EnsureSuccessStatusCode();
    }

    private static async Task<bool> SaysAsync(HttpResponseMessage response, string word, CancellationToken ct)
    {
        try { return (await response.Content.ReadFromJsonAsync<JsonElement>(Desk.Web, ct)).GetProperty("error").GetString() == word; }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or NotSupportedException) { return false; }
    }
}

/// <summary>Fetches cTrack's questions and answers them with the key that is here. Never logs what a bank said.</summary>
public sealed class Runner(BankClient client, Home home, Pairing pairing, Desk desk, TextWriter log)
{
    /// <summary>What may be asked. Not "delete": a key goes only when the person disconnects this computer.</summary>
    private static readonly HashSet<string> Known = ["status", "application", "banks", "start", "finish", "read", "forget"];
    public TimeSpan Pause { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>The page people come back to must be the paired server's: nobody else gets the code of an approval.</summary>
    public static bool ReturnsTo(string server, string address) => address == $"{server.TrimEnd('/')}/settings/bank";

    public async Task RunAsync(CancellationToken ct)
    {
        string? said = null;
        var failures = 0;
        while (true)
        {
            try
            {
                var question = await client.NextAsync(ct);
                if (said is not null) log.WriteLine("cTrack can be reached again.");
                (said, failures) = (null, 0);
                if (question is not null) await AnswerAsync(question, ct);
                continue;
            }
            catch (DisconnectedException)
            {
                log.WriteLine("This computer was disconnected in cTrack. Ending the approvals at the bank and deleting the key.");
                await desk.AnswerAsync(pairing.Box, pairing.Part, "delete", new Ask());
                home.Forget();
                throw;
            }
            catch (Exception e) when (e is HttpRequestException or IOException or JsonException or WrongBuildException || e is OperationCanceledException && !ct.IsCancellationRequested)
            {
                var now = e is WrongBuildException ? e.Message : $"cTrack can't be reached now ({((e as HttpRequestException)?.StatusCode is { } s ? ((int)s).ToString() : e.GetType().Name)}). Trying again.";
                if (now != said) log.WriteLine(now);
                said = now;
            }
            await Task.Delay(Pause * Math.Min(60, Math.Pow(2, Math.Min(failures++, 6))), ct);
        }
    }

    private async Task AnswerAsync(Question q, CancellationToken ct)
    {
        var reply = Known.Contains(q.What) ? await desk.AnswerAsync(pairing.Box, pairing.Part, q.What, q.Body) : new Reply(400, new { error = "wrong" });
        log.WriteLine(q.What switch
        {
            "read" => reply.Status == 200 ? "An account was read." : $"An account could not be read ({Reason(reply)}).",
            "finish" => reply.Status == 200 ? "The bank gave access." : $"The bank gave no access ({Reason(reply)}).",
            _ => $"Asked: {(Known.Contains(q.What) ? q.What : "something unknown")}, {reply.Status}.",
        });
        await client.AnswerAsync(q.Id, reply, ct);
    }

    private static string Reason(Reply r) => JsonSerializer.SerializeToElement(r.Body).TryGetProperty("error", out var e) ? e.GetString() ?? "" : "";

    /// <summary>Makes the key and pairs. The code is used only once everything else has worked.</summary>
    public static async Task<Pairing> PairAsync(BankClient client, Home home, string server, string code, string name, CancellationToken ct)
    {
        home.Open();
        var pairing = new Pairing(server, "", RandomNumberGenerator.GetBytes(Vault.KeySize), RandomNumberGenerator.GetBytes(Vault.KeySize), Guid.Empty);
        var vault = home.Vault(pairing);
        var box = await new Desk(vault, null!, TimeProvider.System, _ => { }).CreateAsync(pairing.Part);
        home.Save(pairing with { Box = box }); // before the code is used: it works once, and would be lost if this couldn't be kept
        try { pairing = pairing with { Box = box, Token = await client.PairAsync(code, name, ct) }; }
        catch { home.Forget(); throw; }
        home.Save(pairing);
        return pairing;
    }
}
