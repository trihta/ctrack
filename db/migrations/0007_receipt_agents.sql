-- Local receipt agents: a program on a user's own computer that reads receipt photos with a
-- local model. It is paired to its owner's account, can be shared with a community, and is
-- chosen per user. The agent only ever sees the scans routed to it, never the ledger.

create table app.ocr_agents (
  id           uuid primary key default gen_random_uuid(),
  owner_id     uuid not null references app.users (id) on delete cascade,
  name         text not null,
  community_id uuid references app.communities (id) on delete set null,   -- also serves this community's members
  token_hash   bytea not null unique,                                    -- SHA-256 of the agent's secret token
  created_at   timestamptz not null default now(),
  last_seen_at timestamptz,
  version      text,
  revoked_at   timestamptz
);

-- One-time pairing codes, shown in the app and typed into the agent (valid 15 minutes).
create table app.ocr_agent_pairings (
  code_hash  bytea primary key,
  user_id    uuid not null references app.users (id) on delete cascade default app.current_user_id(),
  name       text,
  created_at timestamptz not null default now(),
  expires_at timestamptz not null default now() + interval '15 minutes',
  used_at    timestamptz,
  agent_id   uuid references app.ocr_agents (id) on delete set null
);

-- Per-user choice of receipt reader.
create table app.user_preferences (
  user_id          uuid primary key references app.users (id) on delete cascade default app.current_user_id(),
  receipt_reader   text not null default 'server' check (receipt_reader in ('server', 'agent')),
  receipt_agent_id uuid references app.ocr_agents (id) on delete set null
);

alter table app.receipt_scans
  add column agent_id uuid references app.ocr_agents (id) on delete set null,
  add column lease_until timestamptz;
create index receipt_scans_agent_idx on app.receipt_scans (agent_id, created_at) where status in ('pending', 'reading');

-- ---------- helpers ----------
-- May the current user send scans to this agent?
create function app.can_use_agent(p_agent uuid) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select exists (select 1 from app.ocr_agents a
                 where a.id = p_agent and a.revoked_at is null
                   and (a.owner_id = app.current_user_id()
                        or (a.community_id is not null and app.community_role(a.community_id) is not null)))
$$;

-- Does this agent (still) serve this user? Checked again when the agent claims a scan.
create function app.agent_serves_user(p_agent uuid, p_user uuid) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select exists (select 1 from app.ocr_agents a
                 where a.id = p_agent and a.revoked_at is null
                   and (a.owner_id = p_user
                        or (a.community_id is not null
                            and exists (select 1 from app.community_members m
                                        where m.community_id = a.community_id and m.user_id = p_user))))
$$;

-- Called by the API after a scan is uploaded: send it to the user's agent, or queue it for the server.
create function app.route_scan(p_scan uuid) returns text
language plpgsql as $$
declare
  v_reader text;
  v_agent uuid;
begin
  select receipt_reader, receipt_agent_id into v_reader, v_agent from app.user_preferences
  where user_id = app.current_user_id();
  if v_reader = 'agent' and v_agent is not null and app.can_use_agent(v_agent) then
    update app.receipt_scans set agent_id = v_agent where id = p_scan;
    return 'agent';
  end if;
  insert into app.jobs (kind, payload) values ('receipt.scan', jsonb_build_object('scanId', p_scan::text));
  return 'server';
end
$$;

-- ---------- agent protocol (the agent is not a user: these functions check its token instead) ----------
create function app.agent_pair(p_code_hash bytea, p_name text, p_token_hash bytea) returns uuid
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  p app.ocr_agent_pairings;
  v_agent uuid;
begin
  select * into p from app.ocr_agent_pairings
  where code_hash = p_code_hash and used_at is null and expires_at > now()
  for update;
  if not found then raise exception 'pairing code is invalid or expired' using errcode = '28000'; end if;

  insert into app.ocr_agents (owner_id, name, token_hash)
  values (p.user_id, coalesce(nullif(trim(p_name), ''), p.name, 'Receipt agent'), p_token_hash)
  returning id into v_agent;
  update app.ocr_agent_pairings set used_at = now(), agent_id = v_agent where code_hash = p_code_hash;

  -- The owner paired it to use it: switch their receipts to it (they can switch back).
  insert into app.user_preferences (user_id, receipt_reader, receipt_agent_id) values (p.user_id, 'agent', v_agent)
  on conflict (user_id) do update set receipt_reader = 'agent', receipt_agent_id = excluded.receipt_agent_id;
  return v_agent;
