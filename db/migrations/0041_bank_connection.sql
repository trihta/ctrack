-- The bank plugin (docs/bank-plugin.md). A real account at the bank is bound to one account here; its booked payments then arrive by themselves.

-- One box at the plugin per person, and the person's part of the key to it. The plugin has the rest and the key itself; neither opens anything alone,
-- and when this row goes, what the plugin has is noise. The app needs the part to talk to the plugin for the person, the worker to read the bank for them.
-- ctrack_admin: nothing. Not in any copy a person downloads.
create table app.bank_boxes (
  user_id    uuid primary key default app.current_user_id() references app.users (id) on delete cascade,
  box        uuid not null unique,
  part       bytea not null check (octet_length(part) = 32),
  created_at timestamptz not null default now()
);
alter table app.bank_boxes enable row level security;
create policy bank_boxes_own on app.bank_boxes to ctrack_app using (user_id = app.current_user_id()) with check (user_id = app.current_user_id());
create policy bank_boxes_worker on app.bank_boxes for select to ctrack_worker using (true);
grant select, insert (box, part), delete on app.bank_boxes to ctrack_app;
grant select on app.bank_boxes to ctrack_worker;

-- The binding. bank_ref is the bank service's fingerprint of the real account, the same after every renewal.
-- ctrack_admin reads only the columns it was given in 0003: that there is a connection and how it is doing, not at which bank.
alter table app.integration_connections
  add column bank_ref           text,
  add column bank_name          text,
  add column bank_account       text,        -- the account number shortened, to tell which one it is
  add column import_from        date,
  add column next_sync_at       timestamptz, -- when the worker reads it next; null: not by itself
  add column bank_balance_minor bigint,      -- what the bank said, booked payments only
  add column bank_balance_at    timestamptz,
  add column match_balance      boolean not null default false, -- set the opening balance once so that both say the same
  add constraint integration_connections_bank_length check (length(bank_ref) <= 300 and length(bank_name) <= 200 and length(bank_account) <= 40);
-- One real account and one here: two people who both have a joint account at the bank would enter every payment twice.
create unique index integration_connections_bank_idx on app.integration_connections (user_id, provider, bank_ref);
create unique index integration_connections_bound_idx on app.integration_connections (account_id) where bank_ref is not null;
create index integration_connections_next_idx on app.integration_connections (next_sync_at) where next_sync_at is not null;

-- What has been entered needs no second copy: the lines keep their reference only (src/Ctrack.Worker/Integrations.cs).
update app.import_staging set payload = null where status <> 'new';

-- Whether an account gets its payments from a bank, for everybody who sees the account: nobody else should enter them by hand or bind it too.
create function app.bank_bound() returns table (r_account uuid, r_mine boolean)
language sql stable security definer set search_path = app, pg_temp as $$
  select c.account_id, c.user_id = app.current_user_id() from app.integration_connections c
  where c.bank_ref is not null and c.account_id is not null and app.member_role(c.account_id) is not null
$$;
revoke all on function app.bank_bound() from public;
grant execute on function app.bank_bound() to ctrack_app;

-- Puts the accounts that are due into the worker's queue: twice a day. A function, because the worker can't see the list of people, and
-- nothing is read for somebody who is disabled.
create function app.queue_bank_reads() returns integer
language sql security definer set search_path = app, pg_temp as $$
  with due as (
    update app.integration_connections c set next_sync_at = now() + interval '12 hours'
    where c.next_sync_at <= now() and c.status in ('pending', 'active') and c.account_id is not null
      and exists (select 1 from app.users u where u.id = c.user_id and u.status = 'active')
    returning c.id),
  queued as (insert into app.jobs (kind, payload) select 'integration.sync', jsonb_build_object('connectionId', id) from due returning 1)
  select count(*)::integer from queued
$$;
revoke all on function app.queue_bank_reads() from public;
grant execute on function app.queue_bank_reads() to ctrack_worker;

-- Moves the opening balance so that the balance here is what the bank says. Only on one's own binding and as the account's owner.
create function app.match_bank_balance(p_connection uuid) returns boolean
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  c record;
  here bigint;
begin
  select x.account_id, x.bank_balance_minor into c from app.integration_connections x
  where x.id = p_connection and x.user_id = app.current_user_id() and x.bank_balance_minor is not null and app.member_role(x.account_id) = 'owner';
  if not found then return false; end if;
  perform 1 from app.accounts where id = c.account_id for update;
  select a.opening_minor + coalesce((select sum(m.minor) from (
      select case e.kind when 'income' then e.amount_minor else -e.amount_minor end as minor from app.entries e where e.account_id = a.id and e.occurred_on <= current_date
      union all select coalesce(e.to_amount_minor, e.amount_minor) from app.entries e where e.to_account_id = a.id and e.occurred_on <= current_date) m), 0)
    into here from app.accounts a where a.id = c.account_id;
  update app.accounts set opening_minor = opening_minor + c.bank_balance_minor - here where id = c.account_id;
  return true;
end
$$;
revoke all on function app.match_bank_balance(uuid) from public;
grant execute on function app.match_bank_balance(uuid) to ctrack_app, ctrack_worker;

-- As in 0040, and the day access to a bank ends.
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
  -- The day the bank wants to be asked again; row-level security leaves only one's own.
  select 'bank', (array_agg(c.id order by c.id))[1], c.consent_expires_at::date, c.bank_name, null, null, null, true
  from app.integration_connections c where c.bank_ref is not null and c.consent_expires_at::date between p_from and p_to group by c.consent_expires_at::date, c.bank_name
$$;
