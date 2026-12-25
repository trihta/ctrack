using Ctrack.Core;
using Ctrack.Plugins;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Ctrack.Worker;

/// <summary>Reads the sources of one plugin that may enter payments, such as bank accounts. How it reads them is the plugin's matter; this only asks for lines and the balance.</summary>
public sealed class PluginSourceProvider(Plugin plugin, Db db, PluginClient plugins) : IIntegrationProvider
{
    /// <summary>Lines can still appear, or get their final day, some days later. What is known already is left out by its reference.</summary>
    private const int Overlap = 14;

    public string Id => plugin.Id;

    public async Task<FetchResult> FetchAsync(IntegrationContext context, CancellationToken ct)
    {
        var (seat, source, from) = await db.AsUserAsync(context.UserId, async (c, t) =>
        {
            // Asked again here: it may have been switched off while this waited in the queue.
            await using var cmd = new NpgsqlCommand("""
                select c.source_ref, coalesce(c.import_from, c.created_at::date) from app.integration_connections c
                join app.plugin_people m on m.user_id = c.user_id and m.plugin = c.plugin and 'add:entries' = any (m.allowed) join app.plugins p on p.id = m.plugin and p.state = 'on'
                where c.id = @id and c.user_id = app.current_user_id() and c.plugin = @p
                """, c, t);
            cmd.Parameters.AddWithValue("id", context.ConnectionId);
            cmd.Parameters.AddWithValue("p", plugin.Id);
            string found;
            DateOnly day;
            await using (var r = await cmd.ExecuteReaderAsync(ct))
            {
                if (!await r.ReadAsync(ct)) return ((PluginSeat?)null, "", default(DateOnly));
                (found, day) = (r.GetString(0), r.GetFieldValue<DateOnly>(1));
            }
            return (await PluginSeat.ReadAsync(c, t, plugin.Id, ct), found, day);
        }, ct);
        if (seat is null) throw new ProviderException("off");
        if (context.LastSyncAt is { } last && DateOnly.FromDateTime(last.UtcDateTime).AddDays(-Overlap) is var again && again > from) from = again;

        Answer read;
        try { read = await plugins.AskAsync(plugin, seat, new Ask(plugin.Pages[0].Id, "en", DateOnly.FromDateTime(DateTime.UtcNow), true, [], Read: new ReadAsk(source, from)), ct); }
        catch (PluginAnswerException e) { throw new ProviderException(e.Reason); }
        if (read.Trouble is { } trouble) throw new ProviderException(trouble);
        return new FetchResult([.. read.Lines!.Select(l => new StagedTransaction(l.Id, l.On, l.Minor, l.In ? "income" : "expense", l.Currency, l.Name, l.Text, l.Iban))],
            Balance: read.Balance is { } b ? new FetchedBalance(b.Minor, b.Currency, b.On) : null, ValidUntil: read.ValidUntil);
    }
}

/// <summary>Puts the sources that are due into the queue: twice a day, because many banks answer only about four times when nobody is there.</summary>
public sealed class SourceSchedule(NpgsqlDataSource data, ILogger<SourceSchedule> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try { await RunOnceAsync(stop); }
            catch (Exception e) when (!stop.IsCancellationRequested) { log.LogError("Sources could not be put into the queue: {Kind}", e.GetType().Name); }
            try { await Task.Delay(TimeSpan.FromSeconds(20), stop); }
            catch (OperationCanceledException) { return; }
        }
    }

    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        await using var cmd = data.CreateCommand("select app.queue_source_reads()");
        return (int)(await cmd.ExecuteScalarAsync(ct))!;
    }
}