end
$$;

create function app.agent_authenticate(p_token_hash bytea, p_version text) returns uuid
language sql security definer set search_path = app, pg_temp as $$
  update app.ocr_agents set last_seen_at = now(), version = coalesce(p_version, version)
  where token_hash = p_token_hash and revoked_at is null
  returning id
$$;

-- Hands the agent its next scan (oldest first) with a 10-minute lease.
create function app.agent_claim(p_agent uuid)
returns table (r_scan_id uuid, r_content_type text, r_image bytea)
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  return query
  update app.receipt_scans s
  set status = 'reading', reader = 'agent', lease_until = now() + interval '10 minutes', error = null
  where s.id = (
      select x.id from app.receipt_scans x
      where x.agent_id = p_agent
        and (x.status = 'pending' or (x.status = 'reading' and x.lease_until < now()))
        and app.agent_serves_user(p_agent, x.created_by)
      order by x.created_at
      for update skip locked
      limit 1)
  returning s.id, s.content_type, s.image;
end
$$;

create function app.agent_submit(p_agent uuid, p_scan uuid, p_result jsonb, p_error text) returns boolean
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  update app.receipt_scans
  set status = case when p_error is null then 'read' else 'failed' end,
      result = case when p_error is null then p_result else result end,
      error = p_error,
      read_at = case when p_error is null then now() else read_at end,
      lease_until = null
  where id = p_scan and agent_id = p_agent and status = 'reading';
  return found;
end
$$;

-- ---------- row-level security ----------
alter table app.ocr_agents enable row level security;
alter table app.ocr_agent_pairings enable row level security;
alter table app.user_preferences enable row level security;

-- Owners manage their agents; community members see a shared agent so they can choose it.
create policy agents_select on app.ocr_agents for select to ctrack_app
  using (owner_id = app.current_user_id()
         or (community_id is not null and app.community_role(community_id) is not null));
create policy agents_update on app.ocr_agents for update to ctrack_app
  using (owner_id = app.current_user_id())
  with check (owner_id = app.current_user_id()
              and (community_id is null or app.community_role(community_id) in ('owner', 'admin', 'member')));
create policy agents_delete on app.ocr_agents for delete to ctrack_app using (owner_id = app.current_user_id());

create policy pairings_own on app.ocr_agent_pairings for all to ctrack_app
  using (user_id = app.current_user_id()) with check (user_id = app.current_user_id());

create policy preferences_own on app.user_preferences for all to ctrack_app
  using (user_id = app.current_user_id())
  with check (user_id = app.current_user_id() and (receipt_agent_id is null or app.can_use_agent(receipt_agent_id)));

grant select (id, owner_id, name, community_id, created_at, last_seen_at, version, revoked_at) on app.ocr_agents to ctrack_app;
grant update (name, community_id, revoked_at) on app.ocr_agents to ctrack_app;
grant delete on app.ocr_agents to ctrack_app;
grant select, insert, delete on app.ocr_agent_pairings to ctrack_app;
grant select, insert, update, delete on app.user_preferences to ctrack_app;

revoke execute on function app.can_use_agent(uuid), app.agent_serves_user(uuid, uuid), app.route_scan(uuid),
  app.agent_pair(bytea, text, bytea), app.agent_authenticate(bytea, text), app.agent_claim(uuid),
  app.agent_submit(uuid, uuid, jsonb, text) from public;
grant execute on function app.can_use_agent(uuid), app.agent_serves_user(uuid, uuid), app.route_scan(uuid),
  app.agent_pair(bytea, text, bytea), app.agent_authenticate(bytea, text), app.agent_claim(uuid),
  app.agent_submit(uuid, uuid, jsonb, text) to ctrack_app;
-- ctrack_admin: nothing.
