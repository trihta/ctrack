namespace Ctrack.ReceiptAgent;

/// <summary>The agent loop: ask the server for a scan, read it locally, send back the result or the error.</summary>
public sealed class AgentRunner(CtrackClient server, IReceiptModel model, int maxImageSide, TextWriter log)
{
    /// <summary>Handles one scan if there is one. Returns false when the queue is empty.</summary>
    public async Task<bool> ProcessOnceAsync(CancellationToken ct)
    {
        var job = await server.NextAsync(ct);
        if (job is null) return false;

        var started = DateTime.UtcNow;
        try
        {
            var jpeg = ImagePrep.ForModel(Convert.FromBase64String(job.Image), job.ContentType, maxImageSide);
            var result = await model.ReadAsync(jpeg, ct);
            await server.SubmitResultAsync(job.ScanId, result, ct);
            log.WriteLine($"{DateTime.Now:HH:mm:ss} read scan {job.ScanId}: {result.Store ?? "?"}, {result.Lines.Count} lines, " +
                          $"total {(result.TotalMinor is { } t ? (t / 100m).ToString("0.00") : "?")} ({(DateTime.UtcNow - started).TotalSeconds:0}s)");
        }
        catch (Exception ex) when (ex is not AgentUnauthorizedException && !ct.IsCancellationRequested)
        {
            log.WriteLine($"{DateTime.Now:HH:mm:ss} scan {job.ScanId} failed: {ex.Message}");
            await server.SubmitErrorAsync(job.ScanId, ex.Message, ct);
        }
        return true;
    }

    public async Task RunAsync(TimeSpan pollInterval, CancellationToken ct)
    {
        var backoff = TimeSpan.Zero;
        log.WriteLine("Waiting for receipts. Press Ctrl+C to stop.");
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (await ProcessOnceAsync(ct)) { backoff = TimeSpan.Zero; continue; }
                backoff = TimeSpan.Zero;
                await Task.Delay(pollInterval, ct);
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
