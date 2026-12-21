namespace Ctrack.ReceiptAgent;

/// <summary>Owns the local model; restarts it when settings that need a restart (threads, context size) change.</summary>
public interface IModelHost : IAsyncDisposable
{
    IReceiptModel Model { get; }
    string ModelName { get; }
    Task ApplyAsync(int? threads, int? contextSize, CancellationToken ct);
}

public sealed class LlamaModelHost(AgentConfig config, TextWriter log) : IModelHost
{
    private LlamaServer? _server;
    private IReceiptModel? _model;
    private (int Threads, int Context) _running;

    public IReceiptModel Model => _model ?? throw new InvalidOperationException("The model is not started");
    public string ModelName => Path.GetFileNameWithoutExtension(config.Llama.ExternalUrl is { Length: > 0 } url ? url : config.Llama.Model);

    public async Task ApplyAsync(int? threads, int? contextSize, CancellationToken ct)
    {
        var wanted = (threads ?? config.Llama.Threads, contextSize ?? config.Llama.ContextSize);
        if (_server is not null && wanted == _running) return;
        if (_server is not null) { log.WriteLine("Model settings changed; restarting the local model."); await _server.DisposeAsync(); }
        config.Llama.Threads = wanted.Item1;
        config.Llama.ContextSize = wanted.Item2;
        _server = await LlamaServer.StartAsync(config, log, ct);
        _model = new LlamaReceiptModel(new HttpClient { BaseAddress = _server.BaseAddress, Timeout = TimeSpan.FromMinutes(10) });
        _running = wanted;
    }

    public async ValueTask DisposeAsync()
    {
        if (_server is not null) await _server.DisposeAsync();
    }
}
