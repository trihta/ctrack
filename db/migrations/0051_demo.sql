-- A demo server (docs/demo.md): everybody who looks at it gets an account of their own with made-up data, which is deleted after a while.
-- Only for a server where nobody keeps real data: demo_start refuses as soon as anybody else has an account there, and demo_clear only
-- ever finds accounts that demo_start has made.

create function app.demo_start(p_name text) returns uuid
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  v_user uuid;
begin
  perform pg_advisory_xact_lock(hashtext('ctrack demo'));
  if exists (select 1 from app.users u where u.status <> 'deleted' and not exists (select 1 from app.user_identities i where i.user_id = u.id and i.provider = 'demo')) then
    raise exception 'people have accounts here' using errcode = '42501';
  end if;
  if (select count(*) from app.user_identities where provider = 'demo') >= 300 then raise exception 'too many visitors' using errcode = '53400'; end if;
  v_user := gen_random_uuid();
  insert into app.users (id, email, display_name) values (v_user, 'demo-' || left(v_user::text, 8) || '@example.invalid', left(p_name, 100));
  insert into app.user_identities (provider, subject, user_id) values ('demo', v_user::text, v_user);
  return v_user;
end
$$;

-- When the signed-in person's demo account was made; null for everybody else.
create function app.demo_since() returns timestamptz
language sql stable security definer set search_path = app, pg_temp as $$
  select created_at from app.user_identities where provider = 'demo' and user_id = app.current_user_id()
$$;

-- Deletes the demo accounts older than so many minutes. One that can't be deleted doesn't keep the others: r_left counts those, r_why is the last error code, which holds nothing anybody typed.
create function app.demo_clear(p_minutes int, out r_gone int, out r_left int, out r_why text)
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  v_user uuid;
  v_before text := current_setting('app.user_id', true);
begin
  r_gone := 0; r_left := 0;
  for v_user in select user_id from app.user_identities where provider = 'demo' and created_at < now() - make_interval(mins => p_minutes) order by created_at limit 100 loop
    begin
      perform set_config('app.user_id', v_user::text, true);
      perform app.delete_my_account();
      r_gone := r_gone + 1;
    exception when others then
      r_left := r_left + 1; r_why := sqlstate;
    end;
  end loop;
  perform set_config('app.user_id', coalesce(v_before, ''), true);
end
$$;

revoke all on function app.demo_start(text), app.demo_since(), app.demo_clear(int) from public;
grant execute on function app.demo_start(text), app.demo_since(), app.demo_clear(int) to ctrack_app;
