using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace Ctrack.Worker;

public sealed record ReadLine(string Text, decimal Qty, long TotalMinor);
public sealed record ReadReceipt(string? Store, DateOnly? PurchasedOn, long? TotalMinor, string? Currency, IReadOnlyList<ReadLine> Lines);

/// <summary>An OCR provider that turns a receipt image into store, date, total and lines.</summary>
public interface IReceiptReader
{
    string Id { get; }
    Task<ReadReceipt> ReadAsync(byte[] image, string contentType, CancellationToken ct);
}

/// <summary>
/// Job "receipt.scan" with payload {"scanId": "..."}: reads the uploaded image with the configured
/// reader and stores the result for the user to review. The worker never applies a scan itself.
/// </summary>
public sealed class ReceiptScanJob(NpgsqlDataSource data, IEnumerable<IReceiptReader> readers, ILogger<ReceiptScanJob> log) : IJobHandler
{
    private static readonly JsonSerializerOptions Camel = new(JsonSerializerDefaults.Web);

    public string Kind => "receipt.scan";

    public async Task HandleAsync(JsonElement payload, CancellationToken ct)
    {
        var scanId = payload.GetProperty("scanId").GetGuid();

        byte[] image;
        string contentType;
        await using (var load = data.CreateCommand("select content_type, image, status from app.receipt_scans where id = @id"))
        {
            load.Parameters.AddWithValue("id", scanId);
            await using var r = await load.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) { log.LogInformation("Scan {Id} no longer exists", scanId); return; }
            var status = r.GetString(2);
            if (status is "read" or "applied") return; // already done (duplicate job)
            contentType = r.GetString(0);
            image = r.GetFieldValue<byte[]>(1);
        }

        var reader = readers.FirstOrDefault();
        if (reader is null)
        {
            await SetAsync(scanId, "failed", null, null, "This server has no receipt reader. Select a receipt agent under Settings, Agent - OCR, then read the receipt again.", ct);
            return; // nothing to retry until an admin configures a reader
        }

