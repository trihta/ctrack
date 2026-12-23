-- Forecasts: what a period should bring in, cost and put aside, by category, compared with what really happens.
-- Nothing here changes an account's balance. Design: docs/superpowers/specs/2026-12-22-forecasts-design.md

create table app.forecasts (
  id                uuid primary key default gen_random_uuid(),
  owner_id          uuid references app.users (id),
  shared_account_id uuid references app.accounts (id) on delete set null, -- not offered in the app; keeps the shared rules uniform
  community_id      uuid references app.communities (id) on delete cascade,
  name              text not null check (length(trim(name)) between 1 and 100),
  note              text check (length(note) <= 2000),
  currency          char(3) not null references app.currencies (code),
  starts_on         date not null check (extract(day from starts_on) = 1),
  months            int not null check (months between 1 and 60),
  parts             int not null check (parts between 1 and 60),
  created_at        timestamptz not null default now(),
  constraint forecasts_has_home check (owner_id is not null or community_id is not null),
  constraint forecasts_whole_months check (months % parts = 0) -- a part is one or more whole months
);

-- The accounts whose entries count.
create table app.forecast_accounts (
  forecast_id uuid not null references app.forecasts (id) on delete cascade,
  account_id  uuid not null references app.accounts (id) on delete cascade,
  primary key (forecast_id, account_id)
);

-- One line of the table: a category, a whole group of categories, or an account to save on; with an amount for every part.
create table app.forecast_rows (
  id          uuid primary key default gen_random_uuid(),
  forecast_id uuid not null references app.forecasts (id) on delete cascade,
  kind        text not null check (kind in ('income', 'expense', 'saving')),
  category_id uuid references app.categories (id) on delete cascade,
  grp         text check (length(trim(grp)) between 1 and 100),
  account_id  uuid references app.accounts (id) on delete cascade,
  amounts     bigint[] not null,
  constraint forecast_rows_what check (num_nonnulls(category_id, grp, account_id) = 1 and (kind = 'saving') = (account_id is not null)),
  constraint forecast_rows_amounts check (array_position(amounts, null) is null and (kind = 'saving' or 0 <= all (amounts))),
  unique nulls not distinct (forecast_id, kind, category_id, grp, account_id)
);

create function app.check_forecast_row() returns trigger
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  if cardinality(new.amounts) is distinct from (select parts from app.forecasts where id = new.forecast_id) then
    raise exception 'Enter one amount for every part' using errcode = '23514';
  end if;
  if new.category_id is not null and new.kind is distinct from (select kind from app.categories where id = new.category_id) then
    raise exception 'The category is for the other kind of money' using errcode = '23514';
  end if;
  if new.account_id is not null and (select currency from app.accounts where id = new.account_id) is distinct from (select currency from app.forecasts where id = new.forecast_id) then
    raise exception 'Savings need an account in the currency of the forecast' using errcode = '23514';
  end if;
  return new;
end
$$;
create trigger forecast_rows_check before insert or update on app.forecast_rows for each row execute function app.check_forecast_row();
create trigger forecasts_keep_home before update on app.forecasts for each row execute function app.keep_home();

-- ---------- access ----------
create function app.can_view_forecast(p_forecast uuid) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select exists (select 1 from app.forecasts f where f.id = p_forecast and app.can_view_shared(f.owner_id, f.shared_account_id, f.community_id))
$$;
create function app.can_edit_forecast(p_forecast uuid) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select exists (select 1 from app.forecasts f where f.id = p_forecast and app.can_edit_shared(f.owner_id, f.shared_account_id, f.community_id))
$$;

alter table app.forecasts enable row level security;
alter table app.forecast_accounts enable row level security;
alter table app.forecast_rows enable row level security;

create policy forecasts_select on app.forecasts for select to ctrack_app using (app.can_view_shared(owner_id, shared_account_id, community_id));
create policy forecasts_insert on app.forecasts for insert to ctrack_app
  with check (owner_id = app.current_user_id() and shared_account_id is null
              and (community_id is null or app.community_role(community_id) in ('owner', 'admin', 'member')));
create policy forecasts_update on app.forecasts for update to ctrack_app
  using (app.can_edit_shared(owner_id, shared_account_id, community_id))
  with check (app.can_edit_shared(owner_id, shared_account_id, community_id));
create policy forecasts_delete on app.forecasts for delete to ctrack_app
  using (owner_id = app.current_user_id() or (owner_id is null and app.community_role(community_id) in ('owner', 'admin')));

