-- What a plugin like the bank needs (docs/plugins.md): real accounts bound to accounts here, storage of its own, and running on one's own computer.

-- ---------- where it runs ----------
alter table app.plugin_people add column runs text not null default 'server' check (runs in ('server', 'computer'));
grant insert (runs), update (runs) on app.plugin_people to ctrack_app;

-- ---------- storage of its own ----------
-- The person's part of what opens a plugin's box, and the box's number. The plugin has the box and the other part. So nobody can open one alone, and
-- when this row goes, what the plugin has is noise. In no copy a person downloads. ctrack_admin: nothing.
create table app.plugin_boxes (
  user_id uuid not null default app.current_user_id() references app.users (id) on delete cascade,
  plugin  text not null references app.plugins (id) on delete cascade,
  box     uuid not null unique default gen_random_uuid(),
  part    bytea not null check (octet_length(part) = 32),
  primary key (user_id, plugin)
);
create index plugin_boxes_plugin_idx on app.plugin_boxes (plugin);

-- ---------- a person's own computer ----------
-- First a code to pair with, then the program's token; only their hashes.
create table app.plugin_computers (
  user_id         uuid not null default app.current_user_id() references app.users (id) on delete cascade,
  plugin          text not null references app.plugins (id) on delete cascade,
  code_hash       bytea unique,
  code_expires_at timestamptz,
  token_hash      bytea unique check (octet_length(token_hash) = 32),
  name            text constraint plugin_computers_name_length check (length(name) <= 100),
  version         text constraint plugin_computers_version_length check (length(version) <= 40),
  paired_at       timestamptz,
  last_seen_at    timestamptz,
  primary key (user_id, plugin)
);
create index plugin_computers_plugin_idx on app.plugin_computers (plugin);

-- A question for that computer and its answer, for as long as somebody waits for it. Deleted when it is read.
create table app.plugin_questions (
  id       uuid primary key default gen_random_uuid(),
  user_id  uuid not null default app.current_user_id() references app.users (id) on delete cascade,
  plugin   text not null references app.plugins (id) on delete cascade,
  ask      jsonb not null constraint plugin_questions_ask_length check (octet_length(ask::text) <= 30000000),
  asked_at timestamptz not null default now(),
  taken_at timestamptz,
  answered boolean not null default false,
  answer   text constraint plugin_questions_answer_length check (octet_length(answer) <= 20000000)
);
create index plugin_questions_waiting_idx on app.plugin_questions (user_id, plugin, asked_at) where taken_at is null;

alter table app.plugin_boxes enable row level security;
alter table app.plugin_computers enable row level security;
alter table app.plugin_questions enable row level security;
create policy plugin_boxes_own on app.plugin_boxes to ctrack_app, ctrack_worker using (user_id = app.current_user_id()) with check (user_id = app.current_user_id());
create policy plugin_computers_own on app.plugin_computers to ctrack_app, ctrack_worker using (user_id = app.current_user_id()) with check (user_id = app.current_user_id());
create policy plugin_questions_own on app.plugin_questions to ctrack_app, ctrack_worker using (user_id = app.current_user_id()) with check (user_id = app.current_user_id());
grant select, insert (plugin, part), delete on app.plugin_boxes to ctrack_app;
grant select on app.plugin_boxes to ctrack_worker;
grant select (user_id, plugin, code_expires_at, name, version, paired_at, last_seen_at), insert (plugin, code_hash, code_expires_at, name), delete on app.plugin_computers to ctrack_app;
grant select (user_id, plugin, paired_at, last_seen_at) on app.plugin_computers to ctrack_worker;
grant select, insert (plugin, ask), delete on app.plugin_questions to ctrack_app, ctrack_worker;

-- The program on the computer is not a user: these functions check its token instead.
create function app.plugin_computer_pair(p_code bytea, p_token bytea, p_name text, p_plugin text) returns boolean
language sql security definer set search_path = app, pg_temp as $$
  update app.plugin_computers a set token_hash = p_token, code_hash = null, code_expires_at = null, paired_at = now(), name = coalesce(nullif(trim(a.name), ''), left(nullif(trim(p_name), ''), 100), 'Computer')
  where a.code_hash = p_code and a.plugin = p_plugin and a.code_expires_at > now() and a.token_hash is null and exists (select 1 from app.users u where u.id = a.user_id and u.status = 'active')
  returning true
