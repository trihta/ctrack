using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using Ctrack.Versions;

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
    /// <summary>Set while the newest settings from the server can't be read; the last good ones stay in effect.</summary>
    private string? _settingsError;
    /// <summary>Set while this agent and the server don't fit together (<see cref="WrongBuild"/>); it goes on trying.</summary>
    private string? _buildError;
    private string _connection = "connecting";
    private DateTime? _connectedSince;
    private DateTime? _nextRetryAt;
    private readonly object _statusGate = new();
    private AgentStatus? _written;
    /// <summary>Why the local model doesn't run; null while it does. Only the loop touches it.</summary>
    private Exception? _modelError;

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

    /// <summary>The last error while the local model doesn't run.</summary>
    public const string ModelNotStarted = "The local model could not be started";
    /// <summary>The <see cref="State"/> while the local model can't be started: nothing is read, and it is tried again.</summary>
    public const string NoModel = "no model";
    /// <summary>The <see cref="State"/> while this agent or the server is too old for the other: nothing is read, and it is tried again.</summary>
    public const string WrongBuild = "wrong build";

    /// <summary>The last error while the newest settings from the server can't be read.</summary>
    public const string SettingsNotRead = "The settings from Talerino could not be read; the last ones stay in effect";

    /// <summary>The last error when the server calls a result wrong.</summary>
    public const string ResultNotAccepted = "The server did not accept the result";

    /// <summary>How long a finished result waits for the server before it is given up.</summary>
    public TimeSpan ResultPatience { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>The first wait after a failure; it doubles up to 5 minutes.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(15);

    public object Status()
    {
        lock (_statusGate) return Report();
    }

    private object Report() => new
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
        lastError = _buildError ?? _lastError ?? _settingsError,
        connectedSince = _connectedSince,
    };

    /// <summary>
    /// Writes status.json: at once when something changed or when forced (heartbeat), otherwise at most once a second.
    /// </summary>
    private void WriteStatus(bool force = false) => Update(() => { }, force);

    /// <summary>
    /// Changes what is reported and writes it. The loop, the heartbeats during a read and the refresh timer run side by
    /// side: every change and every look at these fields is under the one lock.
    /// </summary>
    private void Update(Action change, bool force = false)
    {
        lock (_statusGate)
        {
            change();
            var status = Snapshot();
            if (!force && _written is { } last && status.UpdatedAt - last.UpdatedAt < TimeSpan.FromSeconds(1)
                && status == last with { UpdatedAt = status.UpdatedAt }) return;
            AgentStatusFile.Write(config.BaseDirectory, status);
            _written = status;
        }
    }

    /// <summary>The last word of a runner that stops while its process (the app) may live on.</summary>
    /// <param name="reason">Why, when it did not stop because it was told to.</param>
    private void WriteStopped(string? reason = null)
    {
        lock (_statusGate)
        {
            // The reason only: an old error of some scan or of the settings is none for having stopped.
            _written = Snapshot() with { State = AgentStatusFile.Stopped, NextRetryAt = null, LastError = _lastError = reason };
            AgentStatusFile.Write(config.BaseDirectory, _written);
        }
    }

    private AgentStatus Snapshot() => new(_connection, _state, _read, _failed, _lastSeconds, _buildError ?? _lastError ?? _settingsError, _nextRetryAt,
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

    /// <summary>
    /// Starts or restarts the model (up to 5 minutes, with heartbeats). If that fails the agent says so, takes no more scans
    /// and tries again (<see cref="LoopAsync"/>).
    /// </summary>
    private async Task ModelAsync(Func<Task> start, CancellationToken ct)
    {
        Update(() => { _state = "starting"; _nextRetryAt = null; });
        try { await KeepingStatusFreshAsync(() => ReportingMeanwhileAsync(start, ct)); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _modelError = ex;
            Update(() => { _state = NoModel; _lastError = ModelNotStarted; });
            throw;
        }
        _modelError = null;
        Update(() =>
        {
            _state = "idle";
            if (_lastError == ModelNotStarted) _lastError = null;
        });
    }

    /// <summary>
    /// Makes sure the model runs, without a word when it does. Asked in every round before a scan is taken, so a model
    /// that died shows while the agent is idle and no receipt has to find out.
    /// </summary>
    private Task EnsureModelAsync(CancellationToken ct) =>
        _modelError is null && host.IsRunning ? Task.CompletedTask : ModelAsync(() => host.EnsureRunningAsync(ct), ct);

    private Task ApplySettingsAsync(CancellationToken ct) =>
        ModelAsync(() => host.ApplyAsync(_settings.Threads, _settings.ContextSize, ct), ct);

    private static bool Unreachable(Exception ex) => ex is HttpRequestException or TaskCanceledException or ResultNotSentException;
    private static bool Stops(Exception ex, CancellationToken ct) => ex is AgentUnauthorizedException || ct.IsCancellationRequested;
    private static string? Refused(Exception ex) => ex is AgentUnauthorizedException ? TokenRefused : null;

    private void Connected()
    {
        var before = _connection;
        Update(() =>
        {
            _nextRetryAt = null; // the server answered: nothing is waiting to be retried
            _buildError = null;
            if (before != "connected") _connectedSince = DateTime.UtcNow;
            _connection = "connected";
        });
        if (before == "connected") return;
        log.WriteLine($"{DateTime.Now:HH:mm:ss} {(before == "offline" ? "reconnected" : "connected")} to {config.ServerUrl}");
    }

    /// <summary>Reports status and applies new settings from the server (restarting the model if needed).</summary>
    public async Task HeartbeatAsync(CancellationToken ct, bool force = false)
    {
        try { await ReportAndApplyAsync(ct, force); }
        catch (Exception ex) when (Stops(ex, ct)) { WriteStopped(Refused(ex)); throw; }
    }

    private async Task ReportAndApplyAsync(CancellationToken ct, bool force)
    {
        if (!force && DateTime.UtcNow - _lastHeartbeat < HeartbeatInterval) return;
        var (version, settings) = await server.HeartbeatAsync(Status(), ct);
        _lastHeartbeat = DateTime.UtcNow;
        Connected();
        WriteStatus(force: true);
        if (version == _settingsVersion) return;
        var first = _settingsVersion < 0;
        _settingsVersion = version;
        ServerSettings? applied = null;
        string? error = null;
        try { applied = settings.Deserialize<ServerSettings>(new JsonSerializerOptions(JsonSerializerDefaults.Web)); }
        catch (JsonException) { error = SettingsNotRead; } // looked at again when the version changes
        Update(() => { _settings = applied ?? _settings; _settingsError = error; });
        if (error is not null) log.WriteLine($"{DateTime.Now:HH:mm:ss} {error} (version {version})");
        else if (!first) log.WriteLine($"{DateTime.Now:HH:mm:ss} new settings from the server (version {version})");
        await ApplySettingsAsync(ct);
        Update(() => _state = Paused ? "paused" : "idle");
        await HeartbeatAsync(ct, force: true); // report what is now in effect (returns at once: same version)
    }

    /// <summary>
    /// Handles one scan if there is one. Returns false when there is nothing to do (or paused). Throws when the server or
    /// the model fails; a scan that was taken and not read then waits for its lease to end.
    /// </summary>
    public async Task<bool> ProcessOnceAsync(CancellationToken ct)
    {
        try { await HeartbeatAsync(ct); }
        catch (Exception ex) when (!Stops(ex, ct) && ex is not WrongBuildException && !ReferenceEquals(ex, _modelError) && (_modelError is not null || !host.IsRunning))
        {
            // The model doesn't wait for the server to come back. (When it can't start, that is the error to show.)
            if (Unreachable(ex))
            {
                if (_connection != "offline") log.WriteLine($"{DateTime.Now:HH:mm:ss} server not reachable; starting the local model meanwhile");
                Update(() => _connection = "offline");
            }
            await EnsureModelAsync(ct);
            throw;
        }
        await EnsureModelAsync(ct);
        if (Paused) { Update(() => _state = "paused"); return false; }
        var job = await server.NextAsync(ct);
        Connected();
        if (job is null) { Update(() => _state = "idle"); return false; }
        try
        {
            await EnsureModelAsync(ct); // it can have died while the server answered
            await ReadScanAsync(job, ct);
            return true;
        }
        catch (Exception ex) when (ReferenceEquals(ex, _modelError))
        {
            // Nothing is wrong with the receipt, so it isn't reported as failed.
            log.WriteLine($"{DateTime.Now:HH:mm:ss} scan {job.ScanId} not read: {ModelNotStarted}. The server hands it out again after 10 minutes.");
            throw;
        }
    }

    /// <summary>
    /// Reads the scan and sends the result, or the reason why it can't be read. Throws, without telling the server, when the
    /// model died and can't be started again (<see cref="_modelError"/>) or the result could not be sent for too long.
    /// </summary>
    private async Task ReadScanAsync(AgentJob job, CancellationToken ct)
    {
        Update(() => { _state = "reading"; _nextRetryAt = null; });
        var started = Stopwatch.StartNew();
        try
        {
            ReceiptResult result;
            try { result = await ReadAsync(); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                if (!await ModelDiedAsync(ex, ct)) throw;
                // Perhaps not the receipt's fault (memory, somebody ended it): once more, and only once.
                log.WriteLine($"{DateTime.Now:HH:mm:ss} the local model stopped while reading scan {job.ScanId}; reading it once more");
                await EnsureModelAsync(ct);
                Update(() => _state = "reading");
                result = await ReadAsync();
            }
            var seconds = Math.Round(started.Elapsed.TotalSeconds, 1); // without the time the result waits for the server
            var taken = false;
            await ReportingMeanwhileAsync(async () => taken = await SendResultAsync(job.ScanId, result, ct), ct);
            if (!taken) return;
            Update(() =>
            {
                _read++;
                _lastError = null;
                _lastSeconds = seconds;
            });
            // No store or amounts in the log: an agent shared with a community reads other people's receipts.
            log.WriteLine($"{DateTime.Now:HH:mm:ss} read scan {job.ScanId}: {result.Lines.Count} lines ({seconds:0}s)");
        }
        catch (Exception ex) when (ex is not (AgentUnauthorizedException or ResultNotSentException) && !ct.IsCancellationRequested && !ReferenceEquals(ex, _modelError))
        {
            var reason = Describe(ex);
            Update(() => { _failed++; _lastError = reason; });
            log.WriteLine($"{DateTime.Now:HH:mm:ss} scan {job.ScanId} failed: {reason}");
            // Only what the agent itself says about the format or size of the photo helps the person who sent it.
            await server.SubmitErrorAsync(job.ScanId, ex is NotSupportedException ? ex.Message : reason, ct);
        }
        finally
        {
            // Also when even the error report fails (server down): the scan is over for this agent.
            Update(() => _state = _modelError is null ? "idle" : NoModel);
        }

        async Task<ReceiptResult> ReadAsync()
        {
            ReceiptResult? result = null;
            await ReportingMeanwhileAsync(async () => result = await ReceiptReader.ReadAsync(host.Model, Convert.FromBase64String(job.Image),
                job.ContentType, MaxImageSide, DateOnly.FromDateTime(DateTime.Now), ct, log), ct);
            return result!;
        }
    }

    /// <summary>
    /// Sends a finished result; reading took minutes, so it isn't thrown away while the server is only away for a while (no
    /// answer, 5xx, too many requests). It is kept in memory only, never on the disk or in the log, and sent again with
    /// growing pauses for <see cref="ResultPatience"/>. False when the server doesn't want it (the scan was deleted or given
    /// to another agent, or an earlier try did arrive).
    /// </summary>
    private async Task<bool> SendResultAsync(Guid scanId, ReceiptResult result, CancellationToken ct)
    {
        var waiting = Stopwatch.StartNew();
        var pause = RetryDelay;
        try
        {
            while (true)
            {
                try
                {
                    await server.SubmitResultAsync(scanId, result, ct);
                    Connected();
                    return true;
                }
                catch (AgentUnauthorizedException)
                {
                    log.WriteLine($"{DateTime.Now:HH:mm:ss} scan {scanId}: the server does not take the result (401)");
                    throw;
                }
                catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Conflict)
                {
                    log.WriteLine($"{DateTime.Now:HH:mm:ss} scan {scanId}: the server does not take the result ({(int)ex.StatusCode})");
                    return false;
                }
                catch (HttpRequestException ex) when (!Passing(ex)) { throw new ResultRefusedException(ex); } // wrong now and later
                catch (Exception ex) when (!ct.IsCancellationRequested && Passing(ex))
                {
                    var status = (ex as HttpRequestException)?.StatusCode;
                    var why = status is { } code ? $"the server answered {(int)code}" : "server not reachable";
                    var left = ResultPatience - waiting.Elapsed;
                    if (left <= TimeSpan.Zero)
                    {
                        // Not away but failing on this very result: handed out again, the scan would be read for ever.
                        if (status == HttpStatusCode.InternalServerError) throw new ResultRefusedException(ex);
                        log.WriteLine($"{DateTime.Now:HH:mm:ss} scan {scanId}: the result could not be sent ({why}) and is given up. The server hands the scan out again.");
                        throw new ResultNotSentException(ex);
                    }
                    // One last try when the time is up. A wait is cut to whole milliseconds and may end a little early: without the extra it became several.
                    if (pause > left) pause = left + TimeSpan.FromMilliseconds(20);
                    log.WriteLine($"{DateTime.Now:HH:mm:ss} scan {scanId}: the result could not be sent ({why}); trying again in {pause.TotalSeconds:0}s");
                    Update(() =>
                    {
                        if (status is null) _connection = "offline";
                        _nextRetryAt = DateTime.UtcNow + pause;
                    });
                }
                await Task.Delay(pause, ct);
                pause = TimeSpan.FromSeconds(Math.Min(120, pause.TotalSeconds * 2));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            log.WriteLine($"{DateTime.Now:HH:mm:ss} scan {scanId}: stopped before the result could be sent. The server hands the scan out again.");
            throw;
        }

        static bool Passing(Exception ex) => ex is TaskCanceledException // the time for one request is up
            || ex is HttpRequestException { StatusCode: null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError };
    }

    /// <summary>The server called a result wrong (400, 413 and the like), or fails on it however often it is sent (500).</summary>
    private sealed class ResultRefusedException(Exception inner) : Exception(null, inner);

    /// <summary>A finished result was given up because the server could not be reached for too long.</summary>
    private sealed class ResultNotSentException(Exception inner) : Exception(null, inner);

    /// <summary>
    /// Whether the read failed because our llama-server ended. Its connections break a moment before the system reports
    /// the end of the process, so after a broken connection this waits a little.
    /// </summary>
    private async Task<bool> ModelDiedAsync(Exception ex, CancellationToken ct)
    {
        if (ex is HttpRequestException or IOException)
            for (var i = 0; i < 20 && host.IsRunning; i++) await Task.Delay(100, ct);
        return !host.IsRunning;
    }

    /// <summary>
    /// Does work that can take many minutes (reading a receipt, starting the model) with a heartbeat every
    /// <see cref="HeartbeatInterval"/>, so the server doesn't call the agent offline. New settings are left alone here:
    /// applying them restarts the model that is at work. The next heartbeat of the loop, right after this, fetches and
    /// applies them. Whatever goes wrong with a heartbeat, the work and its result are not touched.
    /// </summary>
    private async Task ReportingMeanwhileAsync(Func<Task> work, CancellationToken ct)
    {
        using var done = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var reporting = ReportAsync(done.Token);
        try { await work(); }
        finally
        {
            done.Cancel();
            await reporting; // the loop goes on alone: no heartbeat is under way any more
        }

        async Task ReportAsync(CancellationToken stop)
        {
            using var timer = new PeriodicTimer(HeartbeatInterval);
            try
            {
                while (await timer.WaitForNextTickAsync(stop))
                    if (!await ReportOnceAsync(stop)) return;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }

        async Task<bool> ReportOnceAsync(CancellationToken stop)
        {
            try
            {
                var (version, _) = await server.HeartbeatAsync(Status(), stop);
                _lastHeartbeat = version == _settingsVersion ? DateTime.UtcNow : DateTime.MinValue;
                Connected();
            }
            catch (Exception) when (stop.IsCancellationRequested) { return false; } // the work is done, whatever broke off here
            catch (AgentUnauthorizedException) { return false; } // the next request will be refused too and stops the agent
            catch (Exception) // server down or restarting: the work goes on
            {
                if (_connection != "offline") log.WriteLine($"{DateTime.Now:HH:mm:ss} server not reachable; going on with the work meanwhile");
                Update(() => { _connection = "offline"; _nextRetryAt = DateTime.UtcNow + HeartbeatInterval; });
            }
            return true;
        }
    }

    /// <summary>
    /// A short, content-free reason for the status shown in the app. The status is visible to everyone the agent is
    /// shared with, and an exception message can quote the model's answer (store, lines), so it is never sent as is.
    /// </summary>
    public static string Describe(Exception ex) => ex switch
    {
        UnreadablePdfException => ex.Message, // one of a few fixed ones
        FormatException => "The photo could not be opened",
        ResultRefusedException => ResultNotAccepted,
        System.Text.Json.JsonException => "The model's answer could not be understood",
        HttpRequestException => "The local model or the server could not be reached",
        TimeoutException or TaskCanceledException => "Reading took too long",
        _ => $"Reading failed ({ex.GetType().Name})",
    };

    /// <summary>
    /// The whole life of an agent: the settings from the server, the model started with them, then the loop. If the server
    /// can't be reached yet, the model starts with the local settings and the loop keeps trying.
    /// </summary>
    public async Task StartAndRunAsync(CancellationToken ct)
    {
        try
        {
            try { await HeartbeatAsync(ct, force: true); }
            catch (WrongBuildException) { } // no use for the model yet; the loop says it and goes on trying
            catch (Exception ex) when (!Stops(ex, ct) && !ReferenceEquals(ex, _modelError)) // no answer, or a strange one
            {
                var what = Unreachable(ex) ? "server not reachable yet" : $"error ({ex.GetType().Name})";
                log.WriteLine($"{DateTime.Now:HH:mm:ss} {what}; starting with local settings and retrying");
                await ApplySettingsAsync(ct);
            }
        }
        catch (Exception ex)
        {
            // Else the last status looks live for 2 more minutes.
            WriteStopped(ReferenceEquals(ex, _modelError) ? ModelNotStarted : Refused(ex));
            throw;
        }
        await RunAsync(ct);
    }

    public async Task RunAsync(CancellationToken ct)
    {
        string? reason = null;
        try { await KeepingStatusFreshAsync(() => LoopAsync(ct)); }
        catch (AgentUnauthorizedException) { reason = TokenRefused; throw; }
        finally { WriteStopped(reason); }
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        var backoff = TimeSpan.Zero;
        log.WriteLine(runMode == "cli" ? "Waiting for receipts. Press Ctrl+C to stop." : "Waiting for receipts.");
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var handled = await ProcessOnceAsync(ct);
                backoff = TimeSpan.Zero;
                Update(() => _nextRetryAt = null);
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
                // While the model is missing, no longer than a heartbeat, whether or not the server is there.
                var model = ReferenceEquals(ex, _modelError);
                var unreachable = !model && Unreachable(ex);
                var wrongBuild = ex is WrongBuildException;
                var longest = model ? HeartbeatInterval : TimeSpan.FromMinutes(5);
                backoff = backoff == TimeSpan.Zero ? RetryDelay : TimeSpan.FromSeconds(Math.Min(longest.TotalSeconds, backoff.TotalSeconds * 2));
                var what = model ? $"{ModelNotStarted} ({ex.GetType().Name})" : wrongBuild ? ex.Message : unreachable ? "server not reachable" : $"error ({ex.GetType().Name})";
                if (model || wrongBuild && _buildError != ex.Message || !wrongBuild && _connection != "offline" || backoff.TotalSeconds >= 300)
                    log.WriteLine($"{DateTime.Now:HH:mm:ss} {what}; retrying in {backoff.TotalSeconds:0}s");
                Update(() =>
                {
                    if (unreachable) _connection = "offline";
                    if (wrongBuild) (_state, _buildError, _connection) = (WrongBuild, ex.Message, "connecting");
                    _nextRetryAt = DateTime.UtcNow + backoff;
                });
                try { await Task.Delay(backoff, ct); } catch (OperationCanceledException) { break; }
            }
        }
    }
}
