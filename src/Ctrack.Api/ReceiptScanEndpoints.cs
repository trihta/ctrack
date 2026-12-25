using System.Text.Json;
using Ctrack.Core;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;
using static Ctrack.Api.Sql;

namespace Ctrack.Api;

public sealed record ScanLine(string Text, decimal? Qty, long TotalMinor);
public sealed record ScanResult(string? Store, DateOnly? PurchasedOn, long? TotalMinor, string? Currency, ScanLine[] Lines);
/// <param name="PaidMinor">What left the account, when the receipt is in another currency than the account.</param>
public sealed record ApplyScanBody(Guid? AccountId, string? Visibility, Guid? CategoryId, Guid? CardId, long? PaidMinor = null);
public sealed record PayeeBody(string Name, Guid? DefaultCategoryId, Guid? DefaultItemId, Guid? SharedAccountId, Guid? CommunityId = null);

/// <summary>
/// Receipt scanning: upload a photo → the worker reads it → the user reviews/corrects the result
/// → apply creates the entry and receipt lines (matched to products, adding stock).
/// Scans are private to the uploader until applied.
/// </summary>
public static class ReceiptScanEndpoints
{
    public const int MaxImageBytes = 10 * 1024 * 1024;
    public const string UploadPolicy = "receipt-uploads";
    private static readonly JsonSerializerOptions Camel = new(JsonSerializerDefaults.Web);

    private static Task<IResult> Run(HttpContext ctx, Db db, Func<NpgsqlConnection, NpgsqlTransaction, Task<IResult>> work) =>
        Endpoints.Guard(() => db.AsUserAsync<IResult>(ctx.User.UserId(), work));

    /// <summary>Identifies the file from its first bytes; the client's content type is not trusted.</summary>
    public static string? SniffContentType(ReadOnlySpan<byte> b)
    {
        if (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return "image/jpeg";
        if (b.Length >= 8 && b[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })) return "image/png";
        if (b.Length >= 5 && b[..5].SequenceEqual("%PDF-"u8)) return "application/pdf";
        if (b.Length >= 4 && (b[..4].SequenceEqual(new byte[] { 0x49, 0x49, 0x2A, 0x00 }) || b[..4].SequenceEqual(new byte[] { 0x4D, 0x4D, 0x00, 0x2A }))) return "image/tiff";
        if (b.Length >= 12 && b.Slice(4, 4).SequenceEqual("ftyp"u8))
        {
            var brand = System.Text.Encoding.ASCII.GetString(b.Slice(8, 4));
            if (brand is "heic" or "heix" or "hevc" or "heim" or "heis" or "mif1" or "msf1") return "image/heif";
        }
        return null;
    }

    public static void MapReceiptScanEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api").RequireAuthorization();

