namespace Ctrack.ReceiptAgent;

/// <summary>Owns the local model; restarts it when settings that need a restart (threads, context size) change.</summary>
public interface IModelHost : IAsyncDisposable
{
    IReceiptModel Model { get; }
    string ModelName { get; }
    /// <summary>The model can be asked. False once its process has ended; a server that somebody else runs is never missed.</summary>
    bool IsRunning { get; }
    Task ApplyAsync(int? threads, int? contextSize, CancellationToken ct);
    /// <summary>Restarts the local model if it has stopped (crashed, killed).</summary>
    Task EnsureRunningAsync(CancellationToken ct);
}

public sealed class LlamaModelHost(AgentConfig config, TextWriter log) : IModelHost
{
    /// <summary>Kept until its process has really ended, so that a model that can't be ended is not forgotten.</summary>
    private LlamaServer? _server;
    private IReceiptModel? _model;
    private (int Threads, int Context) _running;
    private (int Threads, int Context)? _wanted;

    internal ModelProcess Process { get; init; } = new();

    public bool IsRunning => _server is { IsRunning: true };
    public IReceiptModel Model => _model ?? throw new InvalidOperationException("The model is not started");
    public string ModelName => Path.GetFileNameWithoutExtension(config.Llama.ExternalUrl is { Length: > 0 } url ? url : config.Llama.Model);

    public async Task ApplyAsync(int? threads, int? contextSize, CancellationToken ct)
    {
        var wanted = (threads ?? config.Llama.Threads, contextSize ?? config.Llama.ContextSize);
        _wanted = wanted;
        if (IsRunning)
        {
            if (wanted == _running) return;
            log.WriteLine("Model settings changed; restarting the local model.");
        }
        await StartAsync(wanted, ct);
    }

    /// <summary>With the settings last asked for, also when the model failed to start with them before.</summary>
    public async Task EnsureRunningAsync(CancellationToken ct)
    {
        if (_wanted is not { } wanted || IsRunning) return;
        log.WriteLine("The local model is not running; starting it again.");
        await StartAsync(wanted, ct);
    }

    private async Task StartAsync((int Threads, int Context) settings, CancellationToken ct)
    {
        await DisposeAsync(); // when the old one can't be ended this throws: no second model beside it
        config.Llama.Threads = settings.Threads;
        config.Llama.ContextSize = settings.Context;
        _server = LlamaServer.Launch(config, log, Process);
        try { await _server.WaitUntilReadyAsync(log, ct); }
        catch
        {
            // Also when the agent is stopped while the model loads: don't leave llama-server running.
            try { await DisposeAsync(); }
            catch (Exception ex) { log.WriteLine($"The local model's process could not be ended ({ex.GetType().Name}); that is tried again before the next start."); }
            throw;
        }
        _model = new LlamaReceiptModel(LlamaReceiptModel.Client(_server.BaseAddress), contextSize: settings.Context);
        _running = settings;
    }

    public async ValueTask DisposeAsync()
    {
        if (_server is not null) await _server.DisposeAsync();
        _server = null;
    }
}
