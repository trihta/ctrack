-- What plugins keep (docs/plugins.md). cTrack holds it, so that it is in backups and goes with the person or the community; a plugin only gets it
-- with a question and gives back what changed. Deleting the plugin in the console deletes it for everybody.
create table app.plugin_records (
  plugin       text not null references app.plugins (id) on delete cascade,
  owner_id     uuid references app.users (id) on delete cascade,
  community_id uuid references app.communities (id) on delete cascade,
  kind         text not null check (kind ~ '^[a-z][a-zA-Z0-9-]{0,39}$'),
  key          text not null constraint plugin_records_key_length check (length(key) between 1 and 100),
  value        jsonb not null constraint plugin_records_value_length check (jsonb_typeof(value) = 'object' and octet_length(value::text) <= 40000),
  changed_at   timestamptz not null default now(),
  constraint plugin_records_one_home check ((owner_id is null) <> (community_id is null)), -- a person's or a community's, never both
  -- For the calendar: a wrong date would stop the whole page.
  constraint plugin_records_date check (kind <> 'date' or ((value->>'on')::date is not null and length(value->>'title') between 1 and 200))
);
create unique index plugin_records_own_idx on app.plugin_records (owner_id, plugin, kind, key) where owner_id is not null;
create unique index plugin_records_community_idx on app.plugin_records (community_id, plugin, kind, key) where community_id is not null;

alter table app.plugin_records enable row level security;
create policy plugin_records_select on app.plugin_records for select to ctrack_app using (owner_id = app.current_user_id() or app.community_role(community_id) is not null);
create policy plugin_records_write on app.plugin_records for all to ctrack_app
  using (owner_id = app.current_user_id() or app.community_role(community_id) in ('owner', 'admin', 'member'))
  with check (owner_id = app.current_user_id() or app.community_role(community_id) in ('owner', 'admin', 'member'));
grant select, insert, update (value, changed_at), delete on app.plugin_records to ctrack_app;
-- ctrack_admin and ctrack_worker: nothing.

alter table app.calendar_feeds drop constraint calendar_feeds_kinds_check;
alter table app.calendar_feeds add constraint calendar_feeds_kinds_check check (cardinality(kinds) between 1 and 6 and kinds <@ array['payments', 'documents', 'warranties', 'food', 'projects', 'plugins']);

-- As in 0040, with the dates of plugins.
create or replace function app.calendar(p_from date, p_to date)
returns table (r_kind text, r_id uuid, r_on date, r_title text, r_minor bigint, r_currency text, r_community uuid, r_mine boolean)
language sql stable as $$
  -- Planned costs with their repeats, counted from the first date and on their own day, so that the 31st doesn't creep to the 28th.
  select 'planned', r.id, x.d, r.name, r.expected_minor, r.currency::text, r.community_id, r.owner_id is not distinct from app.current_user_id()
  from app.recurring_costs r
  cross join lateral generate_series(0, case when r.interval_unit is null then 0 else
    greatest(0, (p_to - r.next_due) / (r.interval_count * case r.interval_unit when 'day' then 1 when 'week' then 7 when 'month' then 28 else 365 end)) end) n
  cross join lateral (select case when n = 0 then r.next_due when r.interval_unit = 'day' then r.next_due + n * r.interval_count when r.interval_unit = 'week' then r.next_due + 7 * n * r.interval_count
    else app.day_in_month((date_trunc('month', r.next_due::timestamp) + make_interval(months => n * r.interval_count * case r.interval_unit when 'year' then 12 else 1 end))::date, r.due_day) end as d) x
  where r.active and r.kind = 'cost' and x.d between p_from and p_to
  union all
  select 'loan', a.id, s.r_due, a.name, s.r_instalment, a.currency::text, a.community_id, a.owner_id is not distinct from app.current_user_id()
  from app.loan_terms t join app.accounts a on a.id = t.account_id cross join lateral app.loan_plan(a.id) s
  where not a.archived and s.r_due between p_from and p_to
  union all
  select 'document', d.id, d.valid_until, d.title, null, null, d.community_id, d.owner_id is not distinct from app.current_user_id()
  from app.documents d where d.deleted_at is null and d.valid_until between p_from and p_to
  union all
  select 'notice', d.id, d.valid_until - d.notice_days, d.title, null, null, d.community_id, d.owner_id is not distinct from app.current_user_id()
  from app.documents d where d.deleted_at is null and d.notice_days > 0 and d.valid_until - d.notice_days between p_from and p_to
  union all
  select 'warranty', i.id, i.warranty_until, i.name, null, null, i.community_id, i.owner_id is not distinct from app.current_user_id()
  from app.items i where i.status = 'active' and i.warranty_until between p_from and p_to
  union all
  -- Several packs of the same thing on one day are one line.
  select 'food', p.id, b.best_before, p.name, null, null, p.community_id, p.owner_id is not distinct from app.current_user_id()
  from app.stock_batches b join app.products p on p.id = b.product_id where b.status = 'active' and b.best_before between p_from and p_to
  group by p.id, b.best_before, p.name, p.community_id, p.owner_id
  union all
  select x.kind, p.id, x.d, p.name, null, null, p.community_id, p.owner_id is not distinct from app.current_user_id()
  from app.projects p cross join lateral (values ('project-start', p.starts_on), ('project-end', p.ends_on)) x (kind, d)
  where p.status <> 'done' and x.d between p_from and p_to
  union all
  -- What plugins put there: only of those one uses and has allowed it. r_id is made from the record's name, for lists that need one.
  select 'plugin', md5(r.plugin || r.key || coalesce(r.community_id::text, ''))::uuid, (r.value->>'on')::date, r.value->>'title', null, null, r.community_id, r.owner_id is not null
  from app.plugin_records r join app.plugins p on p.id = r.plugin and p.state = 'on' join app.plugin_people m on m.plugin = r.plugin and m.user_id = app.current_user_id() and 'add:dates' = any (m.allowed)
  where r.kind = 'date' and (r.value->>'on')::date between p_from and p_to
