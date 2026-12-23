-- Admin console › Database: what the database is doing now, and stopping one query that is stuck. No new tables.
-- ctrack_admin gets no view of anyone's contents: the text of a query arrives without its values, and only the functions
-- below may look at other roles' connections. They belong to the schema's owner, who sees the connections of ctrack_app and
-- ctrack_worker once it is a member of both (deploy/postgres/init-roles.sh, or the backup service on servers from before).
-- Without that they still work, but say less.

-- What a query looks like, without anything that could be somebody's: every value becomes "?".
-- Two nets, in case one has a hole. First everything that is written as a value goes; the text ends where quoting gets
-- complicated (comments, backslashes, dollar quotes, quoted names). Then every word that is neither SQL nor a name in this
-- schema goes too.
create function app.query_shape(p_query text) returns text
language plpgsql stable set search_path = pg_catalog, pg_temp as $$
declare
  v_rest text := left(p_query, 4000);
  v_out  text := '';
  v_piece text;
begin
  v_rest := regexp_replace(v_rest, '(\\|--|/\*|"|\$(?!\d)).*$', ' ...');
  v_rest := regexp_replace(v_rest, '''([^'']|'''')*(''|$)', ' ? ', 'g');
  v_rest := regexp_replace(v_rest, '\$\d+', '?', 'g');
  v_rest := regexp_replace(v_rest, '\s+', ' ', 'g');
  -- Words (anything but ASCII punctuation and spaces) one by one, and what stands between them as it is.
  for v_piece in select m[1] from regexp_matches(v_rest, '([^\s!-/:-@\[-\^`{-~]+|[\s!-/:-@\[-\^`{-~]+)', 'g') m loop
    if v_piece ~ '^[\s!-/:-@\[-\^`{-~]' or v_piece ~ '^[a-zA-Z]$'
       or exists (select 1 from pg_get_keywords() k where k.word = lower(v_piece))
       or exists (select 1 from pg_class c where c.relnamespace = 'app'::regnamespace and c.relname = lower(v_piece))
       or exists (select 1 from pg_attribute a join pg_class c on c.oid = a.attrelid where c.relnamespace = 'app'::regnamespace and a.attname = lower(v_piece))
       or exists (select 1 from pg_proc p where p.pronamespace in ('app'::regnamespace, 'pg_catalog'::regnamespace) and p.proname = lower(v_piece))
       or lower(v_piece) = 'app' then
      v_out := v_out || v_piece;
    else
      v_out := v_out || '?';
    end if;
    exit when length(v_out) > 300;
  end loop;
  return case when length(v_out) > 300 then left(v_out, 300) || ' ...' else btrim(v_out) end;
end
$$;

-- The connections to this database. r_state and what follows from it are null where the owner may not look (the superuser's).
create function app.database_activity()
returns table (r_pid int, r_role text, r_state text, r_started bigint, r_seconds int, r_wait text, r_blocked_by int[], r_query text, r_can_cancel boolean)
language sql stable security definer set search_path = pg_catalog, pg_temp as $$
  select a.pid, coalesce(a.usename::text, '-'), a.state,
    (extract(epoch from a.query_start) * 1000000)::bigint,
    case when a.state is not null then greatest(0, extract(epoch from clock_timestamp() - case when a.state = 'active' then a.query_start else a.state_change end))::int end,
    case when a.state = 'active' then a.wait_event_type end,
    case when exists (select 1 from pg_locks l where l.pid = a.pid and not l.granted) then pg_blocking_pids(a.pid) end,
    case when a.state is not null and a.state <> 'idle' then app.query_shape(a.query) end,
    a.state = 'active' and a.usename in ('ctrack_app', 'ctrack_worker') and a.query_start < clock_timestamp() - interval '5 seconds'
  from pg_stat_activity a
  where a.datname = current_database() and a.pid <> pg_backend_pid()
$$;

-- Stops one query of the app or the worker, never another role's: the same one the admin saw, still running after 5 seconds.
-- The connection stays; the change it was making is undone, as after any error.
create function app.cancel_query(p_pid int, p_started bigint) returns boolean
language sql volatile security definer set search_path = pg_catalog, pg_temp as $$
  select coalesce((
    select pg_cancel_backend(a.pid) from pg_stat_activity a
    where a.pid = p_pid and a.datname = current_database() and a.usename in ('ctrack_app', 'ctrack_worker') and a.state = 'active'
      and (extract(epoch from a.query_start) * 1000000)::bigint = p_started and a.query_start < clock_timestamp() - interval '5 seconds'
  ), false)
$$;

revoke execute on function app.query_shape(text), app.database_activity(), app.cancel_query(int, bigint) from public;
grant execute on function app.database_activity(), app.cancel_query(int, bigint) to ctrack_admin;

-- Which migrations have run: file names and times. The migrator makes this table before any migration.
do $$ begin
  if to_regclass('public.schema_migrations') is not null then grant select on public.schema_migrations to ctrack_admin; end if;
end $$;
