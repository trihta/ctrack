using Ctrack.Core;
using Npgsql;
using NpgsqlTypes;
using static Ctrack.Api.Sql;

namespace Ctrack.Api;

public sealed record CostCentreBody(string Name, string? Note, string? Currency, Guid? CommunityId = null);
public sealed record ArchivedBody(bool Archived);
/// <param name="AmountMinor">Null: all of the payment, also when it is changed later. Then there is no other part.</param>
public sealed record CostPart(Guid CentreId, long? AmountMinor = null);
public sealed record CostPartsBody(CostPart[] Parts);
public sealed record CostEntriesBody(Guid[] EntryIds);

/// <summary>Cost centres: what something costs, such as the household, whoever paid. They hold no money. docs/cost-centres.md</summary>
public static class CostCentreEndpoints
{
    private const int MostRows = 1000;

    private static Task<IResult> Run(HttpContext ctx, Db db, Func<NpgsqlConnection, NpgsqlTransaction, Task<IResult>> work) =>
        Endpoints.Guard(() => db.AsUserAsync<IResult>(ctx.User.UserId(), work));

    // Up to today, as every figure for "now"; what is dated ahead counts when its day comes.
    private const string CentreSql = """
        select c.id, c.name, c.note, c.currency::text as currency, c.archived, c.community_id as "communityId", (c.owner_id is null) as "communityOwned", (c.owner_id = app.current_user_id()) is true as mine,
               app.can_edit_cost_centre(c.id) is true as "canEdit",
               (c.owner_id = app.current_user_id() or (c.owner_id is null and app.community_role(c.community_id) in ('owner', 'admin'))) is true as "canDelete",
               s.month as "monthMinor", s.previous as "previousMinor", s.year as "yearMinor"
        from app.cost_centres c cross join lateral (
          select coalesce(sum(minor) filter (where occurred_on >= date_trunc('month', current_date)), 0)::bigint as month,
                 coalesce(sum(minor) filter (where occurred_on < date_trunc('month', current_date) and occurred_on >= date_trunc('month', current_date) - interval '1 month'), 0)::bigint as previous,
                 coalesce(sum(minor), 0)::bigint as year
          from app.cost_centre_spending(c.id, (date_trunc('month', current_date) - interval '11 months')::date, current_date)) s
        """;

    private static string? Wrong(CostCentreBody b) =>
        string.IsNullOrWhiteSpace(b.Name) || b.Name.Trim().Length > 100 ? "Enter a name, up to 100 characters"
        : b.Note?.Length > 2000 ? "The note is too long"
        : b.Currency?.Trim().Length != 3 ? "Select a currency from the list" : null;

    private static NpgsqlCommand Values(NpgsqlCommand cmd, CostCentreBody b) => cmd
        .P("name", b.Name.Trim(), NpgsqlDbType.Text).P("note", string.IsNullOrWhiteSpace(b.Note) ? null : b.Note.Trim(), NpgsqlDbType.Text)
        .P("currency", b.Currency!.Trim().ToUpperInvariant(), NpgsqlDbType.Text).P("community", b.CommunityId, NpgsqlDbType.Uuid);

    public static void MapCostCentreEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api").RequireAuthorization();

