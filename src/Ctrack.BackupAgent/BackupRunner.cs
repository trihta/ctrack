using System.Text.Json;
using Ctrack.Versions;

namespace Ctrack.BackupAgent;

/// <summary>Asks the server every minute what is set, and makes a copy when one is due. Never logs what is in a copy.</summary>
public sealed class BackupRunner(BackupClient client, BackupConfig config, string directory, TextWriter log, Func<DateTime>? now = null)
{
    private readonly Func<DateTime> _now = now ?? (() => DateTime.Now);
    private BackupState _state = BackupState.Load(directory);
    private string? _error;
    private DateTime _notBefore = DateTime.MinValue;
    private int _failures;
    private string? _failedIn;
    private DateTime _looked = DateTime.MinValue;

    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>Between two questions whether the server's copy is ready.</summary>
    public TimeSpan PreparePause { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan RefusedPause { get; init; } = TimeSpan.FromHours(1);
    public TimeSpan PreparePatience { get; init; } = TimeSpan.FromHours(2);

    public async Task RunAsync(CancellationToken ct)
    {
        var (unreachable, refused) = (false, false);
        string? wrong = null;
        while (true)
        {
            try
            {
                await RoundAsync(ct);
                if (unreachable) log.WriteLine("The server can be reached again.");
                (unreachable, wrong) = (false, null);
            }
            // JsonException: something else answered, like the page of a hotel's network.
            catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException)
            {
                if (!unreachable) log.WriteLine($"The server cannot be reached now ({((ex as HttpRequestException)?.StatusCode is { } s ? ((int)s).ToString() : ex.GetType().Name)}). Trying again every minute.");
                unreachable = true;
            }
            // This program or the server is too old for the other. No copy is made, so Talerino says after a while that the newest is too old.
            catch (WrongBuildException ex)
            {
                if (wrong != ex.Message) log.WriteLine($"{ex.Message} No copies are made until then.");
                wrong = ex.Message;
            }
            // Disconnected in Talerino, or the account is disabled, which can end again: a program that gave up would stay silent for good.
            catch (TokenRefusedException ex)
            {
                if (!refused) log.WriteLine(ex.Message);
                refused = true;
                await Task.Delay(RefusedPause, ct);
                continue;
            }
            refused = false;
            await Task.Delay(Interval, ct);
        }
    }

    /// <summary>One look at the settings, and a copy if one is due. True when a copy was made.</summary>
    public async Task<bool> RoundAsync(CancellationToken ct)
    {
        var settings = await client.HeartbeatAsync(new { state = _error is null ? "idle" : "failed", lastGood = _state.LastGood, error = _error }, ct);
        var asked = Schedule.Asked(settings, _state);
        // Now means now; another folder may be the cure; and a clock that was set back must not hold up the next try.
        if (asked || settings.Folder != _failedIn || _notBefore > _now().AddHours(6)) _notBefore = DateTime.MinValue;
        if (_now() < _notBefore || !Schedule.IsDue(settings, _state, _now()) && !Emptied(settings)) return false;

        log.WriteLine("Making a copy…");
        try
        {
            var (store, name, bytes, whole) = await CopyAsync(settings, ct);
            _state = _state with { LastGood = _now(), HandledRequest = settings.RequestedAt ?? _state.HandledRequest, Folder = settings.Folder };
            _state.Save(directory);
            int? copies = null;
            // A copy without some of the documents doesn't replace older ones, which may still have them.
            if (!whole) log.WriteLine($"The server could not read some documents, so they are missing in this copy{(settings.System ? "" : " (documents/MISSING.txt)")}. Older copies are kept.");
            try { copies = !whole ? store.Copies().Count : store.Tidy(settings.KeepLast, settings.KeepMonths, _now(), name); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log.WriteLine("Old copies could not be looked through; next time."); }
            (_error, _failures) = (null, 0);
            log.WriteLine($"Copy saved: {bytes / 1_000_000.0:0.0} MB, {copies} copies kept.");
            await ReportAsync(bytes, copies, null, ct);
            return true;
        }
        catch (Exception any) when (any is BackupFailedException or IOException or UnauthorizedAccessException or JsonException or NotSupportedException or ArgumentException)
        {
            var ex = any as BackupFailedException ?? new BackupFailedException("other", $"The copy failed ({any.GetType().Name}).");
            // Asked for and answered, with a failure: the retries go on as for a planned copy, or "now" would mean every minute.
            _state = _state with { HandledRequest = settings.RequestedAt ?? _state.HandledRequest };
            _state.Save(directory);
            (_error, _failedIn) = (ex.Reason, settings.Folder);
            var pause = TimeSpan.FromMinutes(Math.Min(360, 15 * Math.Pow(2, _failures++)));
            _notBefore = _now() + pause;
            log.WriteLine($"{ex.Message} Trying again in {pause.TotalMinutes:0} minutes.");
            await ReportAsync(null, null, ex.Reason, ct);
            return false;
        }
    }

    /// <summary>The copies are gone, like after a drive was replaced: don't wait for the next planned day. Looked at once an hour.</summary>
    private bool Emptied(BackupSettings settings)
    {
        if (settings.Paused || settings.Folder is null || _now() - _looked is { TotalMinutes: >= 0 and < 60 } || config.FolderProblem(settings.Folder) is not null) return false;
        _looked = _now();
        try
        {
            return Directory.Exists(CopyStore.FolderIn(settings.Folder)) ? new CopyStore(settings.Folder, config.Mark).Copies().Count == 0
                : Directory.Exists(settings.Folder); // a blank drive in the old one's place
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private async Task<(CopyStore Store, string Name, long Bytes, bool Whole)> CopyAsync(BackupSettings settings, CancellationToken ct)
    {
        if (config.FolderProblem(settings.Folder!) is { } problem) throw new BackupFailedException("folder", problem);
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
            var (name, bytes) = await store.SaveAsync(content, response.Content.Headers.ContentLength, sha256, settings.System, _now(), ct);
            return (store, name, bytes, !response.Headers.Contains("X-Missing-Files"));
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
