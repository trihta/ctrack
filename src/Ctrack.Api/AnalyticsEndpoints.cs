using System.Text;
using System.Text.Json;
using Ctrack.Core;
using Npgsql;
using NpgsqlTypes;
using static Ctrack.Api.Sql;

namespace Ctrack.Api;

/// <param name="Field">One of <see cref="AnalyticsEndpoints.Columns"/>, or amount, kind, details, text.</param>
/// <param name="Values">Names; one of them is enough. For text: the words, in any case.</param>
/// <param name="None">Also what has nothing there, such as no category.</param>
/// <param name="Op">For amount: &gt;, &gt;=, &lt;, &lt;= or =.</param>
public sealed record AnalyticsFilter(string Field, string[]? Values = null, bool None = false, bool Not = false, string? Op = null, long? Minor = null);
public sealed record AnalyticsBody(DateOnly From, DateOnly To, string Step = "month", string By = "category", string? Compare = null, AnalyticsFilter[]? Filters = null);
public sealed record AnalyticsViewBody(string? Name, JsonElement Query);

/// <summary>
/// Income and spending by period and by what one asks for. docs/analytics.md. The page sends fields and values, never a text to run: a field is looked up in a
/// fixed list and every value is a parameter. The database's own rules decide which rows there are for this person.
/// </summary>
public static class AnalyticsEndpoints
{
    private const int MostRows = 1000, MostGroups = 200, MostSteps = 400, MostIds = 20_000;

    /// <summary>What one can group and filter by, and the column of "rows" below it stands for. Nothing else reaches the SQL.</summary>
    internal static readonly IReadOnlyDictionary<string, string> Columns = new Dictionary<string, string>
    {
        ["category"] = "category", ["shop"] = "shop", ["account"] = "account", ["person"] = "person", ["centre"] = "centre", ["project"] = "project",
    };
    private static readonly HashSet<string> Steps = ["day", "week", "month", "year"], Ops = [">", ">=", "<", "<=", "="];

    private static Task<IResult> Run(HttpContext ctx, Db db, Func<NpgsqlConnection, NpgsqlTransaction, Task<IResult>> work) =>
        Endpoints.Guard(() => db.AsUserAsync<IResult>(ctx.User.UserId(), work));

    // Income and spending as on the overview: no transfers, a refund lowers the spending, up to today, each entry at the rate of its day.
    private const string Plain = """
        select e.id, e.occurred_on, case when e.refund then 'expense' else e.kind end as kind, case when e.refund then -e.amount_minor else e.amount_minor end as minor, e.currency::text as currency,
               d.payee_text as shop, c.name as category, a.name as account, e.account_id, u.display_name as person, p.name as project, null::text as centre, d.note, d.entry_id is null as hidden, false as part
        from app.entries e
        left join app.accounts a on a.id = e.account_id
        left join app.users u on u.id = e.created_by
        left join app.entry_details d on d.entry_id = e.id
        left join app.categories c on c.id = d.category_id
        left join app.project_entries pe on pe.entry_id = e.id
        left join app.projects p on p.id = pe.project_id
        where e.kind in ('income', 'expense') and e.amount_minor is not null and e.occurred_on between @from and least(@to, current_date)
        """;

    // With cost centres a payment falls into its parts, as on the page of a cost centre: also those of others, paid from accounts one can't see. What is in none stays.
    private const string InParts = $"""
        select s.entry_id as id, s.occurred_on, 'expense' as kind, s.minor, cc.currency::text as currency,
               s.contact as shop, s.category, s.account, e.account_id, s.paid_by as person, p.name as project, cc.name as centre, d.note, s.details_hidden as hidden, s.part is true as part
        from app.cost_centres cc
        cross join lateral app.cost_centre_spending(cc.id, @from, least(@to, current_date)) s
        left join app.entries e on e.id = s.entry_id
        left join app.entry_details d on d.entry_id = s.entry_id
        left join app.project_entries pe on pe.entry_id = s.entry_id
        left join app.projects p on p.id = pe.project_id
        union all
        select w.id, w.occurred_on, w.kind, sign(w.minor)::bigint * (abs(w.minor) - x.minor), w.currency, w.shop, w.category, w.account, w.account_id, w.person, w.project, null, w.note, w.hidden, x.minor > 0
        from ({Plain}) w
        cross join lateral (select coalesce(sum(coalesce(z.amount_minor, abs(w.minor))), 0)::bigint as minor from app.cost_centre_entries z where z.entry_id = w.id) x
        where abs(w.minor) > x.minor
        """;

    /// <summary>Names are the same whether written large or small, Ž and ž included, also where the database's own locale knows only a to z.</summary>
    private static string Lower(string sql) => $"lower({sql} collate \"und-x-icu\")";

