namespace Ctrack.ReceiptAgent;

/// <summary>Owns the local model; restarts it when settings that need a restart (threads, context size) change.</summary>
public interface IModelHost : IAsyncDisposable
{
    IReceiptModel Model { get; }
    string ModelName { get; }
    bool IsRunning { get; }
    Task ApplyAsync(int? threads, int? contextSize, CancellationToken ct);
    /// <summary>Restarts the local model if it has stopped (crashed, killed).</summary>
    Task EnsureRunningAsync(CancellationToken ct);
}

public sealed class LlamaModelHost(AgentConfig config, TextWriter log) : IModelHost
{
    private LlamaServer? _server;
    internal ModelProcess Process { get; init; } = new();
    public bool IsRunning => _server is { HasExited: false };
    private IReceiptModel? _model;
    private (int Threads, int Context) _running;
    private (int Threads, int Context)? _wanted;

    public IReceiptModel Model => _model ?? throw new InvalidOperationException("The model is not started");
    public string ModelName => Path.GetFileNameWithoutExtension(config.Llama.ExternalUrl is { Length: > 0 } url ? url : config.Llama.Model);

    public async Task ApplyAsync(int? threads, int? contextSize, CancellationToken ct)
    {
        var wanted = (threads ?? config.Llama.Threads, contextSize ?? config.Llama.ContextSize);
        _wanted = wanted;
        if (_server is { HasExited: false })
        {
            if (wanted == _running) return;
            log.WriteLine("Model settings changed; restarting the local model.");
        }
        await StartAsync(wanted, ct);
    }

    /// <summary>With the settings last asked for, also when the model failed to start with them before.</summary>
    public async Task EnsureRunningAsync(CancellationToken ct)
    {
        if (_wanted is not { } wanted || _server is { HasExited: false }) return;
        log.WriteLine("The local model isn't running; starting it again.");
        await StartAsync(wanted, ct);
    }

    private async Task StartAsync((int Threads, int Context) settings, CancellationToken ct)
    {
        await DisposeAsync();
        config.Llama.Threads = settings.Threads;
        config.Llama.ContextSize = settings.Context;
        _server = await LlamaServer.StartAsync(config, log, Process, ct); // stays null when this fails: the next try starts afresh
        _model = new LlamaReceiptModel(LlamaReceiptModel.Client(_server.BaseAddress));
        _running = settings;
    }

    public async ValueTask DisposeAsync()
    {
        var server = _server;
        _server = null; // a disposed one is never asked anything
        if (server is not null) await server.DisposeAsync();
    }
}
