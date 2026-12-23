using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;

namespace Ctrack.Worker;

/// <summary>
/// Job "barcode.lookup" with payload {"barcode": "3838..."}: fetches public product data from
/// Open Food Facts into app.barcode_cache. Only the barcode is sent; no user data leaves the server.
/// </summary>
public sealed partial class BarcodeLookupJob(NpgsqlDataSource data, HttpClient http, ILogger<BarcodeLookupJob> log) : IJobHandler
{
    public string Kind => "barcode.lookup";

    [GeneratedRegex(@"^\d{8,14}$")]
    private static partial Regex BarcodePattern();

    public async Task HandleAsync(JsonElement payload, CancellationToken ct)
    {
        var barcode = payload.GetProperty("barcode").GetString() ?? "";
        if (!BarcodePattern().IsMatch(barcode)) throw new ArgumentException("Invalid barcode");

        await using (var cached = data.CreateCommand("select 1 from app.barcode_cache where barcode = @b"))
        {
            cached.Parameters.AddWithValue("b", barcode);
            if (await cached.ExecuteScalarAsync(ct) is not null) return;   // looked up already (duplicate job)
        }

        var url = $"https://world.openfoodfacts.org/api/v2/product/{barcode}.json?fields=product_name,brands,categories_tags,quantity";
        using var response = await http.GetAsync(url, ct);
        var found = false;
        string? name = null, brand = null, category = null, quantity = null;
        if (response.IsSuccessStatusCode)
        {
            var json = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
            if (json.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.Number && status.GetInt32() == 1
                && json.TryGetProperty("product", out var product))
            {
                found = true;
                name = Text(product, "product_name");
                brand = Text(product, "brands")?.Split(',')[0].Trim();
                quantity = Text(product, "quantity");
                if (product.TryGetProperty("categories_tags", out var tags) && tags.ValueKind == JsonValueKind.Array && tags.GetArrayLength() > 0)
                    category = tags[tags.GetArrayLength() - 1].GetString()?.Split(':').Last().Replace('-', ' ');
            }
        }
        else if ((int)response.StatusCode != 404)
        {
            response.EnsureSuccessStatusCode();   // retry later on server errors
        }

        await using var save = data.CreateCommand("""
            insert into app.barcode_cache (barcode, found, name, brand, category, quantity)
            values (@b, @found, @name, @brand, @category, @quantity)
            on conflict (barcode) do update set found = excluded.found, name = excluded.name, brand = excluded.brand,
                category = excluded.category, quantity = excluded.quantity, fetched_at = now()
            """);
        save.Parameters.AddWithValue("b", barcode);
        save.Parameters.AddWithValue("found", found);
        save.Parameters.Add(new NpgsqlParameter("name", NpgsqlDbType.Text) { Value = (object?)name ?? DBNull.Value });
        save.Parameters.Add(new NpgsqlParameter("brand", NpgsqlDbType.Text) { Value = (object?)brand ?? DBNull.Value });
        save.Parameters.Add(new NpgsqlParameter("category", NpgsqlDbType.Text) { Value = (object?)category ?? DBNull.Value });
        save.Parameters.Add(new NpgsqlParameter("quantity", NpgsqlDbType.Text) { Value = (object?)quantity ?? DBNull.Value });
        await save.ExecuteNonQueryAsync(ct);
        log.LogInformation("Barcode lookup: {Result}", found ? "found" : "not found"); // not which one: it tells what someone bought
    }

    private static string? Text(JsonElement e, string property) =>
        e.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s.Length > 300 ? s[..300] : s : null;
}
