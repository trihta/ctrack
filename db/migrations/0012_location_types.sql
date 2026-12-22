-- Location types become a list the user edits; before, six fixed kinds.
create table app.location_types (
  id                uuid primary key default gen_random_uuid(),
  owner_id          uuid not null references app.users (id),
  shared_account_id uuid references app.accounts (id) on delete cascade,
  community_id      uuid references app.communities (id) on delete cascade,
  name              text not null check (length(trim(name)) > 0)
);
create index location_types_owner_idx on app.location_types (owner_id);

alter table app.locations add column type_id uuid references app.location_types (id) on delete set null;

-- Keep what was chosen: one type per kind, shared like the locations that use it.
insert into app.location_types (owner_id, shared_account_id, community_id, name)
select distinct owner_id, shared_account_id, community_id, initcap(kind) from app.locations where kind <> 'other';
update app.locations l set type_id = t.id
from app.location_types t
where t.owner_id = l.owner_id and t.name = initcap(l.kind)
  and t.shared_account_id is not distinct from l.shared_account_id and t.community_id is not distinct from l.community_id;
alter table app.locations drop column kind;

alter table app.location_types enable row level security;
create policy location_types_select on app.location_types for select to ctrack_app
  using (app.can_view_shared(owner_id, shared_account_id, community_id));
create policy location_types_write on app.location_types for all to ctrack_app
  using (app.can_edit_shared(owner_id, shared_account_id, community_id))
  with check (app.can_edit_shared(owner_id, shared_account_id, community_id)
              and app.may_share(shared_account_id, community_id)
              and (shared_account_id is not null or community_id is not null or owner_id = app.current_user_id()));
grant select, insert, update, delete on app.location_types to ctrack_app;
-- ctrack_admin and ctrack_worker: nothing.