        // ---------- payees (names, default category and default item for automatic attaching) ----------
        api.MapGet("/payees", (HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, """
                select id, name, default_category_id as "defaultCategoryId", default_item_id as "defaultItemId",
                       shared_account_id as "sharedAccountId", community_id as "communityId",
                       (owner_id is null) as "communityOwned", (owner_id = app.current_user_id()) is true as mine
                from app.payees order by name
                """).RowsAsync())));

        api.MapPost("/payees", (PayeeBody b, HttpContext ctx, Db db) =>
        {
            if (string.IsNullOrWhiteSpace(b.Name)) return Task.FromResult(Results.BadRequest("Name is required"));
            return Run(ctx, db, async (c, t) =>
            {
                var id = await Cmd(c, t, """
                    insert into app.payees (owner_id, shared_account_id, community_id, name, default_category_id, default_item_id)
                    values (@me, @shared, @community, @name, @cat, @item) returning id
                    """)
                    .P("me", ctx.User.UserId(), NpgsqlDbType.Uuid).P("shared", b.SharedAccountId, NpgsqlDbType.Uuid)
                    .P("community", b.CommunityId, NpgsqlDbType.Uuid)
                    .P("name", b.Name.Trim(), NpgsqlDbType.Text).P("cat", b.DefaultCategoryId, NpgsqlDbType.Uuid)
                    .P("item", b.DefaultItemId, NpgsqlDbType.Uuid).ExecuteScalarAsync();
                return Results.Created($"/api/payees/{id}", new { id });
            });
        });

        api.MapPut("/payees/{id:guid}", (Guid id, PayeeBody b, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var n = await Cmd(c, t, """
                update app.payees set name = @name, default_category_id = @cat, default_item_id = @item,
                    shared_account_id = case when owner_id = app.current_user_id() then @shared else shared_account_id end,
                    community_id = @community
                where id = @id
                """)
                .P("community", b.CommunityId, NpgsqlDbType.Uuid)
                .P("name", b.Name.Trim(), NpgsqlDbType.Text).P("cat", b.DefaultCategoryId, NpgsqlDbType.Uuid)
                .P("item", b.DefaultItemId, NpgsqlDbType.Uuid).P("shared", b.SharedAccountId, NpgsqlDbType.Uuid)
                .P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            return n == 0 ? Results.NotFound() : Results.NoContent();
        }));

        // ---------- receipt scans ----------
        api.MapPost("/receipts/scans", async (IFormFile file, [FromForm] Guid? entryId, HttpContext ctx, Db db, IConfiguration config) =>
        {
            if (file.Length == 0 || file.Length > MaxImageBytes) return Results.BadRequest("The file must be between 1 byte and 10 MB");
            var bytes = new byte[file.Length];
            await using (var stream = file.OpenReadStream())
                await stream.ReadExactlyAsync(bytes);
            var contentType = SniffContentType(bytes);
            if (contentType is null) return Results.BadRequest("Upload a JPEG, PNG, HEIF, TIFF or PDF");

            var quotaBytes = (long)(config.GetValue("Receipts:MaxStoredMegabytes", 200.0) * 1024 * 1024);
            return await Run(ctx, db, async (c, t) =>
            {
                // Per-user storage quota for photos still kept (RLS limits the sum to the caller's own scans).
                // A transaction-scoped advisory lock per user serialises concurrent uploads, so parallel requests
                // can't all pass the check against the same total (CODE_REVIEW.md F-05).
                await Cmd(c, t, "select pg_advisory_xact_lock(hashtextextended('receipt-quota:' || app.current_user_id()::text, 0))")
                    .ExecuteNonQueryAsync();
                var stored = (long)(await Cmd(c, t, "select coalesce(sum(octet_length(image)), 0)::bigint from app.receipt_scans")
                    .ExecuteScalarAsync())!;
                if (stored + bytes.Length > quotaBytes)
                    return Results.Problem($"Storage for receipt photos is full ({quotaBytes / 1024.0 / 1024.0:0.#} MB). Delete old scans or add them to the ledger; their photos are then deleted automatically.",
                        statusCode: StatusCodes.Status413PayloadTooLarge);

                var id = (Guid)(await Cmd(c, t, """
                    insert into app.receipt_scans (entry_id, content_type, image) values (@entry, @type, @image) returning id
                    """)
                    .P("entry", entryId, NpgsqlDbType.Uuid).P("type", contentType, NpgsqlDbType.Text)
                    .P("image", bytes, NpgsqlDbType.Bytea).ExecuteScalarAsync())!;
                // To the user's local agent if they chose one, otherwise to the server's reader.
                var routedTo = (string)(await Cmd(c, t, "select app.route_scan(@id)").P("id", id, NpgsqlDbType.Uuid).ExecuteScalarAsync())!;
                return Results.Accepted($"/api/receipts/scans/{id}", new { id, status = "pending", reader = routedTo });
            });
        }).DisableAntiforgery() // CSRF is covered by the X-Ctrack-Csrf header requirement for all /api writes
          .RequireRateLimiting(UploadPolicy).WithMetadata(new BodyLimit(MaxImageBytes + (1 << 20)));

        // The uploader deletes a scan: the photo and what was read from it. A receipt and entry already
        // created from it stay (they belong to the ledger now).
        api.MapDelete("/receipts/scans/{id:guid}", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var n = await Cmd(c, t, "delete from app.receipt_scans where id = @id").P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            return n == 0 ? Results.NotFound() : Results.NoContent();
        }));

        // Once more, by whoever reads the person's receipts now: after a failure, or when no reader was set up.
        api.MapPost("/receipts/scans/{id:guid}/retry", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var n = await Cmd(c, t, "update app.receipt_scans set status = 'pending', error = null, reader = null, agent_id = null where id = @id and status = 'failed' and image is not null")
                .P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            if (n == 0) return Results.Conflict("Only a photo that could not be read can be read again");
            await Cmd(c, t, "select app.route_scan(@id)").P("id", id, NpgsqlDbType.Uuid).ExecuteScalarAsync();
            return Results.NoContent();
        }));

        // A page at a time, newest first.
        api.MapGet("/receipts/scans", (int? offset, int? limit, HttpContext ctx, Db db) => Run(ctx, db, (c, t) =>
            PageAsync(ctx, sql => Cmd(c, t, sql), """
                select id, status, result ->> 'store' as store, (result ->> 'totalMinor')::bigint as "totalMinor", result ->> 'currency' as currency,
                       created_at as "createdAt", receipt_id as "receiptId", error, image_purged_at as "imagePurgedAt"
                from app.receipt_scans order by created_at desc, id
                """, offset, limit)));

        api.MapGet("/receipts/scans/{id:guid}", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var row = await Cmd(c, t, """
                select id, status, reader, content_type as "contentType", result, error, entry_id as "entryId", receipt_id as "receiptId", document_id as "documentId",
                       created_at as "createdAt", read_at as "readAt", applied_at as "appliedAt",
                       image_purged_at as "imagePurgedAt"
                from app.receipt_scans where id = @id
                """).P("id", id, NpgsqlDbType.Uuid).RowAsync();
            return row is null ? Results.NotFound() : Results.Ok(row);
        }));

        api.MapGet("/receipts/scans/{id:guid}/image", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            await using var cmd = Cmd(c, t, "select content_type, image from app.receipt_scans where id = @id").P("id", id, NpgsqlDbType.Uuid);
            await using var r = await cmd.ExecuteReaderAsync();
            if (!await r.ReadAsync()) return Results.NotFound();
            if (r.IsDBNull(1)) return Results.Problem("The photo was deleted after the receipt was added to the ledger", statusCode: StatusCodes.Status410Gone);
            ctx.Response.Headers.CacheControl = "private, no-store";
            return Results.File(r.GetFieldValue<byte[]>(1), r.GetString(0));
        }));

        // Correct what the reader got wrong before applying.
        api.MapPut("/receipts/scans/{id:guid}", (Guid id, ScanResult b, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var json = JsonSerializer.Serialize(new
            {
                store = b.Store?.Trim(),
                purchasedOn = b.PurchasedOn,
                totalMinor = b.TotalMinor,
                currency = b.Currency,
                lines = b.Lines.Select(l => new { text = l.Text.Trim(), qty = l.Qty ?? 1, totalMinor = l.TotalMinor }),
            }, Camel);
            var n = await Cmd(c, t, "update app.receipt_scans set result = @r::jsonb where id = @id and status = 'read'")
                .P("r", json, NpgsqlDbType.Text).P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            return n == 0 ? Results.Conflict("Only a scan that has been read and not yet applied can be edited") : Results.NoContent();
        }));

        api.MapPost("/receipts/scans/{id:guid}/apply", (Guid id, ApplyScanBody b, HttpContext ctx, Db db) =>
        {
            if (b.Visibility is not null && !Visibility.All.Contains(b.Visibility))
                return Task.FromResult(Results.BadRequest("Unknown visibility"));
            if (b.PaidMinor <= 0) return Task.FromResult(Results.BadRequest("Amount must be greater than zero"));
            return Run(ctx, db, async (c, t) =>
            {
                var receiptId = (Guid)(await Cmd(c, t, "select app.apply_receipt_scan(@scan, @account, @vis, @cat, @card, @paid)")
                    .P("scan", id, NpgsqlDbType.Uuid).P("account", b.AccountId, NpgsqlDbType.Uuid)
                    .P("vis", b.Visibility, NpgsqlDbType.Text).P("cat", b.CategoryId, NpgsqlDbType.Uuid)
                    .P("card", b.CardId, NpgsqlDbType.Uuid).P("paid", b.PaidMinor, NpgsqlDbType.Bigint).ExecuteScalarAsync())!;
                await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "receipt.scan.apply", id.ToString());
                var lines = await Cmd(c, t, """
                    select l.id, l.line_no as "lineNo", l.line_text as text, l.qty, l.total_minor as "totalMinor",
                           l.product_id as "productId", p.name as "productName", (l.product_id is not null) as matched, p.unit, l.pack_qty as "packQty",
                           -- What the text says one piece is, in each unit, to start from when it is matched.
                           json_build_object('g', app.pack_size(l.line_text, 'g', l.qty), 'kg', app.pack_size(l.line_text, 'kg', l.qty),
                                             'ml', app.pack_size(l.line_text, 'ml', l.qty), 'l', app.pack_size(l.line_text, 'l', l.qty)) as packs
                    from app.receipt_lines l left join app.products p on p.id = l.product_id
                    where l.receipt_id = @id order by l.line_no
                    """).P("id", receiptId, NpgsqlDbType.Uuid).RowsAsync();
                var entryId = await Cmd(c, t, "select entry_id from app.receipts where id = @id").P("id", receiptId, NpgsqlDbType.Uuid).ExecuteScalarAsync();
                return Results.Created($"/api/receipts/{receiptId}", new { receiptId, entryId, lines });
            });
        });
    }
}
