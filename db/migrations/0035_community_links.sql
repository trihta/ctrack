-- Invitations to a community by link, for people whose address no provider has confirmed (docs/sharing.md). The one who makes the link sends
-- it. It lets somebody who has an account here join; it makes no account. ctrack_admin and ctrack_worker: nothing.
create table app.community_links (
  id           uuid primary key default gen_random_uuid(),
  token_hash   bytea not null unique check (octet_length(token_hash) = 32),
  community_id uuid not null references app.communities (id) on delete cascade,
  role         text not null check (role in ('admin', 'member', 'viewer')),
  made_by      uuid not null references app.users (id) on delete cascade,
  created_at   timestamptz not null default now(),
  expires_at   timestamptz not null default now() + interval '7 days',
  opened_at    timestamptz,      -- by somebody who could join: an hour is left from then on, as with the links for signing in
  used_at      timestamptz,
  withdrawn_at timestamptz
);
create index community_links_community_idx on app.community_links (community_id);
create index community_links_made_by_idx on app.community_links (made_by);

-- Whether it still lets somebody in. That includes that its maker may still invite, which is asked every time.
create function app.community_link_good(l app.community_links) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select l.used_at is null and l.withdrawn_at is null and l.expires_at > now() and (l.opened_at is null or l.opened_at > now() - interval '1 hour')
    and exists (select 1 from app.community_members m join app.users u on u.id = m.user_id
                where m.community_id = l.community_id and m.user_id = l.made_by and m.role in ('owner', 'admin') and u.status = 'active')
$$;

alter table app.community_links enable row level security;
create policy community_links_select on app.community_links for select to ctrack_app using (app.community_role(community_id) in ('owner', 'admin'));
grant select (id, community_id, role, made_by, created_at, expires_at, opened_at, used_at, withdrawn_at) on app.community_links to ctrack_app;

-- Who may invite may make one, for the roles an invitation by address can have; at most ten open ones per community.
create function app.community_link_make(p_community uuid, p_role text, p_hash bytea) returns uuid
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  v_id uuid;
begin
  perform 1 from app.communities where id = p_community for update; -- counts right, also for two at once
  if coalesce(app.community_role(p_community) in ('owner', 'admin'), false) is not true then raise exception 'not allowed' using errcode = '42501'; end if;
  if (select count(*) from app.community_links l where l.community_id = p_community and app.community_link_good(l)) >= 10 then
    raise exception 'There are ten open links already. Withdraw one first.' using errcode = '22023';
  end if;
  delete from app.community_links where community_id = p_community and created_at < now() - interval '90 days';
  insert into app.community_links (token_hash, community_id, role, made_by) values (p_hash, p_community, p_role, app.current_user_id()) returning id into v_id;
  return v_id;
end
$$;

create function app.community_link_withdraw(p_id uuid) returns uuid
language sql security definer set search_path = app, pg_temp as $$
  update app.community_links set withdrawn_at = now()
  where id = p_id and used_at is null and withdrawn_at is null and app.community_role(community_id) in ('owner', 'admin') returning community_id
$$;

-- For whoever is signed in and has the secret. Somebody who is in it already doesn't start the hour: the maker may look at their own link.
create function app.community_link_look(p_hash bytea) returns table (community_id uuid, community text, invited_by text, role text, member boolean)
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  if app.current_user_id() is null then return; end if;
  update app.community_links l set opened_at = now()
  where l.token_hash = p_hash and l.opened_at is null and app.community_link_good(l) and app.community_role(l.community_id) is null;
  return query select l.community_id, c.name, coalesce(nullif(u.display_name, ''), u.email), l.role, app.community_role(l.community_id) is not null
    from app.community_links l join app.communities c on c.id = l.community_id join app.users u on u.id = l.made_by
    where l.token_hash = p_hash and app.community_link_good(l);
end
$$;

-- Joins, and uses the link up. Null: it is no good (any more). Whoever is in it already stays as they are, and the link stays good.
create function app.community_link_join(p_hash bytea) returns uuid
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  l app.community_links;
begin
  if not exists (select 1 from app.users where id = app.current_user_id() and status = 'active') then return null; end if;
  -- The maker can't be removed or lowered between the question and the answer. First the member, then the link: removing does it in this order, too.
  perform 1 from app.community_members m join app.community_links k on k.community_id = m.community_id and k.made_by = m.user_id where k.token_hash = p_hash for share of m;
  select * into l from app.community_links where token_hash = p_hash for update;
  if not found then return null; end if;
  if not app.community_link_good(l) then return null; end if;
  if app.community_role(l.community_id) is not null then return l.community_id; end if;
  insert into app.community_members (community_id, user_id, role) values (l.community_id, app.current_user_id(), l.role);
  update app.community_links set used_at = now() where id = l.id;
  return l.community_id;
end
$$;

-- Whoever may not invite any more: their links are gone for good, also when they get the right back later.
create function app.drop_community_links() returns trigger
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  if tg_table_name = 'users' then delete from app.community_links where made_by = new.id and used_at is null;
  -- Somebody who is removed may have been sent any of the open links, and would come back with it.
  elsif tg_op = 'DELETE' and old.user_id is distinct from app.current_user_id() then delete from app.community_links where community_id = old.community_id and used_at is null;
  else delete from app.community_links where community_id = old.community_id and made_by = old.user_id and used_at is null; end if;
  return null;
end
$$;
create trigger community_members_links_left after delete on app.community_members for each row execute function app.drop_community_links();
create trigger community_members_links_lowered after update of role on app.community_members
  for each row when (new.role not in ('owner', 'admin')) execute function app.drop_community_links();
create trigger users_disabled_links after update of status on app.users for each row when (new.status <> 'active') execute function app.drop_community_links();

revoke execute on function app.community_link_good(app.community_links), app.community_link_make(uuid, text, bytea), app.community_link_withdraw(uuid),
  app.community_link_look(bytea), app.community_link_join(bytea), app.drop_community_links() from public;
grant execute on function app.community_link_make(uuid, text, bytea), app.community_link_withdraw(uuid), app.community_link_look(bytea), app.community_link_join(bytea) to ctrack_app;