$$;

-- Which plugin this program is; active is false while the account, or the plugin for everybody or for this person, is switched off. No row: disconnected
-- for good. What waited for the computer is read as soon as it is back.
create function app.plugin_computer_seen(p_token bytea, p_version text) returns table (r_plugin text, r_active boolean)
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  c record;
  ok boolean;
begin
  update app.plugin_computers a set last_seen_at = now(), version = coalesce(p_version, a.version) where a.token_hash = p_token returning a.user_id, a.plugin into c;
  if not found then return; end if;
  ok := exists (select 1 from app.users u join app.plugin_people m on m.user_id = u.id and m.plugin = c.plugin join app.plugins p on p.id = m.plugin and p.state = 'on' where u.id = c.user_id and u.status = 'active');
  if ok then
    update app.integration_connections i set next_sync_at = now(), last_error = null where i.user_id = c.user_id and i.plugin = c.plugin and i.last_error = 'away' and i.next_sync_at is not null;
  end if;
  delete from app.plugin_questions q where q.asked_at < now() - interval '15 minutes';
  return query select c.plugin, ok;
end
$$;

create function app.plugin_computer_next(p_token bytea) returns table (r_id uuid, r_ask text)
language sql security definer set search_path = app, pg_temp as $$
  update app.plugin_questions q set taken_at = now()
  where q.id = (select w.id from app.plugin_questions w join app.plugin_computers a on a.user_id = w.user_id and a.plugin = w.plugin
                where a.token_hash = p_token and w.taken_at is null and w.asked_at > now() - interval '5 minutes' order by w.asked_at for update of w skip locked limit 1)
  returning q.id, q.ask::text
$$;

create function app.plugin_computer_answer(p_token bytea, p_id uuid, p_answer text) returns boolean
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  update app.plugin_questions q set answered = true, answer = p_answer from app.plugin_computers a
  where q.id = p_id and q.user_id = a.user_id and q.plugin = a.plugin and a.token_hash = p_token and q.taken_at is not null and not q.answered;
  return found;
end
$$;
revoke all on function app.plugin_computer_pair(bytea, bytea, text, text), app.plugin_computer_seen(bytea, text), app.plugin_computer_next(bytea), app.plugin_computer_answer(bytea, uuid, text) from public;
grant execute on function app.plugin_computer_pair(bytea, bytea, text, text), app.plugin_computer_seen(bytea, text), app.plugin_computer_next(bytea), app.plugin_computer_answer(bytea, uuid, text) to ctrack_app;

-- ---------- sources: real accounts a plugin can read, each bound to one account here ----------
-- account_id is empty until the person has bound it. ctrack_admin reads only the columns it was given in 0003: that there is a connection and how it is
-- doing, not at which bank.
alter table app.integration_connections
  add column plugin                text references app.plugins (id) on delete cascade,
  add column source_ref            text,        -- the plugin's own name for it, the same after every renewal
  add column source_name           text,        -- the bank
  add column source_number         text,        -- the account number shortened
  add column source_currency       text,
  add column import_from           date,
  add column next_sync_at          timestamptz, -- when the worker reads it next; null: not by itself
  add column source_balance_minor  bigint,      -- what the source said, booked payments only
  add column source_balance_at     timestamptz,
  add column match_balance         boolean not null default false, -- set the opening balance once so that both say the same
  add constraint integration_connections_source_length check (length(source_ref) <= 300 and length(source_name) <= 200 and length(source_number) <= 60 and length(source_currency) <= 3),
  add constraint integration_connections_source check ((plugin is null) = (source_ref is null) and (plugin is null or source_name is not null));
create unique index integration_connections_source_idx on app.integration_connections (user_id, plugin, source_ref) where plugin is not null;
-- One real account and one here: two people who both have a joint account at the bank would enter every payment twice.
create unique index integration_connections_bound_idx on app.integration_connections (account_id) where plugin is not null;
create index integration_connections_next_idx on app.integration_connections (next_sync_at) where next_sync_at is not null;
create index integration_connections_plugin_idx on app.integration_connections (plugin) where plugin is not null;

-- What has been entered needs no second copy: the lines keep their reference only (src/Ctrack.Worker/Integrations.cs).
update app.import_staging set payload = null where status <> 'new';

