-- Communities own things (issue #75, first step). A record's home is one of three:
--   owner_id set,  community_id null : personal
--   owner_id set,  community_id set  : personal, shared with the community; leaves with its owner
--   owner_id null, community_id set  : the community's own; stays when people leave
-- can_view_shared and can_edit_shared already work without an owner.

alter table app.accounts add column community_owned_since timestamptz;

do $$
declare
  t text;
begin
  foreach t in array array['accounts', 'categories', 'payees', 'locations', 'location_types', 'items', 'products', 'recurring_costs', 'shopping_items'] loop
    execute format('alter table app.%I alter column owner_id drop not null', t);
    execute format('alter table app.%I add constraint %I check (owner_id is not null or community_id is not null)', t, t || '_has_home');
  end loop;
end
$$;

-- ---------- a record's home changes only on purpose ----------
-- owner_id: only through app.hand_over. The community of a record it owns: never.
-- The community of a personal record: only its owner (accounts: whoever manages the account, as before).
create function app.keep_home() returns trigger
language plpgsql as $$
begin
  if current_user not in ('ctrack_app', 'ctrack_worker') then return new; end if; -- inside our own definer functions
  if new.owner_id is distinct from old.owner_id then
    raise exception 'the owner changes only by handing over' using errcode = '42501';
  end if;
  if old.owner_id is null then
    new.community_id := old.community_id;
  elsif tg_table_name <> 'accounts' and new.community_id is distinct from old.community_id
        and old.owner_id is distinct from app.current_user_id() then
    raise exception 'only its owner decides who this is shared with' using errcode = '42501';
  end if;
  return new;
end
$$;

do $$
declare
  t text;
begin
  foreach t in array array['accounts', 'categories', 'payees', 'locations', 'location_types', 'items', 'products', 'recurring_costs', 'shopping_items'] loop
    execute format('create trigger %I before update on app.%I for each row execute function app.keep_home()', t || '_keep_home', t);
  end loop;
end
$$;

-- ---------- roles on an account the community owns ----------
-- The community decides: its owner and admins act as the account's owner, members get the account's community role.
-- People outside the community can still be members of the single account (an accountant, for example).
create or replace function app.member_role(p_account uuid) returns text
language sql stable security definer set search_path = app, pg_temp as $$
  select coalesce(
    (select case when cm.role in ('owner', 'admin') then 'owner' when cm.role = 'viewer' then 'viewer' else a.community_role end
     from app.accounts a
     join app.community_members cm on cm.community_id = a.community_id and cm.user_id = app.current_user_id()
     where a.id = p_account and a.owner_id is null),
    (select role from app.account_members where account_id = p_account and user_id = app.current_user_id()),
    (select case when cm.role = 'viewer' then 'viewer' else a.community_role end
     from app.accounts a
     join app.community_members cm on cm.community_id = a.community_id and cm.user_id = app.current_user_id()
     where a.id = p_account))
$$;

-- On an account the community owns, its owner and admins see every detail, because they answer for the money.
-- Only for entries made since it became the community's: older private entries stay private.
create or replace function app.can_see_details(p_entry uuid) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select exists (
    select 1 from app.entries e
    where e.id = p_entry
      and (e.created_by = app.current_user_id()
           or (e.visibility = 'account'
               and (app.member_role(e.account_id) is not null
                    or (e.to_account_id is not null and app.member_role(e.to_account_id) is not null)))
           or (e.visibility = 'custom'
               and exists (select 1 from app.entry_viewers v
                           where v.entry_id = e.id and v.user_id = app.current_user_id()))
           or exists (select 1 from app.accounts a
                      where a.id in (e.account_id, e.to_account_id) and a.owner_id is null
                        and e.created_at >= a.community_owned_since
                        and app.community_role(a.community_id) in ('owner', 'admin')))
  )
$$;

-- ---------- handing over ----------
-- Gives a personal record to a community, for good. Virtual accounts and parts of an asset go along.
create function app.hand_over(p_kind text, p_id uuid, p_community uuid) returns boolean
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  me uuid := app.current_user_id();
  tbl text;
  moved uuid[];
begin
  if coalesce(app.community_role(p_community) in ('owner', 'admin', 'member'), false) is not true then
    raise exception 'not allowed' using errcode = '42501';
  end if;
  tbl := case p_kind
    when 'account' then 'accounts' when 'category' then 'categories' when 'payee' then 'payees' when 'location' then 'locations'
    when 'location-type' then 'location_types' when 'item' then 'items' when 'product' then 'products'
    when 'planned' then 'recurring_costs' when 'shopping' then 'shopping_items' end;
  if tbl is null then raise exception 'unknown kind' using errcode = '23514'; end if;

  if tbl in ('accounts', 'items') then
    execute format('with recursive t as (
                      select id from app.%1$I where id = $1 and owner_id = $2
                      union select c.id from app.%1$I c join t on c.parent_id = t.id where c.owner_id = $2)
                    select array_agg(id) from t', tbl) into moved using p_id, me;
  else
    execute format('select array_agg(id) from app.%I where id = $1 and owner_id = $2', tbl) into moved using p_id, me;
  end if;
  if moved is null then return false; end if;

  if tbl = 'accounts' and exists (select 1 from app.accounts a join app.accounts p on p.id = a.parent_id
                                  where a.id = p_id and a.kind = 'virtual' and p.owner_id is not null) then
    raise exception 'an envelope moves with its account' using errcode = '23514';
  end if;

  if tbl = 'accounts' then
    update app.accounts set owner_id = null, community_id = p_community, community_owned_since = clock_timestamp() where id = any (moved);
    delete from app.account_members where account_id = any (moved) and role = 'owner';
  else
    execute format('update app.%I set owner_id = null, shared_account_id = null, community_id = $1 where id = any ($2)', tbl) using p_community, moved;
  end if;
  return true;
end
$$;

-- The community's owner passes the role on and becomes an admin.
create function app.pass_on_community(p_community uuid, p_user uuid) returns boolean
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  if app.community_role(p_community) is distinct from 'owner' then raise exception 'not allowed' using errcode = '42501'; end if;
  if p_user = app.current_user_id()
     or not exists (select 1 from app.community_members m join app.users u on u.id = m.user_id
                    where m.community_id = p_community and m.user_id = p_user and u.status = 'active') then
    return false;
  end if;
  update app.community_members set role = 'admin' where community_id = p_community and user_id = app.current_user_id();
  update app.community_members set role = 'owner' where community_id = p_community and user_id = p_user;
  return true;
end
$$;

-- ---------- leaving and deleting ----------
-- What someone shared leaves with them; before, it stayed visible to the community.
create function app.release_shared(p_community uuid, p_user uuid) returns void
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  t text;
begin
  foreach t in array array['accounts', 'categories', 'payees', 'locations', 'location_types', 'items', 'products', 'recurring_costs', 'shopping_items', 'ocr_agents'] loop
    execute format('update app.%I set community_id = null where community_id = $1 and owner_id is not null and ($2 is null or owner_id = $2)', t)
      using p_community, p_user;
  end loop;
end
$$;

create function app.member_left() returns trigger
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  perform app.release_shared(old.community_id, old.user_id);
  return old;
end
$$;
create trigger community_members_release after delete on app.community_members
for each row execute function app.member_left();

-- Deletes a community with everything it owns. Personal records that were shared with it stay with their owners,
-- and so do the personal sides of transfers: money sent to it stays spent, money received stays income.
create function app.delete_community(p_community uuid) returns boolean
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  own uuid[];
  t text;
begin
  if app.community_role(p_community) is distinct from 'owner' then return false; end if;
  perform app.release_shared(p_community, null);
  select coalesce(array_agg(id), '{}') into own from app.accounts where community_id = p_community and owner_id is null;
  -- Nobody's personal record goes along because it was shared on, or an envelope of, one of these accounts.
  foreach t in array array['categories', 'payees', 'locations', 'location_types', 'items', 'products', 'recurring_costs', 'shopping_items'] loop
    execute format('update app.%I set shared_account_id = null where owner_id is not null and shared_account_id = any ($1)', t) using own;
  end loop;
  update app.accounts set kind = 'real', parent_id = null where parent_id = any (own) and not id = any (own);
  delete from app.entries where account_id = any (own) and (to_account_id is null or to_account_id = any (own));
  update app.entries set kind = 'expense', to_account_id = null where to_account_id = any (own);
  update app.entries set kind = 'income', account_id = to_account_id, to_account_id = null where account_id = any (own);
  delete from app.accounts where id = any (own);
  delete from app.communities where id = p_community;
  return true;
end
$$;

-- Only through the function above.
drop policy communities_delete on app.communities;
revoke delete on app.communities from ctrack_app;

revoke execute on function app.hand_over(text, uuid, uuid), app.pass_on_community(uuid, uuid), app.release_shared(uuid, uuid),
  app.member_left(), app.delete_community(uuid), app.keep_home() from public;
grant execute on function app.hand_over(text, uuid, uuid), app.pass_on_community(uuid, uuid), app.delete_community(uuid) to ctrack_app;
-- No new tables. ctrack_admin: nothing.
