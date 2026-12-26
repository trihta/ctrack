using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ctrack.Core;
using Microsoft.AspNetCore.Authentication;
using Npgsql;
using NpgsqlTypes;
using static Ctrack.Api.Sql;

namespace Ctrack.Api;

/// <summary>
/// A server that shows Talerino to visitors (docs/demo.md). Each one gets an account of their own with made-up data, which is deleted after
/// Demo:Minutes. Off when that isn't set; the database refuses it where anybody else has an account.
/// </summary>
public static class Demo
{
    public static int? Minutes(IConfiguration config) => int.TryParse(config["Demo:Minutes"], out var m) && m is >= 5 and <= 1440 ? m : null;

    /// <summary>When a visitor's account goes; null for everybody else.</summary>
    public static async Task<DateTimeOffset?> EndsAsync(Db db, IConfiguration config, Guid user)
    {
        if (Minutes(config) is not { } minutes) return null;
        return await db.AsUserAsync(user, async (c, t) => await Cmd(c, t, "select app.demo_since()").ExecuteScalarAsync()) is DateTime since
            ? new DateTimeOffset(since, TimeSpan.Zero).AddMinutes(minutes) : null;
    }
}

/// <summary>
/// The made-up household. Everything is written as one of its two people, through the same row-level security as anybody's input: first the
/// visitor's own things and what they share, then what the second person adds. That one can't sign in.
/// </summary>
public static partial class SampleData
{
    [GeneratedRegex(@"\{\{(.*?)\|(.*?)\}\}")] private static partial Regex Words();

    /// <summary>A text in one language: {{English|Slovenian}} becomes one of the two.</summary>
    public static string In(string text, bool slovenian) => Words().Replace(text, slovenian ? "$2" : "$1");

    private static string Script(string name)
    {
        using var stream = typeof(SampleData).Assembly.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public static async Task FillAsync(Db db, FileVault vault, Guid visitor, string? language, CancellationToken ct)
    {
        var sl = language == "sl";
        var second = await db.AsUserAsync(visitor, async (c, t) =>
        {
            var id = (Guid)(await Cmd(c, t, "select app.demo_companion('Marco')").ExecuteScalarAsync())!;
            await Cmd(c, t, "select set_config('app.demo_second', @s, true)").P("s", id.ToString(), NpgsqlDbType.Text).ExecuteNonQueryAsync();
            await Cmd(c, t, In(Script("sample.sql"), sl)).ExecuteNonQueryAsync();
            await ReceiptsAsync(c, t, sl);
            return id;
        }, ct);
        await db.AsUserAsync(second, async (c, t) => { await Cmd(c, t, In(Script("sample-second.sql"), sl)).ExecuteNonQueryAsync(); return true; }, ct);
        if (vault.Ready) await DocumentsAsync(db, vault, visitor, sl, ct); // without a key for files the rest works as well
    }

    private sealed record Item(string Text, decimal Qty, long Minor);

    /// <summary>One receipt that is in the ledger, and one that was read and waits for the visitor to look at it.</summary>
    private static async Task ReceiptsAsync(NpgsqlConnection c, NpgsqlTransaction t, bool sl)
    {
        await AddAsync(3, "10:12", "0418", [new("{{COFFEE BEANS 500G|KAVA ZRNA 500G}}", 1, 899), new("{{EGGS 10 PCS|JAJCA 10 KOS}}", 1, 345), new("{{TOMATOES|PARADIŽNIK}}", 1.12m, 279), new("{{OLIVE OIL 0.75L|OLJČNO OLJE 0,75L}}", 1, 949)], true);
        await AddAsync(0, "17:42", "0523", [new("{{MILK 3.5% 1L|MLEKO 3,5% 1L}}", 2, 258), new("{{WHITE BREAD 500G|KRUH BELI 500G}}", 1, 259), new("{{RED APPLES|JABOLKA RDEČA}}", 1.234m, 246), new("{{BUTTER 250G|MASLO 250G}}", 1, 289)], false);

        async Task AddAsync(int daysAgo, string time, string number, Item[] items, bool add)
        {
            var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-daysAgo);
            var store = In("{{Corner shop|Trgovina za vogalom}}", sl);
            var total = items.Sum(i => i.Minor);
            string Money(long minor) => (minor / 100m).ToString("0.00", CultureInfo.InvariantCulture).Replace('.', sl ? ',' : '.');
            string Middle(string text) => new string(' ', (34 - text.Length) / 2) + text;
            string Row(string left, string right) => left.PadRight(34 - right.Length) + right;
            string[] lines =
            [
                Middle(store.ToUpperInvariant()), Middle(In("{{1 Sample Street|Vzorčna ulica 1}}", sl)), "",
                In("{{Receipt|Račun}}", sl) + $" 1-{number}", $"{day.Day}. {day.Month}. {day.Year}  {time}", "",
                .. items.SelectMany(i => i.Qty == 1 ? [Row(In(i.Text, sl), Money(i.Minor))]
                    : new[] { In(i.Text, sl), Row($"  {i.Qty.ToString(CultureInfo.InvariantCulture).Replace('.', sl ? ',' : '.')} x {Money((long)Math.Round(i.Minor / i.Qty))}", Money(i.Minor)) }),
                new string('-', 34), Row(In("{{TOTAL EUR|ZA PLAČILO EUR}}", sl), Money(total)), "", Middle(In("{{Thank you for your visit|Hvala za nakup}}", sl)),
            ];
            var result = JsonSerializer.Serialize(new { store, purchasedOn = day, totalMinor = total, currency = "EUR", lines = items.Select(i => new { text = In(i.Text, sl), qty = i.Qty, totalMinor = i.Minor }) }, JsonSerializerOptions.Web);
            var scan = (Guid)(await Cmd(c, t, "insert into app.receipt_scans (content_type, image, status, reader, result, created_at, read_at) values ('application/pdf', @image, 'read', 'sample', @result::jsonb, now() - make_interval(days => @ago), now() - make_interval(days => @ago)) returning id")
                .P("image", SamplePdf.Make(lines, receipt: true), NpgsqlDbType.Bytea).P("result", result, NpgsqlDbType.Text).P("ago", daysAgo, NpgsqlDbType.Integer).ExecuteScalarAsync())!;
            if (add)
                await Cmd(c, t, "select app.apply_receipt_scan(@scan, (select id from app.accounts where community_id is not null), null, (select id from app.categories where name = @food))")
                    .P("scan", scan, NpgsqlDbType.Uuid).P("food", In("{{Groceries|Živila}}", sl), NpgsqlDbType.Text).ExecuteNonQueryAsync();
        }
    }

