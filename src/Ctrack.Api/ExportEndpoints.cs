using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Ctrack.Core;
using Ctrack.Versions;
using Npgsql;
using NpgsqlTypes;
using static Ctrack.Api.Sql;

namespace Ctrack.Api;

/// <summary>
/// A user's own data as one ZIP: a CSV per list, everything again as JSON, and the receipt photos.
/// Runs as the user, so row-level security applies: nothing in it is more than the app shows them.
/// </summary>
public static class ExportEndpoints
{
    public const string RatePolicy = "export";

    /// <summary>
    /// own(x) in the queries below: owned by the user, or by a community they are in (such a record has no other owner, so it would be
    /// in nobody's copy otherwise). What other people share with them is left out, apart from entries they made there.
    /// </summary>
    internal static string Expand(string sql) => System.Text.RegularExpressions.Regex.Replace(sql, @"\bown\((\w+)\)",
        "($1.owner_id = @me or $1.owner_id is null and $1.community_id in (select cm.community_id from app.community_members cm where cm.user_id = @me))");

    private static readonly (string File, string Sql)[] Lists =
    [
        ("profile", """select email, display_name as name, created_at as "createdAt" from app.users where id = @me"""),
        ("communities", """
            select c.name, m.role, m.joined_at as "joinedAt" from app.community_members m join app.communities c on c.id = m.community_id
            where m.user_id = @me order by c.name
            """),
        ("accounts", """
            select a.id, a.name, a.kind, a.type, a.currency::text as currency, a.opening_minor * 0.01 as "openingBalance", p.name as "envelopeOf", a.archived, a.created_at as "createdAt"
            from app.accounts a left join app.accounts p on p.id = a.parent_id where own(a) order by a.name
            """),
        ("entries", """
            select e.id, e.occurred_on as date, e.kind, e.refund, e.amount_minor * 0.01 as amount, e.currency::text as currency, a.name as account, t.name as "toAccount",
                   e.to_amount_minor * 0.01 as "arrivedAmount", case when e.to_amount_minor is not null then t.currency::text end as "arrivedCurrency",
                   d.payee_text as contact, c.name as category, d.note, array_to_string(d.tags, ', ') as tags,
                   e.visibility, d.entry_id is null as "detailsHidden", e.created_by = @me as "recordedByMe", e.source, e.created_at as "createdAt"
            from app.entries e left join app.accounts a on a.id = e.account_id left join app.accounts t on t.id = e.to_account_id
            left join app.entry_details d on d.entry_id = e.id left join app.categories c on c.id = d.category_id
            where e.created_by = @me or own(a) or own(t) order by e.occurred_on, e.created_at
            """),
        ("planned", """
            select r.name, r.next_due as "nextDue", r.expected_minor * 0.01 as amount, r.currency::text as currency, r.interval_unit as "repeatUnit", r.interval_count as "repeatEvery",
                   a.name as account, c.name as category, r.payee_text as contact, r.note, r.iban, r.reference, r.active
            from app.recurring_costs r left join app.accounts a on a.id = r.account_id left join app.categories c on c.id = r.category_id
            where own(r) order by r.next_due
            """),
        ("projects", """
            select p.name as project, p.status, p.currency::text as currency, p.budget_minor * 0.01 as budget, p.reserve_percent as "reservePercent", p.ends_on as "endsOn",
                   s.name as section, l.text as line, l.state, l.qty as quantity, l.unit, l.unit_price_minor * 0.01 as "unitPrice", coalesce(l.currency, p.currency)::text as "unitPriceCurrency", t.chosen_minor * 0.01 as total, l.contact, l.link, l.note,
                   (select string_agg(o.name || ': ' || (o.unit_price_minor * 0.01)::text || ' ' || coalesce(o.currency, p.currency) || case when o.chosen then ' (chosen)' else '' end || coalesce(' - ' || o.note, ''), '; ' order by o.position)
                    from app.project_offers o where o.line_id = l.id) as offers
            from app.projects p left join app.project_sections s on s.project_id = p.id left join app.project_lines l on l.section_id = s.id
            left join app.project_line_figures t on t.id = l.id where own(p) order by p.created_at, s.position, l.position
            """),
        ("forecasts", """
            select f.name as forecast, f.currency::text as currency, r.kind, coalesce(k.name, r.grp, a.name, r.label) as row, r.grp is not null as "wholeGroup",
                   (f.starts_on + make_interval(months => (p.n::int - 1) * f.months / f.parts))::date as "from", f.months / f.parts as months, p.minor * 0.01 as amount
            from app.forecasts f join app.forecast_rows r on r.forecast_id = f.id cross join unnest(r.amounts) with ordinality p(minor, n)
            left join app.categories k on k.id = r.category_id left join app.accounts a on a.id = r.account_id where own(f) order by f.starts_on, f.id, r.kind desc, r.id, p.n
            """),
        ("cost-centres", """
            select c.name as "costCentre", s.occurred_on as date, s.minor * 0.01 as amount, c.currency::text as currency, s.part as "partOfPayment", s.paid_by as "paidBy", s.contact, s.category, s.account, c.archived
            from app.cost_centres c left join lateral app.cost_centre_spending(c.id, '-infinity', 'infinity') s on true where own(c) order by c.name, c.id, s.occurred_on, s.entry_id
            """),
        ("loans", """
            select a.name as loan, a.currency::text as currency, app.loan_owed(a.id) * 0.01 as owed, t.kind, r.valid_from as "rateFrom", r.rate as "ratePerYear", p.first_due as "nextDue", p.last_due as "lastDue"
            from app.loan_terms t join app.accounts a on a.id = t.account_id join app.loan_rates r on r.account_id = t.account_id
            left join lateral (select min(r_due) as first_due, max(r_due) as last_due from app.loan_plan(a.id)) p on true where own(a) order by a.name, r.valid_from
            """),
        ("categories", """
            select name, kind, grp as "group", archived from app.categories where own(categories) order by kind, name
            """),
        ("contacts", """
            select p.name, c.name as "usualCategory" from app.payees p left join app.categories c on c.id = p.default_category_id where own(p) order by p.name
            """),
        ("assets", """
            select i.name, i.category, i.status, p.name as "partOf", l.name as location, i.purchased_on as "purchasedOn", i.purchase_minor * 0.01 as "purchasePrice", i.currency::text as currency,
                   app.asset_value(i.id) * 0.01 as value, i.valuation as "valueChange", i.yearly_change as "percentAYear", i.useful_life_months as "monthsOfUse", i.current_value_minor * 0.01 as "enteredValue", i.value_as_of as "enteredValueOf", i.warranty_until as "warrantyUntil", i.serial, i.sold_on as "soldOn", i.sold_minor * 0.01 as "soldFor", i.notes
            from app.items i left join app.items p on p.id = i.parent_id left join app.locations l on l.id = i.location_id where own(i) order by i.name
            """),
        ("items", """
            select p.id, p.name, p.brand, p.category, p.is_food as "isFood", p.unit, p.min_qty as "minimum", p.barcode, l.name as location, p.archived
            from app.products p left join app.locations l on l.id = p.default_location_id where own(p) order by p.name
            """),
        ("stock", """
            select p.name as item, b.qty_initial as bought, b.qty_left as "left", p.unit, b.total_minor * 0.01 as price, b.currency::text as currency, b.purchased_on as "purchasedOn",
                   b.store as merchant, b.best_before as "bestBefore", b.opened_on as "openedOn", b.status, l.name as location
            from app.stock_batches b join app.products p on p.id = b.product_id left join app.locations l on l.id = b.location_id
            where own(p) or b.added_by = @me order by b.purchased_on
            """),
        ("purchase-list", """
            select coalesce(sl.name, 'General') as list, s.text, p.name as item, s.qty, s.source, s.created_at as "createdAt", s.done_at as "doneAt"
            from app.shopping_items s left join app.products p on p.id = s.product_id left join app.shopping_lists sl on sl.id = s.list_id
            where own(s) or s.added_by = @me order by sl.created_at nulls first, s.position
            """),
        ("locations", """
            select l.name, t.name as type from app.locations l left join app.location_types t on t.id = l.type_id where own(l) order by l.name
            """),
        ("documents", """
            select d.id, d.title, d.type, d.party as "otherParty", array_to_string(d.tags, ', ') as tags, d.valid_from as "validFrom", d.valid_until as "validUntil",
                   d.notice_days as "noticeDays", d.note, v.no as version, v.file_name as "fileName", v.bytes, v.created_at as "addedAt",
                   (select string_agg(coalesce(p.name, lp.name || ': ' || pl.text, op.name || ': ' || ol.text || ', ' || o.name), '; ' order by l.created_at)
                    from app.document_links l left join app.projects p on p.id = l.project_id left join app.project_lines pl on pl.id = l.project_line_id left join app.projects lp on lp.id = pl.project_id
                    left join app.project_offers o on o.id = l.offer_id left join app.project_lines ol on ol.id = o.line_id left join app.projects op on op.id = ol.project_id
                    where l.document_id = d.id) as projects
            from app.documents d join app.document_versions v on v.document_id = d.id where own(d) and d.deleted_at is null order by d.title, d.id, v.no
            """),
        ("receipts", """
            select r.id, r.entry_id as "entryId", r.store as merchant, r.purchased_on as date, r.total_minor * 0.01 as total, r.currency::text as currency,
                   l.line_no as "lineNo", l.line_text as item, l.qty as quantity, l.total_minor * 0.01 as amount, p.name as "matchedItem"
            from app.receipts r left join app.receipt_lines l on l.receipt_id = r.id left join app.products p on p.id = l.product_id
            where r.created_by = @me order by r.purchased_on, r.id, l.line_no
            """),
    ];

