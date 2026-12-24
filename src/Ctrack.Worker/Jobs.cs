using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace Ctrack.Worker;

public interface IJobHandler
{
    string Kind { get; }
    Task HandleAsync(JsonElement payload, CancellationToken ct);
}

internal sealed record ClaimedJob(long Id, string Kind, string Payload, int Attempt);

/// <summary>
/// Postgres-backed job queue: jobs are rows in app.jobs, claimed with FOR UPDATE SKIP LOCKED,
/// retried with exponential backoff, and recovered if a worker dies mid-job.
/// Anything (API, admin, cron) enqueues work by inserting a row.
/// </summary>
public sealed class JobRunner(NpgsqlDataSource data, IEnumerable<IJobHandler> handlers, ILogger<JobRunner> log) : BackgroundService
{
    private readonly Dictionary<string, IJobHandler> _handlers = handlers.ToDictionary(h => h.Kind);
    private readonly string _workerId = $"{Environment.MachineName}:{Environment.ProcessId}";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        log.LogInformation("Job runner {Worker} started with handlers: {Kinds}", _workerId, string.Join(", ", _handlers.Keys));
        while (!stoppingToken.IsCancellationRequested)
        {
            ClaimedJob? job = null;
            try
            {
                job = await ClaimAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogError(ex, "Could not claim a job");
            }

            if (job is null)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); }
                catch (OperationCanceledException) { break; }
                continue;
            }

            string? error = null;
            try
            {
                if (!_handlers.TryGetValue(job.Kind, out var handler))
                    throw new InvalidOperationException($"No handler for job kind '{job.Kind}'");
                using var doc = JsonDocument.Parse(job.Payload);
                await HandleAsync(handler, job, doc.RootElement, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                log.LogWarning(ex, "Job {Id} ({Kind}) failed", job.Id, job.Kind);
                error = ex.Message;
            }

            if (!await FinishAsync(job, error, CancellationToken.None))
                log.LogWarning("Job {Id} ({Kind}) took so long that another worker has it now; this result is not used", job.Id, job.Kind);
        }
    }

    /// <summary>Runs the handler and says every few minutes that the job is still being worked on. Stops when it belongs to another worker.</summary>
    private async Task HandleAsync(IJobHandler handler, ClaimedJob job, JsonElement payload, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var renewing = RenewAsync();
        try { await handler.HandleAsync(payload, stop.Token); }
        finally { await stop.CancelAsync(); await renewing; }

        async Task RenewAsync()
        {
            while (true)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMinutes(5), stop.Token);
                    if (!await RenewLeaseAsync(job, stop.Token)) { await stop.CancelAsync(); return; }
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex) { log.LogWarning(ex, "Could not renew job {Id}", job.Id); } // the next try is still in time
            }
        }
    }

    internal async Task<bool> RenewLeaseAsync(ClaimedJob job, CancellationToken ct)
    {
        await using var cmd = data.CreateCommand("update app.jobs set locked_at = now() where id = @id and status = 'running' and attempts = @attempt");
        cmd.Parameters.AddWithValue("id", job.Id);
        cmd.Parameters.AddWithValue("attempt", job.Attempt);
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }

    internal async Task<ClaimedJob?> ClaimAsync(CancellationToken ct)
    {
        // A job that took the worker down every time it was tried must not be tried for ever.
        await using (var give = data.CreateCommand("""
            update app.jobs set status = 'failed', last_error = 'The worker stopped every time while doing this', locked_at = null, locked_by = null, finished_at = now()
            where status = 'running' and locked_at < now() - interval '15 minutes' and attempts >= max_attempts
            """))
            await give.ExecuteNonQueryAsync(ct);
        await using var cmd = data.CreateCommand("""
            update app.jobs set status = 'running', locked_at = now(), locked_by = @me, attempts = attempts + 1
            where id = (
                select id from app.jobs
                where (status = 'queued' and run_at <= now())
                   or (status = 'running' and locked_at < now() - interval '15 minutes')
                order by run_at
                for update skip locked
                limit 1)
            returning id, kind, payload::text, attempts
            """);
        cmd.Parameters.AddWithValue("me", _workerId);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? new ClaimedJob(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt32(3)) : null;
    }

    /// <summary>False when the job was taken over meanwhile: every claim counts attempts up, so the number tells whose turn it is.</summary>
    internal async Task<bool> FinishAsync(ClaimedJob job, string? error, CancellationToken ct)
    {
        await using var cmd = data.CreateCommand("""
            update app.jobs set
                status      = case when @err is null then 'done' when attempts >= max_attempts then 'failed' else 'queued' end,
                last_error  = @err,
                locked_at   = null,
                locked_by   = null,
                run_at      = case when @err is null then run_at
                                   else now() + make_interval(mins => (2 ^ least(attempts, 10))::int) end,
                finished_at = case when @err is null or attempts >= max_attempts then now() end
            where id = @id and status = 'running' and attempts = @attempt
            """);
        cmd.Parameters.Add(new NpgsqlParameter("err", NpgsqlDbType.Text) { Value = (object?)error ?? DBNull.Value });
        cmd.Parameters.AddWithValue("id", job.Id);
        cmd.Parameters.AddWithValue("attempt", job.Attempt);
        return await cmd.ExecuteNonQueryAsync(ct) == 1;
    }
}

public sealed class PingJob(ILogger<PingJob> log) : IJobHandler
{
    public string Kind => "ping";

    public Task HandleAsync(JsonElement payload, CancellationToken ct)
    {
        log.LogInformation("ping: {Payload}", payload.ToString());
        return Task.CompletedTask;
    }
}
