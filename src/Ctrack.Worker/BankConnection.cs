using System.Globalization;
using Ctrack.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Ctrack.Worker;

/// <summary>Reads bound accounts through the bank plugin. The keys are in the plugin; this only asks for lines and the balance.</summary>
public sealed class BankPluginProvider(NpgsqlDataSource data, BankPlugin plugin) : IIntegrationProvider
{
    /// <summary>Lines can still appear, or get their final day, some days later. What is known already is left out by its reference.</summary>
    private const int Overlap = 14;

    public string Id => "enable-banking";

    public async Task<FetchResult> FetchAsync(IntegrationContext context, CancellationToken ct)
    {
        BankBox box;
        string account;
        DateOnly from;
        await using (var cmd = data.CreateCommand("""
            select b.box, b.part, c.bank_ref, coalesce(c.import_from, c.created_at::date) from app.integration_connections c join app.bank_boxes b on b.user_id = c.user_id
            where c.id = @id and c.bank_ref is not null
            """))
        {
            cmd.Parameters.AddWithValue("id", context.ConnectionId);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) throw new ProviderException("gone");
            (box, account, from) = (new BankBox(r.GetGuid(0), r.GetFieldValue<byte[]>(1)), r.GetString(2), r.GetFieldValue<DateOnly>(3));
        }
        if (context.LastSyncAt is { } last && DateOnly.FromDateTime(last.UtcDateTime).AddDays(-Overlap) is var again && again > from) from = again;

        BankReading reading;
        try { reading = await plugin.ReadAsync(box, account, from, ct); }
        catch (BankPluginException e) { throw new ProviderException(e.Reason); }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(box.Part); }

        var lines = new List<StagedTransaction>();
        foreach (var l in reading.Lines)
            if (Minor(l.Amount) is { } minor and > 0) lines.Add(new StagedTransaction(l.Id, l.On, minor, l.In ? "income" : "expense", l.Currency, l.Name, l.Text, l.Iban));
        return new FetchResult(lines, Balance: reading.Balance is { } b && Minor(b.Amount) is { } now ? new FetchedBalance(now, b.Currency) : null, ValidUntil: reading.ValidUntil);
    }

    internal static long? Minor(string text) =>
        decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) && Math.Abs(amount) < 1_000_000_000_000m
            ? (long)Math.Round(amount * 100, MidpointRounding.AwayFromZero) : null;
}

/// <summary>Puts the accounts that are due into the queue: twice a day, because many banks answer only about four times when nobody is there.</summary>
public sealed class BankSchedule(NpgsqlDataSource data, ILogger<BankSchedule> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try { await RunOnceAsync(stop); }
            catch (Exception e) when (!stop.IsCancellationRequested) { log.LogError("Bank accounts could not be put into the queue: {Kind}", e.GetType().Name); }
            try { await Task.Delay(TimeSpan.FromSeconds(20), stop); }
            catch (OperationCanceledException) { return; }
        }
    }

    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        await using var cmd = data.CreateCommand("""
            with due as (
              update app.integration_connections c set next_sync_at = now() + interval '12 hours'
              where c.next_sync_at <= now() and c.status in ('pending', 'active') and c.account_id is not null
                and exists (select 1 from app.users u where u.id = c.user_id and u.status = 'active')
              returning c.id)
            insert into app.jobs (kind, payload) select 'integration.sync', jsonb_build_object('connectionId', id) from due
            """);
        return await cmd.ExecuteNonQueryAsync(ct);
    }
}
