using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Ctrack.Banking;
using Ctrack.Plugins;
using Ctrack.Versions;

namespace Ctrack.BankAgent;

/// <summary>The server doesn't know this computer (any more). It stops asking, and keeps the key: a server that was restored from an old backup, or taken
/// over, must not be able to delete it. Only `ctrack-bank forget` does.</summary>
public sealed class DisconnectedException() : Exception("This computer is no longer connected to Talerino.");

public sealed record Question(Guid Id, Ask Ask);

/// <summary>Talks to /agent/plugin on the Talerino server. Only outgoing HTTPS; nothing listens on this computer.</summary>
public sealed class BankClient : IDisposable
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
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
        using var response = await _http.PostAsJsonAsync("agent/plugin/pair", new { code, name, plugin = "bank" }, Web, ct);
        await WrongBuildException.ThrowIfAsync(response, Compatibility.BankAgent, paired: false, ct: ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized) throw new InvalidOperationException("The pairing code is invalid or has expired.");
        if (response.StatusCode == HttpStatusCode.NotFound) throw new InvalidOperationException("This server does not know ctrack-bank yet. It has to be updated first.");
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Web, ct)).GetProperty("token").GetString()!;
    }

    /// <summary>Waits at the server for up to half a minute. Null: nothing to do.</summary>
    public async Task<Question?> NextAsync(CancellationToken ct)
    {
        using var response = await _http.PostAsJsonAsync("agent/plugin/next", new { }, Web, ct);
        await WrongBuildException.ThrowIfAsync(response, Compatibility.BankAgent, ct: ct);
        // Only the server's own word for it: a proxy in between that wants a sign-in must not cost somebody the key.
        if (response.StatusCode == HttpStatusCode.Unauthorized && await SaysAsync(response, "disconnected", ct)) throw new DisconnectedException();
        response.EnsureSuccessStatusCode();
        return response.StatusCode == HttpStatusCode.NoContent ? null : await response.Content.ReadFromJsonAsync<Question>(Wire.Newer, ct);
    }

    public async Task AnswerAsync(Guid id, Answer answer, CancellationToken ct)
    {
        using var response = await _http.PostAsJsonAsync("agent/plugin/answer", new { id, answer = JsonSerializer.Serialize(answer, Wire.Json) }, Web, ct);
        response.EnsureSuccessStatusCode();
    }

    private static async Task<bool> SaysAsync(HttpResponseMessage response, string word, CancellationToken ct)
    {
        try { return (await response.Content.ReadFromJsonAsync<JsonElement>(Web, ct)).GetProperty("error").GetString() == word; }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException or NotSupportedException) { return false; }
    }
}

/// <summary>Fetches Talerino's questions and answers them with the key that is here. Never logs what a bank said.</summary>
public sealed class Runner(BankClient client, BankPlugin plugin, TextWriter log)
{
    public TimeSpan Pause { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>The page people come back to must be the paired server's: nobody else gets the code of an approval.</summary>
    public static bool ReturnsTo(string server, string address) => address == $"{server.TrimEnd('/')}/p/bank/main";

    /// <summary>The plugin as it runs here: its box is this computer's, whatever a question says.</summary>
    public static BankPlugin PluginOf(Home home, Pairing p, HttpClient way, Action<string> log) =>
        new(home.Vault(p), new EnableBanking(way, TimeProvider.System, log), TimeProvider.System, _ => new Storage(p.Box, p.Part), address => ReturnsTo(p.Server, address));

    public async Task RunAsync(CancellationToken ct)
    {
        string? said = null;
        var failures = 0;
        while (true)
        {
            try
            {
                var question = await client.NextAsync(ct);
                if (said is not null) log.WriteLine("Talerino can be reached again.");
                (said, failures) = (null, 0);
                if (question is not null) await AnswerAsync(question, ct);
                continue;
            }
            catch (DisconnectedException)
            {
                log.WriteLine("This computer is no longer connected to Talerino. The key was kept. To connect again: ctrack-bank pair, with a new code. To delete the key: ctrack-bank forget.");
                throw;
            }
            catch (Exception e) when (e is HttpRequestException or IOException or JsonException or WrongBuildException || e is OperationCanceledException && !ct.IsCancellationRequested)
            {
                var now = e is WrongBuildException ? e.Message : $"Talerino cannot be reached now ({((e as HttpRequestException)?.StatusCode is { } s ? ((int)s).ToString() : e.GetType().Name)}). Trying again.";
                if (now != said) log.WriteLine(now);
                said = now;
            }
            await Task.Delay(Pause * Math.Min(60, Math.Pow(2, Math.Min(failures++, 6))), ct);
        }
    }

    private async Task AnswerAsync(Question q, CancellationToken ct)
    {
        Answer answer;
        // A key goes only when the person disconnects this computer, not because it is asked to.
        try { answer = q.Ask.End ? new Answer() : await plugin.AnswerAsync(q.Ask, ct); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.WriteLine($"A question failed: {e.GetType().Name}"); // not its text: it could hold what was being read
            answer = q.Ask.Read is not null ? new Answer(Trouble: "failed") : new Answer(Problem: "The program on your computer could not complete the request. See its log for details.");
        }
        if (q.Ask.Read is not null) log.WriteLine(answer.Trouble is null ? "An account was read." : $"An account could not be read ({answer.Trouble}).");
        else if (q.Ask.Do is { } what && Check.Name.IsMatch(what)) log.WriteLine($"Asked: {what}{(answer.Problem is null ? "" : ", refused")}.");
        await client.AnswerAsync(q.Id, answer, ct);
    }

    /// <summary>
    /// Makes the key and pairs. The code is used only once everything else has worked. A key that is here already is kept and connected again: after
    /// the server lost this computer, or when pairing was interrupted, which leaves a key without a token.
    /// </summary>
    public static async Task<Pairing> PairAsync(BankClient client, Home home, string server, string code, string name, CancellationToken ct)
    {
        home.Open();
        var before = home.Load();
        if (before is not null && before.Server != server) throw new InvalidOperationException($"This computer has a key for {before.Server}. To use another server, run `ctrack-bank forget` first.");
        var pairing = before ?? new Pairing(server, "", RandomNumberGenerator.GetBytes(Vault.KeySize), RandomNumberGenerator.GetBytes(Vault.KeySize), Guid.NewGuid());
        if (before is null) home.Save(pairing); // before the code is used: it works once, and would be lost if this couldn't be kept
        try
        {
            using var way = new HttpClient();
            var (plugin, at) = (PluginOf(home, pairing, way, _ => { }), new Storage(pairing.Box, pairing.Part));
            if (!plugin.HasKey(at)) await plugin.MakeAsync(at);
            pairing = pairing with { Token = await client.PairAsync(code, name, ct) };
        }
        // Refused for certain, and nothing was here before: nothing is left behind. After anything else the server may know this computer already.
        catch (Exception e) when (before is null && e is InvalidOperationException or WrongBuildException) { if (before is null) home.Forget(); throw; }
        home.Save(pairing);
        return pairing;
    }
}
