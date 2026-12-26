using Ctrack.Core;
using Npgsql;
using NpgsqlTypes;
using static Ctrack.Api.Sql;

namespace Ctrack.Api;

/// <param name="Status">planning, active or done (read-only until it is opened again).</param>
public sealed record ProjectBody(string Name, string? Note, string? Currency, long? BudgetMinor, decimal? ReservePercent, DateOnly? StartsOn, DateOnly? EndsOn,
    string? Status, Guid? CommunityId = null);
public sealed record SectionBody(string Name);
/// <param name="State">idea, decided or bought.</param>
/// <param name="Currency">Of the price. Null: the project's for a new one; for one that is there already, its own stays. A page from before 0049 that is still open doesn't send it.</param>
public sealed record ProjectLineBody(Guid SectionId, string Text, decimal? Qty, string? Unit, long? UnitPriceMinor, string? Contact, string? Link, string? Note, string? State, string? Currency = null);
public sealed record OfferBody(string Name, long UnitPriceMinor, string? Link, string? Note, string? Currency = null);
/// <summary>A purchase for a project: a new entry (with account, amount and day) or one that is in the ledger already (only its id).</summary>
/// <param name="EntryId">For a new entry chosen by the caller, so that sending it twice saves it once.</param>
/// <param name="LineId">What was bought; null: spending that belongs to no line.</param>
/// <param name="Bought">The line is bought with it.</param>
public sealed record ProjectPurchaseBody(Guid EntryId, Guid? LineId, bool Bought, Guid? AccountId = null, long? AmountMinor = null, DateOnly? PaidOn = null, string? Payee = null, string? Visibility = null);
public sealed record PlanLineBody(DateOnly DueOn, long AmountMinor, Guid? AccountId);
public sealed record BuyLineBody(Guid? ListId);
public sealed record EntryProjectBody(Guid? ProjectId, Guid? LineId);
public sealed record OrderBody(Guid[] Ids);
public sealed record StateBody(string? State);

/// <summary>Projects: estimating what something bigger will cost, in sections, with offers to choose from.</summary>
public static class ProjectEndpoints
{
    private static Task<IResult> Run(HttpContext ctx, Db db, Func<NpgsqlConnection, NpgsqlTransaction, Task<IResult>> work) =>
        Endpoints.Guard(() => db.AsUserAsync<IResult>(ctx.User.UserId(), work));

    private const string ProjectSql = """
        select p.id, p.name, p.note, p.currency::text as currency, p.budget_minor as "budgetMinor", p.reserve_percent as "reservePercent",
               p.starts_on as "startsOn", p.ends_on as "endsOn", p.status,
               p.community_id as "communityId", (p.owner_id is null) as "communityOwned", (p.owner_id = app.current_user_id()) is true as mine,
               app.can_edit_shared(p.owner_id, p.shared_account_id, p.community_id) is true as "canEdit",
               (p.owner_id = app.current_user_id() or (p.owner_id is null and app.community_role(p.community_id) in ('owner', 'admin'))) is true as "canDelete",
               t.chosen_minor as "chosenMinor", t.low_minor as "lowMinor", t.high_minor as "highMinor", t.decided_minor as "decidedMinor", t.bought_minor as "boughtMinor",
               t.with_reserve_minor as "withReserveMinor", t.committed_minor as "committedMinor", t.spent_minor as "spentMinor", t.ahead_minor as "aheadMinor", t.forecast_minor as "forecastMinor", t.lines, t.unpriced, t.unrated
        from app.projects p join app.project_figures t on t.project_id = p.id
        """;

    public static void MapProjectEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api").RequireAuthorization();

