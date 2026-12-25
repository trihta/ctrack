using System.Text.Json;
using System.Text.RegularExpressions;
using Ctrack.Core;
using Microsoft.Extensions.Caching.Memory;
using Npgsql;
using NpgsqlTypes;
using static Ctrack.Api.Sql;

namespace Ctrack.Api;

public sealed record LocationTypeBody(string Name, Guid? CommunityId);
public sealed record NewLocation(string Name, Guid? TypeId, Guid? SharedAccountId, Guid? CommunityId = null);
/// <param name="Valuation">manual: the last value entered, else the price; linear: evenly down to ResidualMinor over UsefulLifeMonths; yearly: by YearlyChange percent a year.</param>
/// <param name="CurrentValueMinor">What it was worth on ValueAsOf (left out: today), when somebody knows better than the calculation.</param>
public sealed record ItemBody(string Name, string? Category, Guid? SharedAccountId, Guid? ParentId, Guid? LocationId,
    DateOnly? PurchasedOn, long? PurchaseMinor, string? Currency, Guid? PurchaseEntryId, string? Valuation,
    long? CurrentValueMinor, int? UsefulLifeMonths, long? ResidualMinor, DateOnly? WarrantyUntil, string? Serial,
    Guid? LoanAccountId, string? Notes, Guid? CommunityId = null, DateOnly? ValueAsOf = null, decimal? YearlyChange = null);
public sealed record SellBody(DateOnly SoldOn, long SoldMinor, Guid? SoldEntryId, string? Status);
public sealed record ItemLink(Guid ItemId, long? ShareMinor);
public sealed record LinksBody(ItemLink[] Links);
public sealed record RecurringBody(string Name, string? Kind, string IntervalUnit, int? IntervalCount, DateOnly NextDue,
    long? ExpectedMinor, Guid? ItemId, Guid? ProductId, Guid? CategoryId, string? PayeeText, Guid? SharedAccountId, Guid? CommunityId = null);
/// <param name="DueOn">The due date the person saw: stops one instalment being ticked off twice.</param>
public sealed record DoneBody(Guid? EntryId, DateOnly? DueOn = null);
public sealed record ProductBody(string Name, string? Brand, string? Category, bool? IsFood, string? Unit, string? TrackMode,
    decimal? MinQty, Guid? DefaultLocationId, int? KeepsOpenedDays, string? Barcode, Guid? SharedAccountId, Guid? CommunityId = null);
public sealed record ArchiveBody(bool Archived);
public sealed record StockBody(Guid ProductId, decimal Qty, long? TotalMinor, DateOnly? PurchasedOn, DateOnly? BestBefore,
    Guid? LocationId, string? Store);
public sealed record QtyBody(decimal? Qty, string? Reason);
/// <param name="Discard">Thrown away rather than used.</param>
/// <param name="ToList">Put it on the purchase list too, unless it is on one already.</param>
public sealed record UseProductBody(decimal Qty, bool Discard = false, bool ToList = false);
public sealed record ReceiptLineBody(string Text, decimal? Qty, long TotalMinor);
public sealed record ReceiptBody(string? Store, DateOnly PurchasedOn, long? TotalMinor, ReceiptLineBody[] Lines);
/// <param name="PackQty">How much of the product's unit one piece on the receipt is; left out, it is read from the line.</param>
public sealed record MatchBody(Guid ProductId, bool Learn = true, decimal? PackQty = null);
public sealed record BarcodeBody(string? Code);
public sealed record PurchaseEntryBody(Guid? EntryId);

/// <summary>
/// Inventory: assets with attached costs, consumables and food stock, receipts, shopping list, reports.
/// Logic that matters for correctness lives in SQL functions (db/migrations/0004_inventory.sql) so that
/// row-level security applies and the tests can exercise it directly.
/// </summary>
public static partial class InventoryEndpoints
{
    private static readonly JsonSerializerOptions Camel = new(JsonSerializerDefaults.Web);

    [GeneratedRegex(@"^\d{8,14}$")]
    private static partial Regex BarcodePattern();

    private static Task<IResult> Run(HttpContext ctx, Db db, Func<NpgsqlConnection, NpgsqlTransaction, Task<IResult>> work) =>
        Endpoints.Guard(() => db.AsUserAsync<IResult>(ctx.User.UserId(), work));

    // What was paid for an asset and its parts. Only links the viewer may see; hidden (amount-only) costs of others are not listed.
    private const string AttachedCostsSql = """
        with recursive tree as (
            select id from app.items where id = @id
            union select i.id from app.items i join tree on i.parent_id = tree.id)
        select e.id as "entryId", e.occurred_on as "occurredOn", e.currency,
               least(coalesce(l.share_minor, e.amount_minor), e.amount_minor) * case e.kind when 'income' then -1 else 1 end as "amountMinor",
               d.payee_text as payee, cat.name as category, it.name as item, it.id as "itemId",
               -- Counted through the price or the sale typed on the asset, not again here.
               (it.purchase_minor is not null and e.kind = 'expense' and e.id is not distinct from app.purchase_entry(it.id)) as "isPurchase",
               (it.sold_minor is not null and e.kind = 'income' and it.sold_entry_id is not distinct from e.id) as "isSale",
               (it.purchase_minor is not null and e.kind = 'expense' and e.created_by = app.current_user_id()) as "canBePurchase"
        from app.entry_item_links l
        join app.entries e on e.id = l.entry_id
        join app.items it on it.id = l.item_id
        left join app.entry_details d on d.entry_id = e.id
        left join app.categories cat on cat.id = d.category_id
        where l.item_id in (select id from tree) and e.kind in ('expense', 'income')
        order by e.occurred_on desc, e.created_at desc, e.id, it.id
        """;

    public static void MapInventoryEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api").RequireAuthorization();

