using System.Text.Json;

namespace Ctrack.ReceiptAgent.Desktop;

/// <summary>Shown instead of the app when it can't do anything.</summary>
public sealed record ProblemViewModel(string Text);

/// <summary>What the window shows: pairing until agent.json holds a pairing, then the status.</summary>
public sealed class ShellViewModel : Observable
{
    private readonly string _configPath;
    private object _page;

    public ShellViewModel(string configPath, PairingViewModel pairing, MainViewModel main)
    {
        (_configPath, Pairing, Main, _page) = (configPath, pairing, main, pairing);
        pairing.Paired = RefreshAsync;
        main.Unpaired = serverUrl => { pairing.AfterUnpairing(serverUrl); return RefreshAsync(); };
        _page = PageFor(Load());
    }

    public PairingViewModel Pairing { get; }
    public MainViewModel Main { get; }
    public object Page { get => _page; private set => Set(ref _page, value); }

    /// <summary>agent.json is read each time: the command line can pair this computer too.</summary>
    public async Task RefreshAsync()
    {
        var config = Load();
        Page = PageFor(config);
        if (config is not null) await Main.RefreshAsync(config);
    }

    private object PageFor(AgentConfig? config) => config switch
    {
        // No details: they could quote the file, which holds the token.
        null => new ProblemViewModel("The settings file agent.json next to this program cannot be read. Correct it, or delete it and pair this computer again. This window continues automatically."),
        { ServerUrl.Length: > 0, Token.Length: > 0 } => Main,
        _ => Pairing,
    };

    private AgentConfig? Load()
    {
        try { return AgentConfig.Load(_configPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }
}
