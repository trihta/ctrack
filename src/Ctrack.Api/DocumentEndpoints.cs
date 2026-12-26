using System.Security.Cryptography;
using Ctrack.Core;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;
using Npgsql;
using NpgsqlTypes;
using static Ctrack.Api.Sql;

namespace Ctrack.Api;

/// <param name="NoticeDays">How many days before the end something has to be done, like cancelling a contract.</param>
public sealed record DocumentBody(string Title, string? Type, string? Party, string? Note, string[]? Tags, DateOnly? ValidFrom, DateOnly? ValidUntil, int? NoticeDays, Guid? CommunityId = null);
public sealed record SearchBody(string? Text);
/// <param name="Kind">account, entry, planned, item, project, project-line or offer.</param>
public sealed record DocumentLinkBody(string Kind, Guid RecordId);

/// <summary>
/// Documents: contracts, invoices, warranties and other files, kept with what they are about. The database decides who sees one;
/// the file itself is encrypted in the vault and only ever sent through here, never by a link to where it lies.
/// </summary>
public static class DocumentEndpoints
{
    public const string UploadPolicy = "document-upload";
    /// <summary>The file's name, percent-encoded. Not in the address: names of documents don't belong into logs.</summary>
    public const string NameHeader = "X-File-Name";
    public const string SearchPolicy = "document-search";
    private const int MaxText = 500_000;

    private static readonly Dictionary<string, string> LinkColumns = new()
    {
        ["account"] = "account_id", ["entry"] = "entry_id", ["planned"] = "planned_id", ["item"] = "item_id", ["project"] = "project_id",
        ["project-line"] = "project_line_id", ["offer"] = "offer_id",
    };

    private const string DocumentSql = """
        select d.id, d.title, d.type, d.party, d.note, d.tags, d.valid_from as "validFrom", d.valid_until as "validUntil", d.notice_days as "noticeDays",
               (d.valid_until - coalesce(d.notice_days, 0)) as "actBy", d.created_at as "createdAt", d.changed_at as "changedAt", d.deleted_at as "deletedAt",
               d.community_id as "communityId", (d.owner_id is null) as "communityOwned", (d.owner_id = app.current_user_id()) is true as mine,
               (d.deleted_at is null and app.can_edit_shared(d.owner_id, d.shared_account_id, d.community_id)) is true as "canEdit",
               app.can_delete_document(d.owner_id, d.community_id) as "canDelete",
               v.id as "versionId", v.no as "versionNo", v.file_name as "fileName", v.content_type as "contentType", v.bytes, d.source, (v.text_at is null) as "textMissing",
               coalesce((select json_agg(json_build_object('id', l.id, 'kind', case when l.account_id is not null then 'account' when l.entry_id is not null then 'entry'
                                                             when l.planned_id is not null then 'planned' when l.item_id is not null then 'item'
                                                             when l.project_line_id is not null then 'project-line' when l.offer_id is not null then 'offer' else 'project' end,
                                                           'recordId', coalesce(l.account_id, l.entry_id, l.planned_id, l.item_id, l.project_id, l.project_line_id, l.offer_id),
                                                           'name', coalesce(a.name, r.name, i.name, p.name, pl.text, o.name || ' (' || ol.text || ')', ed.payee_text, 'Entry'),
                                                           'projectId', coalesce(p.id, pl.project_id, ol.project_id), 'on', e.occurred_on) order by l.created_at)
                         from app.document_links l left join app.accounts a on a.id = l.account_id left join app.recurring_costs r on r.id = l.planned_id
                         left join app.items i on i.id = l.item_id left join app.projects p on p.id = l.project_id
                         left join app.project_lines pl on pl.id = l.project_line_id left join app.project_offers o on o.id = l.offer_id left join app.project_lines ol on ol.id = o.line_id
                         left join app.entries e on e.id = l.entry_id left join app.entry_details ed on ed.entry_id = l.entry_id
                         where l.document_id = d.id), '[]') as links
        from app.documents d
        join lateral (select * from app.document_versions where document_id = d.id order by no desc limit 1) v on true
        """;

    private static Task<IResult> Run(HttpContext ctx, Db db, Func<NpgsqlConnection, NpgsqlTransaction, Task<IResult>> work) =>
        Endpoints.Guard(() => db.AsUserAsync<IResult>(ctx.User.UserId(), work));

    public static void MapDocumentEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api").RequireAuthorization();

