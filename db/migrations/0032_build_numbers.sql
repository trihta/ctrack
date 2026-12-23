-- Admin console, Versions: how many computers run which build of a program. Sums only: no names, no owners, no times.
-- ctrack_admin still has no grant on ocr_agents and sees no user's backup program.

create function app.agent_builds() returns table (r_agent text, r_version text, r_computers bigint)
language sql stable security definer set search_path = app, pg_temp as $$
  -- What a program calls itself is its own text: anything that doesn't look like a version is not shown.
  select a.agent, case when a.version ~ '^(dev|[0-9]{1,6}([.][0-9]{1,6}){0,3})$' then a.version end, count(*)
  from (select 'ocr-agent' as agent, version, last_seen_at as seen from app.ocr_agents where revoked_at is null
        union all
        select 'backup-agent', version, last_heartbeat_at from app.backup_agents where revoked_at is null) a
  where a.seen > now() - interval '30 days'
  group by 1, 2
$$;

revoke execute on function app.agent_builds() from public;
grant execute on function app.agent_builds() to ctrack_admin;
