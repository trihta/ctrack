-- Several named purchase lists (issue #59). A line belongs to one list, or to none: the built-in "General" list,
-- where products running low arrive by themselves. A line in a list always has the list's home, so the
-- rules for reading and writing lines stay the ones they have.

create table app.shopping_lists (
  id                uuid primary key default gen_random_uuid(),
  owner_id          uuid references app.users (id),
  shared_account_id uuid references app.accounts (id) on delete cascade,
  community_id      uuid references app.communities (id) on delete cascade,
  name              text not null check (length(trim(name)) between 1 and 100),
  created_at        timestamptz not null default now(),
  constraint shopping_lists_has_home check (owner_id is not null or community_id is not null)
);

alter table app.shopping_items
  add column list_id  uuid references app.shopping_lists (id) on delete cascade,
  -- New lines go last: the clock is always above the small numbers that rearranging gives.
  add column position double precision not null default extract(epoch from clock_timestamp());
update app.shopping_items set position = extract(epoch from created_at);
create index shopping_items_list_idx on app.shopping_items (list_id, position);

-- A line takes the home of its list, on arrival and when it is moved. The caller must see the list;
-- whether they may write there is checked by the line's own policy, on the home it gets here.
create function app.line_home() returns trigger
language plpgsql as $$
begin
  if new.list_id is not null and (tg_op = 'INSERT' or new.list_id is distinct from old.list_id) then
    select owner_id, shared_account_id, community_id into new.owner_id, new.shared_account_id, new.community_id
    from app.shopping_lists where id = new.list_id;
    if not found then raise exception 'list not found' using errcode = '42501'; end if;
  end if;
  return new;
end
$$;
-- After shopping_items_keep_home (triggers run in the order of their names).
create trigger shopping_items_line_home before insert or update on app.shopping_items
for each row execute function app.line_home();

-- When a list changes hands or is shared, its lines follow, whoever added them.
create function app.lines_follow() returns trigger
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  update app.shopping_items set owner_id = new.owner_id, shared_account_id = new.shared_account_id, community_id = new.community_id
  where list_id = new.id;
  return new;
end
$$;
create trigger shopping_lists_lines after update of owner_id, shared_account_id, community_id on app.shopping_lists
for each row execute function app.lines_follow();
create trigger shopping_lists_keep_home before update on app.shopping_lists
for each row execute function app.keep_home();

-- ---------- access ----------
alter table app.shopping_lists enable row level security;
create policy shopping_lists_select on app.shopping_lists for select to ctrack_app using (app.can_view_shared(owner_id, shared_account_id, community_id));
create policy shopping_lists_insert on app.shopping_lists for insert to ctrack_app
  with check (owner_id = app.current_user_id() and (community_id is null or app.community_role(community_id) in ('owner', 'admin', 'member'))
              and (shared_account_id is null or app.member_role(shared_account_id) in ('owner', 'manager', 'contributor')));
create policy shopping_lists_update on app.shopping_lists for update to ctrack_app
  using (app.can_edit_shared(owner_id, shared_account_id, community_id))
  with check (app.can_edit_shared(owner_id, shared_account_id, community_id));
-- Deleting takes the lines along: only its owner, or whoever runs the community that owns it.
create policy shopping_lists_delete on app.shopping_lists for delete to ctrack_app
  using (owner_id = app.current_user_id() or (owner_id is null and app.community_role(community_id) in ('owner', 'admin')));
grant select, insert, update, delete on app.shopping_lists to ctrack_app;

-- ---------- handing over, leaving, deleting: now with lists ----------
create or replace function app.hand_over(p_kind text, p_id uuid, p_community uuid) returns boolean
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
    when 'planned' then 'recurring_costs' when 'shopping' then 'shopping_items'
    when 'shopping-list' then 'shopping_lists' end;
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
  if tbl = 'shopping_items' and exists (select 1 from app.shopping_items where id = p_id and list_id is not null) then
    raise exception 'a line moves with its list' using errcode = '23514';
  end if;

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

create or replace function app.release_shared(p_community uuid, p_user uuid) returns void
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  t text;
begin
  foreach t in array array['accounts', 'categories', 'payees', 'locations', 'location_types', 'items', 'products', 'recurring_costs', 'shopping_lists', 'shopping_items', 'ocr_agents'] loop
    execute format('update app.%I set community_id = null where community_id = $1 and owner_id is not null and ($2 is null or owner_id = $2)', t)
      using p_community, p_user;
  end loop;
end
$$;

create or replace function app.delete_community(p_community uuid) returns boolean
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  own uuid[];
  t text;
begin
  if app.community_role(p_community) is distinct from 'owner' then return false; end if;
  perform app.release_shared(p_community, null);
  select coalesce(array_agg(id), '{}') into own from app.accounts where community_id = p_community and owner_id is null;
  -- Nobody's personal record goes along because it was shared on, or an envelope of, one of these accounts.
  foreach t in array array['categories', 'payees', 'locations', 'location_types', 'items', 'products', 'recurring_costs', 'shopping_lists', 'shopping_items'] loop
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

revoke execute on function app.line_home(), app.lines_follow() from public;
-- ctrack_admin and ctrack_worker: nothing.
