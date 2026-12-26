-- Totals of projects (docs/projects.md, docs/exchange-rates.md): payments are converted, added up and only then rounded; a total has no
-- ceiling that it silently stops at; and payments without a rate are counted, so that the page can say that a total is incomplete.
-- The function and the two views of 0049 stay for one release, because going back to the version before needs them. Nothing here uses them.

-- minor is for showing one payment; exact is for adding up. Both are null without a rate.
create function app.project_payments(p_project uuid)
returns table (entry_id uuid, line_id uuid, occurred_on date, minor bigint, recorded_by text, mine boolean, contact text, category text, account text, details_hidden boolean,
               original_minor bigint, currency text, exact numeric)
language sql stable security definer set search_path = app, pg_temp as $$
  select e.id, x.line_id, e.occurred_on, round(w.exact)::bigint,
         coalesce(nullif(u.display_name, ''), u.email::text), e.created_by = app.current_user_id(),
         case when s.seen then d.payee_text end, case when s.seen then c.name end,
         case when app.member_role(e.account_id) is not null then a.name end, not s.seen, v.minor, e.currency::text, w.exact
  from app.project_entries x
  join app.projects p on p.id = x.project_id
  join app.entries e on e.id = x.entry_id
  join app.accounts a on a.id = e.account_id
  join app.users u on u.id = e.created_by
  cross join lateral (select app.can_see_details(e.id) as seen) s
  cross join lateral (select case when e.kind = 'income' then -e.amount_minor else e.amount_minor end as minor) v
  cross join lateral (select app.convert(v.minor, e.currency::text, p.currency::text, e.occurred_on) as exact) w
  left join app.entry_details d on d.entry_id = e.id
  left join app.categories c on c.id = d.category_id
  where x.project_id = p_project and app.can_view_project(p_project)
$$;
revoke execute on function app.project_payments(uuid) from public;
grant execute on function app.project_payments(uuid) to ctrack_app;

-- What a line would cost is an amount, to the cent; what was paid for it stays exact here. Only for the two views below.
create view app.project_line_sums with (security_invoker = true) as
  select x.id, x.project_id, x.section_id, x.state, x.chosen_minor, x.low_minor, x.high_minor, x.spent, x.ahead, x.unrated,
         case when x.state = 'bought' and x.spent + x.ahead > 0 then x.spent + x.ahead else greatest(coalesce(x.chosen_minor, 0), x.spent + x.ahead) end as forecast,
         case when x.state = 'bought' then 0 else greatest(coalesce(x.chosen_minor, 0) - greatest(x.spent + x.ahead, 0), 0) end as open,
         case when x.state = 'idea' or x.state = 'bought' and x.spent + x.ahead > 0 then x.spent + x.ahead else greatest(coalesce(x.chosen_minor, 0), x.spent + x.ahead) end as committed,
         x.priced and x.chosen_minor is null as no_rate
  from (
    select l.id, l.project_id, l.section_id, l.state, o.offers > 0 or l.unit_price_minor is not null as priced,
           round(l.qty * case when o.offers > 0 then o.chosen else w.minor end) as chosen_minor,
           round(l.qty * case when o.offers > 0 then o.low else w.minor end) as low_minor,
           round(l.qty * case when o.offers > 0 then o.high else w.minor end) as high_minor,
           coalesce(s.spent, 0) as spent, coalesce(s.ahead, 0) as ahead, coalesce(s.unrated, 0) as unrated
    from app.project_lines l
    join app.projects p on p.id = l.project_id
    cross join lateral (select app.convert(l.unit_price_minor, coalesce(l.currency, p.currency)::text, p.currency::text, current_date) as minor) w
    cross join lateral (select count(*) as offers, min(y.minor) as low, max(y.minor) as high, max(y.minor) filter (where y.chosen) as chosen
                        from (select f.chosen, app.convert(f.unit_price_minor, coalesce(f.currency, p.currency)::text, p.currency::text, current_date) as minor
                              from app.project_offers f where f.line_id = l.id) y) o
    left join (select p.id as project_id, g.line_id, sum(g.exact) filter (where g.occurred_on <= current_date) as spent, sum(g.exact) filter (where g.occurred_on > current_date) as ahead,
                      count(*) filter (where g.exact is null) as unrated
               from app.projects p cross join lateral app.project_payments(p.id) g group by 1, 2) s
      on s.project_id = l.project_id and s.line_id = l.id) x;

create view app.project_line_figures with (security_invoker = true) as
  select id, project_id, section_id, state, chosen_minor, low_minor, high_minor, round(spent) as spent_minor, round(forecast) as forecast_minor, round(open) as open_minor,
         round(ahead) as ahead_minor, round(committed) as committed_minor, no_rate, unrated::int as unrated
  from app.project_line_sums;

-- unrated: payments, for a line or for none, that no total contains because their currency has no rate on that day.
create view app.project_figures with (security_invoker = true) as
  select p.id as project_id, t.chosen_minor, t.low_minor, t.high_minor, t.decided_minor, t.bought_minor, t.lines, t.unpriced, round(g.spent) as spent_minor,
         round(t.forecast + g.loose) as forecast_minor, round(t.forecast + g.loose + t.open * p.reserve_percent / 100) as with_reserve_minor,
         round(g.ahead) as ahead_minor, round(t.committed + g.loose) as committed_minor, g.unrated
  from app.projects p
  cross join lateral (
    select coalesce(sum(chosen_minor), 0) as chosen_minor, coalesce(sum(low_minor), 0) as low_minor, coalesce(sum(high_minor), 0) as high_minor,
           coalesce(sum(chosen_minor) filter (where state in ('decided', 'bought')), 0) as decided_minor, coalesce(sum(chosen_minor) filter (where state = 'bought'), 0) as bought_minor,
           count(*)::int as lines, count(*) filter (where chosen_minor is null and spent = 0 and ahead = 0)::int as unpriced,
           coalesce(sum(forecast), 0) as forecast, coalesce(sum(open), 0) as open, coalesce(sum(committed), 0) as committed
    from app.project_line_sums where project_id = p.id) t
  cross join lateral (
    select coalesce(sum(exact) filter (where occurred_on <= current_date), 0) as spent, coalesce(sum(exact) filter (where occurred_on > current_date), 0) as ahead,
           coalesce(sum(exact) filter (where line_id is null), 0) as loose, count(*) filter (where exact is null)::int as unrated from app.project_payments(p.id)) g;
grant select on app.project_line_sums, app.project_line_figures, app.project_figures to ctrack_app;

-- Without a ceiling for the total, the quantity has one: beyond it is a mistake in typing.
alter table app.project_lines add constraint project_lines_qty_most check (qty <= 1000000000) not valid;
