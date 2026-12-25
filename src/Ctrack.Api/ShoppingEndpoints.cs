using System.Text.Json;
using Ctrack.Core;
using Npgsql;
using NpgsqlTypes;
using static Ctrack.Api.Sql;

namespace Ctrack.Api;

/// <param name="ListId">The list it goes on; it then belongs to whoever the list belongs to. Null: the built-in General list.</param>
public sealed record ShoppingBody(string Text, Guid? ProductId, decimal? Qty, Guid? SharedAccountId, Guid? CommunityId = null, Guid? ListId = null, string? Note = null);
public sealed record ShoppingOrderBody(Guid[] Ids);
public sealed record ShoppingListBody(string Name, Guid? CommunityId = null);

/// <summary>Purchase lists: named lists and their lines, plus the built-in General list (lines without a list).</summary>
public static class ShoppingEndpoints
{
    private static Task<IResult> Run(HttpContext ctx, Db db, Func<NpgsqlConnection, NpgsqlTransaction, Task<IResult>> work) =>
        Endpoints.Guard(() => db.AsUserAsync<IResult>(ctx.User.UserId(), work));

    public static void MapShoppingEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api").RequireAuthorization();

        api.MapGet("/shopping-lists", (HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, """
                select l.id, l.name, l.community_id as "communityId", (l.owner_id is null) as "communityOwned", (l.owner_id = app.current_user_id()) is true as mine,
                       app.can_edit_shared(l.owner_id, l.shared_account_id, l.community_id) is true as "canEdit",
                       (l.owner_id = app.current_user_id() or (l.owner_id is null and app.community_role(l.community_id) in ('owner', 'admin'))) is true as "canDelete"
                from app.shopping_lists l order by l.created_at
                """).RowsAsync())));

        api.MapPost("/shopping-lists", (ShoppingListBody b, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var id = await Cmd(c, t, "insert into app.shopping_lists (owner_id, community_id, name) values (app.current_user_id(), @community, @name) returning id")
                .P("community", b.CommunityId, NpgsqlDbType.Uuid).P("name", b.Name?.Trim(), NpgsqlDbType.Text).ExecuteScalarAsync();
            return Results.Created($"/api/shopping-lists/{id}", new { id });
        }));

        // Whoever may edit can rename; only the owner decides who it is shared with (the database checks).
        api.MapPut("/shopping-lists/{id:guid}", (Guid id, ShoppingListBody b, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            if (!await CanShareWithAsync(c, t, b.CommunityId)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            var n = await Cmd(c, t, "update app.shopping_lists set name = @name, community_id = case when owner_id is null then community_id else @community end where id = @id")
                .P("name", b.Name?.Trim(), NpgsqlDbType.Text).P("community", b.CommunityId, NpgsqlDbType.Uuid).P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            return n == 0 ? Results.NotFound() : Results.NoContent();
        }));

        api.MapDelete("/shopping-lists/{id:guid}", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var n = await Cmd(c, t, "delete from app.shopping_lists where id = @id").P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            return n == 0 ? Results.NotFound() : Results.NoContent();
        }));

        // Ticked lines stay on their list until they are deleted. On General, which fills by itself, they go after a week.
        api.MapGet("/shopping", (HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, """
                select s.id, s.list_id as "listId", s.text, s.note, s.qty, s.source, (s.done_at is not null) as done, s.product_id as "productId", s.shared_account_id as "sharedAccountId",
                       s.community_id as "communityId", (s.owner_id is null) as "communityOwned", (s.owner_id = app.current_user_id()) is true as mine,
                       app.can_edit_shared(s.owner_id, s.shared_account_id, s.community_id) is true as "canEdit",
                       u.display_name as "addedBy", s.created_at as "createdAt", p.unit,
                       best.store as "cheapestStore", best.price_per_base_minor as "cheapestPricePerBaseMinor"
                from app.shopping_items s
                left join app.products p on p.id = s.product_id
                left join app.users u on u.id = s.added_by
                -- Once for all lines: it goes through every price of half a year.
                left join (
                    select distinct on (sp.product_id) sp.product_id, sp.store, sp.price_per_base_minor from app.store_prices() sp
                    order by sp.product_id, sp.price_per_base_minor) best on best.product_id = s.product_id
                where s.done_at is null or s.list_id is not null or s.done_at > now() - interval '7 days'
                order by s.position, s.created_at
                """).RowsAsync())));

        api.MapPost("/shopping", (ShoppingBody b, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            if (b.Qty is <= 0) return Results.BadRequest("Quantity must be greater than zero");
            var id = await Cmd(c, t, """
                insert into app.shopping_items (owner_id, shared_account_id, community_id, product_id, text, qty, list_id, note)
                values (@me, @shared, @community, @product, @text, @qty, @list, nullif(trim(@note), '')) returning id
                """)
                .P("me", ctx.User.UserId(), NpgsqlDbType.Uuid).P("shared", b.SharedAccountId, NpgsqlDbType.Uuid)
                .P("community", b.CommunityId, NpgsqlDbType.Uuid)
                .P("product", b.ProductId, NpgsqlDbType.Uuid).P("text", b.Text.Trim(), NpgsqlDbType.Text)
                .P("qty", b.Qty, NpgsqlDbType.Numeric).P("list", b.ListId, NpgsqlDbType.Uuid).P("note", b.Note, NpgsqlDbType.Text).ExecuteScalarAsync();
            return Results.Created($"/api/shopping/{id}", new { id });
        }));

        // Text, note, quantity, the item it is, ticked or not, and the list it is on: only what is sent changes, so two people with the list open don't undo
        // each other's changes.
        api.MapPut("/shopping/{id:guid}", (Guid id, JsonElement b, HttpContext ctx, Db db) =>
        {
            if (b.ValueKind != JsonValueKind.Object) return Task.FromResult(Results.BadRequest("Send what changes"));
            var (hasText, hasQty, hasDone, hasList) = (b.TryGetProperty("text", out var t0), b.TryGetProperty("qty", out var q0), b.TryGetProperty("done", out var d0), b.TryGetProperty("listId", out var l0));
            var text = hasText && t0.ValueKind == JsonValueKind.String ? t0.GetString()!.Trim() : null;
            decimal qty = 0;
            Guid list = default, product = default;
            var (hasNote, hasProduct) = (b.TryGetProperty("note", out var n0), b.TryGetProperty("productId", out var p0));
            if (hasNote && n0.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)) return Task.FromResult(Results.BadRequest("The note is text"));
            if (hasProduct && p0.ValueKind != JsonValueKind.Null && !(p0.ValueKind == JsonValueKind.String && p0.TryGetGuid(out product))) return Task.FromResult(Results.BadRequest("Unknown item"));
            if (hasText && string.IsNullOrEmpty(text)) return Task.FromResult(Results.BadRequest("Enter what to buy"));
            if (hasQty && q0.ValueKind != JsonValueKind.Null && !(q0.ValueKind == JsonValueKind.Number && q0.TryGetDecimal(out qty) && qty > 0)) return Task.FromResult(Results.BadRequest("Quantity must be greater than zero"));
            if (hasDone && d0.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return Task.FromResult(Results.BadRequest("Done is yes or no"));
            if (hasList && l0.ValueKind != JsonValueKind.Null && !(l0.ValueKind == JsonValueKind.String && l0.TryGetGuid(out list))) return Task.FromResult(Results.BadRequest("Unknown list"));
            return Run(ctx, db, async (c, t) =>
            {
                var n = await Cmd(c, t, """
                    update app.shopping_items set text = coalesce(@text, text), note = case when @hasNote then nullif(trim(@note), '') else note end,
                      product_id = case when @hasProduct then @product else product_id end, qty = case when @hasQty then @qty else qty end,
                      list_id = case when @hasList then @list else list_id end,
                      position = case when @hasList and list_id is distinct from @list then extract(epoch from clock_timestamp()) else position end,
                      done_at = case when @done then coalesce(done_at, now()) when not @done then null else done_at end,
                      done_by = case when @done then coalesce(done_by, app.current_user_id()) when not @done then null else done_by end
                    where id = @id and (@product::uuid is null or exists (select 1 from app.products p where p.id = @product))
                    """)
                    .P("hasNote", hasNote, NpgsqlDbType.Boolean).P("note", hasNote ? n0.GetString() : null, NpgsqlDbType.Text)
                    .P("hasProduct", hasProduct, NpgsqlDbType.Boolean).P("product", product == default ? null : product, NpgsqlDbType.Uuid)
                    .P("text", text, NpgsqlDbType.Text).P("hasQty", hasQty, NpgsqlDbType.Boolean).P("qty", qty > 0 ? qty : null, NpgsqlDbType.Numeric)
                    .P("hasList", hasList, NpgsqlDbType.Boolean).P("list", list == default ? null : list, NpgsqlDbType.Uuid)
                    .P("done", hasDone ? d0.ValueKind == JsonValueKind.True : null, NpgsqlDbType.Boolean).P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
                return n == 0 ? Results.NotFound() : Results.NoContent();
            });
        });

        api.MapPost("/shopping/{id:guid}/done", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var n = await Cmd(c, t, "update app.shopping_items set done_at = now(), done_by = @me where id = @id and done_at is null")
                .P("me", ctx.User.UserId(), NpgsqlDbType.Uuid).P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            return n == 0 ? Results.NotFound() : Results.NoContent();
        }));

        // The lines of a list in their new order. Lines the caller may not edit keep their place.
        api.MapPut("/shopping/order", (ShoppingOrderBody b, HttpContext ctx, Db db) =>
        {
            if (b.Ids is not { Length: > 0 and <= 1000 }) return Task.FromResult(Results.BadRequest("Send between 1 and 1000 lines"));
            return Run(ctx, db, async (c, t) =>
            {
                await Cmd(c, t, "update app.shopping_items s set position = o.n from unnest(@ids) with ordinality o(id, n) where s.id = o.id")
                    .P("ids", b.Ids, NpgsqlDbType.Array | NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
                return Results.NoContent();
            });
        });

        api.MapDelete("/shopping/{id:guid}", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var n = await Cmd(c, t, "delete from app.shopping_items where id = @id").P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            return n == 0 ? Results.NotFound() : Results.NoContent();
        }));
    }
}