        api.MapGet("/projects", (HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, ProjectSql + " order by (p.status = 'done'), p.ends_on nulls last, p.created_at desc").RowsAsync())));

        api.MapGet("/projects/{id:guid}", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var project = await Cmd(c, t, ProjectSql + " where p.id = @id").P("id", id, NpgsqlDbType.Uuid).RowAsync();
            if (project is null) return Results.NotFound();
            var sections = await Cmd(c, t, "select id, name from app.project_sections where project_id = @id order by position").P("id", id, NpgsqlDbType.Uuid).RowsAsync();
            var lines = await Cmd(c, t, """
                select l.id, l.section_id as "sectionId", l.text, l.qty, l.unit, l.unit_price_minor as "unitPriceMinor", coalesce(l.currency, p.currency)::text as currency, t.no_rate as "noRate", l.contact, l.link, l.note, l.state,
                       t.chosen_minor as "totalMinor", t.low_minor as "lowMinor", t.high_minor as "highMinor", t.spent_minor as "spentMinor", t.ahead_minor as "aheadMinor", t.unrated,
                       coalesce((select json_agg(json_build_object('id', r.id, 'nextDue', r.next_due, 'minor', r.expected_minor) order by r.next_due)
                                 from app.recurring_costs r where r.project_line_id = l.id and r.active), '[]') as planned,
                       coalesce((select json_agg(json_build_object('list', coalesce(sl.name, 'General'), 'done', s.done_at is not null) order by s.created_at)
                                 from app.shopping_items s left join app.shopping_lists sl on sl.id = s.list_id where s.project_line_id = l.id), '[]') as "toBuy",
                       coalesce((select json_agg(json_build_object('id', o.id, 'name', o.name, 'unitPriceMinor', o.unit_price_minor, 'currency', coalesce(o.currency, p.currency),
                                   'inProjectMinor', app.convert(o.unit_price_minor, coalesce(o.currency, p.currency)::text, p.currency::text, current_date), 'link', o.link, 'note', o.note, 'chosen', o.chosen) order by o.position)
                                 from app.project_offers o where o.line_id = l.id), '[]') as offers
                from app.project_lines l join app.projects p on p.id = l.project_id join app.project_line_figures t on t.id = l.id where l.project_id = @id order by l.position
                """).P("id", id, NpgsqlDbType.Uuid).RowsAsync();
            var spending = await Cmd(c, t, """
                select entry_id as "entryId", line_id as "lineId", occurred_on as "occurredOn", minor, recorded_by as "recordedBy", mine, contact, category, account, details_hidden as "detailsHidden",
                       original_minor as "originalMinor", currency
                from app.project_payments(@id) order by occurred_on desc, entry_id
                """).P("id", id, NpgsqlDbType.Uuid).RowsAsync();
            // The list that was used last for this project: the next line goes there without asking.
            var lastList = await Cmd(c, t, """
                select s.list_id as id, coalesce(sl.name, 'General') as name
                from app.shopping_items s join app.project_lines l on l.id = s.project_line_id left join app.shopping_lists sl on sl.id = s.list_id
                where l.project_id = @id and (s.list_id is null or app.can_edit_shared(sl.owner_id, sl.shared_account_id, sl.community_id)) order by s.created_at desc, s.id limit 1
                """).P("id", id, NpgsqlDbType.Uuid).RowAsync();
            return Results.Ok(new { project, sections, lines, spending, lastList });
        }));

        api.MapPost("/projects", (ProjectBody b, HttpContext ctx, Db db) =>
        {
            if (Wrong(b) is { } wrong) return Task.FromResult(Results.BadRequest(wrong));
            return Run(ctx, db, async (c, t) =>
            {
                if (!await KnownCurrencyAsync(c, t, b.Currency)) return Results.BadRequest("Select a currency from the list");
                var id = await Values(Cmd(c, t, """
                    insert into app.projects (owner_id, community_id, name, note, currency, budget_minor, reserve_percent, starts_on, ends_on, status)
                    values (app.current_user_id(), @community, @name, @note, @currency, @budget, @reserve, @starts, @ends, @status) returning id
                    """), b).ExecuteScalarAsync();
                // Something to add the first line to.
                await Cmd(c, t, "insert into app.project_sections (project_id, name) values (@id, 'General')").P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
                await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "project.create", id!.ToString());
                return Results.Created($"/api/projects/{id}", new { id });
            });
        });

        api.MapPut("/projects/{id:guid}", (Guid id, ProjectBody b, HttpContext ctx, Db db) =>
        {
            if (Wrong(b) is { } wrong) return Task.FromResult(Results.BadRequest(wrong));
            return Run(ctx, db, async (c, t) =>
            {
                if (!await CanShareWithAsync(c, t, b.CommunityId)) return Results.StatusCode(StatusCodes.Status403Forbidden);
                if (!await KnownCurrencyAsync(c, t, b.Currency)) return Results.BadRequest("Select a currency from the list");
                var n = await Values(Cmd(c, t, """
                    update app.projects set name = @name, note = @note, currency = @currency, budget_minor = @budget, reserve_percent = @reserve,
                      starts_on = @starts, ends_on = @ends, status = @status, community_id = case when owner_id is null then community_id else @community end
                    where id = @id
                    """), b).P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
                return n == 0 ? Results.NotFound() : Results.NoContent();
            });
        });

        // One value alone: what someone else changed meanwhile stays.
        api.MapPut("/projects/{id:guid}/status", (Guid id, StateBody b, HttpContext ctx, Db db) =>
            b.State is not ("planning" or "active" or "done") ? Task.FromResult(Results.BadRequest("Unknown status")) : Run(ctx, db, async (c, t) =>
                Changed(await Cmd(c, t, "update app.projects set status = @state where id = @id").P("state", b.State, NpgsqlDbType.Text).P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync())));
        api.MapPut("/project-lines/{id:guid}/state", (Guid id, StateBody b, HttpContext ctx, Db db) =>
            b.State is not ("idea" or "decided" or "bought") ? Task.FromResult(Results.BadRequest("Unknown state")) : Run(ctx, db, async (c, t) =>
            {
                var n = await Cmd(c, t, "update app.project_lines set state = @state where id = @id").P("state", b.State, NpgsqlDbType.Text).P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
                // Also ticked on the purchase lists, or somebody buys it again.
                if (n > 0 && b.State == "bought") await Cmd(c, t, "select app.project_line_bought(@id)").P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
                return Changed(n);
            }));

        api.MapDelete("/projects/{id:guid}", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var n = await Cmd(c, t, "delete from app.projects where id = @id").P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            if (n > 0) await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "project.delete", id.ToString());
            return n == 0 ? Results.NotFound() : Results.NoContent();
        }));

        // ---------- sections ----------
        api.MapPost("/projects/{id:guid}/sections", (Guid id, SectionBody b, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var section = await Cmd(c, t, "insert into app.project_sections (project_id, name) values (@id, @name) returning id")
                .P("id", id, NpgsqlDbType.Uuid).P("name", b.Name?.Trim(), NpgsqlDbType.Text).ExecuteScalarAsync();
            return Results.Created($"/api/project-sections/{section}", new { id = section });
        }));

        api.MapPut("/project-sections/{id:guid}", (Guid id, SectionBody b, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Changed(await Cmd(c, t, "update app.project_sections set name = @name where id = @id")
                .P("name", b.Name?.Trim(), NpgsqlDbType.Text).P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync())));

        api.MapDelete("/project-sections/{id:guid}", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Changed(await Cmd(c, t, "delete from app.project_sections where id = @id").P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync())));

        api.MapPut("/projects/{id:guid}/sections/order", (Guid id, OrderBody b, HttpContext ctx, Db db) => OrderAsync(ctx, db, "project_sections", id, b));
        api.MapPut("/projects/{id:guid}/lines/order", (Guid id, OrderBody b, HttpContext ctx, Db db) => OrderAsync(ctx, db, "project_lines", id, b));

        // ---------- lines ----------
        api.MapPost("/projects/{id:guid}/lines", (Guid id, ProjectLineBody b, HttpContext ctx, Db db) =>
        {
            if (Wrong(b) is { } wrong) return Task.FromResult(Results.BadRequest(wrong));
            return Run(ctx, db, async (c, t) =>
            {
                if (b.Currency is not null && !await KnownCurrencyAsync(c, t, b.Currency)) return Results.BadRequest("Select a currency from the list");
                var line = await Values(Cmd(c, t, """
                    insert into app.project_lines (project_id, section_id, text, qty, unit, unit_price_minor, currency, contact, link, note, state)
                    values (@id, @section, @text, @qty, @unit, @price, (select nullif(@currency, p.currency::text) from app.projects p where p.id = @id), @contact, @link, @note, @state) returning id
                    """), b).P("id", id, NpgsqlDbType.Uuid).ExecuteScalarAsync();
                return Results.Created($"/api/project-lines/{line}", new { id = line });
            });
        });

        api.MapPut("/project-lines/{id:guid}", (Guid id, ProjectLineBody b, HttpContext ctx, Db db) =>
        {
            if (Wrong(b) is { } wrong) return Task.FromResult(Results.BadRequest(wrong));
            return Run(ctx, db, async (c, t) => b.Currency is not null && !await KnownCurrencyAsync(c, t, b.Currency) ? Results.BadRequest("Select a currency from the list") :
                Changed(await Values(Cmd(c, t, """
                    update app.project_lines set text = @text, qty = @qty, unit = @unit, unit_price_minor = @price,
                      currency = case when @currency is null then currency else (select nullif(@currency, p.currency::text) from app.projects p where p.id = project_id) end, contact = @contact, link = @link, note = @note, state = @state,
                      position = case when section_id = @section then position else extract(epoch from clock_timestamp()) end, section_id = @section
                    where id = @id
                    """), b).P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync()));
        });

        api.MapDelete("/project-lines/{id:guid}", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Changed(await Cmd(c, t, "delete from app.project_lines where id = @id").P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync())));

        // ---------- from the estimate to real life ----------
        // A payment for a line, among the planned costs, with the project's currency and home. A line can have several (a deposit, the rest).
        api.MapPost("/project-lines/{id:guid}/plan", (Guid id, PlanLineBody b, HttpContext ctx, Db db) =>
        {
            if (b.AmountMinor <= 0) return Task.FromResult(Results.BadRequest("Amount must be greater than zero"));
            if (b.DueOn.Year < 1970) return Task.FromResult(Results.BadRequest("Due date is required"));
            return Run(ctx, db, async (c, t) =>
            {
                var plan = await Cmd(c, t, """
                    insert into app.recurring_costs (owner_id, community_id, name, kind, interval_count, next_due, expected_minor, currency, account_id, payee_text, project_line_id)
                    select case when p.owner_id is null then null else app.current_user_id() end, p.community_id, left(l.text || ' (' || p.name || ')', 300), 'cost', 1, @due, @amount, p.currency, @account, l.contact, l.id
                    from app.project_lines l join app.projects p on p.id = l.project_id where l.id = @id
                    returning id
                    """).P("due", b.DueOn, NpgsqlDbType.Date).P("amount", b.AmountMinor, NpgsqlDbType.Bigint).P("account", b.AccountId, NpgsqlDbType.Uuid)
                    .P("id", id, NpgsqlDbType.Uuid).ExecuteScalarAsync();
                if (plan is null) return Results.NotFound();
                await DecidedAsync(c, t, id);
                return Results.Created($"/api/planned/{plan}", new { id = plan });
            });
        });

        // Puts a line on a purchase list; ticking it there marks it as bought here.
        api.MapPost("/project-lines/{id:guid}/purchase", (Guid id, BuyLineBody b, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            if (await Cmd(c, t, "select 1 from app.shopping_items where project_line_id = @id and done_at is null").P("id", id, NpgsqlDbType.Uuid).ExecuteScalarAsync() is not null)
                return Results.Conflict("This item is already on a purchase list.");
            var item = await Cmd(c, t, """
                insert into app.shopping_items (owner_id, community_id, text, qty, list_id, project_line_id)
                select case when p.owner_id is null then null else app.current_user_id() end, p.community_id,
                       l.text || case when l.unit is null then '' else ' (' || l.unit || ')' end, l.qty, @list, l.id
                from app.project_lines l join app.projects p on p.id = l.project_id where l.id = @id
                returning id
                """).P("list", b.ListId, NpgsqlDbType.Uuid).P("id", id, NpgsqlDbType.Uuid).ExecuteScalarAsync();
            if (item is null) return Results.NotFound();
            await DecidedAsync(c, t, id);
            return Results.Created($"/api/shopping/{item}", new { id = item });
        }));

        // One step: the entry, its place in the project and the line's state, all or nothing.
        api.MapPost("/projects/{id:guid}/purchases", (Guid id, ProjectPurchaseBody b, HttpContext ctx, Db db) =>
        {
            if (b.EntryId == Guid.Empty) return Task.FromResult(Results.BadRequest("The entry has no id"));
            if (b.Bought && b.LineId is null) return Task.FromResult(Results.BadRequest("Enter what was purchased"));
            if (b.AccountId is not null && b.AmountMinor is not > 0) return Task.FromResult(Results.BadRequest("Amount must be greater than zero"));
            if (b.AccountId is not null && b.PaidOn is not { Year: >= 1970 }) return Task.FromResult(Results.BadRequest("Date is required"));
            if (b.Visibility is not null && !Visibility.All.Contains(b.Visibility)) return Task.FromResult(Results.BadRequest("Unknown visibility"));
            return Run(ctx, db, async (c, t) =>
            {
                var done = (string?)await Cmd(c, t, "select app.project_buy(@id, @line, @entry, @account, @amount, @on, @payee, @vis, @bought)")
                    .P("id", id, NpgsqlDbType.Uuid).P("line", b.LineId, NpgsqlDbType.Uuid).P("entry", b.EntryId, NpgsqlDbType.Uuid).P("account", b.AccountId, NpgsqlDbType.Uuid)
                    .P("amount", b.AmountMinor, NpgsqlDbType.Bigint).P("on", b.PaidOn, NpgsqlDbType.Date).P("payee", b.Payee, NpgsqlDbType.Text).P("vis", b.Visibility, NpgsqlDbType.Text).P("bought", b.Bought, NpgsqlDbType.Boolean).ExecuteScalarAsync();
                if (done == "saved" && b.AccountId is not null) await Audit.WriteAsync(c, t, "user", ctx.User.UserId().ToString(), "entry.create", b.EntryId.ToString());
                return done switch
                {
                    "saved" or "again" => Results.Ok(new { id = b.EntryId }),
                    "bought" => Results.Conflict("This purchase has already been recorded by another person. Reload the page to view it."),
                    "taken" => Results.Conflict("This entry is already assigned to a project."),
                    _ => Results.Conflict("This purchase has already been saved with different values. Reload the page and edit the saved purchase."),
                };
            });
        });

        // The caller's own entries that could belong to this project: not yet in one, newest first, with what they would count there.
        api.MapGet("/projects/{id:guid}/candidates", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, """
                select e.id, e.occurred_on as "occurredOn", e.kind, e.amount_minor as "amountMinor", e.currency::text as currency,
                       round(app.convert(e.amount_minor, e.currency::text, p.currency::text, e.occurred_on))::bigint as "inProjectMinor", d.payee_text as contact, a.name as account
                from app.projects p join app.entries e on e.created_by = app.current_user_id() and e.kind in ('expense', 'income')
                join app.accounts a on a.id = e.account_id left join app.entry_details d on d.entry_id = e.id
                where p.id = @id and e.occurred_on > current_date - 400 and not exists (select 1 from app.project_entries x where x.entry_id = e.id)
                order by e.occurred_on desc, e.created_at desc limit 1000
                """).P("id", id, NpgsqlDbType.Uuid).RowsAsync())));

        api.MapGet("/entries/{id:guid}/project", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
            Results.Ok(await Cmd(c, t, """select project_id as "projectId", line_id as "lineId" from app.project_entries where entry_id = @id""").P("id", id, NpgsqlDbType.Uuid).RowAsync()
                       ?? new Dictionary<string, object?> { ["projectId"] = null, ["lineId"] = null })));

        // Assigns an entry to a project, moves it to another, or takes it out (no project).
        api.MapPut("/entries/{id:guid}/project", (Guid id, EntryProjectBody b, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            var removed = await AssignAsync(c, t, id, b);
            return b.ProjectId is null && removed == 0 ? Results.NotFound() : Results.NoContent();
        }));

        // ---------- offers ----------
        // One at a time and each with its own id, because notes and files belong to it. One of a line's offers is always the chosen one.
        api.MapPost("/project-lines/{id:guid}/offers", (Guid id, OfferBody b, HttpContext ctx, Db db) =>
        {
            if (Wrong(b) is { } wrong) return Task.FromResult(Results.BadRequest(wrong));
            return Run(ctx, db, async (c, t) =>
            {
                // Takes the line, so that two first offers at once don't both become the chosen one.
                if (await Cmd(c, t, "select 1 from app.project_lines where id = @id and app.can_edit_project(project_id) for update").P("id", id, NpgsqlDbType.Uuid).ExecuteScalarAsync() is null)
                    return Results.NotFound();
                if (b.Currency is not null && !await KnownCurrencyAsync(c, t, b.Currency)) return Results.BadRequest("Select a currency from the list");
                var offer = await Values(Cmd(c, t, """
                    insert into app.project_offers (line_id, name, unit_price_minor, currency, link, note, chosen, position)
                    select @id, @name, @price, (select nullif(@currency, p.currency::text) from app.projects p join app.project_lines l on l.project_id = p.id where l.id = @id), @link, @note, count(*) = 0, coalesce(max(position) + 1, 0) from app.project_offers where line_id = @id having count(*) < 20
                    returning id
                    """), b).P("id", id, NpgsqlDbType.Uuid).ExecuteScalarAsync();
                return offer is null ? Results.BadRequest("A line has up to 20 offers") : Results.Created($"/api/project-offers/{offer}", new { id = offer });
            });
        });

        api.MapPut("/project-offers/{id:guid}", (Guid id, OfferBody b, HttpContext ctx, Db db) =>
            Wrong(b) is { } wrong ? Task.FromResult(Results.BadRequest(wrong)) : Run(ctx, db, async (c, t) =>
                b.Currency is not null && !await KnownCurrencyAsync(c, t, b.Currency) ? Results.BadRequest("Select a currency from the list") :
                Changed(await Values(Cmd(c, t, """
                    update app.project_offers set name = @name, unit_price_minor = @price, link = @link, note = @note,
                      currency = case when @currency is null then currency
                        else (select nullif(@currency, p.currency::text) from app.projects p join app.project_lines l on l.project_id = p.id where l.id = line_id) end
                    where id = @id
                    """), b)
                    .P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync())));

        api.MapPut("/project-offers/{id:guid}/chosen", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            if (await LineOfAsync(c, t, id) is not { } line) return Results.NotFound();
            await Cmd(c, t, "update app.project_offers set chosen = false where line_id = @line and chosen and id <> @id").P("line", line, NpgsqlDbType.Uuid).P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            return Changed(await Cmd(c, t, "update app.project_offers set chosen = true where id = @id").P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync());
        }));

        // Its documents stay. When it was the chosen one, the cheapest of the others is.
        api.MapDelete("/project-offers/{id:guid}", (Guid id, HttpContext ctx, Db db) => Run(ctx, db, async (c, t) =>
        {
            if (await LineOfAsync(c, t, id) is not { } line) return Results.NotFound();
            var n = await Cmd(c, t, "delete from app.project_offers where id = @id").P("id", id, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            await Cmd(c, t, """
                update app.project_offers set chosen = true
                where id = (select o.id from app.project_offers o join app.project_lines l on l.id = o.line_id join app.projects p on p.id = l.project_id where o.line_id = @line
                            order by app.convert(o.unit_price_minor, coalesce(o.currency, p.currency)::text, p.currency::text, current_date) nulls last, o.position, o.id limit 1)
                  and not exists (select 1 from app.project_offers where line_id = @line and chosen)
                """).P("line", line, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
            return Changed(n);
        }));
    }

    /// <summary>Takes an entry out of the project it is in, and puts it into this one, if there is one. Returns how many it was taken out of.</summary>
    internal static async Task<int> AssignAsync(NpgsqlConnection c, NpgsqlTransaction t, Guid entry, EntryProjectBody b)
    {
        var removed = await Cmd(c, t, "delete from app.project_entries where entry_id = @id").P("id", entry, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
        if (b.ProjectId is not null)
            await Cmd(c, t, "insert into app.project_entries (entry_id, project_id, line_id) values (@id, @project, @line)")
                .P("id", entry, NpgsqlDbType.Uuid).P("project", b.ProjectId, NpgsqlDbType.Uuid).P("line", b.LineId, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();
        return removed;
    }

    /// <summary>The line of an offer, held until the end, so that two people choosing or deleting at once take turns. Null: not there, or not theirs to change.</summary>
    private static async Task<Guid?> LineOfAsync(NpgsqlConnection c, NpgsqlTransaction t, Guid offer) =>
        await Cmd(c, t, "select l.id from app.project_lines l where l.id = (select line_id from app.project_offers where id = @id) and app.can_edit_project(l.project_id) for update")
            .P("id", offer, NpgsqlDbType.Uuid).ExecuteScalarAsync() as Guid?;

    /// <summary>Whoever plans or buys something has decided on it.</summary>
    private static Task DecidedAsync(NpgsqlConnection c, NpgsqlTransaction t, Guid line) =>
        Cmd(c, t, "update app.project_lines set state = 'decided' where id = @id and state = 'idea'").P("id", line, NpgsqlDbType.Uuid).ExecuteNonQueryAsync();

    private static IResult Changed(int rows) => rows == 0 ? Results.NotFound() : Results.NoContent();

    private static Task<IResult> OrderAsync(HttpContext ctx, Db db, string table, Guid project, OrderBody b)
    {
        if (b.Ids is not { Length: > 0 and <= 1000 }) return Task.FromResult(Results.BadRequest("Send between 1 and 1000 ids"));
        return Run(ctx, db, async (c, t) =>
            Changed(await Cmd(c, t, $"update app.{table} x set position = o.n from unnest(@ids) with ordinality o(id, n) where x.id = o.id and x.project_id = @project")
                .P("ids", b.Ids, NpgsqlDbType.Array | NpgsqlDbType.Uuid).P("project", project, NpgsqlDbType.Uuid).ExecuteNonQueryAsync()));
    }

    private static string? Text(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    private static bool LinkOk(string? link) => Text(link) is not { } l || (Uri.TryCreate(l, UriKind.Absolute, out var u) && u.Scheme is "https" or "http" && l.StartsWith("http", StringComparison.Ordinal));

    internal static async Task<bool> KnownCurrencyAsync(NpgsqlConnection c, NpgsqlTransaction t, string? code) =>
        await Cmd(c, t, "select 1 from app.currencies where code = @code and active").P("code", code?.Trim().ToUpperInvariant(), NpgsqlDbType.Text).ExecuteScalarAsync() is not null;

    private static string? Wrong(ProjectBody b) =>
        string.IsNullOrWhiteSpace(b.Name) || b.Name.Trim().Length > 100 ? "Enter a name of up to 100 characters"
        : b.BudgetMinor is < 0 ? "The budget cannot be negative"
        : b.ReservePercent is < 0 or > 100 ? "The reserve must be between 0 and 100 %"
        : b.StartsOn > b.EndsOn ? "The end date is before the start date"
        : b.Status is not (null or "planning" or "active" or "done") ? "Unknown status" : null;

    private static string? Wrong(ProjectLineBody b) =>
        string.IsNullOrWhiteSpace(b.Text) || b.Text.Trim().Length > 300 ? "Enter a description of up to 300 characters"
        : b.Qty is <= 0 ? "Quantity must be greater than zero"
        : b.Qty is > 1_000_000_000 ? "The quantity is too large"
        : b.Unit?.Trim().Length > 20 ? "The unit is too long"
        : b.UnitPriceMinor is < 0 ? "The price cannot be negative"
        : !LinkOk(b.Link) ? "A link starts with https://"
        : b.State is not (null or "idea" or "decided" or "bought") ? "Unknown state" : null;

    private static string? Wrong(OfferBody b) =>
        string.IsNullOrWhiteSpace(b.Name) || b.Name.Trim().Length > 200 ? "Enter a supplier or product of up to 200 characters"
        : b.UnitPriceMinor < 0 ? "The price cannot be negative"
        : !LinkOk(b.Link) ? "A link starts with https://" : null;

    private static NpgsqlCommand Values(NpgsqlCommand cmd, OfferBody b) => cmd
        .P("name", b.Name.Trim(), NpgsqlDbType.Text).P("price", b.UnitPriceMinor, NpgsqlDbType.Bigint).P("currency", b.Currency?.Trim().ToUpperInvariant(), NpgsqlDbType.Text).P("link", Text(b.Link), NpgsqlDbType.Text).P("note", Text(b.Note), NpgsqlDbType.Text);

    private static NpgsqlCommand Values(NpgsqlCommand cmd, ProjectBody b) => cmd
        .P("name", b.Name.Trim(), NpgsqlDbType.Text).P("note", Text(b.Note), NpgsqlDbType.Text).P("currency", b.Currency!.Trim().ToUpperInvariant(), NpgsqlDbType.Text)
        .P("budget", b.BudgetMinor, NpgsqlDbType.Bigint).P("reserve", b.ReservePercent ?? 10, NpgsqlDbType.Numeric)
        .P("starts", b.StartsOn, NpgsqlDbType.Date).P("ends", b.EndsOn, NpgsqlDbType.Date).P("status", b.Status ?? "planning", NpgsqlDbType.Text)
        .P("community", b.CommunityId, NpgsqlDbType.Uuid);

    private static NpgsqlCommand Values(NpgsqlCommand cmd, ProjectLineBody b) => cmd
        .P("section", b.SectionId, NpgsqlDbType.Uuid).P("text", b.Text.Trim(), NpgsqlDbType.Text).P("qty", b.Qty ?? 1, NpgsqlDbType.Numeric)
        .P("unit", Text(b.Unit), NpgsqlDbType.Text).P("price", b.UnitPriceMinor, NpgsqlDbType.Bigint).P("currency", b.Currency?.Trim().ToUpperInvariant(), NpgsqlDbType.Text).P("contact", Text(b.Contact), NpgsqlDbType.Text)
        .P("link", Text(b.Link), NpgsqlDbType.Text).P("note", Text(b.Note), NpgsqlDbType.Text).P("state", b.State ?? "idea", NpgsqlDbType.Text);
}
