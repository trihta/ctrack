using System.Runtime.InteropServices;
using System.Text.Json;

namespace Ctrack.ReceiptAgent;

/// <summary>Settings managed in the ctrack app; null means "use agent.json".</summary>
public sealed record ServerSettings(int? PollSeconds, int? MaxImageSide, int? Threads, int? ContextSize, bool? Paused);

/// <summary>
/// The agent loop: report status and pull settings (heartbeat), ask the server for a scan, read it
/// locally, send back the result or the error. What it is doing is also written to status.json in the agent folder.
/// </summary>
public sealed class AgentRunner(CtrackClient server, IModelHost host, AgentConfig config, TextWriter log, string runMode = "cli")
{
    private readonly DateTime _started = DateTime.UtcNow;
    private DateTime _lastHeartbeat = DateTime.MinValue;
    private int _settingsVersion = -1;
    private ServerSettings _settings = new(null, null, null, null, null);
    private string _state = "starting";
    private int _read, _failed;
    private double? _lastSeconds;
    private string? _lastError;
    private string _connection = "connecting";
    private DateTime? _connectedSince;
    private DateTime? _nextRetryAt;
    private readonly object _statusGate = new();
    private AgentStatus? _written;

    public TimeSpan PollInterval => TimeSpan.FromSeconds(Math.Max(2, _settings.PollSeconds ?? config.PollSeconds));
    public int MaxImageSide => _settings.MaxImageSide ?? config.MaxImageSide;
    public bool Paused => _settings.Paused == true;
    public string State => _state;
    /// <summary>connecting, connected, or offline (server not reachable, retrying).</summary>
    public string Connection => _connection;
    /// <summary>How often status.json is rewritten while waiting or busy; readers call it stale after 2 minutes.</summary>
    public TimeSpan StatusRefresh { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How often the server hears from the agent, also while a receipt is read (it calls it offline after 3 minutes).</summary>
    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>The last error of an agent whose token the server refused; the desktop app looks for it.</summary>
    public const string TokenRefused = "The server refused this agent's token";

    /// <summary>The first wait after a failure; it doubles up to 5 minutes.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(15);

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
        connectedSince = _connectedSince,
    };

    /// <summary>
    /// Writes status.json: at once when something changed or when forced (heartbeat), otherwise at most once a second.
    /// </summary>
    private void WriteStatus(bool force = false)
    {
        lock (_statusGate)
        {
            var status = Snapshot();
            if (!force && _written is { } last && status.UpdatedAt - last.UpdatedAt < TimeSpan.FromSeconds(1)
                && status == last with { UpdatedAt = status.UpdatedAt }) return;
            AgentStatusFile.Write(config.BaseDirectory, status);
            _written = status;
        }
    }

    /// <summary>The last word of a runner that stops while its process (the app) may live on.</summary>
    private void WriteStopped()
    {
        lock (_statusGate)
        {
            _written = Snapshot() with { State = AgentStatusFile.Stopped, NextRetryAt = null };
            AgentStatusFile.Write(config.BaseDirectory, _written);
        }
    }

    private AgentStatus Snapshot() => new(_connection, _state, _read, _failed, _lastSeconds, _lastError, _nextRetryAt,
        host.ModelName, (int)PollInterval.TotalSeconds, _settings.Threads ?? config.Llama.Threads,
        _settings.ContextSize ?? config.Llama.ContextSize, Paused, CtrackClient.Version, runMode,
        Environment.ProcessId, DateTime.UtcNow);

    /// <summary>Does long work (model start, a slow scan, waiting to retry) without status.json going stale.</summary>
    private async Task KeepingStatusFreshAsync(Func<Task> work)
    {
        WriteStatus();
        using var done = new CancellationTokenSource();
        var refresh = RefreshAsync(done.Token);
        try { await work(); }
        finally
        {
            done.Cancel();
            await refresh;
        }

        async Task RefreshAsync(CancellationToken ct)
        {
            using var timer = new PeriodicTimer(StatusRefresh);
            try { while (await timer.WaitForNextTickAsync(ct)) WriteStatus(force: true); }
            catch (OperationCanceledException) { }
        }
    }

    /// <summary>Starts the model with the settings known so far (used when the server isn't reachable at start).</summary>
    public async Task StartModelAsync(CancellationToken ct)
    {
        try { await KeepingStatusFreshAsync(() => host.ApplyAsync(_settings.Threads, _settings.ContextSize, ct)); }
        catch (Exception ex) when (Stops(ex, ct)) { WriteStopped(); throw; }
    }

    private static bool Stops(Exception ex, CancellationToken ct) => ex is AgentUnauthorizedException || ct.IsCancellationRequested;

    private void Connected()
    {
        _nextRetryAt = null; // the server answered: nothing is waiting to be retried
        if (_connection == "connected") return;
        log.WriteLine(_connection == "offline" ? $"{DateTime.Now:HH:mm:ss} reconnected to {config.ServerUrl}" : $"{DateTime.Now:HH:mm:ss} connected to {config.ServerUrl}");
        _connection = "connected";
        _connectedSince = DateTime.UtcNow;
        WriteStatus();
    }

    /// <summary>Reports status and applies new settings from the server (restarting the model if needed).</summary>
    public async Task HeartbeatAsync(CancellationToken ct, bool force = false)
    {
        try { await ReportAndApplyAsync(ct, force); }
        catch (Exception ex) when (Stops(ex, ct)) { WriteStopped(); throw; }
    }

