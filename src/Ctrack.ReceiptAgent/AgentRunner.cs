using System.Runtime.InteropServices;
using System.Text.Json;

namespace Ctrack.ReceiptAgent;

/// <summary>Settings managed in the ctrack app; null means "use agent.json".</summary>
public sealed record ServerSettings(int? PollSeconds, int? MaxImageSide, int? Threads, int? ContextSize, bool? Paused);

/// <summary>
/// The agent loop: report status and pull settings (heartbeat), ask the server for a scan, read it
/// locally, send back the result or the error.
/// </summary>
public sealed class AgentRunner(CtrackClient server, IModelHost host, AgentConfig config, TextWriter log)
{
    private readonly DateTime _started = DateTime.UtcNow;
    private DateTime _lastHeartbeat = DateTime.MinValue;
    private int _settingsVersion = -1;
    private ServerSettings _settings = new(null, null, null, null, null);
    private string _state = "starting";
    private int _read, _failed;
    private double? _lastSeconds;
    private string? _lastError;

    public TimeSpan PollInterval => TimeSpan.FromSeconds(Math.Max(2, _settings.PollSeconds ?? config.PollSeconds));
    public int MaxImageSide => _settings.MaxImageSide ?? config.MaxImageSide;
    public bool Paused => _settings.Paused == true;
    public string State => _state;

    public object Status() => new
    {
        state = _state,
        version = CtrackClient.Version,
        os = RuntimeInformation.OSDescription,
        arch = RuntimeInformation.OSArchitecture.ToString(),
        cpuCount = Environment.ProcessorCount,
        memoryTotalMb = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024 * 1024),
        model = host.ModelName,
        threads = _settings.Threads ?? config.Llama.Threads,
        contextSize = _settings.ContextSize ?? config.Llama.ContextSize,
        maxImageSide = MaxImageSide,
        startedAt = _started,
        uptimeSeconds = (long)(DateTime.UtcNow - _started).TotalSeconds,
        read = _read,
        failed = _failed,
        lastSeconds = _lastSeconds,
        lastError = _lastError,
    };

    /// <summary>Reports status and applies new settings from the server (restarting the model if needed).</summary>
    public async Task HeartbeatAsync(CancellationToken ct, bool force = false)
    {
        if (!force && DateTime.UtcNow - _lastHeartbeat < TimeSpan.FromSeconds(60)) return;
        var (version, settings) = await server.HeartbeatAsync(Status(), ct);
        _lastHeartbeat = DateTime.UtcNow;
        if (version == _settingsVersion) return;
        var first = _settingsVersion < 0;
        _settingsVersion = version;
        _settings = settings.Deserialize<ServerSettings>(new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? _settings;
        if (!first) log.WriteLine($"{DateTime.Now:HH:mm:ss} new settings from the server (version {version})");
        await host.ApplyAsync(_settings.Threads, _settings.ContextSize, ct);
        _state = Paused ? "paused" : "idle";
        await HeartbeatAsync(ct, force: true); // report what is now in effect (returns at once: same version)
    }

    /// <summary>Handles one scan if there is one. Returns false when there is nothing to do (or paused).</summary>
    public async Task<bool> ProcessOnceAsync(CancellationToken ct)
    {
        await HeartbeatAsync(ct);
        if (Paused) { _state = "paused"; return false; }
        var job = await server.NextAsync(ct);
        if (job is null) { _state = "idle"; return false; }

        _state = "reading";
        var started = DateTime.UtcNow;
        try
        {
            var jpeg = ImagePrep.ForModel(Convert.FromBase64String(job.Image), job.ContentType, MaxImageSide);
            var result = await host.Model.ReadAsync(jpeg, ct);
            await server.SubmitResultAsync(job.ScanId, result, ct);
            _read++;
            _lastError = null;
            _lastSeconds = Math.Round((DateTime.UtcNow - started).TotalSeconds, 1);
            log.WriteLine($"{DateTime.Now:HH:mm:ss} read scan {job.ScanId}: {result.Store ?? "?"}, {result.Lines.Count} lines, " +
                          $"total {(result.TotalMinor is { } t ? (t / 100m).ToString("0.00") : "?")} ({_lastSeconds:0}s)");
        }
        catch (Exception ex) when (ex is not AgentUnauthorizedException && !ct.IsCancellationRequested)
        {
            _failed++;
            _lastError = Describe(ex);
            log.WriteLine($"{DateTime.Now:HH:mm:ss} scan {job.ScanId} failed: {ex.Message}");
            await server.SubmitErrorAsync(job.ScanId, ex.Message, ct);
        }
        _state = "idle";
        return true;
    }

    /// <summary>
    /// A short, content-free reason for the status shown in the app. The status is visible to everyone the agent is
    /// shared with, and an exception message can quote the model's answer (store, lines), so it is never sent as is.
    /// </summary>
    public static string Describe(Exception ex) => ex switch
    {
        SixLabors.ImageSharp.UnknownImageFormatException or SixLabors.ImageSharp.InvalidImageContentException or FormatException
            => "The photo could not be opened",
        System.Text.Json.JsonException => "The model's answer could not be understood",
        HttpRequestException => "The local model or the server could not be reached",
        TimeoutException or TaskCanceledException => "Reading took too long",
        _ => $"Reading failed ({ex.GetType().Name})",
    };

    public async Task RunAsync(CancellationToken ct)
    {
        var backoff = TimeSpan.Zero;
        log.WriteLine("Waiting for receipts. Press Ctrl+C to stop.");
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (await ProcessOnceAsync(ct)) { backoff = TimeSpan.Zero; continue; }
                backoff = TimeSpan.Zero;
                await Task.Delay(PollInterval, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (HttpRequestException ex)
            {
                // Server unreachable (offline, restarting): try again later, up to every 5 minutes.
                backoff = backoff == TimeSpan.Zero ? TimeSpan.FromSeconds(15) : TimeSpan.FromSeconds(Math.Min(300, backoff.TotalSeconds * 2));
                log.WriteLine($"{DateTime.Now:HH:mm:ss} server not reachable ({ex.Message}); retrying in {backoff.TotalSeconds:0}s");
                try { await Task.Delay(backoff, ct); } catch (OperationCanceledException) { break; }
            }
        }
    }
}
