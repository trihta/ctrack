using System.Globalization;
using Ctrack.Core;
using Npgsql;
using NpgsqlTypes;
using static Ctrack.Api.Sql;

namespace Ctrack.Api;

/// <param name="Start">The first month, like 2027-01.</param>
/// <param name="From">What the table starts with: empty, actual (the period before), budgets (the monthly budgets categories used to have) or copy.</param>
/// <param name="CopyOf">The forecast to copy; it also gives the length, the parts and the currency.</param>
public sealed record NewForecastBody(string Name, string? Note, string? Currency, string Start, int Months, int Parts, Guid[]? AccountIds, Guid? CommunityId = null,
    string? From = null, Guid? CopyOf = null);
public sealed record ForecastBody(string Name, string? Note, Guid[]? AccountIds, Guid? CommunityId = null);
/// <summary>One of category, group or account. Kind: income, expense or saving.</summary>
public sealed record ForecastRowBody(string Kind, Guid? CategoryId, string? Group, Guid? AccountId, long[] Amounts);
public sealed record AmountsBody(long[] Amounts);

/// <summary>Forecasts: income, spending and savings planned for a period by category, compared with the ledger.</summary>
public static class ForecastEndpoints
{
    private static Task<IResult> Run(HttpContext ctx, Db db, Func<NpgsqlConnection, NpgsqlTransaction, Task<IResult>> work) =>
        Endpoints.Guard(() => db.AsUserAsync<IResult>(ctx.User.UserId(), work));

    private const string ForecastSql = """
        select f.id, f.name, f.note, f.currency::text as currency, to_char(f.starts_on, 'YYYY-MM') as start, f.months, f.parts,
               f.community_id as "communityId", (f.owner_id is null) as "communityOwned", (f.owner_id = app.current_user_id()) is true as mine,
               app.can_edit_shared(f.owner_id, f.shared_account_id, f.community_id) is true as "canEdit",
               (f.owner_id = app.current_user_id() or (f.owner_id is null and app.community_role(f.community_id) in ('owner', 'admin'))) is true as "canDelete",
               t.income as "incomeMinor", t.expense as "expenseMinor", t.saving as "savingMinor", t.rows
        from app.forecasts f left join lateral (
          select coalesce(sum(s) filter (where kind = 'income'), 0)::bigint as income, coalesce(sum(s) filter (where kind = 'expense'), 0)::bigint as expense,
                 coalesce(sum(s) filter (where kind = 'saving'), 0)::bigint as saving, count(*)::int as rows
          from (select r.kind, (select sum(a) from unnest(r.amounts) a) as s from app.forecast_rows r where r.forecast_id = f.id) x) t on true
        """;

    public static void MapForecastEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api").RequireAuthorization();