    /// <param name="About">The table and the name of what the document belongs to.</param>
    private sealed record Paper(string Title, string Type, string Party, int? EndsInDays, int? NoticeDays, bool Shared, string? Column, string? About, string[] Lines);

    private static readonly Paper[] Papers =
    [
        new("{{Home insurance policy|Polica zavarovanja doma}}", "{{Insurance|Zavarovanje}}", "{{Insurance company|Zavarovalnica}}", 48, 30, true, "item_id", "{{Flat|Stanovanje}}",
            ["{{Insured: flat, 64 m², and its contents|Zavarovano: stanovanje, 64 m², in oprema}}", "{{Sum insured: 158,000 EUR|Zavarovalna vsota: 158.000 EUR}}", "{{Deductible: 100 EUR|Odbitna franšiza: 100 EUR}}",
             "", "{{The policy renews for a year unless it is cancelled 30 days before it ends.|Polica se podaljša za eno leto, če je ne odpoveste 30 dni pred iztekom.}}"]),
        new("{{Washing machine warranty|Garancija za pralni stroj}}", "{{Warranty|Garancija}}", "{{Electronics shop|Trgovina z elektroniko}}", 170, null, true, "item_id", "{{Washing machine|Pralni stroj}}",
            ["{{Model: Sample 8 kg|Model: Vzorec 8 kg}}", "{{Price: 549.00 EUR|Cena: 549,00 EUR}}", "", "{{Keep this sheet together with the receipt.|Ta list hranite skupaj z računom.}}"]),
        new("{{Offer for tiles|Ponudba za ploščice}}", "{{Offer|Ponudba}}", "{{Tile studio|Salon keramike}}", null, null, true, "project_id", "{{Bathroom renovation|Prenova kopalnice}}",
            ["{{Wall tiles, 24 m² at 32.90 EUR|Stenske ploščice, 24 m² po 32,90 EUR}}", "{{Total: 789.60 EUR|Skupaj: 789,60 EUR}}", "", "{{Delivery in two weeks.|Dobava v dveh tednih.}}"]),
        new("{{Employment contract|Pogodba o zaposlitvi}}", "{{Contract|Pogodba}}", "{{Employer|Delodajalec}}", null, null, false, null, null,
            ["{{Working time: 40 hours a week|Delovni čas: 40 ur na teden}}", "{{Notice period: 30 days|Odpovedni rok: 30 dni}}"]),
    ];