-- Whether an account gets its payments from a source, for everybody who sees the account: nobody else should enter them by hand or bind it too.
create function app.source_bound() returns table (r_account uuid, r_mine boolean)
language sql stable security definer set search_path = app, pg_temp as $$
  select c.account_id, c.user_id = app.current_user_id() from app.integration_connections c
  where c.plugin is not null and c.account_id is not null and app.member_role(c.account_id) is not null
$$;
revoke all on function app.source_bound() from public;
grant execute on function app.source_bound() to ctrack_app;

-- Puts the sources that are due into the worker's queue: twice a day. A function, because the worker can't see the list of people. Nothing is read
-- for somebody who is disabled, or while the plugin is switched off or isn't allowed to enter payments.
create function app.queue_source_reads() returns integer
language sql security definer set search_path = app, pg_temp as $$
  with due as (
    update app.integration_connections c set next_sync_at = now() + interval '12 hours'
    where c.plugin is not null and c.next_sync_at <= now() and c.status in ('pending', 'active') and c.account_id is not null
      and exists (select 1 from app.users u join app.plugin_people m on m.user_id = u.id join app.plugins p on p.id = m.plugin and p.state = 'on'
                  where u.id = c.user_id and u.status = 'active' and m.plugin = c.plugin and 'add:entries' = any (m.allowed))
    returning c.id),
  queued as (insert into app.jobs (kind, payload) select 'integration.sync', jsonb_build_object('connectionId', id) from due returning 1)
  select count(*)::integer from queued
$$;
revoke all on function app.queue_source_reads() from public;
grant execute on function app.queue_source_reads() to ctrack_worker;

-- Moves the opening balance so that the balance here is what the source says. Only on one's own binding and as the account's owner.
create function app.match_source_balance(p_connection uuid) returns boolean
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  c record;
  here bigint;
begin
  select x.account_id, x.source_balance_minor into c from app.integration_connections x
  where x.id = p_connection and x.user_id = app.current_user_id() and x.source_balance_minor is not null and app.member_role(x.account_id) = 'owner';
  if not found then return false; end if;
  perform 1 from app.accounts where id = c.account_id for update;
  select a.opening_minor + coalesce((select sum(m.minor) from (
      select case e.kind when 'income' then e.amount_minor else -e.amount_minor end as minor from app.entries e where e.account_id = a.id and e.occurred_on <= current_date
      union all select coalesce(e.to_amount_minor, e.amount_minor) from app.entries e where e.to_account_id = a.id and e.occurred_on <= current_date) m), 0)
    into here from app.accounts a where a.id = c.account_id;
  update app.accounts set opening_minor = opening_minor + c.source_balance_minor - here where id = c.account_id;
  return true;
end
$$;
revoke all on function app.match_source_balance(uuid) from public;
grant execute on function app.match_source_balance(uuid) to ctrack_app, ctrack_worker;

-- As in 0032, with the programs that hold a plugin on somebody's computer: the bank's is Agent - Bank.
create or replace function app.agent_builds() returns table (r_agent text, r_version text, r_computers bigint)
language sql stable security definer set search_path = app, pg_temp as $$
  -- What a program calls itself is its own text: anything that doesn't look like a version is not shown.
  select a.agent, case when a.version ~ '^(dev|[0-9]{1,6}([.][0-9]{1,6}){0,3})$' then a.version end, count(*)
  from (select 'ocr-agent' as agent, version, last_seen_at as seen from app.ocr_agents where revoked_at is null
        union all
        select 'backup-agent', version, last_heartbeat_at from app.backup_agents where revoked_at is null
        union all
        select plugin || '-agent', version, last_seen_at from app.plugin_computers where token_hash is not null) a
  where a.seen > now() - interval '30 days'
  group by 1, 2
$$;

-- As in 0042, and the day the access to a source ends.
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
  union all
  -- The day a source wants to be allowed again; row-level security leaves only one's own.
  select 'source', (array_agg(c.id order by c.id))[1], c.consent_expires_at::date, c.source_name, null, null, null, true
  from app.integration_connections c where c.plugin is not null and c.account_id is not null and c.consent_expires_at::date between p_from and p_to group by c.consent_expires_at::date, c.source_name
$$;
