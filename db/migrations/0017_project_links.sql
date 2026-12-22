-- Projects, second step (issue #56): from the estimate to planned costs, purchase lists and real spending.

alter table app.project_lines add unique (id, project_id);
-- What a planned cost or a purchase list line comes from.
alter table app.recurring_costs add column project_line_id uuid references app.project_lines (id) on delete set null;
alter table app.shopping_items  add column project_line_id uuid references app.project_lines (id) on delete set null;
create index recurring_costs_project_line_idx on app.recurring_costs (project_line_id) where project_line_id is not null;
create index shopping_items_project_line_idx on app.shopping_items (project_line_id) where project_line_id is not null;

-- Real spending: an entry belongs to one project at most, so money is never counted twice.
create table app.project_entries (
  entry_id   uuid primary key references app.entries (id) on delete cascade,
  project_id uuid not null references app.projects (id) on delete cascade,
  line_id    uuid,
  foreign key (line_id, project_id) references app.project_lines (id, project_id) on delete set null (line_id)
);
create index project_entries_project_idx on app.project_entries (project_id, line_id);

alter table app.project_entries enable row level security;
create policy project_entries_select on app.project_entries for select to ctrack_app using (app.can_view_project(project_id));
-- Only one's own entries: everyone in the project then sees their date and amount. Same currency, and no transfers.
create policy project_entries_insert on app.project_entries for insert to ctrack_app
  with check (app.can_edit_project(project_id)
              and exists (select 1 from app.entries e join app.projects p on p.id = project_id
                          where e.id = entry_id and e.created_by = app.current_user_id() and e.kind in ('expense', 'income') and e.currency = p.currency));
create policy project_entries_delete on app.project_entries for delete to ctrack_app
  using (app.can_edit_project(project_id)
         or exists (select 1 from app.entries e where e.id = entry_id and e.created_by = app.current_user_id()));
grant select, insert, delete on app.project_entries to ctrack_app;

-- A link to a project's line needs the right to edit that project.
create function app.check_project_line() returns trigger
language plpgsql as $$
begin
  if new.project_line_id is not null and (tg_op = 'INSERT' or new.project_line_id is distinct from old.project_line_id)
     and current_user = 'ctrack_app' and not app.can_edit_project(app.project_of_line(new.project_line_id)) then
    raise exception 'not allowed' using errcode = '42501';
  end if;
  return new;
end
$$;
create trigger recurring_costs_project_line before insert or update on app.recurring_costs for each row execute function app.check_project_line();
create trigger shopping_items_project_line before insert or update on app.shopping_items for each row execute function app.check_project_line();

-- Ticked off on a purchase list (by hand or by a receipt): bought in the project too, for whoever may edit it.
create function app.bought_for_project() returns trigger
language plpgsql as $$
begin
  if new.done_at is not null and old.done_at is null then
    update app.project_lines set state = 'bought' where id = new.project_line_id and state <> 'bought';
  end if;
  return new;
end
$$;
create trigger shopping_items_bought after update of done_at on app.shopping_items
for each row when (new.project_line_id is not null) execute function app.bought_for_project();

-- The project's spending, for everyone who sees the project: date and amount always, the rest only
-- for those who may see that entry's details. Money that came back (income) counts against it.
create function app.project_spending(p_project uuid)
returns table (entry_id uuid, line_id uuid, occurred_on date, minor bigint, recorded_by text, mine boolean, contact text, category text, account text, details_hidden boolean)
language sql stable security definer set search_path = app, pg_temp as $$
  select e.id, x.line_id, e.occurred_on, case when e.kind = 'income' then -e.amount_minor else e.amount_minor end,
         coalesce(nullif(u.display_name, ''), u.email::text), e.created_by = app.current_user_id(),
         case when s.seen then d.payee_text end, case when s.seen then c.name end,
         case when app.member_role(e.account_id) is not null then a.name end, not s.seen
  from app.project_entries x
  join app.entries e on e.id = x.entry_id
  join app.accounts a on a.id = e.account_id
  join app.users u on u.id = e.created_by
  cross join lateral (select app.can_see_details(e.id) as seen) s
  left join app.entry_details d on d.entry_id = e.id
  left join app.categories c on c.id = d.category_id
  where x.project_id = p_project and app.can_view_project(p_project)
$$;

-- ---------- totals with what was really spent ----------
-- Forecast of a line: what was spent once it is bought, before that the larger of estimate and spending so far.
-- The reserve is only for what is still open.
drop view app.project_totals;
drop view app.project_line_totals;
create view app.project_line_totals with (security_invoker = true) as
  select x.*, case when x.state = 'bought' and x.spent_minor > 0 then x.spent_minor else greatest(coalesce(x.chosen_minor, 0), x.spent_minor) end as forecast_minor,
         case when x.state = 'bought' then 0 else greatest(coalesce(x.chosen_minor, 0) - x.spent_minor, 0) end as open_minor
  from (
    select l.id, l.project_id, l.section_id, l.state,
           round(l.qty * coalesce(o.chosen, l.unit_price_minor))::bigint as chosen_minor,
           round(l.qty * coalesce(o.low, l.unit_price_minor))::bigint as low_minor,
           round(l.qty * coalesce(o.high, l.unit_price_minor))::bigint as high_minor,
           coalesce(s.minor, 0)::bigint as spent_minor
    from app.project_lines l
    left join lateral (select min(unit_price_minor) as low, max(unit_price_minor) as high, max(unit_price_minor) filter (where chosen) as chosen
                       from app.project_offers where line_id = l.id) o on true
    left join (select p.id as project_id, g.line_id, sum(g.minor) as minor from app.projects p cross join lateral app.project_spending(p.id) g group by 1, 2) s
      on s.project_id = l.project_id and s.line_id = l.id) x;

create view app.project_totals with (security_invoker = true) as
  select p.id as project_id, t.chosen_minor, t.low_minor, t.high_minor, t.decided_minor, t.bought_minor, t.lines, t.unpriced,
         g.spent_minor, (t.forecast_minor + g.loose_minor)::bigint as forecast_minor,
         (t.forecast_minor + g.loose_minor + round(t.open_minor * p.reserve_percent / 100))::bigint as with_reserve_minor
  from app.projects p
  cross join lateral (
    select coalesce(sum(chosen_minor), 0)::bigint as chosen_minor, coalesce(sum(low_minor), 0)::bigint as low_minor, coalesce(sum(high_minor), 0)::bigint as high_minor,
           coalesce(sum(chosen_minor) filter (where state in ('decided', 'bought')), 0)::bigint as decided_minor,
           coalesce(sum(chosen_minor) filter (where state = 'bought'), 0)::bigint as bought_minor,
           count(*)::int as lines, (count(*) filter (where chosen_minor is null and spent_minor = 0))::int as unpriced,
           coalesce(sum(forecast_minor), 0) as forecast_minor, coalesce(sum(open_minor), 0) as open_minor
    from app.project_line_totals where project_id = p.id) t
  cross join lateral (
    select coalesce(sum(minor), 0)::bigint as spent_minor, coalesce(sum(minor) filter (where line_id is null), 0)::bigint as loose_minor from app.project_spending(p.id)) g;
grant select on app.project_line_totals, app.project_totals to ctrack_app;

revoke execute on function app.check_project_line(), app.bought_for_project(), app.project_spending(uuid) from public;
grant execute on function app.project_spending(uuid) to ctrack_app;
-- ctrack_admin and ctrack_worker: nothing.
