using System.Net;
using System.Text.Json;

namespace Ctrack.ReceiptAgent.Desktop;

/// <summary>Links this computer to a ctrack account with a one-time code.</summary>
public sealed class PairingViewModel : Observable
{
    private const string NotCtrack = "No cTrack server answers at this address. Check it.";
    private readonly string _configPath;
    private readonly Func<string, CtrackClient> _client;
    private string _serverUrl = "", _code = "", _computerName = Environment.MachineName;
    private string? _error, _notice, _agentsPage;
    private bool _busy;

    /// <param name="client">A client for a server address (tests).</param>
    public PairingViewModel(string configPath, Func<string, CtrackClient>? client = null)
    {
        _configPath = configPath;
        _client = client ?? (url => CtrackClient.For(url, null));
        Pair = new Command(() => PairAsync(CancellationToken.None), () => !Busy);
        OpenAgentsPage = new Command(() => { Error = Links.Open(_agentsPage); return Task.CompletedTask; });
        try { _serverUrl = AgentConfig.Load(configPath).ServerUrl; } // paired before: the address is likely the same
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
    }

    /// <summary>Called after a successful pairing.</summary>
    public Func<Task> Paired { get; set; } = () => Task.CompletedTask;

    public Command Pair { get; }
    public Command OpenAgentsPage { get; }
    public string ServerUrl { get => _serverUrl; set => Set(ref _serverUrl, value ?? ""); }
    public string Code { get => _code; set => Set(ref _code, value ?? ""); }
    public string ComputerName { get => _computerName; set => Set(ref _computerName, value ?? ""); }
    public string? Error { get => _error; set => Set(ref _error, value); }
    /// <summary>What to do after unpairing, with a link to the page for it.</summary>
    public string? Notice { get => _notice; private set => Set(ref _notice, value); }
    public bool Busy { get => _busy; private set { if (Set(ref _busy, value)) Pair.Refresh(); } }

    public static string? Validate(string url) => ServerAddress.Problem(url);

    public void AfterUnpairing(string serverUrl)
    {
        ServerUrl = serverUrl;
        Error = null;
        _agentsPage = serverUrl + "/agents";
        Notice = "This computer is unpaired. Also revoke it in cTrack, so its old token stops working.";
    }

    public async Task<bool> PairAsync(CancellationToken ct)
    {
        if (Busy) return false;
        Error = Validate(ServerUrl) ?? (Code.Trim().Length == 0 ? "Enter the pairing code from cTrack." : null);
        if (Error is not null) return false;
        ServerUrl = ServerAddress.Clean(ServerUrl);
        Busy = true;
        try
        {
            if (LoadToChange() is not { } config)
            {
                Error = "agent.json in the agent's folder can't be read or changed, so the pairing couldn't be kept.";
                return false;
            }
            var name = ComputerName.Trim();
            using var client = _client(ServerUrl);
            var (_, token) = await client.PairAsync(Code.Trim(), name.Length > 0 ? name : Environment.MachineName, ct);
            config.ServerUrl = ServerUrl;
            config.Token = token;
            config.Save();
            // "Refused" was about the old token.
            if (AgentStatusFile.Read(config.BaseDirectory) is { LastError: AgentRunner.TokenRefused } old)
                AgentStatusFile.Write(config.BaseDirectory, old with { LastError = null });
            Code = "";
            Notice = null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
        catch (Exception ex) { Error = Explain(ex); return false; }
        finally { Busy = false; }
        await Paired();
        return true;
    }

    /// <summary>Before the request: a code works once, and would be lost if the token couldn't be saved.</summary>
    private AgentConfig? LoadToChange()
    {
        try
        {
            var config = AgentConfig.Load(_configPath);
            if (File.Exists(_configPath)) new FileStream(_configPath, FileMode.Open, FileAccess.ReadWrite).Dispose();
            return config;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private static string Explain(Exception ex) => ex switch
    {
        InvalidOperationException => ex.Message, // the code: see CtrackClient.PairAsync
        HttpRequestException { StatusCode: null } or TaskCanceledException => "The server could not be reached. Check the address and your connection.",
        HttpRequestException { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed } => NotCtrack,
        HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } => "Too many attempts. Wait a minute and try again.",
        HttpRequestException { StatusCode: { } code } => $"The server answered with an error ({(int)code}). Try again later.",
        JsonException or KeyNotFoundException => NotCtrack, // some web page
        IOException or UnauthorizedAccessException => "The pairing could not be saved in agent.json. Get a new code and try again.",
        _ => $"Pairing failed ({ex.GetType().Name}).",
    };
}