    /// <summary>The rows the question is about, as "rows". One conversion per day and currency.</summary>
    private static string Rows(AnalyticsBody b, bool parts)
    {
        var where = new StringBuilder("true");
        for (var i = 0; i < (b.Filters?.Length ?? 0); i++)
        {
            var f = b.Filters![i];
            var fits = f.Field switch
            {
                "amount" => $"abs(r.value) {f.Op} @minor{i}", // Op is one of Ops
                "kind" => $"r.kind = any (@values{i})",
                "details" => $"(case when r.hidden then 'hidden' else 'visible' end) = any (@values{i})",
                "text" => $"not exists (select 1 from unnest(@values{i}) w where strpos({Lower("concat_ws(' ', r.shop, r.note, r.category, r.account)")}, {Lower("w")}) = 0)",
                _ => $"({Lower($"trim(r.{Columns[f.Field]})")} in (select {Lower("trim(v)")} from unnest(@values{i}) v) or (@none{i} and r.{Columns[f.Field]} is null and not r.hidden))",
            };
            where.Append(f.Not ? $" and ({fits}) is not true" : $" and ({fits})");
        }
        return $"""
            with every as materialized ({(parts ? InParts : Plain)}),
            rate as materialized (
              select currency, occurred_on, app.convert(1, currency, @currency, occurred_on) as rate, app.rate_is_old(currency, @currency, occurred_on) as old
              from (select distinct currency, occurred_on from every) x),
            rows as (select * from (select every.*, every.minor * rate.rate as value, rate.old from every join rate using (currency, occurred_on)) r where {where})
            """;
    }

    private static NpgsqlCommand Ask(NpgsqlConnection c, NpgsqlTransaction t, AnalyticsBody b, bool parts, DateOnly from, DateOnly to, string currency, string select)
    {
        var cmd = Cmd(c, t, Rows(b, parts) + select).P("from", from, NpgsqlDbType.Date).P("to", to, NpgsqlDbType.Date).P("currency", currency, NpgsqlDbType.Text);
        for (var i = 0; i < (b.Filters?.Length ?? 0); i++)
        {
            var f = b.Filters![i];
            if (f.Field == "amount") { cmd.P($"minor{i}", f.Minor, NpgsqlDbType.Bigint); continue; }
            cmd.P($"values{i}", f.Values ?? [], NpgsqlDbType.Array | NpgsqlDbType.Text);
            if (Columns.ContainsKey(f.Field)) cmd.P($"none{i}", f.None, NpgsqlDbType.Boolean);
        }
        return cmd;
    }

    internal static string? Wrong(AnalyticsBody b)
    {
        if (b.From.Year < 1970 || b.To.Year > 2200 || b.To < b.From) return "The end date is before the start date";
        if (!Steps.Contains(b.Step) || !Columns.ContainsKey(b.By) || b.Compare is not (null or "previous" or "year")) return "Unknown selection";
        if ((b.To.DayNumber - b.From.DayNumber) / (b.Step switch { "day" => 1, "week" => 7, "month" => 28, _ => 365 }) > MostSteps) return "Select a longer interval for this period";
        if (b.Filters?.Length > 20) return "Too many filters";
        foreach (var f in b.Filters ?? [])
        {
            if (f is null) return "Unknown selection";
            if (f.Field == "amount") { if (f.Op is null || !Ops.Contains(f.Op) || f.Minor is not (>= 0 and <= 100_000_000_000_000)) return "Enter an amount, e.g. 100"; continue; }
            if (!Columns.ContainsKey(f.Field) && f.Field is not ("kind" or "details" or "text")) return "Unknown selection";
            if (f.Values?.Length > 50 || f.Values?.Any(v => v is null || v.Length > 300 || v.Contains('\0')) == true || !(f.Values?.Length > 0 || f.None)) return "Unknown selection";
        }
        return null;
    }

    /// <summary>
    /// The same days a year earlier, or the time right before. Whole months are compared with whole months, and one that is still running with the
    /// same days of the ones before; any other time with as many days.
    /// </summary>
    public static (DateOnly From, DateOnly To) Before(DateOnly from, DateOnly to, string compare, DateOnly today)
    {
        static bool Ends(DateOnly day) => day.AddDays(1).Day == 1;
        DateOnly Back(DateOnly day, int months) => Ends(day) ? day.AddDays(1).AddMonths(-months).AddDays(-1) : day.AddMonths(-months);
        if (compare == "year") return (from.AddYears(-1), Back(to, 12));
        if (from.Day == 1 && (Ends(to) || to == today)) { var months = (to.Year - from.Year) * 12 + to.Month - from.Month + 1; return (from.AddMonths(-months), Back(to, months)); }
        var days = to.DayNumber - from.DayNumber + 1;
        return (from.AddDays(-days), from.AddDays(-1));
    }