        api.MapGet("/documents", (bool? bin, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, DocumentSql + (bin == true ? " where d.deleted_at is not null order by d.deleted_at desc" : " where d.deleted_at is null order by d.changed_at desc")).RowsAsync())));

        // What the app needs to know before it offers an upload.
        api.MapGet("/documents/status", (HttpContext ctx, Db db, FileVault vault, IConfiguration config) => Run(ctx, db, async (c, t) =>
        {
            var s = (await Cmd(c, t, """
                select max_file_mb * 1048576::bigint as "maxFileBytes", max_person_mb * 1048576::bigint as "quotaBytes", app.file_bytes() as "usedBytes", app.files_open() as open from app.file_settings
                """).RowAsync())!;
            s["closed"] = !vault.Ready ? "key" : s["open"] is true || Demo.Minutes(config) is not null ? null : "backup"; // a demo has nothing to back up
            s.Remove("open");
            return Results.Ok(s);
        }));

        api.MapGet("/documents/{id:guid}", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var document = await Cmd(c, t, DocumentSql + " where d.id = @id").P("id", id, NpgsqlDbType.Uuid).RowAsync();
            if (document is null) return Results.NotFound();
            var versions = await Cmd(c, t, """
                select v.id, v.no, v.file_name as "fileName", v.content_type as "contentType", v.bytes, v.created_at as "createdAt", u.display_name as "addedBy"
                from app.document_versions v left join app.users u on u.id = v.created_by where v.document_id = @id order by v.no desc
                """).P("id", id, NpgsqlDbType.Uuid).RowsAsync();
            return Results.Ok(new { document, versions });
        }));

        // Words inside the files. In the body, not the address. The texts are opened one by one here; the database can't read them.
        api.MapPost("/documents/search", async (SearchBody b, HttpContext ctx, Db db, FileVault vault, IConfiguration config) =>
        {
            var words = Fold(b.Text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct().Take(10).ToArray();
            if (words.Length == 0 || b.Text!.Length > 200 || !vault.Ready) return Results.Ok(Array.Empty<object>());
            // One at a time per person: opening the texts is work for the server.
            var turn = Searches.GetOrAdd(ctx.User.UserId(), _ => new SemaphoreSlim(1));
            if (!await turn.WaitAsync(TimeSpan.FromSeconds(10), ctx.RequestAborted))
                return Results.Problem("Your previous search is still running. Try again shortly.", statusCode: StatusCodes.Status429TooManyRequests);
            try
            {
                return await SearchAsync(ctx, db, vault, words, (long)(config.GetValue("Files:SearchMegabytes", 50.0) * (1 << 20)),
                    TimeSpan.FromSeconds(config.GetValue("Files:SearchSeconds", 5.0)));
            }
            finally { turn.Release(); }
        }).RequireRateLimiting(SearchPolicy);

        // The browser took the text out of a PDF. Only once, and only from someone who may change the document.
        api.MapPut("/document-versions/{id:guid}/text", (Guid id, SearchBody b, HttpContext ctx, Db db, FileVault vault) =>
        {
            if (b.Text is { Length: > MaxText * 2 }) return Task.FromResult(Results.BadRequest("The text is too long"));
            return Run(ctx, db, async (c, t) =>
            {
                var v = await Cmd(c, t, "select storage_key, wrapped_key from app.document_versions where id = @id").P("id", id, NpgsqlDbType.Uuid).RowAsync();
                if (v is null) return Results.NotFound();
                var text = ForSearch(b.Text ?? "");
                byte[]? sealed_;
                try { sealed_ = text.Length == 0 ? null : vault.SealText((Guid)v["storage_key"]!, (byte[])v["wrapped_key"]!, text); }
                catch (FileUnreadableException e) { return Results.Conflict(e.Message); }
                return await Cmd(c, t, "select app.set_version_text(@id, @text)").P("id", id, NpgsqlDbType.Uuid).P("text", sealed_, NpgsqlDbType.Bytea).ExecuteScalarAsync() is true
                    ? Results.NoContent() : Results.NotFound();
            });
        }).WithMetadata(new BodyLimit(MaxText * 2 * 4)); // a character is up to 4 bytes

        // A receipt's photo, kept as a document of its entry. It is the caller's own, like the scan.
        api.MapPost("/receipts/scans/{id:guid}/keep", async (Guid id, HttpContext ctx, Db db, FileVault vault) =>
        {
            Dictionary<string, object?>? scan = null;
            var refused = await Run(ctx, db, async (c, t) =>
            {
                scan = await Cmd(c, t, """
                    select s.image, s.content_type, s.entry_id, s.document_id, coalesce(nullif(r.store, ''), 'Receipt') as store, r.purchased_on as on,
                           fs.max_file_mb * 1048576::bigint as limit, fs.max_person_mb * 1048576::bigint - app.file_bytes() as left, app.files_open() as open
                    from app.receipt_scans s join app.receipts r on r.id = s.receipt_id, app.file_settings fs where s.id = @id and s.status = 'applied'
                    """).P("id", id, NpgsqlDbType.Uuid).RowAsync();
                return scan is null ? Results.NotFound()
                    : scan["document_id"] is Guid there ? Results.Ok(new { id = there })
                    : scan["image"] is null ? Results.Conflict("The photo was already deleted.")
                    : !vault.Ready || scan["open"] is not true ? Results.Conflict("File storage is not available yet. See Documents.")
                    : !vault.Store.HasRoom(((byte[])scan["image"]!).Length) ? Results.Problem("Files cannot be stored because the server is running out of disk space.", statusCode: StatusCodes.Status507InsufficientStorage)
                    : Results.Empty;
            });
            if (refused is not Microsoft.AspNetCore.Http.HttpResults.EmptyHttpResult) return refused;
            var image = (byte[])scan!["image"]!;
            var on = (DateOnly)scan["on"]!;
            var name = CleanName($"{scan["store"]} {on:yyyy-MM-dd}{((string)scan["content_type"]! switch { "application/pdf" => ".pdf", "image/png" => ".png", "image/webp" => ".webp", _ => ".jpg" })}");
            if (FileKind.Of(image.AsSpan(0, Math.Min(image.Length, 4096)), name) is not { } type) return Results.Conflict("This photo cannot be kept as a document.");
            return await StoreAsync(ctx, db, vault, new MemoryStream(image), name, type, (long)scan["limit"]!, (long)scan["left"]!, null, async (c, t) =>
            {
                // Two clicks at the same moment: the second waits here and finds the document.
                if (await Cmd(c, t, "select document_id from app.receipt_scans where id = @id for update").P("id", id, NpgsqlDbType.Uuid).ExecuteScalarAsync() is Guid)
                    throw new PostgresException("Already kept", "ERROR", "ERROR", "23505");
                var title = $"{scan["store"]}, {on.Day}. {on.Month}. {on.Year}";
                var made = (Guid)(await Cmd(c, t, "insert into app.documents (owner_id, title, type, source) values (app.current_user_id(), @title, 'Receipt', 'receipt') returning id")
                    .P("title", title.Length > 200 ? title[..200] : title, NpgsqlDbType.Text).ExecuteScalarAsync())!;
                if (scan["entry_id"] is Guid entry) await LinkAsync(c, t, made, "entry", entry);
                await Cmd(c, t, "update app.receipt_scans set document_id = @doc where id = @id").P("doc", made, NpgsqlDbType.Uuid).P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
                return made;
            });
        }).RequireRateLimiting(UploadPolicy);

        // The limit is a setting, applied before the first byte is read. The file is the whole body, so it is encrypted while it arrives and never lies readable in a temporary file.
        api.MapPost("/documents", (HttpContext ctx, Db db, FileVault vault) => ReceiveAsync(ctx, db, vault, null)).RequireRateLimiting(UploadPolicy).WithMetadata(new BodyLimit(null));
        api.MapPost("/documents/{id:guid}/versions", (Guid id, HttpContext ctx, Db db, FileVault vault) => ReceiveAsync(ctx, db, vault, id)).RequireRateLimiting(UploadPolicy).WithMetadata(new BodyLimit(null));

        api.MapPut("/documents/{id:guid}", (Guid id, DocumentBody b, HttpContext ctx, Db db) =>
        {
            var tags = (b.Tags ?? []).Select(x => x?.Trim() ?? "").Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (Wrong(b, tags) is { } wrong) return Task.FromResult(Results.BadRequest(wrong));
            return Run(ctx, db, async (c, t) =>
            {
                if (!await CanShareWithAsync(c, t, b.CommunityId)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                var n = await Cmd(c, t, """
                    update app.documents set title = @title, type = @type, party = @party, note = @note, tags = @tags, valid_from = @from, valid_until = @until, notice_days = @notice,
                      community_id = case when owner_id is null then community_id else @community end
                    where id = @id
                    """).P("title", b.Title.Trim(), NpgsqlDbType.Text).P("type", Text(b.Type), NpgsqlDbType.Text).P("party", Text(b.Party), NpgsqlDbType.Text).P("note", Text(b.Note), NpgsqlDbType.Text)
                    .P("tags", tags, NpgsqlDbType.Array | NpgsqlDbType.Text).P("from", b.ValidFrom, NpgsqlDbType.Date).P("until", b.ValidUntil, NpgsqlDbType.Date)
                    .P("notice", b.ValidUntil is null ? null : b.NoticeDays, NpgsqlDbType.Integer).P("community", b.CommunityId, NpgsqlDbType.Uuid).P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
                return n == 0 ? Results.NotFound() : Results.NoContent();
            });
        });

        // Into the bin first; from there for good. The file itself goes with the nightly tidying.
        api.MapDelete("/documents/{id:guid}", (Guid id, bool? forGood, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var done = forGood == true
                ? await Cmd(c, t, "delete from app.documents where id = @id").P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync() > 0
                : await Cmd(c, t, "select app.bin_document(@id, true)").P("id", id, NpgsqlDbType.Uuid).ExecuteScalarAsync() is true;
            if (done) await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), forGood == true ? "document.delete" : "document.bin", id.ToString());
            return done ? Results.NoContent() : Results.NotFound();
        }));

        api.MapPost("/documents/{id:guid}/restore", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            await Cmd(c, t, "select app.bin_document(@id, false)").P("id", id, NpgsqlDbType.Uuid).ExecuteScalarAsync() is true ? Results.NoContent() : Results.NotFound()));

        api.MapPost("/documents/{id:guid}/links", (Guid id, DocumentLinkBody b, HttpContext ctx, Db db) =>
        {
            if (!LinkColumns.ContainsKey(b.Kind ?? "")) return Task.FromResult(Results.BadRequest("Unknown kind of record"));
            return Run(ctx, db, async (c, t) =>
            {
                await LinkAsync(c, t, id, b.Kind!, b.RecordId);
                return Results.NoContent();
            });
        });

        api.MapDelete("/documents/{id:guid}/links/{link:guid}", (Guid id, Guid link, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            await Cmd(c, t, "delete from app.document_links where id = @link and document_id = @id").P("link", link, NpgsqlDbType.Uuid).P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync() == 0
                ? Results.NotFound() : Results.NoContent()));

        // A download, or shown by the browser itself for pictures and PDF only.
        api.MapGet("/document-versions/{id:guid}/file", async (Guid id, bool? show, HttpContext ctx, Db db, FileVault vault) =>
        {
            var v = await db.AsUserAsync(ctx.User.UserId(), (c, t) =>
                Cmd(c, t, "select file_name, content_type, bytes, storage_key, wrapped_key from app.document_versions where id = @id").P("id", id, NpgsqlDbType.Uuid).RowAsync());
            if (v is null) return Results.NotFound();
            FileVault.OpenFile file;
            try { file = await vault.OpenAsync((Guid)v["storage_key"]!, (byte[])v["wrapped_key"]!, ctx.RequestAborted); }
            catch (FileUnreadableException e) { return Results.Problem(e.Message, statusCode: StatusCodes.Status500InternalServerError); }
            await using (file)
            {
                var type = (string)v["content_type"]!;
                var disposition = new ContentDispositionHeaderValue(show == true && FileKind.Previewable(type) ? "inline" : "attachment");
                disposition.SetHttpFileName((string)v["file_name"]!);
                var h = ctx.Response.Headers;
                h.ContentDisposition = disposition.ToString();
                h.CacheControl = "private, no-store";
                h.XContentTypeOptions = "nosniff";
                ctx.Response.ContentType = type;
                ctx.Response.ContentLength = (long)v["bytes"]!;
                // Damaged further in: the answer breaks off, so nobody takes half a file for a whole one.
                try { await file.CopyToAsync(ctx.Response.Body, ctx.RequestAborted); }
                catch (FileUnreadableException) { ctx.Abort(); }
            }
            return Results.Empty;
        });
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, SemaphoreSlim> Searches = new();
    /// <summary>In the answer to a search: not every text was looked at, because there are too many for one search.</summary>
    public const string IncompleteHeader = "X-Search-Incomplete";

    /// <summary>
    /// The newest documents first, a few at a time, so that no connection to the database waits while texts are opened. Ends early when it
    /// has opened a certain amount or taken too long, and says so.
    /// </summary>
    private static async Task<IResult> SearchAsync(HttpContext ctx, Db db, FileVault vault, string[] words, long most, TimeSpan longest)
    {
        var ct = ctx.RequestAborted;
        var started = System.Diagnostics.Stopwatch.StartNew();
        List<Dictionary<string, object?>> all = [];
        var listed = await Run(ctx, db, async (c, t) =>
        {
            all = await Cmd(c, t, """
                select d.id, v.id as version, octet_length(v.text_sealed)::bigint as size from app.documents d
                join lateral (select * from app.document_versions where document_id = d.id order by no desc limit 1) v on true
                where d.deleted_at is null and v.text_sealed is not null order by d.changed_at desc, d.id
                """).RowsAsync();
            return Results.Empty;
        });
        if (listed is not Microsoft.AspNetCore.Http.HttpResults.EmptyHttpResult) return listed;

        var found = new List<object>();
        var (at, opened) = (0, 0L);
        bool Enough() => opened >= most || started.Elapsed > longest;
        while (at < all.Count && !Enough())
        {
            var take = new List<Guid>();
            for (var bytes = 0L; at + take.Count < all.Count && take.Count < 50 && bytes < 4 << 20; bytes += (long)all[at + take.Count - 1]["size"]!)
                take.Add((Guid)all[at + take.Count]["version"]!);
            // Read again under the person's own rules: what was taken away meanwhile isn't there any more.
            var texts = await db.AsUserAsync(ctx.User.UserId(), (c, t) => Cmd(c, t, """
                select v.id, v.document_id, v.storage_key, v.wrapped_key, v.text_sealed from app.document_versions v where v.id = any (@ids) and v.text_sealed is not null
                """).P("ids", take.ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Uuid).RowsAsync());
            var byVersion = texts.ToDictionary(x => (Guid)x["id"]!);
            foreach (var version in take)
            {
                ct.ThrowIfCancellationRequested();
                if (Enough()) break;
                at++;
                if (!byVersion.TryGetValue(version, out var v)) continue;
                string text;
                try { text = vault.OpenText((Guid)v["storage_key"]!, (byte[])v["wrapped_key"]!, (byte[])v["text_sealed"]!); }
                catch (FileUnreadableException) { continue; }
                opened += text.Length; // as opened: stored it is packed, and a little can become a lot
                var folded = Fold(text);
                if (words.All(w => folded.Contains(w, StringComparison.Ordinal))) found.Add(new { id = (Guid)v["document_id"]!, around = Around(text, folded, words[0]) });
            }
        }
        // In a header, so that the answer stays the list that open tabs expect.
        if (at < all.Count) ctx.Response.Headers[IncompleteHeader] = "true";
        return Results.Ok(found);
    }

    /// <summary>Takes a file as a new document, or as the next version of one.</summary>
    private static async Task<IResult> ReceiveAsync(HttpContext ctx, Db db, FileVault vault, Guid? document)
    {
        var ct = ctx.RequestAborted;
        // One at a time per person: many at once would all be written before the space is counted.
        var turn = Turns.GetOrAdd(ctx.User.UserId(), _ => new SemaphoreSlim(1));
        await turn.WaitAsync(ct);
        try { return await ReceiveOneAsync(ctx, db, vault, document); }
        finally { turn.Release(); }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, SemaphoreSlim> Turns = new();

    private static async Task<IResult> ReceiveOneAsync(HttpContext ctx, Db db, FileVault vault, Guid? document)
    {
        var ct = ctx.RequestAborted;
        string name;
        try { name = CleanName(Uri.UnescapeDataString(ctx.Request.Headers[NameHeader].ToString())); }
        catch (UriFormatException) { name = ""; }
        if (name.Length == 0) return Results.BadRequest("The file has no name");
        var (community, kind, record) = (GuidQuery(ctx, "community"), ctx.Request.Query["kind"].ToString(), GuidQuery(ctx, "record"));
        var baseVersion = Guid.TryParse(ctx.Request.Headers["X-Base-Version"].ToString(), out var given) ? given : (Guid?)null;
        if (record is not null && !LinkColumns.ContainsKey(kind)) return Results.BadRequest("Unknown kind of record");
        if (!vault.Ready) return Results.Conflict("File storage is not available: the server has no encryption key for files.");

        // Refused before a byte is taken, where that is possible.
        long limit = 0, left = 0;
        var allowed = false;
        var refused = await Run(ctx, db, async (c, t) =>
        {
            var s = (await Cmd(c, t, "select max_file_mb * 1048576::bigint as file, max_person_mb * 1048576::bigint - app.file_bytes(@id) as left, app.files_open() as open from app.file_settings").P("id", document, NpgsqlDbType.Uuid).RowAsync())!;
            (limit, left) = ((long)s["file"]!, (long)s["left"]!);
            if (s["open"] is not true) return Results.Conflict("File storage becomes available once a server backup includes files, or when an administrator allows it.");
            if (document is not null && await Cmd(c, t, "select app.can_edit_document(@id)").P("id", document, NpgsqlDbType.Uuid).ExecuteScalarAsync() is not true) return Results.NotFound();
            if (!await CanShareWithAsync(c, t, community)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            var full = Fits(ctx.Request.ContentLength ?? 0, limit, left);
            allowed = full is null;
            return full ?? Results.Ok();
        });
        if (!allowed) return refused;
        if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size) size.MaxRequestBodySize = limit + 1;

        if (!vault.Store.HasRoom(ctx.Request.ContentLength ?? limit))
            return Results.Problem("Files cannot be stored because the server is running out of disk space. Contact the server administrator.", statusCode: StatusCodes.Status507InsufficientStorage);

        var start = new byte[4096];
        var got = await ctx.Request.Body.ReadAtLeastAsync(start, start.Length, throwOnEndOfStream: false, ct);
        if (got == 0) return Results.BadRequest("The file is empty");
        if (FileKind.Of(start.AsSpan(0, got), name) is not { } type)
            return Results.BadRequest("This file type is not supported. Supported types: PDF, images, Office files, text and ZIP.");

        return await StoreAsync(ctx, db, vault, new Joined(start.AsMemory(0, got), ctx.Request.Body), name, type, limit, left, document, async (c, t) =>
        {
            var title = Path.GetFileNameWithoutExtension(name) is { Length: > 0 } x ? x : name;
            var id = (Guid)(await Cmd(c, t, "insert into app.documents (owner_id, community_id, title) values (app.current_user_id(), @community, @title) returning id")
                .P("community", community, NpgsqlDbType.Uuid).P("title", title.Length > 200 ? title[..200] : title, NpgsqlDbType.Text).ExecuteScalarAsync())!;
            if (record is { } r) await LinkAsync(c, t, id, kind, r);
            return id;
        }, baseVersion);
    }

    /// <summary>Encrypts and stores a file, then writes its row: a version of the given document, or of the one <paramref name="create"/> makes.</summary>
    private static async Task<IResult> StoreAsync(HttpContext ctx, Db db, FileVault vault, Stream content, string name, string type, long limit, long left,
        Guid? document, Func<NpgsqlConnection, NpgsqlTransaction, Task<Guid>> create, Guid? baseVersion = null)
    {
        var ct = ctx.RequestAborted;
        StoredFile stored;
        try { stored = await vault.SaveAsync(content, Math.Min(limit, Math.Max(left, 0)), ct); }
        catch (FileTooLargeException) { return Fits(long.MaxValue, limit, Math.Max(left, 0))!; }
        catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge) { return Fits(long.MaxValue, limit, long.MaxValue)!; }

        var kept = false;
        try
        {
            // What is text already can be searched at once. For PDF the browser sends the text: the server never takes one apart.
            byte[]? text = null;
            if (type.StartsWith("text/", StringComparison.Ordinal) && stored.Bytes <= 4 << 20)
            {
                using var plain = new MemoryStream();
                await vault.ReadAsync(stored.Key, stored.WrappedKey, plain, ct);
                text = vault.SealText(stored.Key, stored.WrappedKey, ForSearch(System.Text.Encoding.UTF8.GetString(plain.GetBuffer(), 0, (int)plain.Length)));
            }
            var answer = await Run(ctx, db, async (c, t) =>
            {
                // Again, now with the owner's lock: other uploads may have arrived meanwhile.
                var room = (long)(await Cmd(c, t, "select max_person_mb * 1048576::bigint - app.file_bytes(@id, true) from app.file_settings").P("id", document, NpgsqlDbType.Uuid).ExecuteScalarAsync())!;
                if (Fits(stored.Bytes, limit, room) is { } full) return full;
                var id = document;
                if (id is null) id = await create(c, t);
                // The row lock keeps two new versions from getting the same number.
                else if (await Cmd(c, t, "select 1 from app.documents where id = @id and app.can_edit_document(id) for update").P("id", id, NpgsqlDbType.Uuid).ExecuteScalarAsync() is null)
                    return Results.NotFound();
                if (baseVersion is not null && await Cmd(c, t, "select id from app.document_versions where document_id = @id order by no desc limit 1").P("id", id, NpgsqlDbType.Uuid).ExecuteScalarAsync() is Guid newest && newest != baseVersion)
                    return Results.Conflict("A newer version has been saved since you opened this page.");
                var version = await Cmd(c, t, """
                    insert into app.document_versions (document_id, no, file_name, content_type, bytes, sha256, storage_key, wrapped_key, created_by, text_sealed, text_at)
                    values (@id, coalesce((select max(no) from app.document_versions where document_id = @id), 0) + 1, @name, @type, @bytes, @sha, @key, @wrapped, app.current_user_id(), @text, case when @look then null else now() end) returning id
                    """).P("id", id, NpgsqlDbType.Uuid).P("name", name, NpgsqlDbType.Text).P("type", type, NpgsqlDbType.Text).P("bytes", stored.Bytes, NpgsqlDbType.Bigint)
                    .P("sha", stored.Sha256, NpgsqlDbType.Text).P("key", stored.Key, NpgsqlDbType.Uuid).P("wrapped", stored.WrappedKey, NpgsqlDbType.Bytea)
                    .P("text", text, NpgsqlDbType.Bytea).P("look", type == "application/pdf", NpgsqlDbType.Boolean).ExecuteScalarAsync();
                await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), document is null ? "document.create" : "document.version", id.ToString());
                return Results.Created($"/api/documents/{id}", new { id, versionId = version });
            });
            kept = answer is IStatusCodeHttpResult { StatusCode: StatusCodes.Status201Created };
            return answer;
        }
        finally
        {
            // Refused after all: gone at once. If the connection to the database broke while it was saving, the row may exist, so the
            // database is asked first; the nightly tidying removes what this misses.
            if (!kept) await RemoveIfUnusedAsync(db, vault, stored.Key);
        }
    }

    private static async Task RemoveIfUnusedAsync(Db db, FileVault vault, Guid key)
    {
        try
        {
            var unused = await db.AsServiceAsync(async c =>
            {
                await using var cmd = new NpgsqlCommand("select count(*) from app.orphaned_files(@k)", c);
                cmd.Parameters.AddWithValue("k", new[] { key });
                return (long)(await cmd.ExecuteScalarAsync())! == 1;
            });
            if (unused) await vault.Store.DeleteAsync(key, CancellationToken.None);
        }
        catch (Exception e) when (e is NpgsqlException or IOException) { /* the nightly tidying does it */ }
    }

    private static IResult? Fits(long bytes, long limit, long left) =>
        bytes > limit ? Results.Problem($"The file is larger than {limit >> 20} MB.", statusCode: StatusCodes.Status413PayloadTooLarge)
        : bytes > left ? Results.Problem("Your file storage is full. Delete older documents, including those in the bin, or ask the administrator for more space.", statusCode: StatusCodes.Status413PayloadTooLarge)
        : null;

    private static Task LinkAsync(NpgsqlConnection c, NpgsqlTransaction t, Guid document, string kind, Guid record) =>
        // The column's name comes from the list above. Twice the same: nothing to do.
        Cmd(c, t, $"insert into app.document_links (document_id, {LinkColumns[kind]}) values (@d, @r) on conflict do nothing")
            .P("d", document, NpgsqlDbType.Uuid).P("r", record, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();

    private static string ForSearch(string text) => text.Length > MaxText ? text[..MaxText] : text;

    // The letters from U+00C0 to U+017F without marks. A table, because the containers carry no Unicode data (InvariantGlobalization),
    // and string.Normalize changes nothing there.
    private const string Bare =
        "aaaaaaæceeeeiiiidnooooo×ouuuuyþsaaaaaaæceeeeiiiidnooooo÷ouuuuyþy" +
        "aaaaaaccccccccddddeeeeeeeeeegggggggghhhhiiiiiiiiiiĳĳjjkkĸllllllŀ" +
        "ŀllnnnnnnŉŋŋooooooœœrrrrrrssssssssttttttuuuuuuuuuuuuwwyyyzzzzzzſ";

    /// <summary>Small letters without their marks, one for one, so a place in the folded text is the same place in the original.</summary>
    public static string Fold(string text) => string.Create(text.Length, text, static (to, from) =>
    {
        for (var i = 0; i < to.Length; i++)
        {
            var ch = from[i];
            if (char.IsWhiteSpace(ch)) { to[i] = ' '; continue; }
            if (ch < 128) { to[i] = char.ToLowerInvariant(ch); continue; }
            to[i] = ch is >= '\u00C0' and < '\u0180' ? Bare[ch - 0xC0] : char.ToLowerInvariant(ch);
        }
    });

    private static string Around(string text, string folded, string word)
    {
        var at = Math.Max(0, folded.IndexOf(word, StringComparison.Ordinal));
        var (from, to) = (Math.Max(0, at - 40), Math.Min(text.Length, at + word.Length + 60));
        if (from > 0 && char.IsLowSurrogate(text[from])) from--;
        if (to < text.Length && char.IsLowSurrogate(text[to])) to++;
        return (from > 0 ? "…" : "") + string.Join(' ', text[from..to].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) + (to < text.Length ? "…" : "");
    }

    private static Guid? GuidQuery(HttpContext ctx, string name) => Guid.TryParse(ctx.Request.Query[name].ToString(), out var id) ? id : null;

    /// <summary>The last part of the name, without characters that file systems or headers can't take.</summary>
    public static string CleanName(string name)
    {
        name = name[(name.LastIndexOfAny(['/', '\\']) + 1)..];
        name = new string([.. name.Where(ch => !char.IsControl(ch) && !"<>:\"|?*".Contains(ch) && !char.IsSurrogate(ch) && char.GetUnicodeCategory(ch) != System.Globalization.UnicodeCategory.Format)]).Trim(' ', '.');
        if (name.Length <= 200) return name;
        var ext = Path.GetExtension(name) is { Length: < 10 } e ? e : "";
        return name[..(200 - ext.Length)] + ext;
    }

    private static string? Text(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static string? Wrong(DocumentBody b, string[] tags) =>
        string.IsNullOrWhiteSpace(b.Title) || b.Title.Trim().Length > 200 ? "Enter a title of up to 200 characters"
        : b.Type?.Trim().Length > 60 ? "The type is too long"
        : b.Party?.Trim().Length > 200 ? "The other party's name is too long"
        : b.Note?.Trim().Length > 5000 ? "The note is too long"
        : tags.Length > 20 || tags.Any(x => x.Length > 40) ? "Up to 20 tags with 40 characters each"
        : b.ValidUntil < b.ValidFrom ? "The end date is before the start date"
        : b.NoticeDays is < 0 or > 3650 ? "The notice period must be between 0 and 3650 days" : null;

    /// <summary>The bytes already read, then the rest.</summary>
    private sealed class Joined(ReadOnlyMemory<byte> start, Stream rest) : Stream
    {
        private ReadOnlyMemory<byte> _start = start;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_start.IsEmpty) return await rest.ReadAsync(buffer, cancellationToken);
            var n = Math.Min(buffer.Length, _start.Length);
            _start[..n].CopyTo(buffer);
            _start = _start[n..];
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>
/// Once a day: empties the bin of what has been there for 30 days, deletes stored files that no document refers to (older than a day,
/// so uploads under way are safe), and reports documents whose file is missing. Logs counts only.
/// </summary>
public sealed class FileTidying(NpgsqlDataSource data, FileVault vault, ILogger<FileTidying> log) : BackgroundService
{
    public async Task<(int Purged, int Deleted, int Missing)> RunOnceAsync(DateTime now, CancellationToken ct)
    {
        await using var purge = data.CreateCommand("select app.purge_documents()");
        var purged = (int)(await purge.ExecuteScalarAsync(ct))!;

        var deleted = 0;
        foreach (var keys in (await vault.Store.ListAsync(now.AddDays(-1), ct).ToListAsync(ct)).Chunk(1000))
        {
            await using var find = data.CreateCommand("select o from app.orphaned_files(@k) o");
            find.Parameters.AddWithValue("k", keys);
            var orphans = new List<Guid>();
            await using (var r = await find.ExecuteReaderAsync(ct))
                while (await r.ReadAsync(ct)) orphans.Add(r.GetGuid(0));
            foreach (var key in orphans) await vault.Store.DeleteAsync(key, ct);
            deleted += orphans.Count;
        }

        // On the disk, and stored with the key the server has now: only then can it be opened.
        var stored = await vault.Store.ListAsync(DateTime.MaxValue, ct).ToHashSetAsync(cancellationToken: ct);
        var missing = 0;
        await using var all = data.CreateCommand("select r_key, r_wrapped from app.stored_files()");
        await using (var r = await all.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct)) if (!stored.Contains(r.GetGuid(0)) || !vault.HasKeyFor(r.GetFieldValue<byte[]>(1))) missing++;
        return (purged, deleted, missing);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken);
                var (purged, deleted, missing) = await RunOnceAsync(DateTime.UtcNow, stoppingToken);
                if (purged + deleted > 0) log.LogInformation("Files: {Purged} documents left the bin, {Deleted} stored files deleted", purged, deleted);
                if (missing > 0) log.LogError("Files: {Missing} stored files are missing or belong to another CTRACK_FILES_KEY; see docs/documents.md", missing);
                await Task.Delay(TimeSpan.FromDays(1), stoppingToken);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception e) when (e is NpgsqlException or IOException or UnauthorizedAccessException) { log.LogError("Files: tidying failed ({Kind})", e.GetType().Name); await Wait(stoppingToken); }
        }
    }

    private static async Task Wait(CancellationToken ct)
    {
        try { await Task.Delay(TimeSpan.FromHours(1), ct); } catch (OperationCanceledException) { }
    }
}