    private static async Task DocumentsAsync(Db db, FileVault vault, Guid visitor, bool sl, CancellationToken ct)
    {
        foreach (var paper in Papers)
        {
            string T(string text) => In(text, sl);
            string[] lines = [T(paper.Title), "", T(paper.Party), "", .. paper.Lines.Select(T), "", T("{{This is a sample document. Nothing in it is real.|To je vzorčni dokument. Podatki v njem niso resnični.}}")];
            var file = await vault.SaveAsync(new MemoryStream(SamplePdf.Make(lines, receipt: false)), 1 << 20, ct);
            // Should this fail, the nightly tidying removes the file.
            await db.AsUserAsync(visitor, async (c, t) =>
            {
                var id = (Guid)(await Cmd(c, t, """
                    insert into app.documents (owner_id, community_id, title, type, party, valid_until, notice_days)
                    values (app.current_user_id(), case when @shared then (select id from app.communities) end, @title, @type, @party, current_date + @ends, @notice) returning id
                    """).P("shared", paper.Shared, NpgsqlDbType.Boolean).P("title", T(paper.Title), NpgsqlDbType.Text).P("type", T(paper.Type), NpgsqlDbType.Text).P("party", T(paper.Party), NpgsqlDbType.Text)
                    .P("ends", paper.EndsInDays, NpgsqlDbType.Integer).P("notice", paper.NoticeDays, NpgsqlDbType.Integer).ExecuteScalarAsync())!;
                await Cmd(c, t, """
                    insert into app.document_versions (document_id, no, file_name, content_type, bytes, sha256, storage_key, wrapped_key, created_by, text_sealed, text_at)
                    values (@id, 1, @name, 'application/pdf', @bytes, @sha, @key, @wrapped, app.current_user_id(), @text, now())
                    """).P("id", id, NpgsqlDbType.Uuid).P("name", T(paper.Title) + ".pdf", NpgsqlDbType.Text).P("bytes", file.Bytes, NpgsqlDbType.Bigint).P("sha", file.Sha256, NpgsqlDbType.Text)
                    .P("key", file.Key, NpgsqlDbType.Uuid).P("wrapped", file.WrappedKey, NpgsqlDbType.Bytea).P("text", vault.SealText(file.Key, file.WrappedKey, string.Join('\n', lines)), NpgsqlDbType.Bytea).ExecuteNonQueryAsync();
                if (paper.Column is not null)
                    await Cmd(c, t, $"insert into app.document_links (document_id, {paper.Column}) select @id, x.id from app.{(paper.Column == "item_id" ? "items" : "projects")} x where x.name = @about")
                        .P("id", id, NpgsqlDbType.Uuid).P("about", T(paper.About!), NpgsqlDbType.Text).ExecuteNonQueryAsync();
                return true;
            }, ct);
        }
    }
}

/// <summary>A PDF of one page with lines of text: enough for the papers of the sample household, without a library for it.</summary>
public static class SamplePdf
{
    // What the letters of Slovenian that the standard encoding lacks are called in a font.
    private const string Fonts = "/Encoding << /Type /Encoding /BaseEncoding /WinAnsiEncoding /Differences [1 /ccaron /Ccaron] >>";

