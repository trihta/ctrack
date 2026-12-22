-- Planned costs, bills and loan instalments (issues #57, #68), and a tighter sharing rule (issue #63).

-- ---------- planned costs: recurring_costs also holds one-off costs ----------
-- interval_unit null = one-off: paying it closes it.
alter table app.recurring_costs alter column interval_unit drop not null;
alter table app.recurring_costs
  add column account_id    uuid references app.accounts (id) on delete set null,   -- usually paid from
  add column to_account_id uuid references app.accounts (id) on delete set null,   -- a loan: paying is a transfer to it
  add column note          text,
  add column iban          text,      -- from a payment slip; with the reference it recognises the same bill
  add column reference     text,
  add column paid_on       date,      -- one-off: when it was paid
  add column paid_entry_id uuid references app.entries (id) on delete set null;
create index recurring_costs_due_idx on app.recurring_costs (next_due) where active;

-- Moves a recurring cost to its next due date; a one-off is finished.
create or replace function app.advance_recurring(p_id uuid) returns date
language sql as $$
  update app.recurring_costs
  set active   = active and interval_unit is not null,
      next_due = next_due + make_interval(
        days   => case interval_unit when 'day' then interval_count when 'week' then 7 * interval_count else 0 end,
        months => case interval_unit when 'month' then interval_count when 'year' then 12 * interval_count else 0 end)
  where id = p_id
  returning next_due
$$;

-- ---------- sharing: only with an account or community one may write to ----------
-- Before, the owner of a personal record could set any account or community id on it, also a stranger's.
create function app.may_share(p_account uuid, p_community uuid) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select (p_account is null or coalesce(app.member_role(p_account) in ('owner', 'manager', 'contributor'), false))
     and (p_community is null or coalesce(app.community_role(p_community) in ('owner', 'admin', 'member'), false))
$$;
revoke execute on function app.may_share(uuid, uuid) from public;
grant execute on function app.may_share(uuid, uuid) to ctrack_app, ctrack_worker;

do $$
declare
  p record;
begin
  for p in select * from (values
      ('categories', 'categories_write'), ('payees', 'payees_write'), ('locations', 'locations_write'), ('items', 'items_write'),
      ('products', 'products_write'), ('recurring_costs', 'recurring_write'), ('shopping_items', 'shopping_write')) v(tbl, pol)
  loop
    execute format('alter policy %I on app.%I with check (app.can_edit_shared(owner_id, shared_account_id, community_id)
                      and app.may_share(shared_account_id, community_id)
                      and (shared_account_id is not null or community_id is not null or owner_id = app.current_user_id()))', p.pol, p.tbl);
  end loop;
end
$$;
-- No new tables, so no new grants. ctrack_admin: nothing.