        await SetAsync(scanId, "reading", reader.Id, null, null, ct);
        try
        {
            var result = await reader.ReadAsync(image, contentType, ct);
            var json = JsonSerializer.Serialize(new
            {
                store = result.Store,
                purchasedOn = result.PurchasedOn,
                totalMinor = result.TotalMinor,
                currency = result.Currency,
                lines = result.Lines.Select(l => new { text = l.Text, qty = l.Qty, totalMinor = l.TotalMinor }),
            }, Camel);
            await SetAsync(scanId, "read", reader.Id, json, null, ct);
            log.LogInformation("Scan {Id} read by {Reader}: {Lines} lines", scanId, reader.Id, result.Lines.Count);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            await SetAsync(scanId, "failed", reader.Id, null, ex.Message, CancellationToken.None);
            throw; // the job queue retries with backoff; a later success overwrites the failure
        }
    }

    private async Task SetAsync(Guid id, string status, string? reader, string? resultJson, string? error, CancellationToken ct)
    {
        await using var cmd = data.CreateCommand("""
            update app.receipt_scans
            set status = @s, reader = coalesce(@reader, reader), result = coalesce(@result::jsonb, result), error = @error,
                read_at = case when @s = 'read' then now() else read_at end
            where id = @id
            """);
        cmd.Parameters.AddWithValue("s", status);
        cmd.Parameters.Add(new NpgsqlParameter("reader", NpgsqlDbType.Text) { Value = (object?)reader ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("result", NpgsqlDbType.Text) { Value = (object?)resultJson ?? DBNull.Value });
        cmd.Parameters.Add(new NpgsqlParameter("error", NpgsqlDbType.Text) { Value = (object?)error ?? DBNull.Value });
        cmd.Parameters.AddWithValue("id", id);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}

/// <summary>
/// Azure AI Document Intelligence, prebuilt receipt model (REST API 2024-11-30).
/// Configure Receipts:Azure:Endpoint (https://&lt;name&gt;.cognitiveservices.azure.com) and Receipts:Azure:Key.
/// Choose an EU region (e.g. West Europe) so receipts stay in the EU. The free tier covers 500 pages a month.
/// </summary>
public sealed class AzureReceiptReader(HttpClient http, IConfiguration config, ILogger<AzureReceiptReader> log) : IReceiptReader
{
    public string Id => "azure-document-intelligence";

    public async Task<ReadReceipt> ReadAsync(byte[] image, string contentType, CancellationToken ct)
    {
        var endpoint = (config["Receipts:Azure:Endpoint"] ?? throw new InvalidOperationException("Receipts:Azure:Endpoint is not set")).TrimEnd('/');
        var key = config["Receipts:Azure:Key"] ?? throw new InvalidOperationException("Receipts:Azure:Key is not set");

        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"{endpoint}/documentintelligence/documentModels/prebuilt-receipt:analyze?api-version=2024-11-30");
        request.Headers.Add("Ocp-Apim-Subscription-Key", key);
        request.Content = new ByteArrayContent(image);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);

        using var submitted = await http.SendAsync(request, ct);
        if (!submitted.IsSuccessStatusCode)
            throw new HttpRequestException($"Document Intelligence refused the receipt: {(int)submitted.StatusCode}");
        var operation = submitted.Headers.TryGetValues("Operation-Location", out var values) ? values.First()
            : throw new HttpRequestException("Document Intelligence returned no Operation-Location");

        for (var attempt = 0; attempt < 30; attempt++)
        {
            await Task.Delay(TimeSpan.FromSeconds(attempt == 0 ? 1 : 2), ct);
            using var poll = new HttpRequestMessage(HttpMethod.Get, operation);
            poll.Headers.Add("Ocp-Apim-Subscription-Key", key);
            using var response = await http.SendAsync(poll, ct);
            response.EnsureSuccessStatusCode();
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            var status = body.GetProperty("status").GetString();
            if (status == "succeeded") return Parse(body);
            if (status == "failed") throw new HttpRequestException("Document Intelligence could not read the receipt");
        }
        log.LogWarning("Document Intelligence timed out");
        throw new TimeoutException("Reading the receipt took too long");
    }

    /// <summary>Maps analyzeResult.documents[0].fields to a ReadReceipt.</summary>
    public static ReadReceipt Parse(JsonElement body)
    {
        var docs = body.GetProperty("analyzeResult").GetProperty("documents");
        if (docs.GetArrayLength() == 0) return new ReadReceipt(null, null, null, null, []);
        var f = docs[0].GetProperty("fields");

        var lines = new List<ReadLine>();
        if (f.TryGetProperty("Items", out var items) && items.TryGetProperty("valueArray", out var array))
        {
            foreach (var it in array.EnumerateArray())
            {
                if (!it.TryGetProperty("valueObject", out var o)) continue;
                var text = Str(o, "Description");
                var total = Money(o, "TotalPrice") ?? (Money(o, "Price") is { } price ? (long?)Math.Round(price * (Num(o, "Quantity") ?? 1m)) : null);
                if (string.IsNullOrWhiteSpace(text) || total is null) continue;
                lines.Add(new ReadLine(text.Trim(), Num(o, "Quantity") is { } q and > 0 ? q : 1m, total.Value));
            }
        }

        DateOnly? date = f.TryGetProperty("TransactionDate", out var d) && d.TryGetProperty("valueDate", out var vd)
                         && DateOnly.TryParseExact(vd.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed : null;
        string? currency = f.TryGetProperty("Total", out var t) && t.TryGetProperty("valueCurrency", out var vc)
                           && vc.TryGetProperty("currencyCode", out var cc) ? cc.GetString() : null;

        return new ReadReceipt(Str(f, "MerchantName"), date, Money(f, "Total"), currency, lines);
    }

    private static string? Str(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) ? (v.TryGetProperty("valueString", out var s) ? s.GetString()
            : v.TryGetProperty("content", out var c) ? c.GetString() : null) : null;

    private static decimal? Num(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.TryGetProperty("valueNumber", out var n) ? n.GetDecimal() : null;

    /// <summary>Currency field → minor units (cents).</summary>
    private static long? Money(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.TryGetProperty("valueCurrency", out var c) && c.TryGetProperty("amount", out var a)
            ? (long)Math.Round(a.GetDecimal() * 100m, MidpointRounding.AwayFromZero)
            : o.TryGetProperty(name, out var v2) && v2.TryGetProperty("valueNumber", out var n)
                ? (long)Math.Round(n.GetDecimal() * 100m, MidpointRounding.AwayFromZero) : null;
}
