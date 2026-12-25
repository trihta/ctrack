-- A project adds up in its own currency; what is in it can be in others: the hotel in dirhams, the flight in euros. Prices of the
-- estimate are converted at the newest rate, payments at the rate of their day. What has no rate has no price until there is one.
-- (docs/projects.md, docs/exchange-rates.md)

-- Null: the project's own.
alter table app.project_lines add column currency char(3) references app.currencies (code);
alter table app.project_offers add column currency char(3) references app.currencies (code);

drop view app.project_totals;
drop view app.project_line_totals;
drop function app.project_spending(uuid);

-- minor is in the project's currency, and null without a rate; original_minor is what was paid, in the currency of the account.
create function app.project_spending(p_project uuid)
returns table (entry_id uuid, line_id uuid, occurred_on date, minor bigint, recorded_by text, mine boolean, contact text, category text, account text, details_hidden boolean,
               original_minor bigint, currency text)
language sql stable security definer set search_path = app, pg_temp as $$
  select e.id, x.line_id, e.occurred_on, round(app.convert(v.minor, e.currency::text, p.currency::text, e.occurred_on))::bigint,
         coalesce(nullif(u.display_name, ''), u.email::text), e.created_by = app.current_user_id(),
         case when s.seen then d.payee_text end, case when s.seen then c.name end,
         case when app.member_role(e.account_id) is not null then a.name end, not s.seen, v.minor, e.currency::text
  from app.project_entries x
  join app.projects p on p.id = x.project_id
  join app.entries e on e.id = x.entry_id
  join app.accounts a on a.id = e.account_id
  join app.users u on u.id = e.created_by
  cross join lateral (select app.can_see_details(e.id) as seen) s
  cross join lateral (select case when e.kind = 'income' then -e.amount_minor else e.amount_minor end as minor) v
  left join app.entry_details d on d.entry_id = e.id
  left join app.categories c on c.id = d.category_id
  where x.project_id = p_project and app.can_view_project(p_project)
$$;
revoke execute on function app.project_spending(uuid) from public;
grant execute on function app.project_spending(uuid) to ctrack_app;

create view app.project_line_totals with (security_invoker = true) as
  select x.id, x.project_id, x.section_id, x.state, x.chosen_minor, x.low_minor, x.high_minor, x.spent_minor,
         case when x.state = 'bought' and x.spent_minor + x.ahead_minor > 0 then x.spent_minor + x.ahead_minor else greatest(coalesce(x.chosen_minor, 0), x.spent_minor + x.ahead_minor) end as forecast_minor,
         case when x.state = 'bought' then 0 else greatest(coalesce(x.chosen_minor, 0) - greatest(x.spent_minor + x.ahead_minor, 0), 0) end as open_minor,
         x.ahead_minor,
         case when x.state = 'idea' or x.state = 'bought' and x.spent_minor + x.ahead_minor > 0 then x.spent_minor + x.ahead_minor else greatest(coalesce(x.chosen_minor, 0), x.spent_minor + x.ahead_minor) end as committed_minor,
         x.priced and x.chosen_minor is null as no_rate
  from (
    -- Not least(): it would take the limit for a price that has no rate.
    select l.id, l.project_id, l.section_id, l.state, o.offers > 0 or l.unit_price_minor is not null as priced,
           round(case when l.qty * case when o.offers > 0 then o.chosen else w.minor end > 100000000000000 then 100000000000000 else l.qty * case when o.offers > 0 then o.chosen else w.minor end end)::bigint as chosen_minor,
           round(case when l.qty * case when o.offers > 0 then o.low else w.minor end > 100000000000000 then 100000000000000 else l.qty * case when o.offers > 0 then o.low else w.minor end end)::bigint as low_minor,
           round(case when l.qty * case when o.offers > 0 then o.high else w.minor end > 100000000000000 then 100000000000000 else l.qty * case when o.offers > 0 then o.high else w.minor end end)::bigint as high_minor,
           coalesce(s.minor, 0)::bigint as spent_minor, coalesce(s.ahead, 0)::bigint as ahead_minor
    from app.project_lines l
    join app.projects p on p.id = l.project_id
    cross join lateral (select app.convert(l.unit_price_minor, coalesce(l.currency, p.currency)::text, p.currency::text, current_date) as minor) w
    cross join lateral (select count(*) as offers, min(y.minor) as low, max(y.minor) as high, max(y.minor) filter (where y.chosen) as chosen
                        from (select f.chosen, app.convert(f.unit_price_minor, coalesce(f.currency, p.currency)::text, p.currency::text, current_date) as minor
                              from app.project_offers f where f.line_id = l.id) y) o
    left join (select p.id as project_id, g.line_id, sum(g.minor) filter (where g.occurred_on <= current_date) as minor, sum(g.minor) filter (where g.occurred_on > current_date) as ahead
               from app.projects p cross join lateral app.project_spending(p.id) g group by 1, 2) s
      on s.project_id = l.project_id and s.line_id = l.id) x;

