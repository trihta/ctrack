using System.Security.Claims;
using Ctrack.Core;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Npgsql;
using NpgsqlTypes;
using static Ctrack.Api.Sql;

namespace Ctrack.Api;

public sealed record CategoryBody(string Name, string? Kind, string? Group, long? MonthlyBudgetMinor, string? Color,
    Guid? SharedAccountId, Guid? CommunityId);

/// <summary>Endpoints the web app needs besides the ledger basics: categories, recent entries, cash flow, sign-in options.</summary>
public static class LedgerExtras
{
    private static Task<IResult> Run(HttpContext ctx, Db db, Func<NpgsqlConnection, NpgsqlTransaction, Task<IResult>> work) =>
        Endpoints.Guard(() => db.AsUserAsync<IResult>(ctx.User.UserId(), work));

    public static void MapLedgerExtras(this WebApplication app)
    {
        // Which sign-in buttons the login page shows.
        app.MapGet("/auth/providers", async (IAuthenticationSchemeProvider schemes, IConfiguration config, IHostEnvironment env) =>
        {
            var list = new List<string>();
            foreach (var p in new[] { "google", "entra" })
                if (await schemes.GetSchemeAsync(p) is not null) list.Add(p);
            if (DevSignInEnabled(config, env)) list.Add("dev");
            return Results.Ok(list);
        });

        // Development only: sign in as any email without Google/Entra (local work and end-to-end tests).
        // Requires ASPNETCORE_ENVIRONMENT=Development AND Auth:DevSignIn=true; never on in production.
        app.MapGet("/auth/dev", async (string email, string? returnUrl, HttpContext ctx, NpgsqlDataSource data, IConfiguration config, IHostEnvironment env) =>
        {
            if (!DevSignInEnabled(config, env) || !email.Contains('@')) return Results.NotFound();
            // Development only: the typed email counts as verified, so test users can accept invitations.
            await using var cmd = data.CreateCommand("select app.resolve_user('dev', @e, @e, @n, true)");
            cmd.Parameters.AddWithValue("e", email.Trim().ToLowerInvariant());
            cmd.Parameters.AddWithValue("n", email.Split('@')[0]);
            var uid = (Guid)(await cmd.ExecuteScalarAsync())!;
            var identity = new ClaimsIdentity(
                [new Claim(SignIn.UserIdClaim, uid.ToString()), new Claim("name", email.Split('@')[0]), new Claim("email", email)],
                CookieAuthenticationDefaults.AuthenticationScheme, "name", null);
            await ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
            return Results.Redirect(returnUrl is { Length: > 0 } && returnUrl.StartsWith('/') && !returnUrl.StartsWith("//") && !returnUrl.StartsWith("/\\") ? returnUrl : "/");
        });

        var api = app.MapGroup("/api").RequireAuthorization();

        api.MapGet("/categories", (HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, """
                select id, name, kind, grp as "group", monthly_budget_minor as "monthlyBudgetMinor", color,
                       shared_account_id as "sharedAccountId", community_id as "communityId"
                from app.categories where not archived order by kind, grp, name
                """).RowsAsync())));

        api.MapPost("/categories", (CategoryBody b, HttpContext ctx, Db db) =>
        {
            if (string.IsNullOrWhiteSpace(b.Name)) return Task.FromResult(Results.BadRequest("Name is required"));
            if (b.Kind is not (null or "expense" or "income")) return Task.FromResult(Results.BadRequest("Kind must be expense or income"));
            return Run(ctx, db, async (c, t) =>
            {
                var id = await Cmd(c, t, """
                    insert into app.categories (owner_id, shared_account_id, community_id, name, kind, grp, monthly_budget_minor, color)
                    values (@me, @shared, @community, @name, @kind, @grp, @budget, @color) returning id
                    """)
                    .P("me", ctx.User.UserId(), NpgsqlDbType.Uuid).P("shared", b.SharedAccountId, NpgsqlDbType.Uuid)
                    .P("community", b.CommunityId, NpgsqlDbType.Uuid).P("name", b.Name.Trim(), NpgsqlDbType.Text)
                    .P("kind", b.Kind ?? "expense", NpgsqlDbType.Text).P("grp", b.Group ?? "", NpgsqlDbType.Text)
                    .P("budget", b.MonthlyBudgetMinor, NpgsqlDbType.Bigint).P("color", b.Color, NpgsqlDbType.Text)
                    .ExecuteScalarAsync();
                return Results.Created($"/api/categories/{id}", new { id });
            });
        });

        // Latest entries across every account the user can see (details hidden where they may not see them).
        api.MapGet("/entries/recent", (int? limit, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, """
                select e.id, e.kind, e.occurred_on as "occurredOn", e.amount_minor as "amountMinor", e.currency,
                       e.account_id as "accountId", a.name as "accountName", e.visibility, e.source,
                       e.created_by as "createdBy", u.display_name as "createdByName",
                       (d.entry_id is not null) as "hasDetails", d.payee_text as payee, cat.name as category
                from app.entries e
                join app.accounts a on a.id = e.account_id
                left join app.users u on u.id = e.created_by
                left join app.entry_details d on d.entry_id = e.id
                left join app.categories cat on cat.id = d.category_id
                order by e.occurred_on desc, e.created_at desc
                limit @n
                """).P("n", Math.Clamp(limit ?? 10, 1, 100), NpgsqlDbType.Integer).RowsAsync())));

        // Income and spending per month over the accounts the user can see (transfers excluded).
        api.MapGet("/reports/cashflow", (int? months, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, """
                with m as (
                  select generate_series(date_trunc('month', current_date) - make_interval(months => @n - 1),
                                         date_trunc('month', current_date), interval '1 month')::date as month)
                select to_char(m.month, 'YYYY-MM') as month,
                       coalesce(sum(e.amount_minor) filter (where e.kind = 'income'), 0)::bigint as "incomeMinor",
                       coalesce(sum(e.amount_minor) filter (where e.kind = 'expense'), 0)::bigint as "expenseMinor"
                from m left join app.entries e on date_trunc('month', e.occurred_on) = m.month
                group by m.month order by m.month
                """).P("n", Math.Clamp(months ?? 6, 1, 24), NpgsqlDbType.Integer).RowsAsync())));
    }

    private static bool DevSignInEnabled(IConfiguration config, IHostEnvironment env) =>
        env.IsDevelopment() && config.GetValue<bool>("Auth:DevSignIn");
}