    /// <summary>
    /// The same data once more as stored, with its ids, so that a backup can be put back later. New tables that hold users' data belong here;
    /// a test compares this list with the database.
    /// </summary>
    public static readonly (string Table, string Where)[] Raw =
    [
        ("accounts", "own(x)"),
        ("cards", "x.owner_id = @me"),
        ("categories", "own(x)"),
        ("payees", "own(x)"),
        ("entries", "(x.created_by = @me or exists (select 1 from app.accounts a where a.id in (x.account_id, x.to_account_id) and own(a)))"),
        ("entry_details", "exists (select 1 from app.entries e where e.id = x.entry_id and (e.created_by = @me or exists (select 1 from app.accounts a where a.id in (e.account_id, e.to_account_id) and own(a))))"),
        ("entry_splits", "exists (select 1 from app.entries e where e.id = x.entry_id and (e.created_by = @me or exists (select 1 from app.accounts a where a.id in (e.account_id, e.to_account_id) and own(a))))"),
        ("entry_viewers", "exists (select 1 from app.entries e where e.id = x.entry_id and (e.created_by = @me or exists (select 1 from app.accounts a where a.id in (e.account_id, e.to_account_id) and own(a))))"),
        ("entry_item_links", "exists (select 1 from app.entries e where e.id = x.entry_id and (e.created_by = @me or exists (select 1 from app.accounts a where a.id in (e.account_id, e.to_account_id) and own(a))))"),
        ("location_types", "own(x)"),
        ("locations", "own(x)"),
        ("items", "own(x)"),
        ("products", "own(x)"),
        ("product_aliases", "exists (select 1 from app.products p where p.id = x.product_id and own(p))"),
        ("stock_batches", "x.added_by = @me or exists (select 1 from app.products p where p.id = x.product_id and own(p))"),
        ("stock_movements", "x.by_user = @me or exists (select 1 from app.stock_batches b join app.products p on p.id = b.product_id where b.id = x.batch_id and (b.added_by = @me or own(p)))"),
        ("recurring_costs", "own(x)"),
        ("shopping_lists", "own(x)"),
        ("shopping_items", "own(x) or x.added_by = @me"),
        ("projects", "own(x)"),
        ("plugin_records", "own(x)"),
        ("project_sections", "exists (select 1 from app.projects p where p.id = x.project_id and own(p))"),
        ("project_lines", "exists (select 1 from app.projects p where p.id = x.project_id and own(p))"),
        ("project_offers", "exists (select 1 from app.project_lines l join app.projects p on p.id = l.project_id where l.id = x.line_id and own(p))"),
        ("project_entries", "exists (select 1 from app.projects p where p.id = x.project_id and own(p))"),
        ("documents", "own(x)"),
        ("document_versions", "exists (select 1 from app.documents d where d.id = x.document_id and own(d))"),
        ("document_links", "exists (select 1 from app.documents d where d.id = x.document_id and own(d))"),
        ("forecasts", "own(x)"),
        ("forecast_accounts", "exists (select 1 from app.forecasts f where f.id = x.forecast_id and own(f))"),
        ("forecast_rows", "exists (select 1 from app.forecasts f where f.id = x.forecast_id and own(f))"),
        ("cost_centres", "own(x)"),
        ("analytics_views", "x.owner_id = @me"),
        ("cost_centre_entries", "exists (select 1 from app.cost_centres c where c.id = x.centre_id and own(c))"),
        ("loan_terms", "exists (select 1 from app.accounts a where a.id = x.account_id and own(a))"),
        ("loan_rates", "exists (select 1 from app.accounts a where a.id = x.account_id and own(a))"),
        ("loan_payments", "exists (select 1 from app.accounts a where a.id = x.account_id and own(a))"),
        ("imports", "x.user_id = @me"),
        ("import_rows", "exists (select 1 from app.imports i where i.id = x.import_id and i.user_id = @me)"),
        ("bank_refs", "x.created_by = @me"),
        ("import_memory", "x.user_id = @me"),
        ("receipts", "x.created_by = @me"),
        ("receipt_lines", "exists (select 1 from app.receipts r where r.id = x.receipt_id and r.created_by = @me)"),
        ("receipt_scans", "x.created_by = @me"),
        ("user_preferences", "x.user_id = @me"),
        ("communities", "exists (select 1 from app.community_members m where m.community_id = x.id and m.user_id = @me)"),
        ("community_members", "x.user_id = @me"),
    ];

