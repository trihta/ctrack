-- Row-level security, helper functions and grants.
-- The database, not the API, is the final guard on who sees what.
-- Helper functions are SECURITY DEFINER so policies can look at membership
-- without recursing into the policies of account_members itself.

create function app.member_role(p_account uuid) returns text
language sql stable security definer set search_path = app, pg_temp as $$
  select role from app.account_members
  where account_id = p_account and user_id = app.current_user_id()
$$;

create function app.is_entry_author(p_entry uuid) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select exists (select 1 from app.entries where id = p_entry and created_by = app.current_user_id())
$$;

create function app.can_see_entry(p_entry uuid) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select exists (
    select 1 from app.entries e
    where e.id = p_entry
      and (app.member_role(e.account_id) is not null
           or (e.to_account_id is not null and app.member_role(e.to_account_id) is not null))
  )
$$;

create function app.can_see_details(p_entry uuid) returns boolean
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
                           where v.entry_id = e.id and v.user_id = app.current_user_id())))
  )
$$;

create function app.shares_account_with(p_user uuid) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select exists (
    select 1 from app.account_members m1
    join app.account_members m2 on m2.account_id = m1.account_id
    where m1.user_id = app.current_user_id() and m2.user_id = p_user
  )
$$;

create function app.find_user_by_email(p_email text) returns uuid
language sql stable security definer set search_path = app, pg_temp as $$
  select id from app.users where lower(email) = lower(p_email) and status = 'active'
  order by created_at limit 1
$$;

create function app.identity_exists(p_provider text, p_subject text) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select exists (select 1 from app.user_identities where provider = p_provider and subject = p_subject)
$$;

-- Maps an identity-provider login to a ctrack user, creating one on first sign-in.
-- Links to an existing user by email only when the provider vouches for the email.
create function app.resolve_user(p_provider text, p_subject text, p_email text, p_name text, p_email_verified boolean)
returns uuid
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  uid uuid;
begin
  select user_id into uid from app.user_identities where provider = p_provider and subject = p_subject;
  if uid is null then
    if p_email_verified then
      select id into uid from app.users where lower(email) = lower(p_email) order by created_at limit 1;
    end if;
    if uid is null then
      insert into app.users (email, display_name) values (p_email, coalesce(p_name, '')) returning id into uid;
    end if;
    insert into app.user_identities (provider, subject, user_id) values (p_provider, p_subject, uid);
  end if;
  if (select status from app.users where id = uid) <> 'active' then
    raise exception 'user is disabled' using errcode = '28000';
  end if;
  update app.users set last_seen_at = now() where id = uid;
  return uid;
end
$$;

-- The creator of an account becomes its owner member.
create function app.add_account_owner() returns trigger
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  insert into app.account_members (account_id, user_id, role) values (new.id, new.owner_id, 'owner');
  return new;
end
$$;
create trigger accounts_add_owner after insert on app.accounts
for each row execute function app.add_account_owner();

create function app.touch_updated_at() returns trigger
language plpgsql as $$
begin
  new.updated_at := now();
  return new;
end
$$;
create trigger entries_touch before update on app.entries
for each row execute function app.touch_updated_at();

revoke execute on all functions in schema app from public;
grant execute on function app.current_user_id(), app.member_role(uuid), app.is_entry_author(uuid),
  app.can_see_entry(uuid), app.can_see_details(uuid), app.shares_account_with(uuid)
  to ctrack_app, ctrack_worker;
grant execute on function app.find_user_by_email(text), app.identity_exists(text, text), app.resolve_user(text, text, text, text, boolean)
  to ctrack_app;

-- ---------- row-level security ----------
alter table app.users enable row level security;
alter table app.user_identities enable row level security;
alter table app.accounts enable row level security;
alter table app.account_members enable row level security;
alter table app.cards enable row level security;
alter table app.categories enable row level security;
alter table app.payees enable row level security;
alter table app.entries enable row level security;
alter table app.entry_details enable row level security;
alter table app.entry_viewers enable row level security;
alter table app.entry_splits enable row level security;

-- users: yourself, and people you share an account with. Admin sees the directory only (column grants below).
create policy users_select on app.users for select to ctrack_app, ctrack_worker
  using (id = app.current_user_id() or app.shares_account_with(id));
create policy users_update on app.users for update to ctrack_app
  using (id = app.current_user_id()) with check (id = app.current_user_id());
create policy users_admin_select on app.users for select to ctrack_admin using (true);
create policy users_admin_update on app.users for update to ctrack_admin using (true) with check (true);

create policy identities_select on app.user_identities for select to ctrack_app
  using (user_id = app.current_user_id());
create policy identities_admin_select on app.user_identities for select to ctrack_admin using (true);

-- accounts
create policy accounts_select on app.accounts for select to ctrack_app, ctrack_worker
  using (owner_id = app.current_user_id() or app.member_role(id) is not null);
create policy accounts_insert on app.accounts for insert to ctrack_app
  with check (owner_id = app.current_user_id());