        // ---------- locations ----------
        api.MapGet("/locations", (HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, """
                select l.id, l.name, l.type_id as "typeId", t.name as type, l.shared_account_id as "sharedAccountId", l.community_id as "communityId",
                       (l.owner_id is null) as "communityOwned", (l.owner_id = app.current_user_id()) is true as mine
                from app.locations l left join app.location_types t on t.id = l.type_id order by l.name
                """).RowsAsync())));

        api.MapPost("/locations", (NewLocation b, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var id = await Cmd(c, t, """
                insert into app.locations (owner_id, shared_account_id, community_id, name, type_id) values (@me, @shared, @community, @name, @type) returning id
                """)
                .P("me", ctx.User.UserId(), NpgsqlDbType.Uuid).P("shared", b.SharedAccountId, NpgsqlDbType.Uuid)
                .P("community", b.CommunityId, NpgsqlDbType.Uuid)
                .P("name", b.Name.Trim(), NpgsqlDbType.Text).P("type", b.TypeId, NpgsqlDbType.Uuid)
                .ExecuteScalarAsync();
            return Results.Created($"/api/locations/{id}", new { id });
        }));

        api.MapPut("/locations/{id:guid}", (Guid id, NewLocation b, HttpContext ctx, Db db) =>
        {
            if (string.IsNullOrWhiteSpace(b.Name)) return Task.FromResult(Results.BadRequest("Name is required"));
            return Run(ctx, db, async (c, t) =>
            {
                if (!await CanShareWithAsync(c, t, b.CommunityId)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                var n = await Cmd(c, t, "update app.locations set name = @name, type_id = @type, community_id = @community where id = @id")
                    .P("name", b.Name.Trim(), NpgsqlDbType.Text).P("type", b.TypeId, NpgsqlDbType.Uuid)
                    .P("community", b.CommunityId, NpgsqlDbType.Uuid).P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
                return n == 0 ? Results.NotFound() : Results.NoContent();
            });
        });

        // What was kept there stays, without a place.
        api.MapDelete("/locations/{id:guid}", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var n = await Cmd(c, t, "delete from app.locations where id = @id").P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            return n == 0 ? Results.NotFound() : Results.NoContent();
        }));

        api.MapGet("/location-types", (HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, """
                select id, name, community_id as "communityId", (owner_id is null) as "communityOwned", (owner_id = app.current_user_id()) is true as mine from app.location_types order by name
                """).RowsAsync())));

        api.MapPost("/location-types", (LocationTypeBody b, HttpContext ctx, Db db) =>
        {
            if (string.IsNullOrWhiteSpace(b.Name)) return Task.FromResult(Results.BadRequest("Name is required"));
            return Run(ctx, db, async (c, t) =>
            {
                var id = await Cmd(c, t, "insert into app.location_types (owner_id, community_id, name) values (@me, @community, @name) returning id")
                    .P("me", ctx.User.UserId(), NpgsqlDbType.Uuid).P("community", b.CommunityId, NpgsqlDbType.Uuid)
                    .P("name", b.Name.Trim(), NpgsqlDbType.Text).ExecuteScalarAsync();
                return Results.Created($"/api/location-types/{id}", new { id });
            });
        });

        api.MapPut("/location-types/{id:guid}", (Guid id, LocationTypeBody b, HttpContext ctx, Db db) =>
        {
            if (string.IsNullOrWhiteSpace(b.Name)) return Task.FromResult(Results.BadRequest("Name is required"));
            return Run(ctx, db, async (c, t) =>
            {
                var n = await Cmd(c, t, "update app.location_types set name = @name, community_id = @community where id = @id")
                    .P("name", b.Name.Trim(), NpgsqlDbType.Text).P("community", b.CommunityId, NpgsqlDbType.Uuid)
                    .P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
                return n == 0 ? Results.NotFound() : Results.NoContent();
            });
        });

        // Locations of this type stay, without a type.
        api.MapDelete("/location-types/{id:guid}", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var n = await Cmd(c, t, "delete from app.location_types where id = @id").P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            return n == 0 ? Results.NotFound() : Results.NoContent();
        }));

        // ---------- assets ----------
        api.MapGet("/items", (HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, """
                select i.id, i.name, i.category, i.status, i.parent_id as "parentId", i.shared_account_id as "sharedAccountId",
                       i.community_id as "communityId", (i.owner_id is null) as "communityOwned", (i.owner_id = app.current_user_id()) is true as mine,
                       i.purchased_on as "purchasedOn", i.purchase_minor as "purchaseMinor", i.currency,
                       i.warranty_until as "warrantyUntil", c.value_minor as "valueMinor",
                       c.monthly_12m_minor as "monthlyCostMinor", c.total_cost_minor as "totalCostMinor", c.left_out as "leftOut"
                from app.items i cross join lateral app.item_costs(i.id) c
                order by i.parent_id nulls first, i.name
                """).RowsAsync())));

        api.MapGet("/items/{id:guid}", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var item = await Cmd(c, t, """
                select i.id, i.name, i.category, i.status, i.parent_id as "parentId", i.shared_account_id as "sharedAccountId",
                       i.community_id as "communityId", (i.owner_id is null) as "communityOwned", (i.owner_id = app.current_user_id()) is true as mine,
                       i.location_id as "locationId", i.purchased_on as "purchasedOn", i.purchase_minor as "purchaseMinor",
                       i.currency, coalesce(app.purchase_entry(i.id), case when app.can_see_details(i.purchase_entry_id) then i.purchase_entry_id end) as "purchaseEntryId", i.valuation, i.current_value_minor as "currentValueMinor",
                       i.useful_life_months as "usefulLifeMonths", i.residual_minor as "residualMinor", i.yearly_change as "yearlyChange", i.value_as_of as "valueAsOf",
                       app.can_edit_shared(i.owner_id, i.shared_account_id, i.community_id) is true as "canEdit",
                       (i.owner_id = app.current_user_id() or (i.owner_id is null and app.community_role(i.community_id) in ('owner', 'admin'))) is true as "canDelete",
                       i.warranty_until as "warrantyUntil", i.serial, case when app.member_role(i.loan_account_id) is not null then i.loan_account_id end as "loanAccountId",
                       i.sold_on as "soldOn", i.sold_minor as "soldMinor", i.notes
                from app.items i where i.id = @id
                """).P("id", id, NpgsqlDbType.Uuid).RowAsync();
            if (item is null) return Results.NotFound();

            var costs = await Cmd(c, t, """
                select purchase_minor as "purchaseMinor", attached_minor as "attachedMinor", attached_12m_minor as "attached12mMinor",
                       monthly_12m_minor as "monthlyMinor", sold_minor as "soldMinor", total_cost_minor as "totalCostMinor",
                       value_minor as "valueMinor", left_out as "leftOut", old_rates as "oldRates",
                       lost_monthly_minor as "lostMonthlyMinor", other_monthly_minor as "otherMonthlyMinor", gained_minor as "gainedMinor"
                from app.item_costs(@id)
                """).P("id", id, NpgsqlDbType.Uuid).RowAsync();

            var children = await Cmd(c, t, "select id, name, status from app.items where parent_id = @id order by name")
                .P("id", id, NpgsqlDbType.Uuid).RowsAsync();

            // For tabs opened before the costs had pages; the app asks /costs.
            var attachedCosts = await Cmd(c, t, AttachedCostsSql + " limit 200").P("id", id, NpgsqlDbType.Uuid).RowsAsync();

            var recurring = await Cmd(c, t, """
                select id, name, kind, interval_unit as "intervalUnit", interval_count as "intervalCount",
                       next_due as "nextDue", expected_minor as "expectedMinor", currency
                from app.recurring_costs where item_id = @id and active order by next_due
                """).P("id", id, NpgsqlDbType.Uuid).RowsAsync();

            // Loans that paid for it, for who sees them. "yours": the value less what is owed, in the asset's currency.
            var loans = await Cmd(c, t, """
                select a.id as "accountId", a.name, a.currency::text as currency, -app.balance_before(a.id, current_date + 1) as "owedMinor",
                       round(app.convert(-app.balance_before(a.id, current_date + 1), a.currency::text, i.currency::text, current_date))::bigint as "owedInItsMinor",
                       (select coalesce(sum(round(x.amount_minor * coalesce(e.to_amount_minor::numeric / e.amount_minor, app.convert(1, x.currency::text, a.currency::text, x.occurred_on), 1))), 0)::bigint
                        from app.loan_payments p join app.entries x on x.id = p.interest_entry_id left join app.entries e on e.id = p.principal_entry_id
                        where p.account_id = a.id and x.occurred_on <= current_date and app.can_see_details(x.id)) as "interestPaidMinor"
                from app.items i join app.accounts a on a.type = 'loan' and (a.id = i.loan_account_id or a.id in (select account_id from app.loan_terms where item_id = i.id))
                where i.id = @id order by a.name
                """).P("id", id, NpgsqlDbType.Uuid).RowsAsync();
            var value = costs?["valueMinor"] as long?;
            var yours = value is not null && loans.Count > 0 && loans.All(l => l["owedInItsMinor"] is long) ? value - loans.Sum(l => (long)l["owedInItsMinor"]!) : null;

            return Results.Ok(new { item, costs, children, attachedCosts, recurring, loans, yoursMinor = yours });
        }));

        api.MapGet("/items/{id:guid}/costs", (Guid id, int? offset, int? limit, HttpContext ctx, Db db) => Run(ctx, db, (c, t) =>
            PageAsync(ctx, sql => Cmd(c, t, sql).P("id", id, NpgsqlDbType.Uuid), AttachedCostsSql, offset, limit)));

        api.MapPost("/items", (ItemBody b, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            if (Problem(b) is { } problem) return Results.BadRequest(problem);
            if (b.Currency is not null && !await ProjectEndpoints.KnownCurrencyAsync(c, t, b.Currency)) return Results.BadRequest("Select a currency from the list");
            var cmd = ItemParams(Cmd(c, t, """
                insert into app.items (owner_id, shared_account_id, community_id, parent_id, name, category, location_id, purchased_on,
                    purchase_minor, currency, purchase_entry_id, valuation, current_value_minor, value_as_of,
                    useful_life_months, residual_minor, warranty_until, serial, loan_account_id, notes, yearly_change)
                values (@me, @shared, @community, @parent, @name, @category, @location, @purchasedOn, @purchase, coalesce(@currency, app.my_currency()), case when app.can_see_details(@entry) then @entry end,
                    @valuation, @value, case when @value is null then null else coalesce(@asOf, current_date) end,
                    @life, @residual, @warranty, @serial, @loan, @notes, @yearly)
                returning id
                """), b).P("me", ctx.User.UserId(), NpgsqlDbType.Uuid);
            var id = await cmd.ExecuteScalarAsync();
            await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "item.create", id?.ToString());
            return Results.Created($"/api/items/{id}", new { id });
        }));

        api.MapPut("/items/{id:guid}", (Guid id, ItemBody b, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            if (Problem(b) is { } problem) return Results.BadRequest(problem);
            if (b.Currency is not null && !await ProjectEndpoints.KnownCurrencyAsync(c, t, b.Currency)) return Results.BadRequest("Select a currency from the list");
            var n = await ItemParams(Cmd(c, t, """
                update app.items set shared_account_id = case when owner_id = app.current_user_id() then @shared else shared_account_id end, community_id = @community, parent_id = @parent, name = @name, category = @category,
                    location_id = @location, purchased_on = @purchasedOn, purchase_minor = @purchase, currency = coalesce(@currency, currency),
                    -- One that the person cannot see stays, and they cannot name one either.
                    purchase_entry_id = case when purchase_entry_id is not null and not app.can_see_details(purchase_entry_id) then purchase_entry_id
                                             when app.can_see_details(@entry) then @entry end, valuation = @valuation,
                    value_as_of = case when @value is null then null when @asOf is not null then @asOf when @value is distinct from current_value_minor then current_date else value_as_of end,
                    current_value_minor = @value, useful_life_months = @life, residual_minor = @residual,
                    warranty_until = @warranty, serial = @serial, loan_account_id = case when @loan is null and app.member_role(loan_account_id) is null then loan_account_id else @loan end, notes = @notes, yearly_change = @yearly
                where id = @id
                """), b).P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            return n == 0 ? Results.NotFound() : Results.NoContent();
        }));

        api.MapPost("/items/{id:guid}/sell", (Guid id, SellBody b, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var n = await Cmd(c, t, """
                update app.items set status = @status, sold_on = @on, sold_minor = @amount, sold_entry_id = case when app.can_see_details(@entry) then @entry end
                where id = @id and status = 'active'
                """)
                .P("status", b.Status == "disposed" ? "disposed" : "sold", NpgsqlDbType.Text)
                .P("on", b.SoldOn, NpgsqlDbType.Date).P("amount", b.SoldMinor, NpgsqlDbType.Bigint)
                .P("entry", b.SoldEntryId, NpgsqlDbType.Uuid).P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            return n == 0 ? Results.NotFound() : Results.NoContent();
        }));

        // A mistake, or it is in use again.
        api.MapPost("/items/{id:guid}/reactivate", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var n = await Cmd(c, t, "update app.items set status = 'active', sold_on = null, sold_minor = null, sold_entry_id = null where id = @id and status <> 'active'")
                .P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            return n == 0 ? Results.NotFound() : Results.NoContent();
        }));

        // The payments stay in the ledger; what was inside it stays, on its own. Whoever it belongs to, as with purchase lists.
        api.MapDelete("/items/{id:guid}", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var n = await Cmd(c, t, """
                delete from app.items where id = @id
                  and (owner_id = app.current_user_id() or (owner_id is null and app.community_role(community_id) in ('owner', 'admin')))
                """).P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            if (n == 0) return Results.NotFound();
            await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "item.delete", id.ToString());
            return Results.NoContent();
        }));

        // Which attached entry is the purchase itself, so that it doesn't count beside the typed price; none takes it back. Like attaching,
        // it is for the entry's author: row-level security lets no one else change the link.
        api.MapPut("/items/{id:guid}/purchase-entry", (Guid id, PurchaseEntryBody b, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var found = await Cmd(c, t, """
                select 1 from app.entry_item_links l join app.entries e on e.id = l.entry_id
                where l.item_id = @id and e.created_by = app.current_user_id() and e.kind = 'expense' and (@entry is null or e.id = @entry) limit 1
                """).P("id", id, NpgsqlDbType.Uuid).P("entry", b.EntryId, NpgsqlDbType.Uuid).ExecuteScalarAsync();
            if (found is null) return Results.NotFound();
            await Cmd(c, t, """
                update app.entry_item_links l set is_purchase = coalesce(l.entry_id = @entry, false)
                where l.item_id = @id and app.is_entry_author(l.entry_id) and l.is_purchase <> coalesce(l.entry_id = @entry, false)
                """).P("id", id, NpgsqlDbType.Uuid).P("entry", b.EntryId, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            await Cmd(c, t, "update app.items set purchase_entry_id = null where id = @id and app.is_entry_author(purchase_entry_id)").P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            return Results.NoContent();
        }));

        // Replace the items an entry is attached to (only the entry's author can).
        api.MapPut("/entries/{id:guid}/items", (Guid id, LinksBody b, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            await Cmd(c, t, "delete from app.entry_item_links where entry_id = @id").P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            foreach (var link in b.Links)
            {
                await Cmd(c, t, "insert into app.entry_item_links (entry_id, item_id, share_minor) values (@e, @i, @s)")
                    .P("e", id, NpgsqlDbType.Uuid).P("i", link.ItemId, NpgsqlDbType.Uuid).P("s", link.ShareMinor, NpgsqlDbType.Bigint)
                    .ExecuteNonQueryAsync();
            }
            return Results.NoContent();
        }));

        // ---------- recurring costs and replacements ----------
        api.MapGet("/recurring", (int? withinDays, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, """
                select r.id, r.name, r.kind, r.interval_unit as "intervalUnit", r.interval_count as "intervalCount",
                       r.next_due as "nextDue", (r.next_due - current_date) as "daysLeft", r.expected_minor as "expectedMinor",
                       r.item_id as "itemId", i.name as "itemName", r.product_id as "productId", p.name as "productName"
                from app.recurring_costs r
                left join app.items i on i.id = r.item_id
                left join app.products p on p.id = r.product_id
                where r.active and r.next_due <= current_date + @days
                order by r.next_due
                """).P("days", withinDays ?? 3650, NpgsqlDbType.Integer).RowsAsync())));

        api.MapPost("/recurring", (RecurringBody b, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            if (string.IsNullOrEmpty(b.IntervalUnit)) return Results.BadRequest("Select how often it repeats; one-off costs go to /api/planned");
            var id = await Cmd(c, t, """
                insert into app.recurring_costs (owner_id, shared_account_id, community_id, item_id, product_id, name, kind,
                    interval_unit, interval_count, next_due, expected_minor, category_id, payee_text, currency)
                values (@me, @shared, @community, @item, @product, @name, @kind, @unit, @count, @due, @expected, @category, @payee,
                    coalesce((select currency from app.items where id = @item), app.my_currency()))
                returning id
                """)
                .P("me", ctx.User.UserId(), NpgsqlDbType.Uuid).P("shared", b.SharedAccountId, NpgsqlDbType.Uuid)
                .P("community", b.CommunityId, NpgsqlDbType.Uuid).P("item", b.ItemId, NpgsqlDbType.Uuid).P("product", b.ProductId, NpgsqlDbType.Uuid)
                .P("name", b.Name.Trim(), NpgsqlDbType.Text).P("kind", b.Kind ?? "cost", NpgsqlDbType.Text)
                .P("unit", b.IntervalUnit, NpgsqlDbType.Text).P("count", b.IntervalCount ?? 1, NpgsqlDbType.Integer)
                .P("due", b.NextDue, NpgsqlDbType.Date).P("expected", b.ExpectedMinor, NpgsqlDbType.Bigint)
                .P("category", b.CategoryId, NpgsqlDbType.Uuid).P("payee", b.PayeeText, NpgsqlDbType.Text)
                .ExecuteScalarAsync();
            return Results.Created($"/api/recurring/{id}", new { id });
        }));

        // Mark this occurrence done: optionally attach the paying entry to the item, then move to the next due date.
        api.MapPost("/recurring/{id:guid}/done", (Guid id, DoneBody b, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            // The row lock makes two at the same moment take turns; the second sees the new date.
            if (await Cmd(c, t, "select next_due from app.recurring_costs where id = @id for update").P("id", id, NpgsqlDbType.Uuid).RowAsync() is not { } plan) return Results.NotFound();
            if (b.DueOn is { } due && (DateOnly)plan["next_due"]! != due) return Results.Conflict("This item has already been marked as done. Reload the page.");
            if (b.EntryId is { } entryId)
            {
                await Cmd(c, t, """
                    insert into app.entry_item_links (entry_id, item_id)
                    select @e, item_id from app.recurring_costs where id = @id and item_id is not null
                    on conflict do nothing
                    """).P("e", entryId, NpgsqlDbType.Uuid).P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            }
            var next = await Cmd(c, t, "select app.advance_recurring(@id)").P("id", id, NpgsqlDbType.Uuid).ExecuteScalarAsync();
            return next is null or DBNull ? Results.NotFound() : Results.Ok(new { nextDue = next });
        }));

        // ---------- products ----------
        api.MapGet("/products", (string? q, bool? food, bool? archived, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, """
                select p.id, p.name, p.brand, p.category, p.is_food as "isFood", p.unit, p.track_mode as "trackMode",
                       p.min_qty as "minQty", p.keeps_opened_days as "keepsOpenedDays", p.barcode,
                       p.shared_account_id as "sharedAccountId", p.community_id as "communityId", (p.owner_id is null) as "communityOwned", (p.owner_id = app.current_user_id()) is true as mine,
                       p.default_location_id as "defaultLocationId", p.archived,
                       app.product_on_hand(p.id) as "onHand",
                       (p.track_mode = 'stock' and p.min_qty is not null and app.product_on_hand(p.id) < p.min_qty) as low
                from app.products p
                where (not p.archived or @all)
                  and (@q is null or p.name ilike '%' || @q || '%' or p.barcode = @q)
                  and (@food is null or p.is_food = @food)
                order by p.name
                """).P("q", string.IsNullOrWhiteSpace(q) ? null : q.Trim(), NpgsqlDbType.Text)
                .P("food", food, NpgsqlDbType.Boolean).P("all", archived ?? false, NpgsqlDbType.Boolean).RowsAsync())));

        api.MapPost("/products", (ProductBody b, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var id = await ProductParams(Cmd(c, t, """
                insert into app.products (owner_id, shared_account_id, community_id, name, brand, category, is_food, unit,
                    track_mode, min_qty, default_location_id, keeps_opened_days, barcode)
                values (@me, @shared, @community, @name, @brand, @category, @food, @unit, @mode, @min, @location, @keeps, @barcode)
                returning id
                """), b).P("me", ctx.User.UserId(), NpgsqlDbType.Uuid).ExecuteScalarAsync();
            return Results.Created($"/api/products/{id}", new { id });
        }));

        api.MapPut("/products/{id:guid}", (Guid id, ProductBody b, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var n = await ProductParams(Cmd(c, t, """
                update app.products set shared_account_id = case when owner_id = app.current_user_id() then @shared else shared_account_id end, community_id = @community, name = @name, brand = @brand, category = @category,
                    is_food = @food, unit = @unit, track_mode = @mode, min_qty = @min, default_location_id = @location,
                    keeps_opened_days = @keeps, barcode = @barcode
                where id = @id
                """), b).P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            return n == 0 ? Results.NotFound() : Results.NoContent();
        }));

        // Archived products leave the lists; their price history and stock stay.
        api.MapPost("/products/{id:guid}/archive", (Guid id, ArchiveBody b, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var n = await Cmd(c, t, "update app.products set archived = @archived where id = @id")
                .P("archived", b.Archived, NpgsqlDbType.Boolean).P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            return n == 0 ? Results.NotFound() : Results.NoContent();
        }));

        api.MapGet("/products/{id:guid}/prices", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, """
                select pp.observed_on as "observedOn", pp.store, pp.qty, pp.total_minor as "totalMinor", pp.currency::text as currency,
                       round(pp.total_minor / (pp.qty * app.base_factor(p.unit)))::bigint as "pricePerBaseMinor"
                from app.product_prices pp join app.products p on p.id = pp.product_id
                where pp.product_id = @id
                order by pp.observed_on desc
                limit 200
                """).P("id", id, NpgsqlDbType.Uuid).RowsAsync())));

        // Your products with this barcode, plus public product data (looked up in the background if unknown). In the body: an address ends up
        // in logs, and a barcode says what someone buys.
        api.MapPost("/barcodes", (BarcodeBody b, HttpContext ctx, Db db, IMemoryCache asked, IConfiguration config) =>
        {
            var code = b.Code ?? "";
            if (!BarcodePattern().IsMatch(code)) return Task.FromResult(Results.BadRequest("Barcode must be 8-14 digits"));
            // Everybody waits the same few seconds the first time. Without it an answer at once would say that somebody here asked before.
            var wait = TimeSpan.FromSeconds(config.GetValue("Barcodes:FirstAnswerSeconds", 5.0));
            var first = false;
            var since = asked.GetOrCreate(("barcode", ctx.User.UserId(), code), e =>
            {
                e.SlidingExpiration = TimeSpan.FromHours(1);
                first = true;
                return DateTimeOffset.UtcNow;
            });
            return Run(ctx, db, async (c, t) =>
            {
                var products = await Cmd(c, t, "select id, name, unit, track_mode as \"trackMode\" from app.products where barcode = @b and not archived")
                    .P("b", code, NpgsqlDbType.Text).RowsAsync();
                var lookup = await Cmd(c, t, "select found, name, brand, category, quantity from app.barcode_cache where barcode = @b")
                    .P("b", code, NpgsqlDbType.Text).RowAsync();
                if (lookup is null && first)
                {
                    // Only the barcode leaves the server; nothing about the user.
                    await Cmd(c, t, "insert into app.jobs (kind, payload) values ('barcode.lookup', jsonb_build_object('barcode', @b::text))")
                        .P("b", code, NpgsqlDbType.Text).ExecuteNonQueryAsync();
                }
                if (first || DateTimeOffset.UtcNow - since < wait) lookup = null;
                return Results.Ok(new { products, lookup, pending = lookup is null });
            });
        });

        // ---------- stock ----------
        Delegate listStock = (Guid? locationId, int? days, bool? food, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, """
                select b.id, b.product_id as "productId", p.name as "productName", p.unit, p.is_food as "isFood",
                       b.qty_left as "qtyLeft", b.best_before as "bestBefore", (b.best_before - current_date) as "daysLeft",
                       b.opened_on as "openedOn", b.location_id as "locationId", l.name as location,
                       b.purchased_on as "purchasedOn", b.store
                from app.stock_batches b
                join app.products p on p.id = b.product_id
                left join app.locations l on l.id = b.location_id
                where b.status = 'active'
                  and (@loc is null or b.location_id = @loc)
                  and (@days is null or b.best_before <= current_date + @days)
                  and (@food is null or p.is_food = @food)
                order by b.best_before nulls last, p.name
                """).P("loc", locationId, NpgsqlDbType.Uuid).P("days", days, NpgsqlDbType.Integer)
                .P("food", food, NpgsqlDbType.Boolean).RowsAsync()));
        api.MapGet("/stock", listStock);

        api.MapGet("/stock/expiring", (int? days, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, """
                select b.id, p.name as "productName", b.qty_left as "qtyLeft", p.unit, b.best_before as "bestBefore",
                       (b.best_before - current_date) as "daysLeft", l.name as location
                from app.stock_batches b
                join app.products p on p.id = b.product_id
                left join app.locations l on l.id = b.location_id
                where b.status = 'active' and b.best_before is not null and b.best_before <= current_date + @days
                order by b.best_before, p.name
                """).P("days", days ?? 3, NpgsqlDbType.Integer).RowsAsync())));

        api.MapPost("/stock", (StockBody b, HttpContext ctx, Db db) =>
        {
            if (b.Qty <= 0) return Task.FromResult(Results.BadRequest("Quantity must be greater than zero"));
            return Run(ctx, db, async (c, t) =>
            {
                var id = await Cmd(c, t, "select app.add_stock(@p, @q, @total, @on, @best, @loc, @store)")
                    .P("p", b.ProductId, NpgsqlDbType.Uuid).P("q", b.Qty, NpgsqlDbType.Numeric)
                    .P("total", b.TotalMinor, NpgsqlDbType.Bigint).P("on", b.PurchasedOn ?? await TodayAsync(c, t), NpgsqlDbType.Date)
                    .P("best", b.BestBefore, NpgsqlDbType.Date).P("loc", b.LocationId, NpgsqlDbType.Uuid)
                    .P("store", b.Store, NpgsqlDbType.Text).ExecuteScalarAsync();
                return Results.Created($"/api/stock/{id}", new { id });
            });
        });

        api.MapPost("/stock/{id:guid}/use", (Guid id, QtyBody b, HttpContext ctx, Db db) => Consume(ctx, db, id, b, "use"));
        api.MapPost("/stock/{id:guid}/discard", (Guid id, QtyBody b, HttpContext ctx, Db db) => Consume(ctx, db, id, b, "discard"));

        // So much of an item, whichever packages it comes from: the open ones first, then what expires first.
        api.MapPost("/products/{id:guid}/use", (Guid id, UseProductBody b, HttpContext ctx, Db db) =>
        {
            if (b.Qty <= 0) return Task.FromResult(Results.BadRequest("Quantity must be greater than zero"));
            return Run(ctx, db, async (c, t) =>
            {
                var batches = await Cmd(c, t, """
                    select id, qty_left as qty from app.stock_batches where product_id = @id and status = 'active'
                    order by opened_on is null, best_before nulls last, purchased_on, id for update
                    """).P("id", id, NpgsqlDbType.Uuid).RowsAsync();
                if (batches.Count == 0) return Results.NotFound();
                if (b.Qty > batches.Sum(x => (decimal)x["qty"]!)) return Results.BadRequest("There is less than that in stock");
                var open = b.Qty;
                foreach (var batch in batches)
                {
                    if (open <= 0) break;
                    var part = Math.Min(open, (decimal)batch["qty"]!);
                    await Cmd(c, t, "select app.consume(@id, @q, @kind, @reason)").P("id", batch["id"], NpgsqlDbType.Uuid).P("q", part, NpgsqlDbType.Numeric)
                        .P("kind", b.Discard ? "discard" : "use", NpgsqlDbType.Text).P("reason", b.Discard ? "expired" : null, NpgsqlDbType.Text).ExecuteScalarAsync();
                    open -= part;
                }
                // Below its minimum it went on the list just now.
                if (b.ToList)
                    await Cmd(c, t, """
                        insert into app.shopping_items (owner_id, community_id, product_id, text)
                        select app.current_user_id(), p.community_id, p.id, p.name from app.products p
                        where p.id = @id and not exists (select 1 from app.shopping_items s where s.product_id = p.id and s.done_at is null)
                        """).P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
                return Results.Ok(new { qtyLeft = batches.Sum(x => (decimal)x["qty"]!) - b.Qty });
            });
        });

        api.MapPost("/stock/{id:guid}/open", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(new { bestBefore = await Cmd(c, t, "select app.open_batch(@id)").P("id", id, NpgsqlDbType.Uuid).ExecuteScalarAsync() })));

        // ---------- shopping list ----------

        // ---------- receipts ----------
        api.MapPost("/entries/{id:guid}/receipt", (Guid id, ReceiptBody b, HttpContext ctx, Db db) =>
        {
            if (b.Lines.Length == 0) return Task.FromResult(Results.BadRequest("A receipt needs at least one line"));
            return Run(ctx, db, async (c, t) =>
            {
                var lines = JsonSerializer.Serialize(b.Lines.Select(l => new { text = l.Text.Trim(), qty = l.Qty ?? 1, totalMinor = l.TotalMinor }), Camel);
                var receiptId = (Guid)(await Cmd(c, t, "select app.ingest_receipt(@e, @store, @on, @total, @lines::jsonb)")
                    .P("e", id, NpgsqlDbType.Uuid).P("store", b.Store?.Trim(), NpgsqlDbType.Text)
                    .P("on", b.PurchasedOn, NpgsqlDbType.Date).P("total", b.TotalMinor, NpgsqlDbType.Bigint)
                    .P("lines", lines, NpgsqlDbType.Text).ExecuteScalarAsync())!;
                return Results.Created($"/api/receipts/{receiptId}", await ReceiptAsync(c, t, receiptId));
            });
        });

        api.MapGet("/receipts/{id:guid}", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            await ReceiptAsync(c, t, id) is { } receipt ? Results.Ok(receipt) : Results.NotFound()));

        api.MapPost("/receipt-lines/{lineId:long}/match", (long lineId, MatchBody b, HttpContext ctx, Db db) =>
        {
            if (b.PackQty is < 0.001m or > 1_000_000m) return Task.FromResult(Results.BadRequest("Enter the size of one unit, greater than zero"));
            return Run(ctx, db, async (c, t) =>
            {
                await Cmd(c, t, "select app.match_receipt_line(@l, @p, @learn, @pack)")
                    .P("l", lineId, NpgsqlDbType.Bigint).P("p", b.ProductId, NpgsqlDbType.Uuid).P("learn", b.Learn, NpgsqlDbType.Boolean).P("pack", b.PackQty, NpgsqlDbType.Numeric)
                    .ExecuteNonQueryAsync();
                return Results.NoContent();
            });
        });

        // ---------- reports ----------
        api.MapGet("/reports/waste", (DateOnly? from, DateOnly? to, HttpContext ctx, Db db) =>
        {
            return Run(ctx, db, async (c, t) =>
            {
                var today = await TodayAsync(c, t);
                var start = from ?? today.AddDays(1 - today.Day);
                var end = to ?? start.AddMonths(1);
                var total = await Cmd(c, t, "select app.waste_minor(@f, @t)")
                    .P("f", start, NpgsqlDbType.Date).P("t", end, NpgsqlDbType.Date).ExecuteScalarAsync();
                var top = await Cmd(c, t, """
                    select p.name, p.unit, sum(-m.qty) as qty, round(sum(app.convert(m.value_minor, b.currency::text, app.my_currency(), m.at::date)))::bigint as "valueMinor",
                           mode() within group (order by m.reason) as "commonReason"
                    from app.stock_movements m
                    join app.stock_batches b on b.id = m.batch_id
                    join app.products p on p.id = b.product_id
                    where m.kind = 'discard' and m.at >= @f and m.at < @t
                    group by p.name, p.unit
                    order by "valueMinor" desc nulls last
                    limit 10
                    """).P("f", start, NpgsqlDbType.Date).P("t", end, NpgsqlDbType.Date).RowsAsync();
                var leftOut = await Cmd(c, t, """
                    select distinct b.currency::text as currency from app.stock_movements m join app.stock_batches b on b.id = m.batch_id
                    where m.kind = 'discard' and m.at >= @f and m.at < @t and m.value_minor is not null
                      and app.convert(1, b.currency::text, app.my_currency(), m.at::date) is null
                    """).P("f", start, NpgsqlDbType.Date).P("t", end, NpgsqlDbType.Date).RowsAsync();
                return Results.Ok(new { from = start, to = end, totalMinor = total, top, leftOut = leftOut.Select(x => x["currency"]) });
            });
        });

        // Personal inflation: the last N months against the same months a year earlier.
        api.MapGet("/reports/basket", (int? months, HttpContext ctx, Db db) =>
        {
            var m = Math.Clamp(months ?? 3, 1, 12);
            return Run(ctx, db, async (c, t) =>
            {
                var cmpTo = (await TodayAsync(c, t)).AddDays(1);
                var cmpFrom = cmpTo.AddMonths(-m);
                var index = await Cmd(c, t, "select app.basket_index(@bf, @bt, @cf, @ct)")
                    .P("bf", cmpFrom.AddYears(-1), NpgsqlDbType.Date).P("bt", cmpTo.AddYears(-1), NpgsqlDbType.Date)
                    .P("cf", cmpFrom, NpgsqlDbType.Date).P("ct", cmpTo, NpgsqlDbType.Date).ExecuteScalarAsync();
                return Results.Ok(new
                {
                    index = index is DBNull ? null : index,
                    baseFrom = cmpFrom.AddYears(-1), baseTo = cmpTo.AddYears(-1), from = cmpFrom, to = cmpTo,
                });
            });
        });

        api.MapGet("/reports/stores", (DateOnly? since, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, """
                select sp.product_id as "productId", p.name as product, p.unit, sp.store, sp.observed_on as "observedOn",
                       sp.price_per_base_minor as "pricePerBaseMinor"
                from app.store_prices(@since) sp join app.products p on p.id = sp.product_id
                order by p.name, sp.price_per_base_minor nulls last
                """).P("since", since ?? (await TodayAsync(c, t)).AddDays(-180), NpgsqlDbType.Date).RowsAsync())));

        api.MapGet("/reports/food-spending", (int? months, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, """
                select to_char(r.purchased_on, 'YYYY-MM') as month,
                       coalesce(nullif(p.category, ''), 'Uncategorised') as category,
                       round(sum(app.convert(l.total_minor, r.currency::text, app.my_currency(), r.purchased_on)))::bigint as "totalMinor"
                from app.receipt_lines l
                join app.receipts r on r.id = l.receipt_id
                -- A discount belongs to what it was given for.
                left join app.receipt_lines given on given.id = l.discount_of
                left join app.products p on p.id = coalesce(given.product_id, l.product_id)
                where r.purchased_on >= @from and (p.id is null or p.is_food)
                group by 1, 2
                order by 1, 2
                """).P("from", (await TodayAsync(c, t)).AddMonths(-Math.Clamp(months ?? 6, 1, 36)), NpgsqlDbType.Date).RowsAsync())));

        // Net worth: account balances (loans are negative accounts) plus asset values, in the user's default currency.
        // Today: nothing dated ahead. Other currencies are converted at the newest rate; "converted" says which and from when. Those without a rate are listed apart.
        api.MapGet("/networth", (HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var currency = (string)(await Cmd(c, t, DefaultCurrencySql).ExecuteScalarAsync())!;
            var rows = await Cmd(c, t, """
                with balances as (
                  select a.currency::text as currency, a.type, a.opening_minor
                     + coalesce((select sum(case e.kind when 'income' then e.amount_minor else -e.amount_minor end)
                                 from app.entries e where e.account_id = a.id and e.occurred_on <= current_date), 0)
                     + coalesce((select sum(coalesce(e.to_amount_minor, e.amount_minor)) from app.entries e where e.to_account_id = a.id and e.occurred_on <= current_date), 0) as minor
                  from app.accounts a where not a.archived),
                parts as (
                  select currency, minor as accounts, case when type in ('checking', 'savings', 'cash') then minor else 0 end as liquid, 0::numeric as assets from balances
                  union all
                  select i.currency::text, 0, 0, app.asset_value(i.id) from app.items i where i.status = 'active' and app.asset_value(i.id) is not null
                    and coalesce(i.purchased_on, current_date) <= current_date)
                select currency, sum(accounts)::bigint as "accountsMinor", sum(liquid)::bigint as "liquidMinor", sum(assets)::bigint as "assetsMinor",
                       sum(accounts + assets)::bigint as "netWorthMinor"
                from parts group by currency order by currency
                """).RowsAsync();
            var others = rows.Where(r => (string)r["currency"]! != currency).ToList();
            var rates = others.Count == 0 ? [] : (await Cmd(c, t, """
                select x as currency, app.convert(1, x, @to, current_date) as rate, least(app.rate_day(x, current_date), app.rate_day(@to, current_date)) as on, app.rate_is_old(x, @to, current_date) as old
                from unnest(@from) x
                """).P("to", currency, NpgsqlDbType.Text).P("from", others.Select(r => (string)r["currency"]!).ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Text).RowsAsync())
                .Where(r => r["rate"] is decimal).ToDictionary(r => (string)r["currency"]!, r => (Rate: (decimal)r["rate"]!, On: (DateOnly?)r["on"], Old: r["old"] is true));
            // Added up first, rounded once.
            long Total(string key) => (long)Math.Round(rows.Sum(r => (long)r[key]! * ((string)r["currency"]! == currency ? 1 : rates.TryGetValue((string)r["currency"]!, out var x) ? x.Rate : 0)), MidpointRounding.AwayFromZero);
            // Something and a debt that cancel out are still something the total doesn't contain.
            static bool Any(Dictionary<string, object?> r) => r["netWorthMinor"] is not 0L || r["assetsMinor"] is not 0L || r["liquidMinor"] is not 0L;
            return Results.Ok(new
            {
                currency, accountsMinor = Total("accountsMinor"), liquidMinor = Total("liquidMinor"), assetsMinor = Total("assetsMinor"), netWorthMinor = Total("netWorthMinor"),
                converted = others.Where(r => rates.ContainsKey((string)r["currency"]!) && Any(r))
                    .Select(r => new { currency = r["currency"], netWorthMinor = r["netWorthMinor"], rateOn = rates[(string)r["currency"]!].On, old = rates[(string)r["currency"]!].Old }),
                others = others.Where(r => !rates.ContainsKey((string)r["currency"]!) && Any(r))
                    .Select(r => new { currency = r["currency"], netWorthMinor = r["netWorthMinor"], liquidMinor = r["liquidMinor"], assetsMinor = r["assetsMinor"] }),
            });
        }));
    }

    /// <summary>The currency totals are shown in: the user's own choice, else the system's.</summary>
    internal const string DefaultCurrencySql = """
        select app.my_currency()
        """;

    private static Task<IResult> Consume(HttpContext ctx, Db db, Guid batchId, QtyBody b, string kind) =>
        Run(ctx, db, async (c, t) =>
        {
            var left = await Cmd(c, t, "select app.consume(@id, @q, @kind, @reason)")
                .P("id", batchId, NpgsqlDbType.Uuid).P("q", b.Qty, NpgsqlDbType.Numeric)
                .P("kind", kind, NpgsqlDbType.Text).P("reason", kind == "discard" ? b.Reason ?? "other" : null, NpgsqlDbType.Text)
                .ExecuteScalarAsync();
            return Results.Ok(new { qtyLeft = left });
        });

    private static async Task<object?> ReceiptAsync(NpgsqlConnection c, NpgsqlTransaction t, Guid id)
    {
        var receipt = await Cmd(c, t, """
            select id, entry_id as "entryId", store, purchased_on as "purchasedOn", total_minor as "totalMinor"
            from app.receipts where id = @id
            """).P("id", id, NpgsqlDbType.Uuid).RowAsync();
        if (receipt is null) return null;
        var lines = await Cmd(c, t, """
            select l.id, l.line_no as "lineNo", l.line_text as text, l.qty, l.total_minor as "totalMinor",
                   l.product_id as "productId", p.name as "productName", (l.product_id is not null) as matched
            from app.receipt_lines l left join app.products p on p.id = l.product_id
            where l.receipt_id = @id order by l.line_no
            """).P("id", id, NpgsqlDbType.Uuid).RowsAsync();
        return new { receipt, lines };
    }

    private static NpgsqlCommand ItemParams(NpgsqlCommand cmd, ItemBody b) => cmd
        .P("shared", b.SharedAccountId, NpgsqlDbType.Uuid).P("community", b.CommunityId, NpgsqlDbType.Uuid)
        .P("parent", b.ParentId, NpgsqlDbType.Uuid)
        .P("name", b.Name.Trim(), NpgsqlDbType.Text).P("category", b.Category ?? "", NpgsqlDbType.Text)
        .P("location", b.LocationId, NpgsqlDbType.Uuid).P("purchasedOn", b.PurchasedOn, NpgsqlDbType.Date)
        .P("purchase", b.PurchaseMinor, NpgsqlDbType.Bigint).P("currency", b.Currency?.ToUpperInvariant(), NpgsqlDbType.Text)
        .P("entry", b.PurchaseEntryId, NpgsqlDbType.Uuid).P("valuation", b.Valuation ?? "manual", NpgsqlDbType.Text)
        .P("value", b.CurrentValueMinor, NpgsqlDbType.Bigint).P("life", b.UsefulLifeMonths, NpgsqlDbType.Integer)
        .P("residual", b.ResidualMinor ?? 0, NpgsqlDbType.Bigint).P("warranty", b.WarrantyUntil, NpgsqlDbType.Date)
        .P("serial", b.Serial, NpgsqlDbType.Text).P("loan", b.LoanAccountId, NpgsqlDbType.Uuid)
        .P("notes", b.Notes, NpgsqlDbType.Text).P("asOf", b.ValueAsOf, NpgsqlDbType.Date).P("yearly", b.YearlyChange, NpgsqlDbType.Numeric);

    private static string? Problem(ItemBody b) =>
        string.IsNullOrWhiteSpace(b.Name) ? "Name is required"
        : b.PurchaseMinor < 0 || b.CurrentValueMinor < 0 || b.ResidualMinor < 0 ? "The amount cannot be negative"
        : b.CurrentValueMinor is not null && b.ValueAsOf > DateOnly.FromDateTime(DateTime.UtcNow).AddDays(1) ? "The valuation date is in the future"
        : b.Valuation is not (null or "manual" or "linear" or "yearly" or "none") ? "Unknown way to value it"
        : b.Valuation == "linear" && (b.PurchaseMinor is null || b.PurchasedOn is null || b.UsefulLifeMonths is null or < 1) ? "Straight-line depreciation requires a purchase price, a purchase date and a useful life"
        : b.Valuation == "yearly" && b.YearlyChange is null or < -100 or > 100 ? "Enter the annual change in %, from -100 to 100"
        : b.Valuation == "yearly" && b.CurrentValueMinor is null && (b.PurchaseMinor is null || b.PurchasedOn is null) ? "An annual change requires a purchase price and date, or the current value" : null;

    private static NpgsqlCommand ProductParams(NpgsqlCommand cmd, ProductBody b) => cmd
        .P("shared", b.SharedAccountId, NpgsqlDbType.Uuid).P("community", b.CommunityId, NpgsqlDbType.Uuid)
        .P("name", b.Name.Trim(), NpgsqlDbType.Text).P("brand", b.Brand, NpgsqlDbType.Text).P("category", b.Category ?? "", NpgsqlDbType.Text)
        .P("food", b.IsFood ?? true, NpgsqlDbType.Boolean).P("unit", b.Unit ?? "pcs", NpgsqlDbType.Text)
        .P("mode", b.TrackMode ?? "spending", NpgsqlDbType.Text).P("min", b.MinQty, NpgsqlDbType.Numeric)
        .P("location", b.DefaultLocationId, NpgsqlDbType.Uuid).P("keeps", b.KeepsOpenedDays, NpgsqlDbType.Integer)
        .P("barcode", string.IsNullOrWhiteSpace(b.Barcode) ? null : b.Barcode.Trim(), NpgsqlDbType.Text);
}
