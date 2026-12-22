-- A user's own backups: a small program on their computer fetches a full copy of their data on a schedule.
-- The user sets folder, schedule and how much to keep in the app; the program reads that with every heartbeat.

create table app.backup_agents (
  id               uuid primary key default gen_random_uuid(),
  owner_id         uuid not null references app.users (id) on delete cascade,
  name             text not null,
  token_hash       bytea not null unique,                 -- SHA-256 of the program's secret token
  created_at       timestamptz not null default now(),
  revoked_at       timestamptz,
  -- settings, changed by the owner
  folder           text check (length(folder) between 1 and 400),
  every            text not null default 'day' check (every in ('day', 'week', 'month')),
  weekday          smallint not null default 7 check (weekday between 1 and 7),       -- 1 = Monday
  month_day        smallint not null default 1 check (month_day between 1 and 28),
  at_time          time not null default '03:00',         -- in the computer's own time
  keep_last        int not null default 14 check (keep_last between 3 and 365),
  keep_months      int not null default 12 check (keep_months between 0 and 120),     -- besides that, one per month
  paused           boolean not null default false,
  requested_at     timestamptz,                           -- "Back up now"
  -- reported by the program
  version          text,
  status           jsonb,
  last_heartbeat_at timestamptz
);
create index backup_agents_owner_idx on app.backup_agents (owner_id);

create table app.backup_agent_pairings (
  code_hash  bytea primary key,
  user_id    uuid not null references app.users (id) on delete cascade default app.current_user_id(),
  name       text,
  created_at timestamptz not null default now(),
  expires_at timestamptz not null default now() + interval '15 minutes',
  used_at    timestamptz
);

create table app.backup_runs (
  id        bigint generated always as identity primary key,
  agent_id  uuid not null references app.backup_agents (id) on delete cascade,
  at        timestamptz not null default now(),
  bytes     bigint check (bytes >= 0),
  copies    int check (copies >= 0),                      -- copies kept after this run
  error     text check (error in ('folder', 'space', 'network', 'checksum', 'other')),
  check ((error is null) = (bytes is not null))
);
create index backup_runs_agent_idx on app.backup_runs (agent_id, at desc);

-- ---------- the program's side: it is not a user, these functions check its token instead ----------
create function app.backup_agent_pair(p_code_hash bytea, p_name text, p_token_hash bytea) returns uuid
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  p app.backup_agent_pairings;
  v_agent uuid;
begin
  select * into p from app.backup_agent_pairings
  where code_hash = p_code_hash and used_at is null and expires_at > now()
  for update;
  if not found then raise exception 'pairing code is invalid or expired' using errcode = '28000'; end if;
  insert into app.backup_agents (owner_id, name, token_hash)
  values (p.user_id, left(coalesce(nullif(trim(p.name), ''), nullif(trim(p_name), ''), 'Backup'), 100), p_token_hash)
  returning id into v_agent;
  update app.backup_agent_pairings set used_at = now() where code_hash = p_code_hash;
  return v_agent;
end
$$;

-- Whose data this token may fetch. Nothing for a revoked program or an account that isn't active.
create function app.backup_agent_authenticate(p_token_hash bytea)
returns table (r_agent uuid, r_owner uuid)
language sql stable security definer set search_path = app, pg_temp as $$
  select a.id, a.owner_id from app.backup_agents a join app.users u on u.id = a.owner_id
  where a.token_hash = p_token_hash and a.revoked_at is null and u.status = 'active'
$$;

create function app.backup_agent_heartbeat(p_agent uuid, p_version text, p_status jsonb) returns jsonb
language sql security definer set search_path = app, pg_temp as $$
  update app.backup_agents
  set status = p_status, version = coalesce(p_version, version), last_heartbeat_at = now()
  where id = p_agent and revoked_at is null
  returning jsonb_build_object('folder', folder, 'every', every, 'weekday', weekday, 'monthDay', month_day, 'at', to_char(at_time, 'HH24:MI'),
                               'keepLast', keep_last, 'keepMonths', keep_months, 'paused', paused, 'requestedAt', requested_at)
$$;

create function app.backup_agent_report(p_agent uuid, p_bytes bigint, p_copies int, p_error text) returns void
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  insert into app.backup_runs (agent_id, bytes, copies, error) values (p_agent, case when p_error is null then p_bytes end, p_copies, p_error);
  delete from app.backup_runs where agent_id = p_agent
    and id not in (select id from app.backup_runs where agent_id = p_agent order by id desc limit 200);
end
$$;

-- ---------- row-level security: only the owner, and never the token ----------
alter table app.backup_agents enable row level security;
alter table app.backup_agent_pairings enable row level security;
alter table app.backup_runs enable row level security;

create policy backup_agents_select on app.backup_agents for select to ctrack_app using (owner_id = app.current_user_id());
create policy backup_agents_update on app.backup_agents for update to ctrack_app
  using (owner_id = app.current_user_id()) with check (owner_id = app.current_user_id());
create policy backup_pairings_own on app.backup_agent_pairings for all to ctrack_app
  using (user_id = app.current_user_id()) with check (user_id = app.current_user_id());
create policy backup_runs_select on app.backup_runs for select to ctrack_app
  using (exists (select 1 from app.backup_agents a where a.id = agent_id and a.owner_id = app.current_user_id()));

grant select (id, owner_id, name, created_at, revoked_at, folder, every, weekday, month_day, at_time, keep_last, keep_months, paused, requested_at,
              version, status, last_heartbeat_at) on app.backup_agents to ctrack_app;
grant update (name, revoked_at, folder, every, weekday, month_day, at_time, keep_last, keep_months, paused, requested_at) on app.backup_agents to ctrack_app;
grant select, insert, delete on app.backup_agent_pairings to ctrack_app;
grant select on app.backup_runs to ctrack_app;

revoke execute on function app.backup_agent_pair(bytea, text, bytea), app.backup_agent_authenticate(bytea),
  app.backup_agent_heartbeat(uuid, text, jsonb), app.backup_agent_report(uuid, bigint, int, text) from public;
grant execute on function app.backup_agent_pair(bytea, text, bytea), app.backup_agent_authenticate(bytea),
  app.backup_agent_heartbeat(uuid, text, jsonb), app.backup_agent_report(uuid, bigint, int, text) to ctrack_app;
-- ctrack_admin: nothing.