create policy accounts_update on app.accounts for update to ctrack_app
  using (app.member_role(id) in ('owner', 'manager'))
  with check (app.member_role(id) in ('owner', 'manager'));
create policy accounts_delete on app.accounts for delete to ctrack_app
  using (app.member_role(id) = 'owner');

-- members: members see each other; owners/managers manage everyone except the owner row
create policy members_select on app.account_members for select to ctrack_app, ctrack_worker
  using (app.member_role(account_id) is not null);
create policy members_insert on app.account_members for insert to ctrack_app
  with check (role <> 'owner' and app.member_role(account_id) in ('owner', 'manager'));
create policy members_update on app.account_members for update to ctrack_app
  using (role <> 'owner' and app.member_role(account_id) in ('owner', 'manager'))
  with check (role <> 'owner' and app.member_role(account_id) in ('owner', 'manager'));
create policy members_delete on app.account_members for delete to ctrack_app
  using (role <> 'owner' and (app.member_role(account_id) in ('owner', 'manager') or user_id = app.current_user_id()));

-- cards
create policy cards_select on app.cards for select to ctrack_app, ctrack_worker
  using (app.member_role(account_id) is not null);
create policy cards_write on app.cards for all to ctrack_app
  using (app.member_role(account_id) in ('owner', 'manager'))
  with check (app.member_role(account_id) in ('owner', 'manager') and owner_id = app.current_user_id());

-- categories and payees: personal, or shared with an account's members
create policy categories_select on app.categories for select to ctrack_app, ctrack_worker
  using (owner_id = app.current_user_id()
         or (shared_account_id is not null and app.member_role(shared_account_id) is not null));
create policy categories_write on app.categories for all to ctrack_app
  using (owner_id = app.current_user_id()) with check (owner_id = app.current_user_id());

create policy payees_select on app.payees for select to ctrack_app, ctrack_worker
  using (owner_id = app.current_user_id()
         or (shared_account_id is not null and app.member_role(shared_account_id) is not null));
create policy payees_write on app.payees for all to ctrack_app, ctrack_worker
  using (owner_id = app.current_user_id()) with check (owner_id = app.current_user_id());

-- entries: every member of the account sees the row (amount, date, author)
create policy entries_select on app.entries for select to ctrack_app, ctrack_worker
  using (app.member_role(account_id) is not null
         or (to_account_id is not null and app.member_role(to_account_id) is not null));
create policy entries_insert on app.entries for insert to ctrack_app, ctrack_worker
  with check (created_by = app.current_user_id()
              and app.member_role(account_id) in ('owner', 'manager', 'contributor')
              and (to_account_id is null or app.member_role(to_account_id) in ('owner', 'manager', 'contributor')));
create policy entries_update on app.entries for update to ctrack_app, ctrack_worker
  using (created_by = app.current_user_id())
  with check (created_by = app.current_user_id()
              and app.member_role(account_id) in ('owner', 'manager', 'contributor'));
create policy entries_delete on app.entries for delete to ctrack_app
  using (created_by = app.current_user_id() or app.member_role(account_id) in ('owner', 'manager'));

-- entry details: only the author, or everyone when visibility = 'account', or chosen viewers
create policy details_select on app.entry_details for select to ctrack_app, ctrack_worker
  using (app.can_see_details(entry_id));
create policy details_write on app.entry_details for all to ctrack_app, ctrack_worker
  using (app.is_entry_author(entry_id)) with check (app.is_entry_author(entry_id));

create policy viewers_select on app.entry_viewers for select to ctrack_app
  using (user_id = app.current_user_id() or app.is_entry_author(entry_id));
create policy viewers_write on app.entry_viewers for all to ctrack_app
  using (app.is_entry_author(entry_id)) with check (app.is_entry_author(entry_id));

create policy splits_select on app.entry_splits for select to ctrack_app
  using (app.can_see_entry(entry_id));
create policy splits_write on app.entry_splits for all to ctrack_app
  using (app.is_entry_author(entry_id) or user_id = app.current_user_id())
  with check (app.is_entry_author(entry_id) or user_id = app.current_user_id());

-- ---------- grants ----------
grant select, update (display_name, last_seen_at, public_key, wrapped_private_key, key_version) on app.users to ctrack_app;
grant select on app.users to ctrack_worker;
grant select on app.user_identities to ctrack_app;
grant select, insert, update, delete on app.accounts, app.account_members, app.cards,
  app.categories, app.payees, app.entries, app.entry_details, app.entry_viewers, app.entry_splits
  to ctrack_app;
grant select on app.accounts, app.account_members, app.cards, app.categories to ctrack_worker;
grant select, insert, update on app.payees, app.entries, app.entry_details to ctrack_worker;

-- The admin role gets a directory of users and nothing about money: no grants on
-- accounts, entries, details, categories or payees at all.
grant select (id, email, display_name, status, created_at, last_seen_at) on app.users to ctrack_admin;
grant update (status) on app.users to ctrack_admin;
grant select (provider, user_id, created_at) on app.user_identities to ctrack_admin;
