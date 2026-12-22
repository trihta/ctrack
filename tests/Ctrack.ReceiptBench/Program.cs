using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Ctrack.ReceiptAgent;

// Reads the receipts of make_receipts.py with the real model, once per variant, and writes a Markdown table.
//   Ctrack.ReceiptBench <folder with the photos> <agent.json of a bundle> <table.md>

const string PromptBefore = """
    Read this shop receipt. Return JSON only, with:
    - store: the shop or company name at the top
    - date: purchase date as YYYY-MM-DD, or null
    - currency: ISO code such as EUR, or null
    - total: the amount paid (often after "ZA PLAČILO", "SKUPAJ", "TOTAL"), as a number with a dot for decimals
    - lines: one entry per purchased item, in order, with text (as printed), qty (default 1) and total (the line amount)
    Do not include subtotals, VAT/DDV summary rows, payment, change or loyalty lines as items.
    Use numbers with a dot as decimal separator, e.g. 2.59, never 2,59.
    """;
var today = new DateOnly(2026, 12, 22); // the day the made-up receipts are read

var (folder, agentJson, table) = (args[0], args[1], args[2]);
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
var receipts = JsonSerializer.Deserialize<List<Expected>>(File.ReadAllText(Path.Combine(folder, "expected.json")), json)!;
(string Name, int Side, PrepSteps Steps, string? Prompt)[] variants =
[
    ("1280, as in 0.2.0", 1280, PrepSteps.None, PromptBefore),
    ("1280, new prompt", 1280, PrepSteps.None, null),
    ("2048 only", 2048, PrepSteps.None, null),
    ("2048 + finding", 2048, PrepSteps.FindReceipt, null),
    ("2048 + finding + lighting", 2048, PrepSteps.All, null),
];

Console.WriteLine(OpenCvSharp.Cv2.GetBuildInformation()); // TEMPORARY
await using var llama = await LlamaServer.StartAsync(AgentConfig.Load(agentJson), Console.Out, CancellationToken.None);
using var http = new HttpClient { BaseAddress = llama.BaseAddress, Timeout = TimeSpan.FromMinutes(20) };
var summary = new StringBuilder("""
    ## Made-up receipts read by the real model

    Right answers. *Date, model*: the model's own first answer; *date, final*: after the fiscal code and the second question.

    | Variant | Store | Date, model | Date, final | Total | Lines | Quantities | Extra lines | Seconds per receipt |
    |---|---|---|---|---|---|---|---|---|

    """);
var details = new StringBuilder("\n| Variant | Receipt | Fiscal code | Store | Date, model | Date, final | Total | Lines | Quantities | Extra lines | Seconds |\n|---|---|---|---|---|---|---|---|---|---|---|\n");
foreach (var v in variants)
{
    var model = new LlamaReceiptModel(http, v.Prompt);
    var scores = new List<Score>();
    foreach (var receipt in receipts)
    {
        var watch = Stopwatch.StartNew();
        var photo = ImagePrep.Prepare(await File.ReadAllBytesAsync(Path.Combine(folder, receipt.File)), "image/jpeg", v.Side, v.Steps);
        var prepared = watch.Elapsed;
        ReceiptResult result;
        try { result = await model.ReadAsync(photo.Jpeg, CancellationToken.None); }
        catch (Exception ex) when (ex is JsonException or FormatException) // an answer cut off in the middle
        {
            Console.WriteLine($"{v.Name} {receipt.File}: {ex.GetType().Name}");
            result = new ReceiptResult(null, null, null, null, []);
        }
        var date = await ReceiptReader.DateAsync(model, photo, result.PurchasedOn, today, CancellationToken.None);
        var score = Judge(receipt, result, date, watch.Elapsed.TotalSeconds);
        scores.Add(score);
        Console.WriteLine($"{v.Name} {receipt.File} (prepared in {prepared.TotalSeconds:0.0} s, {score.Seconds:0} s): {JsonSerializer.Serialize(result, json)}");
        details.AppendLine(CultureInfo.InvariantCulture, $"| {v.Name} | {receipt.File} | {(photo.Code is null ? "–" : "read")} | {Yes(score.Store)} | {Yes(score.ModelDate)} | {Yes(score.FinalDate)} | {Yes(score.Total)} | {score.Lines}/{receipt.Lines.Count} | {score.Quantities}/{receipt.Lines.Count} | {score.Extra} | {score.Seconds:0} |");
    }
    var (n, lines) = (receipts.Count, receipts.Sum(r => r.Lines.Count));
    summary.AppendLine(CultureInfo.InvariantCulture, $"| {v.Name} | {scores.Count(s => s.Store)}/{n} | {scores.Count(s => s.ModelDate)}/{n} | {scores.Count(s => s.FinalDate)}/{n} | {scores.Count(s => s.Total)}/{n} | {scores.Sum(s => s.Lines)}/{lines} | {scores.Sum(s => s.Quantities)}/{lines} | {scores.Sum(s => s.Extra)} | {scores.Average(s => s.Seconds):0} |");
}
await File.WriteAllTextAsync(table, summary.ToString() + details);
Console.WriteLine(summary.ToString() + details);

static string Yes(bool right) => right ? "yes" : "**no**";

// A line is right when an answer has its name (up to a few misread letters) and its amount; the quantity counts on its own.
static Score Judge(Expected expected, ReceiptResult result, DateOnly? date, double seconds)
{
    var left = result.Lines.ToList();
    var (lines, quantities) = (0, 0);
    foreach (var line in expected.Lines)
    {
        var match = left.Where(l => Alike(l.Text, line.Text)).OrderByDescending(l => l.TotalMinor == line.TotalMinor).ThenBy(l => Distance(Plain(l.Text), Plain(line.Text))).FirstOrDefault();
        if (match is null) continue;
        left.Remove(match);
        if (match.TotalMinor == line.TotalMinor) lines++;
        if (match.Qty == line.Qty) quantities++;
    }
    return new Score(Plain(result.Store ?? "") == Plain(expected.Store), result.PurchasedOn == expected.Date, date == expected.Date,
        result.TotalMinor == expected.TotalMinor, lines, quantities, left.Count, seconds);
}

static string Plain(string text) => string.Concat(text.ToUpperInvariant().Where(char.IsLetterOrDigit));

static bool Alike(string a, string b) => Plain(a).Contains(Plain(b)) || Distance(Plain(a), Plain(b)) <= Plain(b).Length / 3;

static int Distance(string a, string b)
{
    var row = Enumerable.Range(0, b.Length + 1).ToArray();
    for (var i = 1; i <= a.Length; i++)
    {
        var diagonal = row[0];
        row[0] = i;
        for (var j = 1; j <= b.Length; j++)
            (diagonal, row[j]) = (row[j], Math.Min(Math.Min(row[j], row[j - 1]) + 1, diagonal + (a[i - 1] == b[j - 1] ? 0 : 1)));
    }
    return row[^1];
}

internal sealed record ExpectedLine(string Text, decimal Qty, long TotalMinor);
internal sealed record Expected(string File, string Store, DateOnly Date, long TotalMinor, List<ExpectedLine> Lines);
internal sealed record Score(bool Store, bool ModelDate, bool FinalDate, bool Total, int Lines, int Quantities, int Extra, double Seconds);
