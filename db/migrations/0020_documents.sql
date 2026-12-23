-- Documents (issues #25, #75): files kept with what they are about. The files themselves are encrypted outside the database
-- (src/Ctrack.Core/FileVault.cs); here is who may see them, what they are and the wrapped key of each.
-- Design: docs/superpowers/specs/2026-12-22-file-storage-design.md

create table app.documents (
  id                uuid primary key default gen_random_uuid(),
  owner_id          uuid references app.users (id),
  shared_account_id uuid references app.accounts (id) on delete set null, -- not offered in the app; keeps the shared rules uniform
  community_id      uuid references app.communities (id) on delete cascade,
  title             text not null check (length(trim(title)) between 1 and 200),
  type              text check (length(type) <= 60),
  party             text check (length(party) <= 200),
  note              text check (length(note) <= 5000),
  tags              text[] not null default '{}' check (cardinality(tags) <= 20),
  valid_from        date,
  valid_until       date,
  notice_days       int check (notice_days between 0 and 3650), -- how long before the end something has to be done
  created_at        timestamptz not null default now(),
  changed_at        timestamptz not null default now(),
  deleted_at        timestamptz, -- in the bin since; removed for good after 30 days
  constraint documents_has_home check (owner_id is not null or community_id is not null),
  constraint documents_dates check (valid_until is null or valid_from is null or valid_until >= valid_from),
  constraint documents_notice check (notice_days is null or valid_until is not null)
);
create index documents_owner_idx on app.documents (owner_id);
create index documents_community_idx on app.documents (community_id);

-- One stored file. Never changed: a new file is a new version.
create table app.document_versions (
  id           uuid primary key default gen_random_uuid(),
  document_id  uuid not null references app.documents (id) on delete cascade,
  no           int not null check (no > 0),
  file_name    text not null check (length(file_name) between 1 and 255),
  content_type text not null check (length(content_type) <= 100),
  bytes        bigint not null check (bytes > 0),
  sha256       text not null check (sha256 ~ '^[0-9a-f]{64}$'), -- of the readable file
  store        text not null default 'disk' check (store in ('disk')), -- further stores later
  storage_key  uuid not null unique,
  wrapped_key  bytea not null,
  created_by   uuid not null references app.users (id),
  created_at   timestamptz not null default now(),
  unique (document_id, no)
);
create index document_versions_creator_idx on app.document_versions (created_by);

-- What a document is about: exactly one record per row, any number of rows.
create table app.document_links (
  id          uuid primary key default gen_random_uuid(),
  document_id uuid not null references app.documents (id) on delete cascade,
  account_id  uuid references app.accounts (id) on delete cascade,
  entry_id    uuid references app.entries (id) on delete cascade,
  planned_id  uuid references app.recurring_costs (id) on delete cascade,
  item_id     uuid references app.items (id) on delete cascade,
  project_id  uuid references app.projects (id) on delete cascade,
  created_at  timestamptz not null default now(),
  constraint document_links_one check (num_nonnulls(account_id, entry_id, planned_id, item_id, project_id) = 1),
  unique nulls not distinct (document_id, account_id, entry_id, planned_id, item_id, project_id)
);

-- Limits, and whether files may be stored before a backup holds them. One row.
create table app.file_settings (
  only_row                boolean primary key default true check (only_row),
  max_file_mb             int not null default 25 check (max_file_mb between 1 and 200),
  max_person_mb           int not null default 2000 check (max_person_mb between 10 and 1000000),
  accepted_without_backup boolean not null default false
);
insert into app.file_settings default values;

alter table app.system_backups add column with_files boolean not null default false, add column missing_files int not null default 0;
-- Documents that the last copy of a user's data could not hold.
alter table app.backup_agents add column missing_files int not null default 0;
grant select (missing_files) on app.backup_agents to ctrack_app;
create function app.backup_agent_missing(p_agent uuid, p_missing int) returns void
language sql security definer set search_path = app, pg_temp as $$ update app.backup_agents set missing_files = p_missing where id = p_agent $$;

create trigger documents_keep_home before update on app.documents for each row execute function app.keep_home();

-- ---------- access ----------
-- In the bin: only those who may put it back.
create function app.can_delete_document(p_owner uuid, p_community uuid) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select coalesce(p_owner = app.current_user_id() or (p_owner is null and app.community_role(p_community) in ('owner', 'admin')), false)
$$;
create function app.can_view_document(p_document uuid) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select exists (select 1 from app.documents d where d.id = p_document
                 and case when d.deleted_at is null then app.can_view_shared(d.owner_id, d.shared_account_id, d.community_id)
                          else app.can_delete_document(d.owner_id, d.community_id) end)
$$;
create function app.can_edit_document(p_document uuid) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select exists (select 1 from app.documents d where d.id = p_document and d.deleted_at is null
                 and app.can_edit_shared(d.owner_id, d.shared_account_id, d.community_id))
$$;

alter table app.documents enable row level security;
alter table app.document_versions enable row level security;
alter table app.document_links enable row level security;
alter table app.file_settings enable row level security;

create policy documents_select on app.documents for select to ctrack_app
  using (case when deleted_at is null then app.can_view_shared(owner_id, shared_account_id, community_id) else app.can_delete_document(owner_id, community_id) end);
create policy documents_insert on app.documents for insert to ctrack_app
  with check (owner_id = app.current_user_id() and shared_account_id is null and deleted_at is null
              and (community_id is null or app.community_role(community_id) in ('owner', 'admin', 'member')));
create policy documents_update on app.documents for update to ctrack_app
  using (deleted_at is null and app.can_edit_shared(owner_id, shared_account_id, community_id))
  with check (app.can_edit_shared(owner_id, shared_account_id, community_id)
              and (community_id is null or owner_id is null or owner_id <> app.current_user_id() or app.community_role(community_id) in ('owner', 'admin', 'member')));
-- For good, and only from the bin.
create policy documents_delete on app.documents for delete to ctrack_app
  using (deleted_at is not null and app.can_delete_document(owner_id, community_id));

create policy document_versions_select on app.document_versions for select to ctrack_app using (app.can_view_document(document_id));
create policy document_versions_insert on app.document_versions for insert to ctrack_app
  with check (created_by = app.current_user_id() and app.can_edit_document(document_id));

-- The record itself must be visible too, so a link never tells of an entry or account someone may not see.
-- The subqueries run as the caller: the records' own rules apply.
create policy document_links_select on app.document_links for select to ctrack_app
  using (app.can_view_document(document_id) and (
    exists (select 1 from app.accounts x where x.id = account_id) or exists (select 1 from app.entry_details x where x.entry_id = document_links.entry_id)
    or exists (select 1 from app.recurring_costs x where x.id = planned_id) or exists (select 1 from app.items x where x.id = item_id)
    or exists (select 1 from app.projects x where x.id = project_id)));
create policy document_links_insert on app.document_links for insert to ctrack_app
  with check (app.can_edit_document(document_id) and (
    exists (select 1 from app.accounts x where x.id = account_id) or exists (select 1 from app.entry_details x where x.entry_id = document_links.entry_id)
    or exists (select 1 from app.recurring_costs x where x.id = planned_id) or exists (select 1 from app.items x where x.id = item_id)
    or exists (select 1 from app.projects x where x.id = project_id)));
create policy document_links_delete on app.document_links for delete to ctrack_app using (app.can_edit_document(document_id));

create policy file_settings_read on app.file_settings for select to ctrack_app, ctrack_admin using (true);
create policy file_settings_admin on app.file_settings for update to ctrack_admin using (true) with check (true);

-- deleted_at and changed_at change only through the functions below and the trigger.
grant select, insert, delete on app.documents to ctrack_app;
grant update (title, type, party, note, tags, valid_from, valid_until, notice_days, community_id) on app.documents to ctrack_app;
grant select, insert on app.document_versions to ctrack_app;
grant select, insert, delete on app.document_links to ctrack_app;
grant select on app.file_settings to ctrack_app, ctrack_admin;
grant update (max_file_mb, max_person_mb, accepted_without_backup) on app.file_settings to ctrack_admin;

create function app.document_changed() returns trigger
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  if tg_table_name = 'documents' then new.changed_at := now(); return new; end if;
  update app.documents set changed_at = now() where id = new.document_id;
  return new;
end
$$;
create trigger documents_changed before update of title, type, party, note, tags, valid_from, valid_until, notice_days, community_id on app.documents
  for each row execute function app.document_changed();
create trigger document_versions_changed after insert on app.document_versions for each row execute function app.document_changed();

-- Into the bin, or back out of it.
create function app.bin_document(p_document uuid, p_in boolean) returns boolean
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  update app.documents set deleted_at = case when p_in then now() end
  where id = p_document and (deleted_at is null) = p_in and app.can_delete_document(owner_id, community_id);
  return found;
end
$$;

-- ---------- storing ----------
-- Files are stored once a backup of the server has held them, or when an admin has said that it is fine without.
create function app.files_open() returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select (select accepted_without_backup from app.file_settings)
      or exists (select 1 from app.system_backups where with_files and created_at is not null)
$$;
-- What is stored in the space a file would go to: the owner's of the document, or the community's when it owns it; without a document
-- the caller's own. So it always counts for someone who can also delete it. The lock keeps two uploads from both fitting into the last space.
create function app.file_bytes(p_document uuid default null, p_lock boolean default false) returns bigint
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  v_owner uuid := app.current_user_id();
  v_community uuid;
begin
  if p_document is not null then
    if not app.can_view_document(p_document) then return 0; end if;
    select owner_id, case when owner_id is null then community_id end into v_owner, v_community from app.documents where id = p_document;
  end if;
  if p_lock then perform pg_advisory_xact_lock(hashtextextended('files:' || coalesce(v_owner, v_community)::text, 0)); end if;
  return (select coalesce(sum(v.bytes), 0) from app.document_versions v join app.documents d on d.id = v.document_id
          where d.owner_id = v_owner or (d.owner_id is null and d.community_id = v_community));
end
$$;

-- ---------- for the server's own housekeeping, without a user ----------
create function app.purge_documents() returns int
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  n int;
begin
  delete from app.documents where deleted_at < now() - interval '30 days';
  get diagnostics n = row_count;
  return n;
end
$$;
-- Which of these stored files belong to nothing; none while a backup is being made, so its database and its files fit together.
create function app.orphaned_files(p_keys uuid[]) returns setof uuid
language sql stable security definer set search_path = app, pg_temp as $$
  select k from unnest(p_keys) k
  where not exists (select 1 from app.document_versions v where v.storage_key = k)
    and not exists (select 1 from app.system_backups b where b.created_at is null and b.error is null and b.requested_at > now() - interval '2 hours')
$$;
create function app.stored_files() returns table (r_key uuid, r_wrapped bytea)
language sql stable security definer set search_path = app, pg_temp as $$ select storage_key, wrapped_key from app.document_versions where store = 'disk' $$;

-- For the admin console: how much, never whose or what.
create function app.document_usage() returns table (r_people bigint, r_files bigint, r_bytes bigint)
language sql stable security definer set search_path = app, pg_temp as $$
  select count(distinct created_by), count(*), coalesce(sum(bytes), 0)::bigint from app.document_versions
$$;

revoke execute on function app.can_delete_document(uuid, uuid), app.can_view_document(uuid), app.can_edit_document(uuid), app.bin_document(uuid, boolean),
  app.files_open(), app.file_bytes(uuid, boolean), app.purge_documents(), app.orphaned_files(uuid[]), app.stored_files(), app.document_usage(), app.document_changed(), app.backup_agent_missing(uuid, int) from public;
grant execute on function app.can_delete_document(uuid, uuid), app.can_view_document(uuid), app.can_edit_document(uuid), app.bin_document(uuid, boolean),
  app.files_open(), app.file_bytes(uuid, boolean), app.purge_documents(), app.orphaned_files(uuid[]), app.stored_files(), app.backup_agent_missing(uuid, int) to ctrack_app;
grant execute on function app.files_open(), app.document_usage() to ctrack_admin;

-- ---------- handing over, leaving, deleting: now with documents ----------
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
    when 'shopping-list' then 'shopping_lists' when 'project' then 'projects'
    when 'document' then 'documents' end;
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
  foreach t in array array['accounts', 'categories', 'payees', 'locations', 'location_types', 'items', 'products', 'recurring_costs', 'shopping_lists', 'shopping_items', 'projects', 'documents', 'ocr_agents'] loop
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
  foreach t in array array['categories', 'payees', 'locations', 'location_types', 'items', 'products', 'recurring_costs', 'shopping_lists', 'shopping_items', 'projects', 'documents'] loop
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
