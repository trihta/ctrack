using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Ctrack.ReceiptAgent;

public interface IReceiptModel
{
    Task<ReceiptResult> ReadAsync(byte[] jpeg, CancellationToken ct);
}

/// <summary>
/// Reads a receipt with a local vision model behind an OpenAI-compatible chat API (the bundled
/// llama-server). The answer is constrained to a JSON schema, then converted to minor units.
/// </summary>
public sealed class LlamaReceiptModel(HttpClient http) : IReceiptModel
{
    public const string Prompt = """
        Read this shop receipt. Return JSON only, with:
        - store: the shop or company name at the top
        - date: purchase date as YYYY-MM-DD, or null
        - currency: ISO code such as EUR, or null
        - total: the amount paid (often after "ZA PLAČILO", "SKUPAJ", "TOTAL"), as a number with a dot for decimals
        - lines: one entry per purchased item, in order, with text (as printed), qty (default 1) and total (the line amount)
        Do not include subtotals, VAT/DDV summary rows, payment, change or loyalty lines as items.
        Use numbers with a dot as decimal separator, e.g. 2.59, never 2,59.
        """;

    private static readonly JsonObject Schema = JsonNode.Parse("""
        {
          "type": "object",
          "properties": {
            "store": { "type": ["string", "null"] },
            "date": { "type": ["string", "null"] },
            "currency": { "type": ["string", "null"] },
            "total": { "type": ["number", "null"] },
            "lines": {
              "type": "array",
              "items": {
                "type": "object",
                "properties": {
                  "text": { "type": "string" },
                  "qty": { "type": "number" },
                  "total": { "type": "number" }
                },
                "required": ["text", "qty", "total"]
              }
            }
          },
          "required": ["store", "date", "currency", "total", "lines"]
        }
        """)!.AsObject();

    public async Task<ReceiptResult> ReadAsync(byte[] jpeg, CancellationToken ct)
    {
        var withSchema = Request(jpeg, constrained: true);
        using var response = await http.PostAsJsonAsync("v1/chat/completions", withSchema, ct);
        HttpResponseMessage final = response;
        HttpResponseMessage? retry = null;
        if (response.StatusCode == HttpStatusCode.BadRequest)
        {
            // Older servers may not support json_schema; ask again without the constraint.
            retry = await http.PostAsJsonAsync("v1/chat/completions", Request(jpeg, constrained: false), ct);
            final = retry;
        }
        try
        {
            final.EnsureSuccessStatusCode();
            var body = await final.Content.ReadFromJsonAsync<JsonElement>(ct);
            var content = body.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "";
            return Parse(content);
        }
        finally
        {
            retry?.Dispose();
        }
    }

    private static JsonObject Request(byte[] jpeg, bool constrained)
    {
        var request = new JsonObject
        {
            ["temperature"] = 0,
            ["max_tokens"] = 2048,
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "system", ["content"] = "You extract data from shop receipts and answer with JSON only." },
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray
                    {
                        new JsonObject { ["type"] = "text", ["text"] = Prompt },
                        new JsonObject
                        {
                            ["type"] = "image_url",
                            ["image_url"] = new JsonObject { ["url"] = "data:image/jpeg;base64," + Convert.ToBase64String(jpeg) },
                        },
                    },
                },
            },
        };
        if (constrained)
        {
            request["response_format"] = new JsonObject
            {
                ["type"] = "json_schema",
                ["json_schema"] = new JsonObject { ["name"] = "receipt", ["schema"] = Schema.DeepClone() },
            };
        }
        return request;
    }

    /// <summary>Turns the model's JSON (possibly wrapped in prose or a code fence) into a result in minor units.</summary>
    public static ReceiptResult Parse(string content)
    {
        var start = content.IndexOf('{');
        var end = content.LastIndexOf('}');
        if (start < 0 || end <= start) throw new FormatException("The model did not answer with JSON.");
        using var doc = JsonDocument.Parse(content[start..(end + 1)]);
        var root = doc.RootElement;

        var lines = new List<ResultLine>();
        if (root.TryGetProperty("lines", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var l in arr.EnumerateArray())
            {
                var text = Str(l, "text");
                var total = Minor(l, "total");
                if (string.IsNullOrWhiteSpace(text) || total is null) continue;
                var qty = Num(l, "qty") is { } q and > 0 ? q : 1m;
                lines.Add(new ResultLine(text.Trim(), qty, total.Value));
            }
        }

        var currency = Str(root, "currency")?.Trim().ToUpperInvariant();
        if (currency is "€") currency = "EUR";
        return new ReceiptResult(
            Str(root, "store")?.Trim(),
            Date(Str(root, "date")),
            Minor(root, "total"),
            currency is { Length: 3 } ? currency : null,
            lines);
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static decimal? Num(JsonElement e, string name)
    {
        if (!e.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number) return v.GetDecimal();
        if (v.ValueKind == JsonValueKind.String)
        {
            // Tolerate "2,59" and "1.234,56" in case the model ignores the instruction.
            var s = (v.GetString() ?? "").Replace("€", "").Replace("EUR", "").Trim();
            if (s.Contains(',') && s.Contains('.')) s = s.Replace(".", "");
            s = s.Replace(',', '.');
            if (decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) return d;
        }
        return null;
    }

    private static long? Minor(JsonElement e, string name) =>
        Num(e, name) is { } d ? (long)Math.Round(d * 100m, MidpointRounding.AwayFromZero) : null;

    private static DateOnly? Date(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        string[] formats = ["yyyy-MM-dd", "dd.MM.yyyy", "d.M.yyyy", "dd.MM.yy", "dd/MM/yyyy"];
        return DateOnly.TryParseExact(s.Trim(), formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
    }
}
