using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Ctrack.ReceiptAgent;

// Reads the receipts of make_receipts.py with the real model in one variant and writes the rows of two Markdown tables.
//   Ctrack.ReceiptBench <folder with the photos> <agent.json of a bundle> <variant, 0 to 7> <summary.md> <details.md>

if (PdfWorker.Run(args) is { } pdfExitCode) return pdfExitCode; // this start only opens a PDF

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

var (folder, agentJson, number) = (args[0], args[1], int.Parse(args[2], CultureInfo.InvariantCulture));
const int pdfs = 6, pdfsWithoutText = 7;
var pdf = number >= pdfs;
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
var receipts = JsonSerializer.Deserialize<List<Expected>>(File.ReadAllText(Path.Combine(folder, pdf ? "expected-pdf.json" : "expected.json")), json)!;
(string Name, int Side, PrepSteps Steps, string? Prompt)[] variants =
[
    ("1280, old question", 1280, PrepSteps.None, PromptBefore),
    ("1280, new question", 1280, PrepSteps.None, null),
    ("2048 only", 2048, PrepSteps.None, null),
    ("2048 + finding", 2048, PrepSteps.FindReceipt, null),
    ("2048 + finding + lighting", 2048, PrepSteps.All, null),
    ("1280 + finding + lighting (default)", 1280, PrepSteps.All, null),
    ("PDFs, picture and text (default)", 1280, PrepSteps.None, null),
    ("PDFs, picture only", 1280, PrepSteps.None, null),
];
var v = variants[number];

await using var llama = await LlamaServer.StartAsync(AgentConfig.Load(agentJson), Console.Out, CancellationToken.None);
using var http = new HttpClient(new RawAnswers()) { BaseAddress = llama.BaseAddress, Timeout = TimeSpan.FromMinutes(20) };
var details = new StringBuilder();
IReceiptModel model = new LlamaReceiptModel(http, v.Prompt);
if (number == pdfsWithoutText) model = new WithoutText(model);
var scores = new List<Score>();
foreach (var receipt in receipts)
{
    var watch = Stopwatch.StartNew();
    var file = await File.ReadAllBytesAsync(Path.Combine(folder, receipt.File));
    // Of a PDF only the whole way from the file to the result is measured.
    var photo = pdf ? null : ImagePrep.Prepare(file, "image/jpeg", v.Side, v.Steps);
    var prepared = watch.Elapsed;
    ReceiptResult result;
    try
    {
        result = photo is null
            ? await ReceiptReader.ReadAsync(model, file, PdfPages.ContentType, v.Side, today, CancellationToken.None, Console.Out)
            : await model.ReadAsync(photo.Jpeg, null, CancellationToken.None);
    }
    catch (JsonException ex) // an answer cut off in the middle
    {
        Console.WriteLine($"{v.Name} {receipt.File}: {ex.GetType().Name}");
        result = new ReceiptResult(null, null, null, null, []);
    }
    var date = photo is null ? result.PurchasedOn : await ReceiptReader.DateAsync(model, photo, result.PurchasedOn, today, CancellationToken.None);
    var score = Judge(receipt, result, date, watch.Elapsed.TotalSeconds);
    scores.Add(score);
    Console.WriteLine($"{v.Name} {receipt.File} (prepared in {prepared.TotalSeconds:0.0} s, {score.Seconds:0} s): {JsonSerializer.Serialize(result, json)}");
    details.AppendLine(CultureInfo.InvariantCulture, $"| {v.Name} | {receipt.File} | {(photo?.Code is null ? "–" : "read")} | {Yes(score.Store)} | {Yes(score.ModelDate)} | {Yes(score.FinalDate)} | {Yes(score.Total)} | {score.Lines}/{receipt.Lines.Count} | {score.Quantities}/{receipt.Lines.Count} | {score.Extra} | {score.Seconds:0} |");
}
var (n, lines) = (receipts.Count, receipts.Sum(r => r.Lines.Count));
await File.WriteAllTextAsync(args[3], string.Create(CultureInfo.InvariantCulture, $"| {v.Name} | {scores.Count(s => s.Store)}/{n} | {scores.Count(s => s.ModelDate)}/{n} | {scores.Count(s => s.FinalDate)}/{n} | {scores.Count(s => s.Total)}/{n} | {scores.Sum(s => s.Lines)}/{lines} | {scores.Sum(s => s.Quantities)}/{lines} | {scores.Sum(s => s.Extra)} | {scores.Average(s => s.Seconds):0} |\n"));
await File.WriteAllTextAsync(args[4], details.ToString());
return 0;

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

/// <summary>As if the PDFs held only pictures.</summary>
internal sealed class WithoutText(IReceiptModel model) : IReceiptModel
{
    public Task<ReceiptResult> ReadAsync(byte[] jpeg, string? text, CancellationToken ct) => model.ReadAsync(jpeg, null, ct);
    public Task<DateOnly?> ReadDateAsync(byte[] jpeg, CancellationToken ct) => model.ReadDateAsync(jpeg, ct);
}

// The start of each answer as the model gave it: store, date, currency, total.
internal sealed class RawAnswers() : DelegatingHandler(new HttpClientHandler())
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var response = await base.SendAsync(request, ct);
        await response.Content.LoadIntoBufferAsync(ct);
        var answer = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct)).RootElement;
        if (answer.TryGetProperty("choices", out var c)) Console.WriteLine("answer: " + new string([.. c[0].GetProperty("message").GetProperty("content").GetString()!.ReplaceLineEndings(" ").Take(200)]));
        return response;
    }
}

internal sealed record ExpectedLine(string Text, decimal Qty, long TotalMinor);
internal sealed record Expected(string File, string Store, DateOnly Date, long TotalMinor, List<ExpectedLine> Lines);
internal sealed record Score(bool Store, bool ModelDate, bool FinalDate, bool Total, int Lines, int Quantities, int Extra, double Seconds);
