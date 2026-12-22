namespace Ctrack.BackupAgent;

/// <summary>Asks the server every minute what is set, and makes a copy when one is due. Never logs what is in a copy.</summary>
public sealed class BackupRunner(BackupClient client, BackupConfig config, string directory, TextWriter log, Func<DateTime>? now = null)
{
    private readonly Func<DateTime> _now = now ?? (() => DateTime.Now);
    private BackupState _state = BackupState.Load(directory);
    private string? _error;
    private DateTime _notBefore = DateTime.MinValue;
    private int _failures;

    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>Between two questions whether the server's copy is ready.</summary>
    public TimeSpan PreparePause { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan PreparePatience { get; init; } = TimeSpan.FromHours(2);

    public async Task RunAsync(CancellationToken ct)
    {
        var unreachable = false;
        while (true)
        {
            try
            {
                await RoundAsync(ct);
                if (unreachable) log.WriteLine("The server can be reached again.");
                unreachable = false;
            }
            catch (HttpRequestException ex)
            {
                if (!unreachable) log.WriteLine($"The server can't be reached now ({(ex.StatusCode is { } s ? (int)s : ex.HttpRequestError)}). Trying again every minute.");
                unreachable = true;
            }
            await Task.Delay(Interval, ct);
        }
    }

    /// <summary>One look at the settings, and a copy if one is due. True when a copy was made.</summary>
    public async Task<bool> RoundAsync(CancellationToken ct)
    {
        var settings = await client.HeartbeatAsync(new { state = _error is null ? "idle" : "failed", lastGood = _state.LastGood, error = _error }, ct);
        if (settings.RequestedAt is { } asked && (_state.HandledRequest is not { } handled || asked > handled)) _notBefore = DateTime.MinValue; // now means now
        if (!Schedule.IsDue(settings, _state, _now()) || _now() < _notBefore) return false;

        log.WriteLine("Making a copy…");
        try
        {
            var (bytes, copies) = await CopyAsync(settings, ct);
            _state = new BackupState(_now(), settings.RequestedAt ?? _state.HandledRequest);
            _state.Save(directory);
            (_error, _failures) = (null, 0);
            log.WriteLine($"Copy saved: {bytes / 1_000_000.0:0.0} MB, {copies} copies kept.");
            await ReportAsync(bytes, copies, null, ct);
            return true;
        }
        catch (BackupFailedException ex)
        {
            // Asked for and answered, with a failure: the retries go on as for a planned copy, or "now" would mean every minute.
            _state = _state with { HandledRequest = settings.RequestedAt ?? _state.HandledRequest };
            _state.Save(directory);
            _error = ex.Reason;
            var pause = TimeSpan.FromMinutes(Math.Min(360, 15 * Math.Pow(2, _failures++)));
            _notBefore = _now() + pause;
            log.WriteLine($"{ex.Message} Trying again in {pause.TotalMinutes:0} minutes.");
            await ReportAsync(null, null, ex.Reason, ct);
            return false;
        }
    }

    private async Task<(long Bytes, int Copies)> CopyAsync(BackupSettings settings, CancellationToken ct)
    {
        var store = new CopyStore(settings.Folder!, config.Mark);
        store.Open(); // before the server goes to any trouble
        try
        {
            for (var waited = TimeSpan.Zero; ; waited += PreparePause)
            {
                var state = await client.PrepareAsync(ct);
                if (state == "ready") break;
                if (state == "failed" || waited > PreparePatience) throw new BackupFailedException("server", "The server could not make the copy.");
                await Task.Delay(PreparePause, ct);
            }
            using var response = await client.DownloadAsync(ct);
            var sha256 = response.Headers.TryGetValues("X-Content-SHA256", out var values) ? values.First() : "";
            await using var content = await response.Content.ReadAsStreamAsync(ct);
            var now = _now();
            var bytes = await store.SaveAsync(content, response.Content.Headers.ContentLength, sha256, settings.System, now, ct);
            return (bytes, store.Tidy(settings.KeepLast, settings.KeepMonths, now));
        }
        catch (HttpRequestException ex) { throw new BackupFailedException(ex.StatusCode is null ? "network" : "server", ex.Message); }
    }

    /// <summary>The copy counts whether or not the server hears of it.</summary>
    private async Task ReportAsync(long? bytes, int? copies, string? error, CancellationToken ct)
    {
        try { await client.ReportAsync(bytes, copies, error, ct); }
        catch (HttpRequestException) { log.WriteLine("The result could not be reported to the server."); }
    }
}
