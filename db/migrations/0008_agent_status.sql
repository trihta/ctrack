-- Receipt agents: settings managed in the app and pulled by the agent, a heartbeat with the
-- agent's status, and timing data for metrics shown to the people who use the agent.

alter table app.ocr_agents
  add column settings jsonb not null default '{}',      -- owner-editable; see AgentEndpoints for allowed keys and ranges
  add column settings_version int not null default 1,
  add column status jsonb,                               -- last heartbeat: state, os, cpu, memory, model, counters
  add column last_heartbeat_at timestamptz;

alter table app.receipt_scans add column claimed_at timestamptz;

-- A paused agent receives nothing new: uploads go to the server's reader instead.
create or replace function app.can_use_agent(p_agent uuid) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select exists (select 1 from app.ocr_agents a
                 where a.id = p_agent and a.revoked_at is null
                   and coalesce((a.settings ->> 'paused')::boolean, false) = false
                   and (a.owner_id = app.current_user_id()
                        or (a.community_id is not null and app.community_role(a.community_id) is not null)))
$$;

-- Same as 0007, plus: a paused agent gets no work, and the claim time is recorded for metrics.
create or replace function app.agent_claim(p_agent uuid)
returns table (r_scan_id uuid, r_content_type text, r_image bytea)
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  if exists (select 1 from app.ocr_agents where id = p_agent and coalesce((settings ->> 'paused')::boolean, false)) then
    return;
  end if;
  return query
  update app.receipt_scans s
  set status = 'reading', reader = 'agent', lease_until = now() + interval '10 minutes', error = null, claimed_at = now()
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

-- The agent reports its status and receives its current settings.
create function app.agent_heartbeat(p_agent uuid, p_status jsonb)
returns table (r_settings jsonb, r_settings_version int)
language sql security definer set search_path = app, pg_temp as $$
  update app.ocr_agents
  set status = p_status, last_heartbeat_at = now(), last_seen_at = now()
  where id = p_agent and revoked_at is null
  returning settings, settings_version
$$;

-- Queue and throughput for an agent the current user can see (owner or community member).
create function app.agent_stats(p_agent uuid)
returns table (pending bigint, reading bigint, read_24h bigint, failed_24h bigint, read_7d bigint, failed_7d bigint,
               avg_seconds_7d numeric, last_read_at timestamptz)
language sql stable security definer set search_path = app, pg_temp as $$
  select count(*) filter (where s.status = 'pending'),
         count(*) filter (where s.status = 'reading'),
         count(*) filter (where s.status in ('read', 'applied') and s.read_at > now() - interval '24 hours'),
         count(*) filter (where s.status = 'failed' and s.created_at > now() - interval '24 hours'),
         count(*) filter (where s.status in ('read', 'applied') and s.read_at > now() - interval '7 days'),
         count(*) filter (where s.status = 'failed' and s.created_at > now() - interval '7 days'),
         round(avg(extract(epoch from (s.read_at - s.claimed_at)))
               filter (where s.read_at > now() - interval '7 days' and s.claimed_at is not null), 1),
         max(s.read_at)
  from app.receipt_scans s
  where s.agent_id = p_agent
    and exists (select 1 from app.ocr_agents a
                where a.id = p_agent
                  and (a.owner_id = app.current_user_id()
                       or (a.community_id is not null and app.community_role(a.community_id) is not null)))
$$;

grant select (settings, settings_version, status, last_heartbeat_at) on app.ocr_agents to ctrack_app;
grant update (settings, settings_version) on app.ocr_agents to ctrack_app;
revoke execute on function app.agent_heartbeat(uuid, jsonb), app.agent_stats(uuid) from public;
grant execute on function app.agent_heartbeat(uuid, jsonb), app.agent_stats(uuid) to ctrack_app;
-- ctrack_admin: nothing.