-- The accounts and categories themselves must be visible to whoever adds them. The subqueries run as the caller.
create policy forecast_accounts_select on app.forecast_accounts for select to ctrack_app using (app.can_view_forecast(forecast_id));
create policy forecast_accounts_insert on app.forecast_accounts for insert to ctrack_app
  with check (app.can_edit_forecast(forecast_id) and exists (select 1 from app.accounts a where a.id = account_id));
create policy forecast_accounts_delete on app.forecast_accounts for delete to ctrack_app using (app.can_edit_forecast(forecast_id));

create policy forecast_rows_select on app.forecast_rows for select to ctrack_app using (app.can_view_forecast(forecast_id));
create policy forecast_rows_insert on app.forecast_rows for insert to ctrack_app
  with check (app.can_edit_forecast(forecast_id)
              and (category_id is null or exists (select 1 from app.categories c where c.id = category_id))
              and (account_id is null or exists (select 1 from app.accounts a where a.id = account_id)));
create policy forecast_rows_update on app.forecast_rows for update to ctrack_app
  using (app.can_edit_forecast(forecast_id)) with check (app.can_edit_forecast(forecast_id));
create policy forecast_rows_delete on app.forecast_rows for delete to ctrack_app using (app.can_edit_forecast(forecast_id));

-- The period, its parts and the currency stay: every amount depends on them. For another period, copy the forecast.
grant select, insert, delete on app.forecasts, app.forecast_accounts, app.forecast_rows to ctrack_app;
grant update (name, note, community_id) on app.forecasts to ctrack_app;
grant update (amounts) on app.forecast_rows to ctrack_app;

-- ---------- what really happened ----------
-- Income and spending on the forecast's accounts by category and month (1 = the first), up to today, at the rate of each day.
-- Runs as the caller: only entries on accounts they see, and what is marked amount only comes without a category (hidden).
-- Null minor: there is no rate for that currency. Old: the rate was old already on that day.
-- r_open: details that everyone on the account sees; only those may go into a plan that others read.
create function app.forecast_actuals(p_forecast uuid, p_from date, p_months int)
returns table (r_kind text, r_category uuid, r_hidden boolean, r_open boolean, r_month int, r_currency text, r_old boolean, r_minor numeric)
language sql stable as $$
  select x.kind, x.category_id, x.hidden, x.open, x.month, x.currency, app.rate_is_old(x.currency, x.target, x.occurred_on), sum(app.convert(x.minor, x.currency, x.target, x.occurred_on))
  from (
    select e.kind, d.category_id, d.entry_id is null as hidden, e.visibility = 'account' as open, e.occurred_on, e.currency::text as currency, f.currency::text as target, sum(e.amount_minor) as minor,
           ((extract(year from e.occurred_on) - extract(year from p_from)) * 12 + extract(month from e.occurred_on) - extract(month from p_from))::int + 1 as month
    from app.forecasts f join app.forecast_accounts fa on fa.forecast_id = f.id join app.entries e on e.account_id = fa.account_id
    left join app.entry_details d on d.entry_id = e.id
    where f.id = p_forecast and e.kind in ('income', 'expense') and e.amount_minor is not null
      and e.occurred_on >= p_from and e.occurred_on < p_from + make_interval(months => p_months) and e.occurred_on <= current_date
    group by e.kind, d.category_id, d.entry_id is null, e.visibility, e.occurred_on, e.currency, f.currency) x
  group by x.kind, x.category_id, x.hidden, x.open, x.month, x.currency, app.rate_is_old(x.currency, x.target, x.occurred_on), app.convert(1, x.currency, x.target, x.occurred_on) is null
$$;

-- An account's balance at the start of a day.
create function app.balance_before(p_account uuid, p_day date) returns bigint
language sql stable as $$
  select (a.opening_minor
    + coalesce((select sum(case e.kind when 'income' then e.amount_minor else -e.amount_minor end) from app.entries e where e.account_id = a.id and e.occurred_on < p_day), 0)
    + coalesce((select sum(coalesce(e.to_amount_minor, e.amount_minor)) from app.entries e where e.to_account_id = a.id and e.occurred_on < p_day), 0))::bigint
  from app.accounts a where a.id = p_account
$$;

revoke execute on function app.can_view_forecast(uuid), app.can_edit_forecast(uuid), app.check_forecast_row(), app.forecast_actuals(uuid, date, int), app.balance_before(uuid, date) from public;
grant execute on function app.can_view_forecast(uuid), app.can_edit_forecast(uuid), app.forecast_actuals(uuid, date, int), app.balance_before(uuid, date) to ctrack_app;