        api.MapGet("/forecasts", (HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, ForecastSql + " order by f.starts_on desc, f.created_at desc").RowsAsync())));

        // The table with what really happened beside it, month by month. "other": money in categories without a row; "hidden": entries
        // whose details the caller may not see, as one sum per kind.
        api.MapGet("/forecasts/{id:guid}", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var forecast = await Cmd(c, t, ForecastSql + " where f.id = @id").P("id", id, NpgsqlDbType.Uuid).RowAsync();
            if (forecast is null) return Results.NotFound();
            var (start, months) = (MonthOf((string)forecast["start"]!)!.Value, (int)forecast["months"]!);
            var rows = await Cmd(c, t, """
                select r.id, r.kind, r.category_id as "categoryId", r.grp as "group", r.account_id as "accountId", r.amounts, coalesce(k.name, r.grp, a.name, r.label) as name, (r.label is not null) as "gone", k.grp as "ofGroup"
                from app.forecast_rows r left join app.categories k on k.id = r.category_id left join app.accounts a on a.id = r.account_id
                where r.forecast_id = @id order by r.kind desc, lower(coalesce(k.grp, r.grp, '')), lower(coalesce(k.name, r.grp, a.name, r.label)), r.id
                """).P("id", id, NpgsqlDbType.Uuid).RowsAsync();
            var actuals = await ActualsAsync(c, t, id, start, months);
            var groups = (await Cmd(c, t, "select id, name, grp from app.categories").RowsAsync()).ToDictionary(k => (Guid)k["id"]!, k => (Name: (string)k["name"]!, Group: (string)k["grp"]!));

            // Every sum of the ledger goes to one place: its category's row, else its group's, else "other".
            var byRow = rows.ToDictionary(r => (Guid)r["id"]!, _ => new decimal[months]);
            var other = new Dictionary<(string Kind, Guid? Category), decimal[]>();
            var hidden = new Dictionary<string, decimal[]>();
            foreach (var x in actuals.Where(x => x.Minor is not null))
            {
                decimal[] sums;
                if (x.Hidden) sums = Get(hidden, x.Kind);
                else
                {
                    var row = rows.FirstOrDefault(r => (string)r["kind"]! == x.Kind && x.Category is not null && r["categoryId"] as Guid? == x.Category)
                        ?? rows.FirstOrDefault(r => (string)r["kind"]! == x.Kind && r["group"] is string g && x.Category is { } k && groups.TryGetValue(k, out var of) && of.Group == g);
                    sums = row is not null ? byRow[(Guid)row["id"]!] : Get(other, (x.Kind, x.Category));
                }
                sums[x.Month - 1] += x.Minor!.Value;
            }
            var saving = rows.Where(r => r["kind"] is "saving" && r["accountId"] is not null && r["name"] is not null).ToList();
            Dictionary<Guid, long[]> balances = saving.Count == 0 ? new() : await BalancesAsync(c, t, [.. saving.Select(r => (Guid)r["accountId"]!).Distinct()], start, months);
            foreach (var r in rows) r["actual"] = r["kind"] is "saving" ? null : Exact(byRow[(Guid)r["id"]!]);
            foreach (var r in saving) r["balances"] = balances[(Guid)r["accountId"]!];
            var accounts = await Cmd(c, t, """
                select fa.account_id as id, a.name from app.forecast_accounts fa left join app.accounts a on a.id = fa.account_id where fa.forecast_id = @id order by a.name
                """).P("id", id, NpgsqlDbType.Uuid).RowsAsync();
            return Results.Ok(new
            {
                forecast, rows,
                other = other.Select(o => new { kind = o.Key.Kind, categoryId = o.Key.Category, name = o.Key.Category is { } k && groups.TryGetValue(k, out var of) ? of.Name : null, actual = Exact(o.Value) })
                    .OrderByDescending(o => o.actual.Sum()),
                hidden = hidden.Select(h => new { kind = h.Key, actual = Exact(h.Value) }),
                accounts = accounts.Where(a => a["name"] is not null), hiddenAccounts = accounts.Count(a => a["name"] is null),
                leftOut = actuals.Where(x => x.Minor is null).Select(x => x.Currency).Distinct(),
                oldRates = actuals.Where(x => x.Minor is not null && x.Old).Select(x => x.Currency).Distinct(),
            });

            decimal[] Get<TKey>(Dictionary<TKey, decimal[]> d, TKey key) where TKey : notnull => d.TryGetValue(key, out var v) ? v : d[key] = new decimal[months];
        }));

        api.MapPost("/forecasts", (NewForecastBody b, HttpContext ctx, Db db) =>
        {
            if (Wrong(b.Name, b.Note) is { } wrong) return Task.FromResult(Results.BadRequest(wrong));
            if (MonthOf(b.Start) is not { } start) return Task.FromResult(Results.BadRequest("Select the first month"));
            var from = b.From ?? "empty";
            if (from is not ("empty" or "actual" or "budgets" or "copy") || (from == "copy") != b.CopyOf.HasValue) return Task.FromResult(Results.BadRequest("Select what the forecast starts with"));
            if (from != "copy" && (b.Months is < 1 or > 60 || b.Parts is < 1 or > 60 || b.Months % b.Parts != 0))
                return Task.FromResult(Results.BadRequest("A forecast has 1 to 60 months, and every part one or more whole months"));
            return Run(ctx, db, async (c, t) =>
            {
                var (months, parts, currency) = (b.Months, b.Parts, b.Currency?.Trim().ToUpperInvariant());
                if (b.CopyOf is { } source)
                {
                    if (await Cmd(c, t, "select months, parts, currency::text as currency from app.forecasts where id = @id").P("id", source, NpgsqlDbType.Uuid).RowAsync() is not { } s) return Results.NotFound();
                    (months, parts, currency) = ((int)s["months"]!, (int)s["parts"]!, (string)s["currency"]!);
                }
                if (await Cmd(c, t, "select 1 from app.currencies where code = @code and active").P("code", currency, NpgsqlDbType.Text).ExecuteScalarAsync() is null)
                    return Results.BadRequest("Select a currency from the list");
                var id = (Guid)(await Cmd(c, t, """
                    insert into app.forecasts (owner_id, community_id, name, note, currency, starts_on, months, parts)
                    values (app.current_user_id(), @community, @name, @note, @currency, @start, @months, @parts) returning id
                    """).P("community", b.CommunityId, NpgsqlDbType.Uuid).P("name", b.Name.Trim(), NpgsqlDbType.Text).P("note", Text(b.Note), NpgsqlDbType.Text)
                    .P("currency", currency, NpgsqlDbType.Text).P("start", start, NpgsqlDbType.Date).P("months", months, NpgsqlDbType.Integer).P("parts", parts, NpgsqlDbType.Integer).ExecuteScalarAsync())!;
                // Those budgets never said their currency; they were shown in the default one.
                if (from == "budgets" && currency != (string)(await Cmd(c, t, InventoryEndpoints.DefaultCurrencySql).ExecuteScalarAsync())!)
                    return Results.BadRequest("Monthly budgets are in your default currency. Select that currency or another starting point.");
                await AddAccountsAsync(c, t, id, b.AccountIds ?? []);
                var fill = from switch
                {
                    // Rows about a category or account the caller can't see are left out.
                    "copy" => Cmd(c, t, """
                        insert into app.forecast_rows (forecast_id, kind, category_id, grp, account_id, label, amounts)
                        select @id, r.kind, r.category_id, r.grp, r.account_id, r.label, r.amounts from app.forecast_rows r
                        where r.forecast_id = @source and (r.category_id is null or exists (select 1 from app.categories k where k.id = r.category_id))
                          and (r.account_id is null or exists (select 1 from app.accounts a where a.id = r.account_id))
                        """).P("source", b.CopyOf, NpgsqlDbType.Uuid),
                    "budgets" => Cmd(c, t, """
                        insert into app.forecast_rows (forecast_id, kind, category_id, amounts)
                        select @id, k.kind, k.id, array_fill(k.monthly_budget_minor * @perPart, array[@parts]) from app.categories k where k.monthly_budget_minor > 0 and not k.archived
                        """).P("perPart", months / parts, NpgsqlDbType.Integer).P("parts", parts, NpgsqlDbType.Integer),
                    _ => null,
                };
                if (fill is not null) await fill.P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
                var skipped = from == "actual" ? await FromActualAsync(c, t, id, start, months, parts, b.CommunityId is not null) : null;
                await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "forecast.create", id.ToString());
                return Results.Created($"/api/forecasts/{id}", new { id, skipped });
            });
        });

        api.MapPut("/forecasts/{id:guid}", (Guid id, ForecastBody b, HttpContext ctx, Db db) =>
        {
            if (Wrong(b.Name, b.Note) is { } wrong) return Task.FromResult(Results.BadRequest(wrong));
            return Run(ctx, db, async (c, t) =>
            {
                if (!await CanShareWithAsync(c, t, b.CommunityId)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                var n = await Cmd(c, t, "update app.forecasts set name = @name, note = @note, community_id = case when owner_id is null then community_id else @community end where id = @id")
                    .P("name", b.Name.Trim(), NpgsqlDbType.Text).P("note", Text(b.Note), NpgsqlDbType.Text).P("community", b.CommunityId, NpgsqlDbType.Uuid).P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
                if (n == 0) return Results.NotFound();
                if (b.AccountIds is { } accounts)
                {
                    // Accounts the caller can't see were not in their list, so they stay.
                    await Cmd(c, t, "delete from app.forecast_accounts fa where forecast_id = @id and account_id <> all (@accounts) and exists (select 1 from app.accounts a where a.id = fa.account_id)")
                        .P("id", id, NpgsqlDbType.Uuid).P("accounts", accounts, NpgsqlDbType.Array | NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
                    await AddAccountsAsync(c, t, id, accounts);
                }
                return Results.NoContent();
            });
        });

        api.MapDelete("/forecasts/{id:guid}", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var n = await Cmd(c, t, "delete from app.forecasts where id = @id").P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            if (n > 0) await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "forecast.delete", id.ToString());
            return n == 0 ? Results.NotFound() : Results.NoContent();
        }));

        api.MapPost("/forecasts/{id:guid}/rows", (Guid id, ForecastRowBody b, HttpContext ctx, Db db) =>
        {
            if (Wrong(b.Amounts, b.Kind) is { } wrong) return Task.FromResult(Results.BadRequest(wrong));
            return Run(ctx, db, async (c, t) =>
            {
                if (await Cmd(c, t, "select app.can_view_forecast(@id)").P("id", id, NpgsqlDbType.Uuid).ExecuteScalarAsync() is not true) return Results.NotFound();
                var row = await Cmd(c, t, """
                    insert into app.forecast_rows (forecast_id, kind, category_id, grp, account_id, amounts) values (@id, @kind, @category, @grp, @account, @amounts)
                    on conflict do nothing returning id
                    """).P("id", id, NpgsqlDbType.Uuid).P("kind", b.Kind, NpgsqlDbType.Text).P("category", b.CategoryId, NpgsqlDbType.Uuid).P("grp", Text(b.Group), NpgsqlDbType.Text)
                    .P("account", b.AccountId, NpgsqlDbType.Uuid).P("amounts", b.Amounts, NpgsqlDbType.Array | NpgsqlDbType.Bigint).ExecuteScalarAsync();
                return row is null ? Results.Conflict("The forecast already has a row for this.") : Results.Created($"/api/forecast-rows/{row}", new { id = row });
            });
        });

        api.MapPut("/forecast-rows/{id:guid}", (Guid id, AmountsBody b, HttpContext ctx, Db db) =>
        {
            if (Wrong(b.Amounts, null) is { } wrong) return Task.FromResult(Results.BadRequest(wrong));
            return Run(ctx, db, async (c, t) =>
                await Cmd(c, t, "update app.forecast_rows set amounts = @amounts where id = @id").P("amounts", b.Amounts, NpgsqlDbType.Array | NpgsqlDbType.Bigint)
                    .P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync() == 0 ? Results.NotFound() : Results.NoContent());
        });

        api.MapDelete("/forecast-rows/{id:guid}", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            await Cmd(c, t, "delete from app.forecast_rows where id = @id").P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync() == 0 ? Results.NotFound() : Results.NoContent()));
    }

    private sealed record Actual(string Kind, Guid? Category, bool Hidden, bool Open, int Month, string Currency, bool Old, decimal? Minor);

    private static async Task<List<Actual>> ActualsAsync(NpgsqlConnection c, NpgsqlTransaction t, Guid forecast, DateOnly from, int months) =>
        [.. (await Cmd(c, t, "select r_kind, r_category, r_hidden, r_open, r_month, r_currency, r_old, r_minor from app.forecast_actuals(@id, @from, @months)")
            .P("id", forecast, NpgsqlDbType.Uuid).P("from", from, NpgsqlDbType.Date).P("months", months, NpgsqlDbType.Integer).RowsAsync())
            .Select(r => new Actual((string)r["r_kind"]!, (Guid?)r["r_category"], (bool)r["r_hidden"]!, (bool)r["r_open"]!, (int)r["r_month"]!, (string)r["r_currency"]!, (bool)r["r_old"]!, (decimal?)r["r_minor"]))];

    /// <summary>What a new plan doesn't contain, so that it doesn't look complete when it isn't.</summary>
    private sealed record Skipped(long IncomeMinor, long ExpenseMinor, string[] Currencies);

    /// <summary>
    /// A row per category with what it really was in the same part of the period before; one that isn't over yet has what there is.
    /// Shared: planned amounts are for everybody who sees the forecast, so entries whose details are not for everyone stay out.
    /// </summary>
    private static async Task<Skipped?> FromActualAsync(NpgsqlConnection c, NpgsqlTransaction t, Guid id, DateOnly start, int months, int parts, bool shared)
    {
        var before = await ActualsAsync(c, t, id, start.AddMonths(-months), months);
        var used = new Dictionary<string, decimal> { ["income"] = 0, ["expense"] = 0 };
        foreach (var k in before.Where(x => x is { Hidden: false, Minor: not null, Category: not null } && (x.Open || !shared)).GroupBy(x => (x.Kind, x.Category)))
        {
            var sums = new decimal[parts];
            foreach (var x in k) sums[(x.Month - 1) / (months / parts)] += x.Minor!.Value;
            // More came back than was spent: there is nothing to plan.
            var plan = sums.Select(x => Math.Max(x, 0)).ToArray();
            // Only categories that are still in use, and only for their own kind: income in a spending category that isn't marked as a refund is not a plan.
            var n = await Cmd(c, t, """
                insert into app.forecast_rows (forecast_id, kind, category_id, amounts)
                select @id, k.kind, k.id, @amounts from app.categories k where k.id = @category and k.kind = @kind and not k.archived
                """).P("id", id, NpgsqlDbType.Uuid).P("amounts", Rounded(plan), NpgsqlDbType.Array | NpgsqlDbType.Bigint).P("category", k.Key.Category, NpgsqlDbType.Uuid)
                .P("kind", k.Key.Kind, NpgsqlDbType.Text).ExecuteNonQueryAsync();
            if (n > 0) used[k.Key.Kind] += sums.Sum();
        }
        long Rest(string kind) => Rounded([before.Where(x => x.Kind == kind).Sum(x => x.Minor ?? 0) - used[kind]])[0];
        var skipped = new Skipped(Rest("income"), Rest("expense"), [.. before.Where(x => x.Minor is null).Select(x => x.Currency).Distinct()]);
        return skipped is { IncomeMinor: 0, ExpenseMinor: 0, Currencies.Length: 0 } ? null : skipped;
    }

    /// <summary>
    /// Each account's balance before the period and after each of its months that has begun; the running month's is today's. What app.balance_before
    /// says for every one of these days, but with every entry read once.
    /// </summary>
    private static async Task<Dictionary<Guid, long[]>> BalancesAsync(NpgsqlConnection c, NpgsqlTransaction t, Guid[] accounts, DateOnly start, int months) =>
        (await Cmd(c, t, """
            with cuts as materialized (
              select m, least((@start::date + make_interval(months => m))::date, current_date + 1) as day
              from generate_series(0, @months) m where m = 0 or @start::date + make_interval(months => m - 1) <= current_date),
            days as (
              select id, occurred_on, sum(minor) as minor from (
                select e.account_id as id, e.occurred_on, case e.kind when 'income' then e.amount_minor else -e.amount_minor end as minor from app.entries e where e.account_id = any (@accounts)
                union all
                select e.to_account_id, e.occurred_on, coalesce(e.to_amount_minor, e.amount_minor) from app.entries e where e.to_account_id = any (@accounts)) x
              group by 1, 2),
            -- An entry counts from the first of these days that is after it.
            steps as (select id, (select count(*) from cuts where cuts.day <= days.occurred_on) as m, sum(minor) as minor from days group by 1, 2)
            select id, array_agg(minor order by m) as balances from (
              select a.id, k.m, (a.opening_minor + coalesce(sum(s.minor) over (partition by a.id order by k.m), 0))::bigint as minor
              from app.accounts a cross join cuts k left join steps s on s.id = a.id and s.m = k.m where a.id = any (@accounts)) y
            group by id
            """).P("accounts", accounts, NpgsqlDbType.Array | NpgsqlDbType.Uuid).P("start", start, NpgsqlDbType.Date).P("months", months, NpgsqlDbType.Integer).RowsAsync())
        .ToDictionary(r => (Guid)r["id"]!, r => (long[])r["balances"]!);

    private static async Task AddAccountsAsync(NpgsqlConnection c, NpgsqlTransaction t, Guid id, Guid[] accounts)
    {
        foreach (var a in accounts.Distinct())
            await Cmd(c, t, "insert into app.forecast_accounts (forecast_id, account_id) values (@id, @account) on conflict do nothing")
                .P("id", id, NpgsqlDbType.Uuid).P("account", a, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
    }

    /// <summary>Converted amounts with their fractions of a cent: the page adds them up and rounds once. The division takes off zeros at the end.</summary>
    private static decimal[] Exact(decimal[] sums) => [.. sums.Select(x => Math.Round(x, 6) / 1.0000000000000000000000000000m)];

    private static long[] Rounded(decimal[] sums) => [.. sums.Select(x => (long)Math.Round(x, MidpointRounding.AwayFromZero))];

    private static DateOnly? MonthOf(string? month) =>
        DateOnly.TryParseExact(month + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && d.Year is >= 1970 and <= 2200 ? d : null;

    private static string? Text(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static string? Wrong(string? name, string? note) =>
        string.IsNullOrWhiteSpace(name) || name.Trim().Length > 100 ? "Enter a name of up to 100 characters" : note?.Trim().Length > 2000 ? "The note is too long" : null;

    private static string? Wrong(long[]? amounts, string? kind) =>
        kind is not (null or "income" or "expense" or "saving") ? "Unknown kind of row"
        : amounts is not { Length: > 0 and <= 60 } ? "Enter one amount for every part"
        : amounts.Any(a => Math.Abs(a) > 100_000_000_000_000) ? "The amount is too large"
        : kind is "income" or "expense" && amounts.Any(a => a < 0) ? "The amount cannot be negative" : null;
}
