using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ctrack.Core;
using Ctrack.Core.Import;
using Npgsql;
using NpgsqlTypes;
using static Ctrack.Api.Sql;

namespace Ctrack.Api;

/// <param name="Ids">The rows on the page, filtered and sorted as they are shown; null: all.</param>
/// <param name="Format">xlsx, csv, or ofx for the ledger.</param>
/// <param name="Comma">The person writes 12,50: then a CSV has semicolons between the columns.</param>
/// <param name="Into">The project or forecast the rows belong to.</param>
/// <param name="Accounts">The accounts the ledger shows.</param>
/// <param name="Year">For the ledger without ids: all of this year.</param>
/// <param name="Template">Only the headings.</param>
public sealed record ExportListBody(Guid[]? Ids, string? Format, bool Comma = false, Guid? Into = null, Guid[]? Accounts = null, bool Template = false, int? Year = null);

/// <summary>What the person has chosen about a file; travels in a header, because the body is the file.</summary>
/// <param name="Account">Where the entries go when the file doesn't say.</param>
/// <param name="Sure">The account was chosen, not only proposed.</param>
/// <param name="Statement">Which account of the bank's file, when there are several.</param>
public sealed record ImportOptions(Guid? Account = null, bool Sure = false, string? Statement = null, Guid? Into = null, TableChoice? Table = null);

public sealed record SaveImportBody(string? Format, JsonElement[]? Rows, Guid? Account = null, string? Statement = null, string? Visibility = null, Guid? Community = null, Guid? Into = null, string? Layout = null, TableChoice? Table = null);
public sealed record LedgerSaveRow(int N, Guid Account, string? Ref, DateOnly On, long Minor, string? Action, Guid? Entry, Guid? Other, long? OtherMinor, string? Payee, string? Note, Guid? Category, bool Refund, string[]? Tags);

/// <summary>
/// Export and import of every list, and bank statements into the ledger. A file is read in memory, shown, and forgotten: only what the person agrees to
/// comes back and is saved, as them, in one transaction. Nothing of its content goes into a log.
/// </summary>
public static partial class ImportExportEndpoints
{
    public const string RatePolicy = "import-export";
    public const string OptionsHeader = "X-Import";
    private const int MostSaved = 40 << 20; // the rows as JSON are larger than the file

    private static Task<IResult> Run(HttpContext ctx, Db db, Func<NpgsqlConnection, NpgsqlTransaction, Task<IResult>> work) =>
        Endpoints.Guard(() => db.AsUserAsync<IResult>(ctx.User.UserId(), work));

    /// <summary>What is wrong with a file is an answer, not an error of the server.</summary>
    private static async Task<IResult> Reading(Func<Task<IResult>> work)
    {
        try { return await work(); }
        catch (ImportException e) { return Results.BadRequest(e.Message); }
        catch (RegexMatchTimeoutException) { return Results.BadRequest("Processing this file takes too long. Split it into smaller files."); }
    }

    public static void MapImportExportEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api").RequireAuthorization();

        // Reading, so also for what one may only look at. A POST, because the ids don't fit into an address.
        api.MapPost("/export/{list}", (string list, ExportListBody b, HttpContext ctx, Db db) =>
        {
            if (b.Format is not ("xlsx" or "csv" or "ofx") || b.Format == "ofx" && list != "ledger") return Task.FromResult(Results.BadRequest("Select Excel or CSV"));
            if (b.Ids?.Length > ImportLimits.Rows) return Task.FromResult(Results.BadRequest("A maximum of 20 000 rows can be exported at once. Select a shorter period."));
            if (b.Year is < 1970 or > 2200) return Task.FromResult(Results.BadRequest("Select a year"));
            return Run(ctx, db, async (c, t) =>
            {
                var today = await TodayAsync(c, t);
                byte[] file;
                if (b.Format == "ofx") file = await OfxAsync(c, t, b, today);
                else
                {
                    var (name, columns, rows) = await TableAsync(c, t, list, b);
                    if (columns.Length == 0) return Results.NotFound();
                    OutColumn[] heads = [.. columns.Select(f => new OutColumn(f.Title, f.Type == FieldType.Money))];
                    file = b.Format == "csv" ? Csv.Write(heads, rows, b.Comma) : Xlsx.Write(heads, rows, name);
                }
                if (!b.Template) await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "list.export", list);
                ctx.Response.Headers.CacheControl = "private, no-store";
                return Results.File(file, b.Format switch { "csv" => "text/csv", "ofx" => "application/x-ofx", _ => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" },
                    $"ctrack-{list}{(b.Template ? "-template" : $"-{today:yyyy-MM-dd}")}.{b.Format}");
            });
        }).RequireRateLimiting(RatePolicy).WithMetadata(new BodyLimit(2 << 20));