    private static bool Parts(AnalyticsBody b) => b.By == "centre" || b.Filters?.Any(f => f.Field == "centre") == true;

    public static void MapAnalyticsEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api/analytics").RequireAuthorization();

        // A POST that changes nothing: names of shops and people don't belong into addresses, which end up in logs.
        api.MapPost("/", (AnalyticsBody b, HttpContext ctx, Db db) => Wrong(b) is { } wrong ? Task.FromResult(Results.BadRequest(wrong)) : Run(ctx, db, async (c, t) =>
        {
            await Cmd(c, t, "set local statement_timeout = '20s'").ExecuteNonQueryAsync();
            var currency = (string)(await Cmd(c, t, "select app.my_currency()").ExecuteScalarAsync())!;
            var today = await TodayAsync(c, t);
            var to = b.To > today ? today : b.To; // so that half a month is compared with half a month
            var parts = Parts(b);
            var by = Columns[b.By];
            // Three sums over the same rows: by period, by group, and all of it with what has no rate.
            Task<List<Dictionary<string, object?>>> SumsAsync(DateOnly from, DateOnly until) => Ask(c, t, b, parts, from, until, currency, $"""

                select grouping(period) = 0 as "byPeriod", grouping(grp) = 0 as "byGroup", period, grp as key, min(name) as name, hid as hidden, kind, round(coalesce(sum(value), 0))::bigint as minor, count(distinct id)::int as count,
                       coalesce(array_agg(distinct currency) filter (where value is null), array[]::text[]) as "leftOut", coalesce(array_agg(distinct currency) filter (where old and value is not null), array[]::text[]) as "oldRates"
                from (select *, date_trunc(@step, occurred_on)::date as period, {Lower($"trim({by})")} as grp, {by} as name, '{by}' in ('category', 'shop') and hidden as hid from rows) x
                group by grouping sets ((period, kind), (grp, hid, kind), (kind))
                """).P("step", b.Step, NpgsqlDbType.Text).RowsAsync();
            var now = await SumsAsync(b.From, to);
            (DateOnly From, DateOnly To)? before = b.Compare is null || to < b.From ? null : Before(b.From, to, b.Compare, today);
            var then = before is { } p ? await SumsAsync(p.From, p.To) : null;

            static bool Is(Dictionary<string, object?> r, string what) => r[what] is true;
            object Totals(List<Dictionary<string, object?>> sums) => new { incomeMinor = Total(sums, "income"), expenseMinor = Total(sums, "expense") };
            static long Total(List<Dictionary<string, object?>> sums, string kind) => sums.Where(r => !Is(r, "byPeriod") && !Is(r, "byGroup") && r["kind"] is string k && k == kind).Sum(r => (long)r["minor"]!);
            object Series(List<Dictionary<string, object?>> sums) => sums.Where(r => Is(r, "byPeriod")).GroupBy(r => (DateOnly)r["period"]!).OrderBy(g => g.Key)
                .Select(g => new { period = g.Key, incomeMinor = g.Where(r => r["kind"] is "income").Sum(r => (long)r["minor"]!), expenseMinor = g.Where(r => r["kind"] is "expense").Sum(r => (long)r["minor"]!) }).ToList();
            static (string?, bool, string) Key(Dictionary<string, object?> r) => (r["key"] as string, Is(r, "hidden"), (string)r["kind"]!);
            var was = (then ?? []).Where(r => Is(r, "byGroup")).ToDictionary(Key, r => (long)r["minor"]!);
            var groups = now.Where(r => Is(r, "byGroup")).ToDictionary(Key, r => (Minor: (long)r["minor"]!, Count: (int)r["count"]!));
            // Written in several ways, a name is one: "Lipa" and "LIPA".
            var names = now.Concat(then ?? []).Where(r => Is(r, "byGroup") && r["key"] is not null).GroupBy(r => (string)r["key"]!).ToDictionary(g => g.Key, g => (string)g.First()["name"]!);
            string[] Named(string what) => [.. now.Concat(then ?? []).SelectMany(r => (string[])r[what]!).Distinct().Order()];

            var entries = await Ask(c, t, b, parts, b.From, to, currency, """

                select id, occurred_on as "occurredOn", kind, minor, currency, round(value)::bigint as "valueMinor", shop, category, account, account_id as "accountId", person, project, centre, hidden, part
                from rows order by occurred_on desc, id, centre nulls last limit @most
                """).P("most", MostRows, NpgsqlDbType.Integer).RowsAsync();
            return Results.Ok(new
            {
                currency, from = b.From, to, totals = Totals(now), series = Series(now),
                before = then is null ? null : new { from = before!.Value.From, to = before.Value.To, totals = Totals(then), series = Series(then) },
                groups = groups.Keys.Union(was.Keys).Select(k => new { name = k.Item1 is null ? null : names[k.Item1], hidden = k.Item2, kind = k.Item3, minor = groups.GetValueOrDefault(k).Minor, count = groups.GetValueOrDefault(k).Count, beforeMinor = then is null ? (long?)null : was.GetValueOrDefault(k) })
                    .OrderByDescending(g => Math.Max(Math.Abs(g.minor), Math.Abs(g.beforeMinor ?? 0))).ThenBy(g => g.name, StringComparer.Ordinal).Take(MostGroups),
                entries, more = entries.Count == MostRows, leftOut = Named("leftOut"), oldRates = Named("oldRates"),
            });
        })).WithMetadata(new BodyLimit(256 << 10));

