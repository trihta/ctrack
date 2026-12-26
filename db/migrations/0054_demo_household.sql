-- The demo (0051_demo.sql) shows sharing too: each visitor gets a second made-up person who lives in the same household. That person has
-- no session and no way to sign in, and goes together with the visitor.

-- Made for the visitor who asks, once. Nobody else gets one: only demo_start makes accounts of the provider 'demo'.
create function app.demo_companion(p_name text) returns uuid
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  me uuid := app.current_user_id();
  v_since timestamptz;
  v_user uuid := gen_random_uuid();
begin
  select created_at into v_since from app.user_identities where provider = 'demo' and user_id = me and subject = me::text for update;
  if not found or exists (select 1 from app.user_identities where provider = 'demo' and subject = 'with:' || me) then raise exception 'not allowed' using errcode = '42501'; end if;
  -- The address is confirmed so that an invitation to the household can be accepted; nothing can ever be sent there.
  insert into app.users (id, email, display_name, email_verified) values (v_user, 'demo-' || v_user || '@example.invalid', left(p_name, 100), true);
  insert into app.user_identities (provider, subject, user_id, created_at) values ('demo', 'with:' || me, v_user, v_since);
  return v_user;
end
$$;

create or replace function app.demo_start(p_name text) returns uuid
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  v_user uuid;
begin
  perform pg_advisory_xact_lock(hashtext('ctrack demo'));
  if exists (select 1 from app.users u where u.status <> 'deleted' and not exists (select 1 from app.user_identities i where i.user_id = u.id and i.provider = 'demo')) then
    raise exception 'people have accounts here' using errcode = '42501';
  end if;
  if (select count(*) from app.user_identities where provider = 'demo' and subject not like 'with:%') >= 300 then raise exception 'too many visitors' using errcode = '53400'; end if;
  v_user := gen_random_uuid();
  insert into app.users (id, email, display_name) values (v_user, 'demo-' || left(v_user::text, 8) || '@example.invalid', left(p_name, 100));
  insert into app.user_identities (provider, subject, user_id) values ('demo', v_user::text, v_user);
  return v_user;
end
$$;

-- As before, but the second person goes first, because a visitor who still shares a household would have to pass it on. While the visitor's
-- account had entries of that person, the row of the person had to stay; afterwards it goes as well. r_gone counts visitors.
create or replace function app.demo_clear(p_minutes int, out r_gone int, out r_left int, out r_why text)
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  v record;
  v_before text := current_setting('app.user_id', true);
begin
  r_gone := 0; r_left := 0;
  for v in select i.user_id, i.subject like 'with:%' as alone, s.user_id as second from app.user_identities i
             left join app.user_identities s on s.provider = 'demo' and s.subject = 'with:' || i.user_id
           where i.provider = 'demo' and i.created_at < now() - make_interval(mins => p_minutes)
             and (i.subject not like 'with:%' or not exists (select 1 from app.user_identities o where o.provider = 'demo' and 'with:' || o.user_id = i.subject))
           order by i.created_at limit 100 loop
    begin
      if v.second is not null then
        perform set_config('app.user_id', v.second::text, true);
        perform app.delete_my_account();
      end if;
      perform set_config('app.user_id', v.user_id::text, true);
      perform app.delete_my_account();
      delete from app.users where id = v.second;
      if not v.alone then r_gone := r_gone + 1; end if;
    exception when others then
      r_left := r_left + 1; r_why := sqlstate;
    end;
  end loop;
  perform set_config('app.user_id', coalesce(v_before, ''), true);
end
$$;

revoke all on function app.demo_companion(text) from public;
grant execute on function app.demo_companion(text) to ctrack_app;