        // Reads a file and says what it would do. Saves nothing.
        api.MapPost("/import/{list}", (string list, HttpContext ctx, Db db) => Reading(async () =>
        {
            ImportOptions? o;
            try { o = JsonSerializer.Deserialize<ImportOptions>(Uri.UnescapeDataString(ctx.Request.Headers[OptionsHeader].ToString() is { Length: > 0 } h ? h : "{}"), Web); }
            catch (Exception e) when (e is JsonException or UriFormatException) { o = null; }
            if (o is null) return Results.BadRequest("The choices cannot be read");
            using var body = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(body, ctx.RequestAborted);
            var file = body.ToArray();
            if (file.Length == 0) return Results.BadRequest("The file is empty");
            return await Run(ctx, db, (c, t) => list == "ledger" ? LedgerAsync(c, t, file, o) : ListAsync(c, t, list, file, o));
        })).RequireRateLimiting(RatePolicy).WithMetadata(new BodyLimit(ImportLimits.Bytes));

        api.MapPost("/import/{list}/save", (string list, SaveImportBody b, HttpContext ctx, Db db) => Reading(async () =>
        {
            if (b.Rows is not { Length: > 0 }) return Results.BadRequest("Select at least one row");
            if (b.Rows.Length > ImportLimits.Rows) return Results.BadRequest("Too many rows");
            if (b.Format is not ("Excel" or "CSV" or "CAMT.052" or "CAMT.053" or "CAMT.054" or "MT940" or "OFX")) return Results.BadRequest("Unknown kind of file");
            if (b.Visibility is not (null or "account" or "amount_only")) return Results.BadRequest("Unknown visibility");
            return await Run(ctx, db, async (c, t) =>
            {
                Guid id;
                if (list == "ledger")
                {
                    List<ImportRow> rows = [];
                    foreach (var j in b.Rows)
                    {
                        LedgerSaveRow? r;
                        try { r = j.Deserialize<LedgerSaveRow>(Web); } catch (JsonException) { r = null; }
                        if (r is null || r.Minor == 0 || r.On.Year is < 1970 or > 2200 || r.Ref?.Length is 0 or > 200 || r.Tags?.Length > 100 || r.Action is not ("new" or "link" or "join") || r.Action != "new" && r.Entry is null)
                            return Results.BadRequest($"Row {r?.N}: required values are missing");
                        rows.Add(new(r.N, r.Account, r.Ref, r.On, r.Minor, r.Action, r.Entry, r.Other, r.OtherMinor, r.Payee, r.Note, r.Category, r.Refund, r.Tags));
                    }
                    id = await LedgerImport.SaveAsync(c, t, rows, b.Format, b.Visibility, b.Account);
                    // Next time a statement of this account finds its place by itself, and a payment to it is known as a transfer.
                    if (b.Account is not null && BankFile.Iban(b.Statement) is { } iban) await RememberAsync(c, t, "iban", iban, new { account = b.Account });
                }
                else
                {
                    if (await DefinitionAsync(c, t, list, b.Into) is not { } d) return Results.NotFound();
                    if (!await CanShareWithAsync(c, t, b.Community)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                    var rows = new List<Dictionary<string, object?>>();
                    foreach (var j in b.Rows)
                    {
                        if (Checked(d, j, out var row) is { } wrong) return Results.BadRequest(wrong);
                        rows.Add(row);
                    }
                    await using var save = Cmd(c, t, "select app.import_list(@list, @rows, @format, @community, @into)").P("list", list, NpgsqlDbType.Text).P("rows", JsonSerializer.Serialize(rows, Web), NpgsqlDbType.Jsonb)
                        .P("format", b.Format, NpgsqlDbType.Text).P("community", b.Community, NpgsqlDbType.Uuid).P("into", b.Into, NpgsqlDbType.Uuid);
                    save.CommandTimeout = 300;
                    id = (Guid)(await save.ExecuteScalarAsync())!;
                }
                if (b is { Layout: { Length: 64 } layout, Table.Columns: { Count: <= 100 } }) await RememberAsync(c, t, "layout", $"{list}:{layout}", b.Table);
                await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "list.import", id.ToString());
                return Results.Ok(await Cmd(c, t, "select id, made, linked from app.imports where id = @id").P("id", id, NpgsqlDbType.Uuid).RowAsync());
            });
        })).RequireRateLimiting(RatePolicy).WithMetadata(new BodyLimit(MostSaved));

