using Ctrack.Versions;

namespace Ctrack.ReceiptAgent.Desktop;

/// <summary>
/// Runs the agent inside this program, for "while I'm signed in". Everything happens on background threads and never
/// waits for the window's thread, so the window may wait for <see cref="StopAsync"/> when the program ends.
/// </summary>
/// <param name="model">The local model (tests).</param>
/// <param name="client">The connection to the server (tests).</param>
public sealed class AgentHost(string configPath, Func<AgentConfig, TextWriter, IModelHost>? model = null,
    Func<AgentConfig, CtrackClient>? client = null)
{
    private readonly SemaphoreSlim _gate = new(1);
    private CancellationTokenSource _stop = new();
    private volatile Task _running = Task.CompletedTask;
    private volatile string? _error;

    public bool IsRunning => !_running.IsCompleted;
    /// <summary>Why the last run ended, unless it was told to stop.</summary>
    public string? Error => _error;

    /// <summary>Null once the agent is running, or why it was not started. Loading the model goes on afterwards.</summary>
    public async Task<string?> StartAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (IsRunning) return null;
            // Its own copy: running the agent changes it (the server's settings), and that must not be saved.
            var config = AgentConfig.Load(configPath);
            if (config.Token.Length == 0 || config.ServerUrl.Length == 0) return "Pair this computer first.";
            if (InstanceLock.TryAcquire(config.BaseDirectory) is not { } instance) return AlreadyRunning(config.BaseDirectory);
            _error = null;
            _stop.Dispose();
            _stop = new CancellationTokenSource();
            var stop = _stop.Token;
            _running = Task.Run(() => RunAsync(config, instance, stop), CancellationToken.None);
            return null;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Returns when the agent, and its local model, have ended.</summary>
    public async Task StopAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _stop.Cancel();
            await _running.ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    /// <summary>For another pairing: what ended the last run was about the old one.</summary>
    public void ForgetError() => _error = null;

    private static string AlreadyRunning(string agentDir) =>
        AgentStatusFile.Read(agentDir) is { } status && AgentStatusFile.IsLive(status, DateTime.UtcNow, Processes.IsAlive) ? status.RunMode switch
        {
            "cli" => "ctrack-agent is already running in a terminal.",
            "app" => "Another window of this program is already running this agent.",
            _ => ServiceRuns,
        } : ServiceRuns;

    private const string ServiceRuns = "The background service is already running this agent.";

    private async Task RunAsync(AgentConfig config, InstanceLock instance, CancellationToken ct)
    {
        // Released last, when the model has ended and the log is closed.
        using var held = instance;
        using var log = new AgentLog(TextWriter.Null, config.Resolve(config.LogDirectory));
        try
        {
            log.WriteLine($"Talerino Agent - OCR, {Build.Name(Build.Text)}, for {config.ServerUrl} (started in the desktop app)");
            using var server = client?.Invoke(config) ?? CtrackClient.For(config.ServerUrl, config.Token);
            await using var host = model?.Invoke(config, log) ?? new LlamaModelHost(config, log);
            await new AgentRunner(server, host, config, log, "app").StartAndRunAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (AgentUnauthorizedException)
        {
            _error = RefusedHelp;
            log.WriteLine($"{AgentRunner.TokenRefused}; the agent stopped.");
        }
        catch (Exception ex)
        {
            // Messages of the agent itself (files missing, the model not starting); of anything else only the kind.
            var known = ex is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException;
            log.WriteLine(known ? ex.Message : $"error ({ex.GetType().Name})");
            _error = known ? ex.Message.Split('\n')[0].TrimEnd('\r', ':') : $"The agent stopped because of an error ({ex.GetType().Name}).";
        }
    }

    public const string RefusedHelp = AgentRunner.TokenRefused + ": it was revoked, or belongs to another pairing. Unpair, then pair again with a new code.";
}