$$;

-- As in 0037, with what plugins keep.
create or replace function app.reset_my_data() returns void
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  me uuid := app.current_user_id();
  own uuid[];
  t text;
begin
  if me is null then raise exception 'not allowed' using errcode = '42501'; end if;
  select coalesce(array_agg(id), '{}') into own from app.accounts where owner_id = me;

  -- Other people's and communities' records don't go along because they are shared on, or about, something that goes.
  foreach t in array array['categories', 'payees', 'locations', 'location_types', 'items', 'products', 'recurring_costs', 'shopping_lists', 'shopping_items', 'projects', 'documents', 'forecasts'] loop
    execute format('update app.%I set shared_account_id = null where owner_id is distinct from $2 and shared_account_id = any ($1)', t) using own, me;
  end loop;
  update app.recurring_costs r set item_id = null where r.owner_id is distinct from me and r.item_id in (select id from app.items where owner_id = me);
  update app.recurring_costs r set product_id = null where r.owner_id is distinct from me and r.product_id in (select id from app.products where owner_id = me);
  update app.shopping_items s set product_id = null where s.owner_id is distinct from me and s.product_id in (select id from app.products where owner_id = me);
  update app.forecast_rows r set category_id = null, account_id = null, label = 'Deleted'
  from app.forecasts f
  where f.id = r.forecast_id and f.owner_id is distinct from me
    and (r.category_id in (select id from app.categories where owner_id = me) or r.account_id = any (own));

  -- Accounts with their entries.
  delete from app.loan_payments p where p.account_id = any (own)
    or exists (select 1 from app.entries e where e.id in (p.principal_entry_id, p.interest_entry_id) and e.account_id = any (own));
  update app.accounts set kind = 'real', parent_id = null where parent_id = any (own) and not id = any (own);
  delete from app.entries where account_id = any (own) and (to_account_id is null or to_account_id = any (own));
  update app.entries set kind = 'expense', to_account_id = null, to_amount_minor = null where to_account_id = any (own);
  update app.entries e set kind = 'income', account_id = to_account_id, to_account_id = null, amount_minor = coalesce(to_amount_minor, amount_minor), to_amount_minor = null,
    currency = (select a.currency from app.accounts a where a.id = e.to_account_id)
  where account_id = any (own);
  delete from app.accounts where id = any (own);

  -- Everything else one owns, and what only served one's own work. A line one put on somebody else's list stays on it.
  delete from app.receipt_scans where created_by = me;
  delete from app.shopping_items s where s.owner_id = me and (s.list_id is null or s.list_id in (select id from app.shopping_lists where owner_id = me));
  foreach t in array array['documents', 'forecasts', 'projects', 'recurring_costs', 'shopping_lists', 'items', 'products', 'locations', 'location_types', 'payees', 'categories', 'cards', 'plugin_records'] loop
    execute format('delete from app.%I where owner_id = $1', t) using me;
  end loop;
  delete from app.imports where user_id = me;
  delete from app.import_memory where user_id = me;
  delete from app.integration_connections where user_id = me;
  delete from app.product_aliases where learned_by = me;
end
$$;