create view app.project_totals with (security_invoker = true) as
  select p.id as project_id, t.chosen_minor, t.low_minor, t.high_minor, t.decided_minor, t.bought_minor, t.lines, t.unpriced, g.spent_minor,
         (t.forecast_minor + g.loose_minor)::bigint as forecast_minor,
         (t.forecast_minor + g.loose_minor + round(t.open_minor * p.reserve_percent / 100))::bigint as with_reserve_minor,
         g.ahead_minor, (t.committed_minor + g.loose_minor)::bigint as committed_minor
  from app.projects p
  cross join lateral (
    select coalesce(sum(chosen_minor), 0)::bigint as chosen_minor, coalesce(sum(low_minor), 0)::bigint as low_minor, coalesce(sum(high_minor), 0)::bigint as high_minor,
           coalesce(sum(chosen_minor) filter (where state in ('decided', 'bought')), 0)::bigint as decided_minor, coalesce(sum(chosen_minor) filter (where state = 'bought'), 0)::bigint as bought_minor,
           count(*)::int as lines, count(*) filter (where chosen_minor is null and spent_minor = 0 and ahead_minor = 0)::int as unpriced,
           coalesce(sum(forecast_minor), 0) as forecast_minor, coalesce(sum(open_minor), 0) as open_minor, coalesce(sum(committed_minor), 0) as committed_minor
    from app.project_line_totals where project_id = p.id) t
  cross join lateral (
    select coalesce(sum(minor) filter (where occurred_on <= current_date), 0)::bigint as spent_minor, coalesce(sum(minor) filter (where occurred_on > current_date), 0)::bigint as ahead_minor,
           coalesce(sum(minor) filter (where line_id is null), 0)::bigint as loose_minor from app.project_spending(p.id)) g;
grant select on app.project_line_totals, app.project_totals to ctrack_app;

-- Only one's own entries, as before (0017), but in any currency.
alter policy project_entries_insert on app.project_entries
  with check (app.can_edit_project(project_id)
              and exists (select 1 from app.entries e where e.id = entry_id and e.created_by = app.current_user_id() and e.kind in ('expense', 'income')));

do $$
declare
  d text;
  o text;
  procedure_ text;
begin
  -- Paid from an account in any currency: the entry has the account's.
  d := pg_get_functiondef('app.project_buy(uuid, uuid, uuid, uuid, bigint, date, text, text, boolean)'::regprocedure);
  o := regexp_replace(d, '\s+if \(select currency::text from app\.accounts where id = p_account\) <> v_currency then\s+raise exception [^;]+;\s+end if;', '');
  if o = d then raise exception 'project_buy is not as expected'; end if;
  execute o;

  -- Lists that are read in: a line's price can be in another currency than its project's.
  d := pg_get_functiondef('app.import_list(text, jsonb, text, uuid, uuid)'::regprocedure);
  o := replace(d, 'insert into app.project_lines (project_id, section_id, text, qty, unit, unit_price_minor, contact, link, note, state)',
                  'insert into app.project_lines (project_id, section_id, text, qty, unit, unit_price_minor, currency, contact, link, note, state)');
  o := replace(o, 'nullif(trim(x.unit), ''''), x.price, x.contact, x.link, x.note, coalesce(x.state, ''idea''))',
                  'nullif(trim(x.unit), ''''), x.price, (select nullif(x.currency, p.currency::text) from app.projects p where p.id = p_into), x.contact, x.link, x.note, coalesce(x.state, ''idea''))');
  if length(o) < length(d) + 80 then raise exception 'import_list is not as expected'; end if;
  execute o;
  select oid::regprocedure::text into procedure_ from pg_proc where proname = 'import_known' and pronamespace = 'app'::regnamespace;
  d := pg_get_functiondef(procedure_::regprocedure);
  o := replace(d, 'qty numeric, unit text, price bigint, link text)', 'qty numeric, unit text, price bigint, link text, currency text)');
  o := regexp_replace(o, '(when x\.link is not null and x\.link !~ ''\^https\?://'' then ''[^'']+'')',
                      '\1 when x.currency is not null and not exists (select 1 from app.currencies where code = x.currency and active) then format(''There is no currency "%s"'', x.currency)');
  if length(o) < length(d) + 100 then raise exception 'import_known is not as expected'; end if;
  execute o;
end $$;