    public static byte[] Make(string[] lines, bool receipt)
    {
        var (width, height, size, step) = receipt ? (260, 60 + lines.Length * 16, 11, 16) : (595, 842, 12, 20);
        var text = new StringBuilder("BT\n");
        var y = height - (receipt ? 36 : 90);
        for (var i = 0; i < lines.Length; i++, y -= step)
        {
            var title = !receipt && i == 0;
            text.Append(CultureInfo.InvariantCulture, $"/F{(title ? 2 : 1)} {(title ? 20 : size)} Tf 1 0 0 1 {(receipt ? 18 : 72)} {y} Tm ({Escaped(lines[i])}) Tj\n");
            if (title) y -= 12;
        }
        text.Append("ET");
        var (plain, bold) = receipt ? ("Courier", "Courier-Bold") : ("Helvetica", "Helvetica-Bold");
        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R >>", "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {width} {height}] /Contents 4 0 R /Resources << /Font << /F1 5 0 R /F2 6 0 R >> >> >>",
            $"<< /Length {text.Length} >>\nstream\n{text}\nendstream",
            $"<< /Type /Font /Subtype /Type1 /BaseFont /{plain} {Fonts} >>", $"<< /Type /Font /Subtype /Type1 /BaseFont /{bold} {Fonts} >>",
        ];
        var pdf = new StringBuilder("%PDF-1.4\n");
        var at = new List<int>();
        for (var i = 0; i < objects.Length; i++)
        {
            at.Add(pdf.Length);
            pdf.Append(CultureInfo.InvariantCulture, $"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }
        var table = pdf.Length;
        pdf.Append(CultureInfo.InvariantCulture, $"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (var offset in at) pdf.Append(CultureInfo.InvariantCulture, $"{offset:D10} 00000 n \n");
        pdf.Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{table}\n%%EOF\n");
        return Encoding.Latin1.GetBytes(pdf.ToString()); // one byte for each letter, so the positions above are right
    }

    private static string Escaped(string line)
    {
        var s = new StringBuilder();
        foreach (var letter in line)
            s.Append(letter switch { '(' or ')' or '\\' => $"\\{letter}", 'č' => "\\001", 'Č' => "\\002", 'š' => "\\232", 'Š' => "\\212", 'ž' => "\\236", 'Ž' => "\\216", > 'ÿ' => "?", _ => letter.ToString() });
        return s.ToString();
    }
}

public sealed record DemoBody(string? Language);

public static class DemoEndpoints
{
    public const string StartPolicy = "demo-start";

    public static void MapDemoEndpoints(this WebApplication app)
    {
        app.MapPost("/auth/demo", async (DemoBody b, HttpContext ctx, NpgsqlDataSource data, Db db, FileVault vault, Sessions sessions, IConfiguration config) =>
        {
            if (Demo.Minutes(config) is null) return Results.NotFound();
            if (await Sessions.WhoAsync(ctx) is not null) return Results.NoContent(); // another click, or a tab that is open already
            Guid user;
            await using (var start = data.CreateCommand("select app.demo_start(@n)"))
            {
                start.Parameters.AddWithValue("n", b.Language == "sl" ? "Predstavitev" : "Demo visitor");
                try { user = (Guid)(await start.ExecuteScalarAsync())!; }
                catch (PostgresException e) when (e.SqlState == "42501") { return Results.Text("The demo is not available on this server because other accounts exist.", statusCode: StatusCodes.Status409Conflict); }
                catch (PostgresException e) when (e.SqlState == "53400") { return Results.Text("The demo is in use by many visitors. Try again later.", statusCode: StatusCodes.Status503ServiceUnavailable); }
            }
            await SampleData.FillAsync(db, vault, user, b.Language, ctx.RequestAborted);
            await sessions.StartAsync(ctx, user, "Demo");
            return Results.NoContent();
        }).RequireRateLimiting(StartPolicy);
    }
}

/// <summary>
/// On a demo server nothing is taken from a visitor that others could get to see or that costs something: no files, no invitations, no
/// programs, no addresses to be read from outside, no ways to sign in.
/// </summary>
public sealed partial class DemoMiddleware(RequestDelegate next, IConfiguration config)
{
    public const string Refusal = "This function is not available in the demo.";

    [GeneratedRegex(@"^/(auth/(local|login|callback)|agent|api/(documents|document-versions|receipts/scans|agents|backups|calendar/feed|plugins|sign-in|sources|integrations|invites|invitations|community-links|communities/[^/]+/(invites|links)))(/|$)", RegexOptions.IgnoreCase)]
    private static partial Regex Closed();

    public static bool Refuses(string method, string path) => !HttpMethods.IsGet(method) && !HttpMethods.IsHead(method) && !HttpMethods.IsOptions(method) && Closed().IsMatch(path);

    public Task InvokeAsync(HttpContext ctx)
    {
        if (Demo.Minutes(config) is null || !Refuses(ctx.Request.Method, ctx.Request.Path.Value ?? "")) return next(ctx);
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        return ctx.Response.WriteAsync(Refusal);
    }
}

/// <summary>Deletes the accounts of visitors whose time is over.</summary>
public sealed class DemoClearing(NpgsqlDataSource data, IConfiguration config, ILogger<DemoClearing> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (Demo.Minutes(config) is not { } minutes) return;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try
            {
                var (_, left, why) = await ClearAsync(data, minutes, stop);
                if (left > 0) log.LogWarning("{Count} demo accounts could not be deleted: {Reason}", left, why);
            }
            catch (Exception e) when (e is NpgsqlException or TimeoutException) { log.LogWarning("Demo accounts were not cleared: {Reason}", e.GetType().Name); }
        }
        while (await timer.WaitForNextTickAsync(stop));
    }

    public static async Task<(int Gone, int Left, string? Why)> ClearAsync(NpgsqlDataSource data, int minutes, CancellationToken ct = default)
    {
        // The function sets whose data it deletes for the length of a transaction.
        await using var conn = await data.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        (int, int, string?) done;
        await using (var cmd = new NpgsqlCommand("select r_gone, r_left, r_why from app.demo_clear(@m)", conn, tx))
        {
            cmd.Parameters.AddWithValue("m", minutes);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            await r.ReadAsync(ct);
            done = (r.GetInt32(0), r.GetInt32(1), r.IsDBNull(2) ? null : r.GetString(2));
        }
        await tx.CommitAsync(ct);
        return done;
    }
}
