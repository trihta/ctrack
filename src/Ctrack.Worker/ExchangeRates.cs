using System.Globalization;
using System.IO.Compression;
using System.Net;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace Ctrack.Worker;

public sealed record DayRate(string Currency, DateOnly On, decimal PerEuro);

/// <summary>
/// Loads the European Central Bank's reference rates: everything since 1999 the first time, then what is new. One public file for
/// everybody; nothing about the users or their currencies is sent. Asks every six hours, and gets an answer only when the file changed.
/// </summary>
public sealed class ExchangeRates(NpgsqlDataSource data, HttpClient http, ILogger<ExchangeRates> log) : BackgroundService
{
    public const string Url = "https://www.ecb.europa.eu/stats/eurofxref/eurofxref-hist.zip";
    private const int MaxZipBytes = 10 << 20, MaxCsvBytes = 50 << 20;
    private DateTimeOffset? _changed;

    /// <summary>How many rates were new or corrected.</summary>
    public async Task<int> RunOnceAsync(CancellationToken stop)
    {
        // The whole run: the client's own limit ends with the headers, and a download that stalls would hold this up for good.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(TimeSpan.FromMinutes(5));
        var ct = limit.Token;
        using var request = new HttpRequestMessage(HttpMethod.Get, Url);
        request.Headers.IfModifiedSince = _changed;
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.NotModified) return 0;
        response.EnsureSuccessStatusCode();
        using var buffer = new MemoryStream();
        await CopyAsync(await response.Content.ReadAsStreamAsync(ct), buffer, MaxZipBytes, ct);
        using var zip = new ZipArchive(buffer);
        var file = zip.Entries.FirstOrDefault(e => e.Name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)) ?? throw new InvalidDataException("No table in the file");
        using var csv = new MemoryStream();
        await using (var packed = file.Open()) await CopyAsync(packed, csv, MaxCsvBytes, ct);
        csv.Position = 0;
        var rates = Parse(new StreamReader(csv));
        if (rates.Count == 0) throw new InvalidDataException("No rates in the file");
        var saved = await SaveAsync(rates, ct);
        _changed = response.Content.Headers.LastModified; // only now: a failed run asks for the file again
        return saved;
    }

    /// <summary>
    /// "Date,USD,JPY,…" and a line per day; "N/A" where a currency had no rate. A line that can't be understood makes the whole file
    /// invalid: half of it, or a number read wrongly, would be worse than yesterday's rates.
    /// </summary>
    public static List<DayRate> Parse(TextReader csv)
    {
        var head = csv.ReadLine()?.Split(',').Select(x => x.Trim()).ToArray() ?? [];
        if (head.Length < 2 || head[0] != "Date") throw new InvalidDataException("Not a table of rates");
        var rates = new List<DayRate>();
        var last = new Dictionary<string, decimal>();
        var columns = Array.FindLastIndex(head, h => h.Length > 0) + 1;
        var tomorrow = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1);
        while (csv.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var cells = line.Split(',');
            if (!DateOnly.TryParseExact(cells[0].Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var on)) throw new InvalidDataException("A line without a date");
            if (on > tomorrow) throw new InvalidDataException("A day that is still to come");
            if (cells.Length < columns) throw new InvalidDataException("A line that was cut off");
            for (var i = 1; i < columns; i++)
            {
                var cell = cells[i].Trim();
                if (head[i].Length != 3 || cell is "" or "N/A") continue;
                if (!decimal.TryParse(cell, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var rate) || rate <= 0) throw new InvalidDataException("A rate that is not a number");
                // No currency has moved like this from one published day to the next; a shifted comma does.
                if (last.TryGetValue(head[i], out var before) && (rate > before * 5 || rate < before / 5)) throw new InvalidDataException("A rate that cannot be right");
                last[head[i]] = rate;
                rates.Add(new DayRate(head[i], on, rate));
            }
        }
        return rates;
    }

    private async Task<int> SaveAsync(List<DayRate> rates, CancellationToken ct)
    {
        // Currencies that Talerino doesn't offer (the Slovenian tolar, for example) are left out.
        await using var cmd = data.CreateCommand("""
            insert into app.exchange_rates (currency, on_date, per_euro)
            select x.currency, x.on_date, x.rate from unnest(@c, @d, @r) x(currency, on_date, rate) join app.currencies k on k.code = x.currency
            on conflict (currency, on_date) do update set per_euro = excluded.per_euro, source = 'ecb' where exchange_rates.per_euro <> excluded.per_euro or exchange_rates.source <> 'ecb'
            """);
        cmd.CommandTimeout = 300;
        cmd.Parameters.Add(new NpgsqlParameter("c", NpgsqlDbType.Array | NpgsqlDbType.Text) { Value = rates.Select(r => r.Currency).ToArray() });
        cmd.Parameters.Add(new NpgsqlParameter("d", NpgsqlDbType.Array | NpgsqlDbType.Date) { Value = rates.Select(r => r.On).ToArray() });
        cmd.Parameters.Add(new NpgsqlParameter("r", NpgsqlDbType.Array | NpgsqlDbType.Numeric) { Value = rates.Select(r => r.PerEuro).ToArray() });
        var saved = await cmd.ExecuteNonQueryAsync(ct);
        await using var any = data.CreateCommand("select exists (select 1 from app.exchange_rates)");
        return await any.ExecuteScalarAsync(ct) is true ? saved : throw new InvalidDataException("None of the currencies is known");
    }

    private static async Task CopyAsync(Stream from, Stream to, int max, CancellationToken ct)
    {
        var buffer = new byte[81920];
        var total = 0;
        for (int n; (n = await from.ReadAsync(buffer, ct)) > 0;)
        {
            if ((total += n) > max) throw new InvalidDataException("The file is far too large");
            await to.WriteAsync(buffer.AsMemory(0, n), ct);
        }
        to.Position = 0;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var failures = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            var wait = TimeSpan.FromHours(6);
            try
            {
                var n = await RunOnceAsync(stoppingToken);
                failures = 0;
                if (n > 0) log.LogInformation("Exchange rates: {Count} new", n);
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                // Yesterday's rates go on being used, with their date.
                wait = TimeSpan.FromHours(Math.Min(24, Math.Pow(2, failures++)));
                log.LogWarning("Exchange rates could not be loaded ({Kind}); trying again in {Hours} h", e.GetType().Name, wait.TotalHours);
            }
            try { await Task.Delay(wait, stoppingToken); } catch (OperationCanceledException) { return; }
        }
    }
}