-- categories.monthly_budget_minor is no longer shown or changed. It stays, so that a first forecast can start from it and the
-- version before this one still runs.

-- ---------- handing over, leaving, deleting: now with forecasts ----------
create or replace function app.hand_over(p_kind text, p_id uuid, p_community uuid) returns boolean
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  me uuid := app.current_user_id();
  tbl text;
  moved uuid[];
begin
  if coalesce(app.community_role(p_community) in ('owner', 'admin', 'member'), false) is not true then
    raise exception 'not allowed' using errcode = '42501';
  end if;
  tbl := case p_kind
    when 'account' then 'accounts' when 'category' then 'categories' when 'payee' then 'payees' when 'location' then 'locations'
    when 'location-type' then 'location_types' when 'item' then 'items' when 'product' then 'products'
    when 'planned' then 'recurring_costs' when 'shopping' then 'shopping_items'
    when 'shopping-list' then 'shopping_lists' when 'project' then 'projects'
    when 'document' then 'documents' when 'forecast' then 'forecasts' end;
  if tbl is null then raise exception 'unknown kind' using errcode = '23514'; end if;

  if tbl in ('accounts', 'items') then
    execute format('with recursive t as (
                      select id from app.%1$I where id = $1 and owner_id = $2
                      union select c.id from app.%1$I c join t on c.parent_id = t.id where c.owner_id = $2)
                    select array_agg(id) from t', tbl) into moved using p_id, me;
  else
    execute format('select array_agg(id) from app.%I where id = $1 and owner_id = $2', tbl) into moved using p_id, me;
  end if;
  if moved is null then return false; end if;
  if tbl = 'shopping_items' and exists (select 1 from app.shopping_items where id = p_id and list_id is not null) then
    raise exception 'a line moves with its list' using errcode = '23514';
  end if;

  if tbl = 'accounts' and exists (select 1 from app.accounts a join app.accounts p on p.id = a.parent_id
                                  where a.id = p_id and a.kind = 'virtual' and p.owner_id is not null) then
    raise exception 'an envelope moves with its account' using errcode = '23514';
  end if;

  if tbl = 'accounts' then
    update app.accounts set owner_id = null, community_id = p_community, community_owned_since = clock_timestamp() where id = any (moved);
    delete from app.account_members where account_id = any (moved) and role = 'owner';
  else
    execute format('update app.%I set owner_id = null, shared_account_id = null, community_id = $1 where id = any ($2)', tbl) using p_community, moved;
  end if;
  return true;
end
$$;

create or replace function app.release_shared(p_community uuid, p_user uuid) returns void
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  t text;
begin
  foreach t in array array['accounts', 'categories', 'payees', 'locations', 'location_types', 'items', 'products', 'recurring_costs', 'shopping_lists', 'shopping_items', 'projects', 'documents', 'forecasts', 'ocr_agents'] loop
    execute format('update app.%I set community_id = null where community_id = $1 and owner_id is not null and ($2 is null or owner_id = $2)', t)
      using p_community, p_user;
  end loop;
end
$$;

create or replace function app.delete_community(p_community uuid) returns boolean
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  own uuid[];
  t text;
begin
  if app.community_role(p_community) is distinct from 'owner' then return false; end if;
  perform app.release_shared(p_community, null);
  select coalesce(array_agg(id), '{}') into own from app.accounts where community_id = p_community and owner_id is null;
  -- Nobody's personal record goes along because it was shared on, or an envelope of, one of these accounts.
  foreach t in array array['categories', 'payees', 'locations', 'location_types', 'items', 'products', 'recurring_costs', 'shopping_lists', 'shopping_items', 'projects', 'documents', 'forecasts'] loop
    execute format('update app.%I set shared_account_id = null where owner_id is not null and shared_account_id = any ($1)', t) using own;
  end loop;
  update app.accounts set kind = 'real', parent_id = null where parent_id = any (own) and not id = any (own);
  delete from app.entries where account_id = any (own) and (to_account_id is null or to_account_id = any (own));
  update app.entries set kind = 'expense', to_account_id = null, to_amount_minor = null where to_account_id = any (own);
  -- What arrived stays as it arrived, in the currency of the account it came to.
  update app.entries e set kind = 'income', account_id = to_account_id, to_account_id = null, amount_minor = coalesce(to_amount_minor, amount_minor), to_amount_minor = null,
    currency = (select a.currency from app.accounts a where a.id = e.to_account_id)
  where account_id = any (own);
  delete from app.accounts where id = any (own);
  delete from app.communities where id = p_community;
  return true;
end
$$;
-- ctrack_admin and ctrack_worker: nothing.