    public static void MapExportEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api").RequireAuthorization();

        // decimalComma: spreadsheets in many countries expect "12,50" and semicolons between the columns.
        api.MapGet("/export", async (bool? decimalComma, HttpContext ctx, Db db, FileVault vault) =>
        {
            FileStream file;
            try { (file, _) = await CreateAsync(db, vault, ctx.User.UserId(), decimalComma ?? false, raw: false,
                (c, t) => Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "data.export"), ctx.RequestAborted); }
            catch (IOException) { return NoSpace(); }
            ctx.Response.Headers.CacheControl = "private, no-store";
            return Results.File(file, "application/zip", $"ctrack-export-{DateTime.UtcNow:yyyy-MM-dd}.zip");
        }).RequireRateLimiting(RatePolicy);
    }

    internal static IResult NoSpace() => Results.Problem("The server does not have enough free space to create the backup.", statusCode: StatusCodes.Status507InsufficientStorage);

    /// <summary>The ZIP as an open temporary file at its start; it disappears when it is closed.</summary>
    internal static async Task<(FileStream File, int Missing)> CreateAsync(Db db, FileVault vault, Guid user, bool decimalComma, bool raw, Func<NpgsqlConnection, NpgsqlTransaction, Task> audit, CancellationToken ct)
    {
        // On disk, not in memory: photos can add up.
        var file = new FileStream(Path.Combine(Path.GetTempPath(), $"ctrack-export-{Guid.NewGuid():N}"), new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Options = FileOptions.DeleteOnClose | FileOptions.Asynchronous,
            UnixCreateMode = OperatingSystem.IsWindows() ? null : UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });
        var missing = 0;
        try
        {
            await db.AsUserAsync(user, async (c, t) =>
            {
                using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
                {
                    await WriteAsync(zip, c, t, user, decimalComma);
                    missing = await WriteFilesAsync(zip, c, t, vault, user, bin: raw, ct);
                    if (raw)
                    {
                        await WriteRawAsync(zip, c, t, user);
                        await TextAsync(zip, CopyManifest.FileName, CopyManifest.Of("person", Schema.Newest).ToJson());
                    }
                }
                await audit(c, t);
                return true;
            }, ct, System.Data.IsolationLevel.RepeatableRead); // everything as of one moment, also when someone writes meanwhile
            file.Position = 0;
            return (file, missing);
        }
        catch
        {
            await file.DisposeAsync();
            throw;
        }
    }

    /// <summary>Columns that name an entry, an account or an asset the person may not see, in records they do see; and who may see it.</summary>
    private static readonly (string Table, string Column, string Seen)[] NamingColumns = [
        ("items", "purchase_entry_id", "app.can_see_details($)"), ("items", "sold_entry_id", "app.can_see_details($)"), ("items", "loan_account_id", "app.member_role($) is not null"),
        ("recurring_costs", "paid_entry_id", "app.can_see_details($)"), ("loan_payments", "principal_entry_id", "app.can_see_details($)"), ("loan_payments", "interest_entry_id", "app.can_see_details($)"),
        ("loan_terms", "pay_account_id", "app.member_role($) is not null"), ("loan_terms", "item_id", "exists (select 1 from app.items i where i.id = $)")];

    private static async Task WriteRawAsync(ZipArchive zip, NpgsqlConnection c, NpgsqlTransaction t, Guid me)
    {
        foreach (var (table, where) in Raw)
        {
            // One row per line. The names come from the list above, never from a request.
            await using var w = new StreamWriter(zip.CreateEntry($"restore/{table}.jsonl").Open(), new UTF8Encoding(false));
            // Nor which entry something was bought, sold or paid with, when the person may not see that entry.
            var hide = string.Concat(NamingColumns.Where(n => n.Table == table).Select(n => $" - case when x.{n.Column} is null or {n.Seen.Replace("$", $"x.{n.Column}")} then '' else '{n.Column}' end"));
            await using var r = await Cmd(c, t, Expand(table == "entries"
                // The bank's reference is not among what others may see of an entry.
                ? $"select (to_jsonb(x) - case when x.created_by = @me then '' else 'source_ref' end)::text from app.entries x where {where}"
                : $"select (to_jsonb(x) - 'image' - 'wrapped_key' - 'storage_key' - 'text_sealed'{hide})::text from app.{table} x where {where}")).P("me", me, NpgsqlDbType.Uuid).ExecuteReaderAsync();
            while (await r.ReadAsync()) await w.WriteLineAsync(r.GetString(0));
        }
    }

    private static async Task WriteAsync(ZipArchive zip, NpgsqlConnection c, NpgsqlTransaction t, Guid me, bool decimalComma)
    {
        var all = new Dictionary<string, object?> { ["format"] = 1, ["exportedAt"] = DateTime.UtcNow };
        foreach (var (name, sql) in Lists)
        {
            var rows = await Cmd(c, t, Expand(sql)).P("me", me, NpgsqlDbType.Uuid).RowsAsync();
            all[name] = rows;
            if (rows.Count > 0) await TextAsync(zip, $"{name}.csv", Csv(rows, decimalComma));
        }
        await TextAsync(zip, "data.json", JsonSerializer.Serialize(all, new JsonSerializerOptions { WriteIndented = true }));

        // One photo at a time.
        var photos = await Cmd(c, t, "select id, content_type as type from app.receipt_scans where created_by = @me and image is not null order by created_at")
            .P("me", me, NpgsqlDbType.Uuid).RowsAsync();
        foreach (var p in photos)
        {
            var ext = p["type"] switch { "image/jpeg" => "jpg", "image/png" => "png", "image/heif" => "heif", "image/tiff" => "tiff", "application/pdf" => "pdf", _ => "bin" };
            if (await Cmd(c, t, "select image from app.receipt_scans where id = @id").P("id", p["id"], NpgsqlDbType.Uuid).ExecuteScalarAsync() is not byte[] bytes) continue;
            await using var entry = zip.CreateEntry($"receipt-photos/{p["id"]}.{ext}", CompressionLevel.NoCompression).Open();
            await entry.WriteAsync(bytes);
        }
    }

    /// <summary>
    /// Every version of the documents, readable, in a folder per document. A file the server can't read doesn't stop the copy of all the
    /// others, but it is said, in the copy itself.
    /// </summary>
    private static async Task<int> WriteFilesAsync(ZipArchive zip, NpgsqlConnection c, NpgsqlTransaction t, FileVault vault, Guid me, bool bin, CancellationToken ct)
    {
        var files = await Cmd(c, t, Expand("""
            select d.id, d.title, v.no, v.file_name as name, v.storage_key as key, v.wrapped_key as wrapped, v.bytes, d.deleted_at is not null as binned
            from app.documents d join app.document_versions v on v.document_id = d.id where own(d) and (d.deleted_at is null or @bin) order by d.title, d.id, v.no
            """)).P("me", me, NpgsqlDbType.Uuid).P("bin", bin, NpgsqlDbType.Boolean).RowsAsync();
        // The copy lies on the server's disk until it is sent, next to the database.
        if (files.Count > 0 && new DriveInfo(Path.GetTempPath()).AvailableFreeSpace < files.Sum(f => (long)f["bytes"]!) + (512L << 20))
            throw new IOException("Not enough space for the copy");
        var unreadable = new StringBuilder();
        var missing = 0;
        foreach (var f in files)
        {
            var title = DocumentEndpoints.CleanName(((string)f["title"]!).Replace('/', '-').Replace('\\', '-'));
            // The short id keeps two documents with the same title apart; the version's number keeps their files apart.
            var path = $"documents/{(f["binned"] is true ? "in the bin/" : "")}{(title.Length > 80 ? title[..80].Trim() : title)} ({f["id"]!.ToString()![..8]})/{f["no"]} {f["name"]}";
            try
            {
                await using var file = await vault.OpenAsync((Guid)f["key"]!, (byte[])f["wrapped"]!, ct);
                await using var entry = zip.CreateEntry(path, CompressionLevel.NoCompression).Open();
                await file.CopyToAsync(entry, ct);
            }
            catch (FileUnreadableException e) { missing++; unreadable.Append(path).Append(": ").Append(e.Message).Append("\r\n"); }
        }
        if (unreadable.Length > 0) await TextAsync(zip, "documents/MISSING.txt", "These files could not be read on the server:\r\n" + unreadable);
        return missing;
    }

    private static async Task TextAsync(ZipArchive zip, string name, string text)
    {
        // The byte order mark makes Excel read č, š and ž correctly.
        await using var w = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(name.EndsWith(".csv", StringComparison.Ordinal)));
        await w.WriteAsync(text);
    }

    internal static string Csv(List<Dictionary<string, object?>> rows, bool decimalComma)
    {
        var separator = decimalComma ? ';' : ',';
        var numbers = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        if (decimalComma) numbers.NumberFormat.NumberDecimalSeparator = ",";
        var csv = new StringBuilder();
        csv.AppendJoin(separator, rows[0].Keys).Append("\r\n");
        foreach (var row in rows) csv.AppendJoin(separator, row.Values.Select(Cell)).Append("\r\n");
        return csv.ToString();

        string Cell(object? value)
        {
            var text = value switch
            {
                null => "",
                bool b => b ? "yes" : "no",
                decimal d => d.ToString("0.00##", numbers),
                DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                DateTime d => d.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                // A text that starts like a formula would be run by a spreadsheet; the apostrophe makes it text.
                string s => s.Length > 0 && "=+-@\t\r".Contains(s[0]) ? "'" + s : s,
                IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
                _ => value.ToString() ?? "",
            };
            return text.AsSpan().IndexOfAny(['"', separator, '\n', '\r']) >= 0 ? $"\"{text.Replace("\"", "\"\"")}\"" : text;
        }
    }
}
