-- The person's whole account goes: their data as in app.reset_my_data, their way in, settings, agents, memberships, name and address.
-- What they entered on other people's and communities' accounts belongs to those and stays, by "Deleted user": for that an empty row of
-- app.users is kept, only when something still points to it.
alter table app.users drop constraint users_status_check;
alter table app.users add constraint users_status_check check (status in ('active', 'disabled', 'deleted'));

-- Communities the person owns with others in them: these are passed on or deleted first.
create function app.communities_to_pass_on() returns table (id uuid, name text)
language sql stable security definer set search_path = app, pg_temp as $$
  select c.id, c.name from app.communities c join app.community_members m on m.community_id = c.id and m.user_id = app.current_user_id() and m.role = 'owner'
  where exists (select 1 from app.community_members o where o.community_id = c.id and o.user_id <> m.user_id) order by c.name
$$;

create function app.delete_my_account() returns void
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  me uuid := app.current_user_id();
  mail text;
  c uuid;
  t text[];
begin
  if me is null then raise exception 'not allowed' using errcode = '42501'; end if;
  -- One at a time with whoever joins one of these communities right now.
  perform 1 from app.communities where id in (select community_id from app.community_members where user_id = me and role = 'owner') order by id for update;
  if exists (select 1 from app.communities_to_pass_on()) then raise exception 'communities to pass on' using errcode = 'P0001'; end if;
  select email into mail from app.users where id = me for update;

  perform app.reset_my_data();
  for c in select community_id from app.community_members where user_id = me and role = 'owner' loop perform app.delete_community(c); end loop;
  delete from app.community_members where user_id = me;
  delete from app.account_members where user_id = me;
  -- Revoked first: photos waiting for an agent stop then, and never go to another reader by themselves.
  update app.ocr_agents set revoked_at = now() where owner_id = me and revoked_at is null;
  delete from app.community_invites where invited_by = me or (lower(email) = lower(mail) and (select email_verified from app.users where id = me));
  delete from app.sign_in_links where user_id = me or (used_at is not null and lower(email) = lower(mail));

  -- Everything that would go along with the person's row, also when the row has to stay.
  for t in select array[format('%s', k.conrelid::regclass), a.attname::text] from pg_constraint k join pg_attribute a on a.attrelid = k.conrelid and a.attnum = k.conkey[1]
           where k.confrelid = 'app.users'::regclass and k.contype = 'f' and k.confdeltype = 'c' loop
    execute format('delete from %s where %I = $1', t[1], t[2]) using me;
  end loop;
  begin
    delete from app.users where id = me;
  exception when foreign_key_violation then
    update app.users set status = 'deleted', email = '', display_name = 'Deleted user', email_verified = false, email_from = null, last_seen_at = null,
      public_key = null, wrapped_private_key = null where id = me;
  end;
end
$$;
revoke all on function app.communities_to_pass_on(), app.delete_my_account() from public;
grant execute on function app.communities_to_pass_on(), app.delete_my_account() to ctrack_app;