        api.MapGet("/cost-centres", (HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, CentreSql + " order by c.archived, lower(c.name), c.id").RowsAsync())));

        // month: the last one shown. months: 1, or 12 for the year that ends with it.
        api.MapGet("/cost-centres/{id:guid}", (Guid id, DateOnly? month, int? months, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            if (months is not (null or 1 or 12) || month is { Year: < 1970 or > 2200 }) return Results.BadRequest("Select a month");
            var centre = await Cmd(c, t, CentreSql + " where c.id = @id").P("id", id, NpgsqlDbType.Uuid).RowAsync();
            if (centre is null) return Results.NotFound();
            var at = month ?? await TodayAsync(c, t);
            var first = new DateOnly(at.Year, at.Month, 1);
            var last = first.AddMonths(1).AddDays(-1);
            var yearFrom = first.AddMonths(-11);
            var from = months == 12 ? yearFrom : first;
            NpgsqlCommand Rows(string sql, DateOnly since) => Cmd(c, t, sql).P("id", id, NpgsqlDbType.Uuid).P("from", since, NpgsqlDbType.Date).P("to", last, NpgsqlDbType.Date);
            var perMonth = await Rows("""
                select to_char(m.day, 'YYYY-MM') as month, coalesce(sum(s.minor), 0)::bigint as minor
                from generate_series(@from::date, @to::date, interval '1 month') m(day)
                left join app.cost_centre_spending(@id, @from, least(@to, current_date)) s on date_trunc('month', s.occurred_on) = m.day group by 1 order by 1
                """, yearFrom).RowsAsync();
            // hidden: of others, who don't show their details; not the same as having no category.
            var categories = await Rows("""
                select category as name, details_hidden as hidden, sum(minor)::bigint as minor from app.cost_centre_spending(@id, @from, least(@to, current_date)) group by 1, 2 order by 3 desc, 1
                """, from).RowsAsync();
            var people = await Rows("""
                select payer as id, max(paid_by) as name, bool_or(mine) as mine, sum(minor)::bigint as minor from app.cost_centre_spending(@id, @from, least(@to, current_date)) group by 1 order by 4 desc, 2
                """, from).RowsAsync();
            var entries = await Rows("""
                select entry_id as "entryId", occurred_on as "occurredOn", minor, part is true as part, paid_by as "paidBy", mine, contact, category, account, details_hidden as "detailsHidden", occurred_on > current_date as ahead
                from app.cost_centre_spending(@id, @from, @to) order by occurred_on desc, entry_id limit @most
                """, from).P("most", MostRows, NpgsqlDbType.Integer).RowsAsync();
            return Results.Ok(new { centre, months = perMonth, categories, people, entries, totalMinor = people.Sum(p => (long)p["minor"]!), more = entries.Count == MostRows });
        }));

        api.MapPost("/cost-centres", (CostCentreBody b, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            if (Wrong(b) is { } wrong) return Results.BadRequest(wrong);
            if (!await ProjectEndpoints.KnownCurrencyAsync(c, t, b.Currency)) return Results.BadRequest("Select a currency from the list");
            var id = await Values(Cmd(c, t, "insert into app.cost_centres (owner_id, community_id, name, note, currency) values (app.current_user_id(), @community, @name, @note, @currency) returning id"), b).ExecuteScalarAsync();
            await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "cost-centre.create", id!.ToString());
            return Results.Created($"/api/cost-centres/{id}", new { id });
        }));

        api.MapPut("/cost-centres/{id:guid}", (Guid id, CostCentreBody b, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            if (Wrong(b) is { } wrong) return Results.BadRequest(wrong);
            if (!await CanShareWithAsync(c, t, b.CommunityId)) return Results.StatusCode(StatusCodes.Status403Forbidden);
            if (!await ProjectEndpoints.KnownCurrencyAsync(c, t, b.Currency)) return Results.BadRequest("Select a currency from the list");
            var n = await Values(Cmd(c, t, """
                update app.cost_centres set name = @name, note = @note, currency = @currency, community_id = case when owner_id is null then community_id else @community end where id = @id
                """), b).P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            return n == 0 ? Results.NotFound() : Results.NoContent();
        }));

        api.MapPut("/cost-centres/{id:guid}/archived", (Guid id, ArchivedBody b, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            await Cmd(c, t, "update app.cost_centres set archived = @a where id = @id").P("a", b.Archived, NpgsqlDbType.Boolean).P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync() == 0 ? Results.NotFound() : Results.NoContent()));

        // The payments stay in their accounts.
        api.MapDelete("/cost-centres/{id:guid}", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            if (await Cmd(c, t, "delete from app.cost_centres where id = @id").P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync() == 0) return Results.NotFound();
            await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "cost-centre.delete", id.ToString());
            return Results.NoContent();
        }));

        // One's own payments that count nowhere yet, newest first: what a bank brought in, for example.
        api.MapGet("/cost-centres/{id:guid}/candidates", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, """
                select e.id, e.occurred_on as "occurredOn", e.kind, e.amount_minor as "amountMinor", d.payee_text as contact, k.name as category, a.name as account
                from app.cost_centres s join app.entries e on e.currency = s.currency and e.created_by = app.current_user_id() and (e.kind = 'expense' or e.refund)
                join app.accounts a on a.id = e.account_id left join app.entry_details d on d.entry_id = e.id left join app.categories k on k.id = d.category_id
                where s.id = @id and e.occurred_on > current_date - 400 and not exists (select 1 from app.cost_centre_entries x where x.entry_id = e.id)
                order by e.occurred_on desc, e.created_at desc limit @most
                """).P("id", id, NpgsqlDbType.Uuid).P("most", MostRows, NpgsqlDbType.Integer).RowsAsync())));

        // Several at once, each as a whole. One that counts somewhere already is refused, and then none is saved.
        api.MapPost("/cost-centres/{id:guid}/entries", (Guid id, CostEntriesBody b, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            if (b.EntryIds is not { Length: > 0 and <= MostRows }) return Results.BadRequest("Select at least one payment");
            await Cmd(c, t, "insert into app.cost_centre_entries (entry_id, centre_id) select distinct unnest(@ids), @id")
                .P("ids", b.EntryIds, NpgsqlDbType.Array | NpgsqlDbType.Uuid).P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            return Results.NoContent();
        }));

        api.MapDelete("/cost-centres/{id:guid}/entries/{entry:guid}", (Guid id, Guid entry, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            await Cmd(c, t, "delete from app.cost_centre_entries where centre_id = @id and entry_id = @entry").P("id", id, NpgsqlDbType.Uuid).P("entry", entry, NpgsqlDbType.Uuid).ExecuteNonQueryAsync() == 0 ? Results.NotFound() : Results.NoContent()));

        api.MapGet("/entries/{id:guid}/cost-centres", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, """select centre_id as "centreId", amount_minor as "amountMinor" from app.cost_centre_entries where entry_id = @id order by amount_minor desc, centre_id""").P("id", id, NpgsqlDbType.Uuid).RowsAsync())));

        // All parts at once. The database checks at the end that they aren't more than the payment.
        api.MapPut("/entries/{id:guid}/cost-centres", (Guid id, CostPartsBody b, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            if (Wrong(b.Parts) is { } wrong) return Results.BadRequest(wrong);
            if (await Cmd(c, t, "select 1 from app.entries where id = @id").P("id", id, NpgsqlDbType.Uuid).ExecuteScalarAsync() is null) return Results.NotFound();
            await SetPartsAsync(c, t, id, b.Parts);
            return Results.NoContent();
        }));
    }

    internal static string? Wrong(CostPart[]? parts) =>
        parts is not { Length: <= 20 } || parts.Any(p => p.AmountMinor is <= 0) || parts.DistinctBy(p => p.CentreId).Count() != parts.Length ? "Each cost centre requires one amount greater than zero" : null;

    internal static async Task SetPartsAsync(NpgsqlConnection c, NpgsqlTransaction t, Guid entry, CostPart[] parts)
    {
        await Cmd(c, t, "delete from app.cost_centre_entries where entry_id = @id").P("id", entry, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
        foreach (var p in parts)
            await Cmd(c, t, "insert into app.cost_centre_entries (entry_id, centre_id, amount_minor) values (@id, @centre, @minor)")
                .P("id", entry, NpgsqlDbType.Uuid).P("centre", p.CentreId, NpgsqlDbType.Uuid).P("minor", p.AmountMinor, NpgsqlDbType.Bigint).ExecuteNonQueryAsync();
    }
}