    private async Task ReportAndApplyAsync(CancellationToken ct, bool force)
    {
        if (!force && DateTime.UtcNow - _lastHeartbeat < TimeSpan.FromSeconds(60)) return;
        var (version, settings) = await server.HeartbeatAsync(Status(), ct);
        _lastHeartbeat = DateTime.UtcNow;
        Connected();
        WriteStatus(force: true);
        if (version == _settingsVersion) return;
        var first = _settingsVersion < 0;
        _settingsVersion = version;
        _settings = settings.Deserialize<ServerSettings>(new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? _settings;
        if (!first) log.WriteLine($"{DateTime.Now:HH:mm:ss} new settings from the server (version {version})");
        await KeepingStatusFreshAsync(() => host.ApplyAsync(_settings.Threads, _settings.ContextSize, ct));
        _state = Paused ? "paused" : "idle";
        await HeartbeatAsync(ct, force: true); // report what is now in effect (returns at once: same version)
    }

    /// <summary>Handles one scan if there is one. Returns false when there is nothing to do (or paused).</summary>
    public async Task<bool> ProcessOnceAsync(CancellationToken ct)
    {
        await HeartbeatAsync(ct);
        if (Paused) { _state = "paused"; WriteStatus(); return false; }
        var job = await server.NextAsync(ct);
        Connected();
        if (job is null) { _state = "idle"; WriteStatus(); return false; }
        await host.EnsureRunningAsync(ct);

        _state = "reading";
        _nextRetryAt = null;
        WriteStatus();
        var started = DateTime.UtcNow;
        try
        {
            var result = await ReceiptReader.ReadAsync(host.Model, Convert.FromBase64String(job.Image), job.ContentType, MaxImageSide,
                DateOnly.FromDateTime(DateTime.Now), ct);
            await server.SubmitResultAsync(job.ScanId, result, ct);
            _read++;
            _lastError = null;
            _lastSeconds = Math.Round((DateTime.UtcNow - started).TotalSeconds, 1);
            // No store or amounts in the log: an agent shared with a community reads other people's receipts.
            log.WriteLine($"{DateTime.Now:HH:mm:ss} read scan {job.ScanId}: {result.Lines.Count} lines ({_lastSeconds:0}s)");
        }
        catch (Exception ex) when (ex is not AgentUnauthorizedException && !ct.IsCancellationRequested)
        {
            _failed++;
            _lastError = Describe(ex);
            log.WriteLine($"{DateTime.Now:HH:mm:ss} scan {job.ScanId} failed: {_lastError}");
            // Only what the agent itself says about the format or size of the photo helps the person who sent it.
            await server.SubmitErrorAsync(job.ScanId, ex is NotSupportedException ? ex.Message : _lastError, ct);
        }
        finally
        {
            // Also when even the error report fails (server down): the scan is over for this agent.
            _state = "idle";
            WriteStatus();
        }
        return true;
    }

    /// <summary>
    /// A short, content-free reason for the status shown in the app. The status is visible to everyone the agent is
    /// shared with, and an exception message can quote the model's answer (store, lines), so it is never sent as is.
    /// </summary>
    public static string Describe(Exception ex) => ex switch
    {
        FormatException => "The photo could not be opened",
        System.Text.Json.JsonException => "The model's answer could not be understood",
        HttpRequestException => "The local model or the server could not be reached",
        TimeoutException or TaskCanceledException => "Reading took too long",
        _ => $"Reading failed ({ex.GetType().Name})",
    };

    /// <summary>From nothing to waiting for receipts: settings from the server, then the model, then the loop.</summary>
    public async Task StartAndRunAsync(CancellationToken ct)
    {
        await HeartbeatAsync(ct, force: true);
        await RunAsync(ct);
    }

    public async Task RunAsync(CancellationToken ct)
    {
        try { await KeepingStatusFreshAsync(() => LoopAsync(ct)); }
        finally { WriteStopped(); } // stopped, or the token was refused
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        var backoff = TimeSpan.Zero;
        log.WriteLine("Waiting for receipts. Press Ctrl+C to stop.");
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var handled = await ProcessOnceAsync(ct);
                backoff = TimeSpan.Zero;
                _nextRetryAt = null;
                WriteStatus();
                if (handled) continue;
                await Task.Delay(PollInterval, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (AgentUnauthorizedException)
            {
                throw; // revoked or wrong token: retrying can't help
            }
            catch (Exception ex)
            {
                // Server unreachable or restarting, a timeout, an unexpected answer, the local model stopping:
                // never give up, retry with backoff up to every 5 minutes.
                backoff = backoff == TimeSpan.Zero ? RetryDelay : TimeSpan.FromSeconds(Math.Min(300, backoff.TotalSeconds * 2));
                var what = ex is HttpRequestException or TaskCanceledException ? "server not reachable" : $"error ({ex.GetType().Name})";
                if (_connection != "offline" || backoff.TotalSeconds >= 300)
                    log.WriteLine($"{DateTime.Now:HH:mm:ss} {what}; retrying in {backoff.TotalSeconds:0}s");
                if (ex is HttpRequestException or TaskCanceledException) _connection = "offline";
                _nextRetryAt = DateTime.UtcNow + backoff;
                WriteStatus();
                try { await Task.Delay(backoff, ct); } catch (OperationCanceledException) { break; }
            }
        }
    }
}