        // All entries behind the figures, for the export of the ledger.
        api.MapPost("/entries", (AnalyticsBody b, HttpContext ctx, Db db) => Wrong(b) is { } wrong ? Task.FromResult(Results.BadRequest(wrong)) : Run(ctx, db, async (c, t) =>
        {
            await Cmd(c, t, "set local statement_timeout = '20s'").ExecuteNonQueryAsync();
            var currency = (string)(await Cmd(c, t, "select app.my_currency()").ExecuteScalarAsync())!;
            // Only those one can open: a payment of somebody else in a shared cost centre is on an account one doesn't see.
            var rows = await Ask(c, t, b, Parts(b), b.From, b.To, currency, " select id from rows where account_id is not null group by id, occurred_on order by occurred_on desc, id limit @most").P("most", MostIds + 1, NpgsqlDbType.Integer).RowsAsync();
            return rows.Count > MostIds ? Results.BadRequest("A maximum of 20 000 rows can be exported at once. Select a shorter period.") : Results.Ok(rows.Select(r => (Guid)r["id"]!));
        })).WithMetadata(new BodyLimit(256 << 10));

        // What the query line suggests: names this person can see anyway.
        api.MapGet("/names", (HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            async Task<List<string>> NamesAsync(string sql) => [.. (await Cmd(c, t, sql).RowsAsync()).Select(r => (string)r["name"]!)];
            return Results.Ok(new
            {
                category = await NamesAsync("select min(name) as name from app.categories where trim(name) <> '' group by lower(name) order by lower(min(name)) limit 1000"),
                // The ones used most first; there can be thousands.
                shop = await NamesAsync("select min(payee_text) as name from app.entry_details where trim(payee_text) <> '' group by lower(payee_text) order by count(*) desc, lower(min(payee_text)) limit 1000"),
                account = await NamesAsync("select min(name) as name from app.accounts group by lower(name) order by lower(min(name)) limit 1000"),
                person = await NamesAsync("select u.display_name as name from app.users u where trim(u.display_name) <> '' and exists (select 1 from app.entries e where e.created_by = u.id) group by 1 order by 1 limit 200"),
                centre = await NamesAsync("select min(name) as name from app.cost_centres group by lower(name) order by lower(min(name)) limit 1000"),
                project = await NamesAsync("select min(name) as name from app.projects group by lower(name) order by lower(min(name)) limit 1000"),
            });
        }));

        api.MapGet("/views", (HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, "select id, name, query from app.analytics_views order by lower(name), id").RowsAsync())));

        api.MapPost("/views", (AnalyticsViewBody b, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            if (string.IsNullOrWhiteSpace(b.Name) || b.Name.Trim().Length > 100) return Results.BadRequest("Enter a name of up to 100 characters");
            if (b.Query.ValueKind != JsonValueKind.Object || b.Query.GetRawText() is not { Length: <= 15_000 } query || query.Contains("\\u0000")) return Results.BadRequest("Unknown selection");
            if ((long)(await Cmd(c, t, "select count(*) from app.analytics_views").ExecuteScalarAsync())! >= 100) return Results.BadRequest("A maximum of 100 views can be saved");
            // The same name again replaces it.
            var id = await Cmd(c, t, "insert into app.analytics_views (name, query) values (@name, @query) on conflict (owner_id, lower(trim(name))) do update set name = excluded.name, query = excluded.query returning id")
                .P("name", b.Name.Trim(), NpgsqlDbType.Text).P("query", query, NpgsqlDbType.Jsonb).ExecuteScalarAsync();
            return Results.Ok(new { id });
        })).WithMetadata(new BodyLimit(64 << 10));

        api.MapDelete("/views/{id:guid}", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            await Cmd(c, t, "delete from app.analytics_views where id = @id").P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync() == 0 ? Results.NotFound() : Results.NoContent()));
    }
}