        api.MapGet("/imports", (string? list, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, """
                select i.id, i.list, i.format, i.made, i.linked, i.created_at as "createdAt", i.undone_at as "undoneAt", i.kept, a.name as account
                from app.imports i left join app.accounts a on a.id = i.account_id where (@list is null or i.list = @list) and i.made + i.linked > 0 order by i.created_at desc, i.id limit 20
                """).P("list", list, NpgsqlDbType.Text).RowsAsync())));

        // Removes what the import made, except what was changed or used since.
        api.MapPost("/imports/{id:guid}/undo", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            await using var undo = Cmd(c, t, "select app.undo_import(@id)").P("id", id, NpgsqlDbType.Uuid);
            undo.CommandTimeout = 300;
            if (await undo.ExecuteScalarAsync() is not string done) return Results.NotFound();
            await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "list.import.undo", id.ToString());
            return Results.Text(done, "application/json");
        })).RequireRateLimiting(RatePolicy);
    }

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static Task RememberAsync(NpgsqlConnection c, NpgsqlTransaction t, string kind, string key, object value) =>
        Cmd(c, t, "insert into app.import_memory (kind, key, value) values (@kind, @key, @value) on conflict (user_id, kind, key) do update set value = excluded.value")
            .P("kind", kind, NpgsqlDbType.Text).P("key", key, NpgsqlDbType.Text).P("value", JsonSerializer.Serialize(value, Web), NpgsqlDbType.Jsonb).ExecuteNonQueryAsync();

    private static async Task<Dictionary<string, TableChoice>> LayoutsAsync(NpgsqlConnection c, NpgsqlTransaction t, string list)
    {
        var rows = await Cmd(c, t, "select key, value from app.import_memory where kind = 'layout' and key like @list || ':%'").P("list", list, NpgsqlDbType.Text).RowsAsync();
        return rows.ToDictionary(r => ((string)r["key"]!)[(list.Length + 1)..], r => ((JsonElement)r["value"]!).Deserialize<TableChoice>(Web)!);
    }

    // ---------- definitions ----------
    /// <summary>A forecast has a column for every period, so its columns are known only with it. Null: there is no such list, or no such record.</summary>
    private static async Task<ListDefinition?> DefinitionAsync(NpgsqlConnection c, NpgsqlTransaction t, string list, Guid? into)
    {
        if (ListDefinition.All.FirstOrDefault(d => d.Key == list) is not { } d || d.Into != into.HasValue) return null;
        if (list == "project-lines") return await Cmd(c, t, "select 1 from app.projects where id = @id").P("id", into, NpgsqlDbType.Uuid).ExecuteScalarAsync() is null ? null : d;
        if (list != "forecast-rows") return d;
        var f = await Cmd(c, t, "select starts_on, months, parts from app.forecasts where id = @id").P("id", into, NpgsqlDbType.Uuid).RowAsync();
        if (f is null) return null;
        var (start, step, parts) = ((DateOnly)f["starts_on"]!, (int)f["months"]! / (int)f["parts"]!, (int)f["parts"]!);
        return d with { Fields = [.. d.Fields, .. Enumerable.Range(0, parts).Select(i => new Field($"p{i}", start.AddMonths(i * step).ToString("yyyy-MM", CultureInfo.InvariantCulture), FieldType.Money))] };
    }

    // ---------- export ----------
    private static async Task<(string Name, Field[] Columns, List<object?[]> Rows)> TableAsync(NpgsqlConnection c, NpgsqlTransaction t, string list, ExportListBody b)
    {
        string name;
        Field[] columns;
        List<Dictionary<string, object?>> rows;
        if (list == "ledger")
        {
            (name, columns) = ("Ledger", [.. ListDefinition.LedgerWritten.Select(k => ListDefinition.Ledger.First(f => f.Key == k))]);
            rows = b.Template ? [] : await Cmd(c, t, ListDefinition.LedgerSql).P("ids", b.Year is null ? b.Ids ?? [] : null, NpgsqlDbType.Array | NpgsqlDbType.Uuid).P("accounts", b.Accounts ?? [], NpgsqlDbType.Array | NpgsqlDbType.Uuid)
                .P("from", new DateOnly(b.Year ?? 2000, 1, 1), NpgsqlDbType.Date).P("to", new DateOnly(b.Year ?? 2000, 12, 31), NpgsqlDbType.Date).RowsAsync();
        }
        else
        {
            if (await DefinitionAsync(c, t, list, b.Into) is not { } d) return ("", [], []);
            (name, columns) = (d.Name, b.Template ? d.Fields : [.. d.Columns]);
            rows = b.Template ? [] : await Cmd(c, t, d.Sql).P("ids", b.Ids, NpgsqlDbType.Array | NpgsqlDbType.Uuid).P("into", b.Into, NpgsqlDbType.Uuid).RowsAsync();
            foreach (var r in rows) if (r.Remove("amounts", out var amounts)) foreach (var (minor, i) in ((long[])amounts!).Select((m, i) => (m, i))) r[$"p{i}"] = minor;
        }
        return (name, columns, [.. rows.Select(r => columns.Select(f => Written(f, r.GetValueOrDefault(f.Key))).ToArray())]);
    }

    private static object? Written(Field f, object? value) => value switch
    {
        null or "" => null,
        long minor when f.Type == FieldType.Money => minor * 0.01m,
        decimal minor when f.Type == FieldType.Money => minor * 0.01m,
        string s => f.Word(s),
        _ => value,
    };

    private static async Task<byte[]> OfxAsync(NpgsqlConnection c, NpgsqlTransaction t, ExportListBody b, DateOnly today)
    {
        var rows = await Cmd(c, t, ListDefinition.OfxSql).P("ids", b.Year is null ? b.Ids ?? [] : null, NpgsqlDbType.Array | NpgsqlDbType.Uuid).P("accounts", b.Accounts ?? [], NpgsqlDbType.Array | NpgsqlDbType.Uuid)
                .P("from", new DateOnly(b.Year ?? 2000, 1, 1), NpgsqlDbType.Date).P("to", new DateOnly(b.Year ?? 2000, 12, 31), NpgsqlDbType.Date).RowsAsync();
        var ibans = (await LedgerImport.IbansAsync(c, t)).GroupBy(i => i.Value).ToDictionary(g => g.Key, g => g.First().Key);
        return BankFile.WriteOfx(rows.GroupBy(r => (Guid)r["account"]!).Select(g =>
        {
            var (first, days) = (g.First(), g.Select(r => (DateOnly)r["on"]!).ToList());
            return new BankFile.OfxAccount(ibans.GetValueOrDefault(g.Key) ?? g.Key.ToString("N")[..22], (string)first["currency"]!, (string)first["type"]! == "credit", days.Min(), days.Max(), (long)first["closing"]!,
                [.. g.Select(r => (((Guid)r["id"]!).ToString("N"), (DateOnly)r["on"]!, (long)r["minor"]!, (string?)r["payee"], (string?)r["note"]))]);
        }), today.ToDateTime(TimeOnly.MinValue));
    }

    // ---------- import of a list ----------
    private static async Task<IResult> ListAsync(NpgsqlConnection c, NpgsqlTransaction t, string list, byte[] file, ImportOptions o)
    {
        if (await DefinitionAsync(c, t, list, o.Into) is not { } d) return Results.NotFound();
        if (BankFile.Read(file) is not null) throw new ImportException("This is a bank statement. Import it from the Ledger page.");
        var layouts = await LayoutsAsync(c, t, list);
        var table = TableReader.Read(TableReader.Cells(file), d.Fields, layouts.GetValueOrDefault, o.Table);
        if (table.Choice.Columns!.Values.All(x => x < 0)) table = table with { Rows = [.. table.Rows.Select(r => r with { Problem = "Select the columns first" })] };
        var rows = table.Rows.Select(r => (Row: r, Values: Stored(d, r.Values))).ToList();
        var good = rows.Where(r => r.Row.Problem is null).Select(r => Shaped(d, r.Row.Line, r.Values)).ToList();
        var known = good.Count == 0 ? [] : (await Cmd(c, t, "select r_n, r_known, r_hint, r_problem from app.import_known(@list, @rows, @into)").P("list", list, NpgsqlDbType.Text)
            .P("rows", JsonSerializer.Serialize(good, Web), NpgsqlDbType.Jsonb).P("into", o.Into, NpgsqlDbType.Uuid).RowsAsync()).ToDictionary(r => (int)r["r_n"]!);
        return Results.Ok(new
        {
            format = Kind(file), fields = Told(d.Fields), headings = table.Headings, choice = table.Choice, questions = table.Questions, layout = table.Layout,
            rows = rows.Select(r =>
            {
                var k = known.GetValueOrDefault(r.Row.Line);
                var problem = r.Row.Problem ?? (string?)k?["r_problem"];
                return new { n = r.Row.Line, status = problem is not null ? "problem" : k?["r_known"] is true ? "there" : "new", problem, hint = k?["r_hint"] as string is { Length: > 0 } h ? h : null, values = r.Values };
            }),
        });
    }

    private static string Kind(byte[] file) => file is [(byte)'P', (byte)'K', ..] ? "Excel" : "CSV";
    private static object Told(IEnumerable<Field> fields) => fields.Select(f => new { key = f.Key, title = f.Title, type = f.Type.ToString().ToLowerInvariant(), required = f.Required, words = f.Choices?.ToDictionary(x => x.Value, x => x.Words[0]) });

    /// <summary>As the database keeps them: money in hundredths, a currency in capitals.</summary>
    private static Dictionary<string, object?> Stored(ListDefinition d, Dictionary<string, object?> values)
    {
        var stored = new Dictionary<string, object?>();
        foreach (var f in d.Fields)
            if (values.GetValueOrDefault(f.Key) is { } v) stored[f.Key] = f.Type == FieldType.Money ? (long)Math.Round((decimal)v * 100, MidpointRounding.AwayFromZero) : f.Key == "currency" ? ((string)v).ToUpperInvariant() : v;
        return stored;
    }

    /// <summary>For the functions: with the row's number, and a forecast's periods as one list.</summary>
    private static Dictionary<string, object?> Shaped(ListDefinition d, int n, Dictionary<string, object?> values)
    {
        var row = new Dictionary<string, object?>(values) { ["n"] = n };
        if (d.Key != "forecast-rows") return row;
        var periods = d.Fields.Where(f => f.Key[0] == 'p').Select(f => f.Key).ToList();
        row["amounts"] = periods.Select(p => row.Remove(p, out var minor) ? (long)minor! : 0L).ToArray();
        return row;
    }

    /// <summary>What comes back from the browser is checked like what somebody types: only known columns, each with a value of its kind.</summary>
    private static string? Checked(ListDefinition d, JsonElement j, out Dictionary<string, object?> row)
    {
        row = [];
        if (j.ValueKind != JsonValueKind.Object || !j.TryGetProperty("n", out var n0) || !n0.TryGetInt32(out var n) || !j.TryGetProperty("values", out var sent) || sent.ValueKind != JsonValueKind.Object) return "A row cannot be read";
        var values = new Dictionary<string, object?>();
        foreach (var f in d.Fields)
        {
            if (!sent.TryGetProperty(f.Key, out var v) || v.ValueKind == JsonValueKind.Null) { if (f.Required) return $"Row {n}: {f.Title} is missing"; continue; }
            object? value = f.Type switch
            {
                FieldType.Text => v.ValueKind == JsonValueKind.String && v.GetString()!.Trim() is { } s && s.Length <= f.Most ? s : null,
                FieldType.Choice => v.ValueKind == JsonValueKind.String && f.Choices!.Any(x => x.Value == v.GetString()) ? v.GetString() : null,
                FieldType.Date => v.ValueKind == JsonValueKind.String && DateOnly.TryParseExact(v.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var on) ? on : null,
                FieldType.Money => v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var minor) && Math.Abs(minor) <= 100_000_000_000_000 ? minor : null,
                FieldType.Number => v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var number) && Math.Abs(number) <= 1_000_000_000_000m ? number : null,
                _ => v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null,
            };
            if (value is null || f.Required && value is "") return $"Row {n}: {f.Title} cannot be read";
            if (value is not "") values[f.Key] = value;
        }
        row = Shaped(d, n, values);
        return null;
    }

    // ---------- import into the ledger ----------
    private sealed record Line(int N, Guid Account, string Ref, DateOnly On, long Minor, string? Payee, string? Iban, string? Note, string? Category, Guid? Other, long? OtherMinor, bool Refund, string[] Tags, string? Problem, string? Hint);

    private static async Task<IResult> LedgerAsync(NpgsqlConnection c, NpgsqlTransaction t, byte[] file, ImportOptions o)
    {
        var accounts = await Cmd(c, t, "select id, name, currency::text as currency from app.accounts where app.member_role(id) in ('owner', 'manager', 'contributor') and not archived order by name, id").RowsAsync();
        if (accounts.Count == 0) throw new ImportException("Add an account before adding entries.");
        string NameOf(Guid id) => (string)accounts.First(a => (Guid)a["id"]! == id)["name"]!;
        string CurrencyOf(Guid id) => (string)accounts.First(a => (Guid)a["id"]! == id)["currency"]!;
        Guid? Known(Guid? id) => accounts.Any(a => (Guid)a["id"]! == id) ? id : null;

        List<Line> lines;
        var account = Known(o.Account);
        var guessed = false;
        Statement? statement = null;
        TableResult? table = null;
        var bank = BankFile.Read(file);
        if (bank is not null)
        {
            var ibans = await LedgerImport.IbansAsync(c, t);
            statement = bank.Statements.FirstOrDefault(s => s.Account == o.Statement)
                        ?? (o.Sure ? bank.Statements.FirstOrDefault(s => ibans.TryGetValue(s.Account, out var a) && a == account) : null) ?? bank.Statements.OrderByDescending(s => ibans.ContainsKey(s.Account)).ThenByDescending(s => s.Rows.Count).First();
            if (!o.Sure && ibans.TryGetValue(statement.Account, out var own)) (account, guessed) = (own, true);
            // Not known yet: the only account in its currency, else the one that is open.
            else if (!o.Sure && accounts.Where(a => (string)a["currency"]! == statement.Currency).ToList() is [var only]) account = (Guid)only["id"]!;
            account ??= (Guid)accounts[0]["id"]!;
            var currency = CurrencyOf(account.Value);
            // The other currency is said once, not for every row.
            var wrong = statement.Currency is not null && statement.Currency != currency ? $"The statement is in {statement.Currency}, but {NameOf(account.Value)} is in {currency}. Select another account." : null;
            lines = [.. statement.Rows.Select((r, i) => new Line(i + 1, account.Value, r.Ref, r.On, r.Minor, r.Name, r.Iban, Joined(r.Text, r.Reference), null, null, null, false, [],
                r.Problem ?? (r.Pending ? "Not booked yet. It will be included in a later statement." : wrong ?? (r.Currency is not null && r.Currency != currency ? $"In {r.Currency}, not in {currency}" : null)), null))];
        }
        else
        {
            var layouts = await LayoutsAsync(c, t, "ledger");
            table = TableReader.Read(TableReader.Cells(file), ListDefinition.Ledger, layouts.GetValueOrDefault, o.Table);
            account ??= (Guid)accounts[0]["id"]!;
            lines = FromTable(table, accounts, account.Value);
        }

        var ok = lines.Where(l => l.Problem is null).ToList();
        var found = (await LedgerImport.MatchAsync(c, t, [.. ok.Select(l => new MatchRow(l.N, l.Account, l.Ref, l.On, l.Minor, l.Payee, l.Iban))])).ToDictionary(f => f.N);
        var entries = await EntriesAsync(c, t, [.. found.Values.Where(f => f.Entry is not null).Select(f => f.Entry!.Value).Distinct()]);
        var suggest = await SuggestAsync(c, t);
        object? balance = null;
        if (statement is { ClosingOn: { } on, ClosingMinor: { } closing })
            balance = new { on, statementMinor = closing, oursMinor = (long)(await Cmd(c, t, "select app.balance_before(@a, @on)").P("a", account, NpgsqlDbType.Uuid).P("on", on.AddDays(1), NpgsqlDbType.Date).ExecuteScalarAsync())! };
        return Results.Ok(new
        {
            format = bank?.Format ?? Kind(file), account, guessed, balance,
            statement = statement?.Account, statements = bank?.Statements.Select(s => new { account = s.Account, currency = s.Currency, rows = s.Rows.Count }),
            fields = table is null ? null : Told(ListDefinition.Ledger), headings = table?.Headings, choice = table?.Choice, questions = table?.Questions ?? [], layout = table?.Layout,
            rows = lines.Select(l =>
            {
                var f = found.GetValueOrDefault(l.N);
                var entry = f?.Entry is { } e ? entries.GetValueOrDefault(e) : null;
                var other = l.Other ?? (f?.Status == "new" && f.Other is { } x && CurrencyOf(x) == CurrencyOf(l.Account) ? x : null);
                var (payee, category) = suggest(l.Payee, l.Category, l.Minor);
                return new
                {
                    n = l.N, status = l.Problem is not null ? "problem" : f!.Status, clear = f?.Clear ?? false, problem = l.Problem, hint = l.Hint, account = l.Account, @ref = l.Ref, on = l.On, minor = l.Minor,
                    payee, note = l.Note, category = other is null ? category : null, other, otherMinor = l.OtherMinor, refund = l.Refund, tags = l.Tags,
                    entry = f?.Entry, entryOn = entry?["on"], entryName = entry?["name"], entryAccount = f?.Status == "other-side" && f.Other is { } half ? NameOf(half) : null,
                };
            }),
        });
    }

    private static string? Joined(string? text, string? reference)
    {
        if (reference is null || text is not null && FileText.Key(text).Contains(FileText.Key(reference), StringComparison.Ordinal)) return text is { Length: > 0 } ? text : null;
        return string.IsNullOrEmpty(text) ? reference : $"{text} ({reference})";
    }

    private static List<Line> FromTable(TableResult table, List<Dictionary<string, object?>> accounts, Guid fallback)
    {
        var byName = accounts.GroupBy(a => ((string)a["name"]!).Trim().ToLowerInvariant()).ToDictionary(g => g.Key, g => g.First());
        var byId = accounts.ToDictionary(a => (Guid)a["id"]!);
        var seen = new Dictionary<string, int>();
        return [.. table.Rows.Select(r =>
        {
            T? Get<T>(string key) => r.Values.GetValueOrDefault(key) is T v ? v : default;
            string? problem = r.Problem, hint = null;
            var account = byId[fallback];
            if (Get<string>("account") is { } name && !byName.TryGetValue(name.Trim().ToLowerInvariant(), out account!)) (account, problem) = (byId[fallback], problem ?? $"No account \"{name}\" with write access was found");
            var kind = Get<string>("kind");
            // Two columns, or one with a sign or a word that says the direction.
            var (gone, came) = (Math.Abs(Get<decimal>("out")), Math.Abs(Get<decimal>("in")));
            var amount = r.Values.GetValueOrDefault("amount") is decimal a ? (kind == "expense" ? -Math.Abs(a) : kind == "income" ? Math.Abs(a) : a) : came - gone;
            var minor = (long)Math.Round(amount * 100, MidpointRounding.AwayFromZero);
            if (minor == 0) problem ??= "The amount is missing or zero";
            var currency = (string)account["currency"]!;
            if (Get<string>("currency") is { } c && !c.Equals(currency, StringComparison.OrdinalIgnoreCase)) problem ??= $"In {c}, but {account["name"]} is in {currency}";
            Guid? other = null;
            long? there = null;
            if (Get<string>("other") is { } to)
            {
                if (byName.TryGetValue(to.Trim().ToLowerInvariant(), out var second) && second != account)
                {
                    other = (Guid)second["id"]!;
                    if ((string)second["currency"]! != currency)
                    {
                        there = r.Values.GetValueOrDefault("otherAmount") is decimal d ? (long)Math.Round(Math.Abs(d) * 100, MidpointRounding.AwayFromZero) : null;
                        if (there is null or 0) problem ??= "A transfer to another currency needs both amounts";
                    }
                }
                else hint = $"No account \"{to}\" with write access was found; recorded as {(minor < 0 ? "an expense" : "income")}";
            }
            else if (kind == "transfer") hint = $"The other account is not specified; recorded as {(minor < 0 ? "an expense" : "income")}";
            var (on, payee, note, reference) = (Get<DateOnly>("on"), Get<string>("payee"), Get<string>("note"), Get<string>("reference"));
            if (payee?.Length > 300) (payee, note) = (payee[..300], $"{payee} {note}".Trim());
            var id = (Guid)account["id"]!;
            return new Line(r.Line, id, BankFile.Mark(on, minor, $"{id}|{payee}|{note}|{reference}", seen), on, minor, payee, BankFile.Iban(Get<string>("iban")), Joined(note, reference), Get<string>("category"), other, there,
                Get<bool>("refund") && minor > 0, [.. (Get<string>("tags") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(100)], problem, hint);
        })];
    }

    private static async Task<Dictionary<Guid, Dictionary<string, object?>>> EntriesAsync(NpgsqlConnection c, NpgsqlTransaction t, Guid[] ids) =>
        ids.Length == 0 ? [] : (await Cmd(c, t, """select e.id, e.occurred_on as "on", d.payee_text as name from app.entries e left join app.entry_details d on d.entry_id = e.id where e.id = any (@ids)""")
            .P("ids", ids, NpgsqlDbType.Array | NpgsqlDbType.Uuid).RowsAsync()).ToDictionary(r => (Guid)r["id"]!);

    /// <summary>
    /// The bank writes a shop's name its own way: "LIPA LJUBLJANA 1203" is the contact "Lipa". The contact gives its usual category; without one, the last
    /// entry with this name does. A category named in the file goes first.
    /// </summary>
    private static async Task<Func<string?, string?, long, (string? Payee, Guid? Category)>> SuggestAsync(NpgsqlConnection c, NpgsqlTransaction t)
    {
        var categories = (await Cmd(c, t, "select id, name, kind from app.categories where not archived").RowsAsync()).Select(r => (Id: (Guid)r["id"]!, Name: FileText.Key((string)r["name"]!), Kind: (string)r["kind"]!)).ToList();
        var contacts = (await Cmd(c, t, "select trim(name) as name, default_category_id as category from app.payees order by length(name) desc, id limit 5000").RowsAsync())
            .Select(r => (Name: (string)r["name"]!, Key: FileText.Key((string)r["name"]!), Category: (Guid?)r["category"])).Where(p => p.Key.Length >= 3).ToList();
        var used = (await Cmd(c, t, """
            select distinct on (lower(trim(d.payee_text)), e.kind) d.payee_text as name, d.category_id as category, e.kind from app.entry_details d join app.entries e on e.id = d.entry_id
            where e.created_by = app.current_user_id() and d.category_id is not null and trim(d.payee_text) <> '' order by lower(trim(d.payee_text)), e.kind, e.occurred_on desc, e.id limit 5000
            """).RowsAsync()).GroupBy(r => (FileText.Key((string)r["name"]!), (string)r["kind"]!)).ToDictionary(g => g.Key, g => (Guid)g.First()["category"]!);
        var done = new Dictionary<(string?, string?, string), (string?, Guid?)>();
        return (name, category, minor) =>
        {
            var kind = minor < 0 ? "expense" : "income";
            if (done.TryGetValue((name, category, kind), out var ready)) return ready;
            var key = FileText.Key(name ?? "");
            var contact = key.Length < 3 ? default : contacts.FirstOrDefault(p => p.Key == key) is { Name: not null } same ? same : contacts.FirstOrDefault(p => p.Key.Length >= 4 && key.StartsWith(p.Key, StringComparison.Ordinal));
            Guid? Fits(Guid? id) => id is not null && categories.Any(x => x.Id == id && x.Kind == kind) ? id : null;
            var chosen = (category is not null ? categories.Where(x => x.Name == FileText.Key(category) && x.Kind == kind).Select(x => (Guid?)x.Id).FirstOrDefault() : null)
                         ?? Fits(contact.Category) ?? (used.TryGetValue((FileText.Key(contact.Name ?? name ?? ""), kind), out var last) ? Fits(last) : null);
            return done[(name, category, kind)] = (contact.Name ?? (name?.Length > 300 ? name[..300] : name), chosen);
        };
    }
}
