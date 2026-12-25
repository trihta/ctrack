using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace Ctrack.Worker;

/// <summary>
/// Rates for the currencies that the European Central Bank doesn't publish, such as the dirham: from Frankfurter, which collects them from
/// central banks (https://frankfurter.dev, open source). The bank's own rates always come first (<see cref="ExchangeRates"/>). Every
/// currency is asked for, so nothing says which ones are used here. What was loaded once stays: only the last days are asked for again.
/// </summary>
public sealed class MoreRates(NpgsqlDataSource data, HttpClient http, string address, ILogger<MoreRates> log) : BackgroundService
{
    public const string Usual = "https://api.frankfurter.dev";
    private const int MaxBytes = 60 << 20, Years = 5;

    private sealed record Row([property: JsonPropertyName("date")] DateOnly On, [property: JsonPropertyName("base")] string Base,
        [property: JsonPropertyName("quote")] string Quote, [property: JsonPropertyName("rate")] decimal Rate);

    /// <summary>How many rates were new or corrected; null: the bank's have to be there first, or this would load those too.</summary>
    public async Task<int?> RunOnceAsync(CancellationToken stop)
    {
        await using (var any = data.CreateCommand("select exists (select 1 from app.exchange_rates where source = 'ecb')"))
            if (await any.ExecuteScalarAsync(stop) is not true) return null;
        await using var newest = data.CreateCommand("select max(on_date) from app.exchange_rates where source = 'frankfurter'");
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var from = await newest.ExecuteScalarAsync(stop) is DateOnly last ? last.AddDays(-7) : new DateOnly(today.Year - Years, 1, 1);
        var saved = 0;
        // A year at a time, the oldest first: what was loaded counts, also when the rest fails.
        while (from <= today)
        {
            var to = new DateOnly(from.Year, 12, 31) is var end && end < today ? end : today;
            saved += await SaveAsync(await LoadAsync(from, to, stop), today, stop);
            from = to.AddDays(1);
        }
        return saved;
    }

    private async Task<Row[]> LoadAsync(DateOnly from, DateOnly to, CancellationToken stop)
    {
        // The whole answer: the client's own limit ends with the headers.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(TimeSpan.FromMinutes(5));
        using var response = await http.GetAsync($"{address.TrimEnd('/')}/v2/rates?base=EUR&from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}", HttpCompletionOption.ResponseHeadersRead, limit.Token);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(MaxBytes, limit.Token);
        var rows = await response.Content.ReadFromJsonAsync<Row[]>(limit.Token) ?? [];
        // It has metals and other things too, which are no currencies here.
        var good = rows.Where(r => r is { Base: "EUR", Quote.Length: 3, Rate: > 0 } && r.On >= from && r.On <= to).ToArray();
        return good.Length > 0 ? good : throw new InvalidDataException("No rates in the answer");
    }

    private async Task<int> SaveAsync(Row[] rows, DateOnly today, CancellationToken stop)
    {
        // Only known currencies, and not for days that the bank covers: its rate counts until it has been silent for a month.
        await using var cmd = data.CreateCommand("""
            insert into app.exchange_rates (currency, on_date, per_euro, source)
            select distinct on (x.currency, x.on_date) x.currency, x.on_date, x.rate, 'frankfurter'
            from unnest(@c, @d, @r) x(currency, on_date, rate) join app.currencies k on k.code = x.currency
            left join (select currency, min(on_date) as first, max(on_date) as last from app.exchange_rates where source = 'ecb' group by currency) b on b.currency = x.currency
            where x.currency <> 'EUR' and x.on_date <= @today and (b.last is null or x.on_date < b.first or x.on_date > b.last + 30)
            on conflict (currency, on_date) do update set per_euro = excluded.per_euro where exchange_rates.source = 'frankfurter' and exchange_rates.per_euro <> excluded.per_euro
            """);
        cmd.CommandTimeout = 300;
        cmd.Parameters.Add(new NpgsqlParameter("c", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = rows.Select(r => r.Quote).ToArray() });
        cmd.Parameters.Add(new NpgsqlParameter("d", NpgsqlDbType.Array | NpgsqlDbType.Date) { Value = rows.Select(r => r.On).ToArray() });
        cmd.Parameters.Add(new NpgsqlParameter("r", NpgsqlDbType.Array | NpgsqlDbType.Numeric) { Value = rows.Select(r => r.Rate).ToArray() });
        cmd.Parameters.Add(new NpgsqlParameter("today", NpgsqlDbType.Date) { Value = today });
        return await cmd.ExecuteNonQueryAsync(stop);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (address == "off") return;
        var failures = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            var wait = TimeSpan.FromHours(12);
            try
            {
                var n = await RunOnceAsync(stoppingToken);
                failures = 0;
                if (n is null) wait = TimeSpan.FromMinutes(1);
                else if (n > 0) log.LogInformation("Exchange rates of other central banks: {Count} new", n);
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                // The rates there are go on being used, with their date.
                wait = TimeSpan.FromHours(Math.Min(24, Math.Pow(2, failures++)));
                log.LogWarning("Exchange rates of other central banks could not be loaded ({Kind}); trying again in {Hours} h", e.GetType().Name, wait.TotalHours);
            }
            try { await Task.Delay(wait, stoppingToken); } catch (OperationCanceledException) { return; }
        }
    }
}
