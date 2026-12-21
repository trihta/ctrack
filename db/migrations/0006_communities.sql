-- Communities (households, families, flat-shares): people join by invitation, and accounts and
-- shared records (categories, payees, inventory, pantry, shopping list, receipt agents) can be
-- shared with a whole community instead of one account's members. Per-entry privacy is unchanged.

create table app.communities (
  id          uuid primary key default gen_random_uuid(),
  name        text not null,
  created_by  uuid not null references app.users (id) default app.current_user_id(),
  created_at  timestamptz not null default now(),
  enc_meta    bytea,
  key_version smallint not null default 0
);

create table app.community_members (
  community_id uuid not null references app.communities (id) on delete cascade,
  user_id      uuid not null references app.users (id) on delete cascade,
  role         text not null check (role in ('owner', 'admin', 'member', 'viewer')),
  joined_at    timestamptz not null default now(),
  primary key (community_id, user_id)
);
create index community_members_user_idx on app.community_members (user_id);

-- Invitations are addressed to an email; the invitee accepts after signing in with that email.
create table app.community_invites (
  id           uuid primary key default gen_random_uuid(),
  community_id uuid not null references app.communities (id) on delete cascade,
  email        text not null,
  role         text not null default 'member' check (role in ('admin', 'member', 'viewer')),
  invited_by   uuid not null references app.users (id) default app.current_user_id(),
  created_at   timestamptz not null default now(),
  expires_at   timestamptz not null default now() + interval '14 days',
  accepted_at  timestamptz,
  declined_at  timestamptz
);
create index community_invites_email_idx on app.community_invites (lower(email)) where accepted_at is null and declined_at is null;

-- ---------- helpers ----------
create function app.community_role(p_community uuid) returns text
language sql stable security definer set search_path = app, pg_temp as $$
  select role from app.community_members where community_id = p_community and user_id = app.current_user_id()
$$;

create function app.my_email() returns text
language sql stable security definer set search_path = app, pg_temp as $$
  select email from app.users where id = app.current_user_id()
$$;

create function app.add_community_owner() returns trigger
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  insert into app.community_members (community_id, user_id, role) values (new.id, new.created_by, 'owner');
  return new;
end
$$;
create trigger communities_add_owner after insert on app.communities
for each row execute function app.add_community_owner();

create function app.accept_invite(p_invite uuid) returns uuid
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  i app.community_invites;
begin
  select * into i from app.community_invites
  where id = p_invite and accepted_at is null and declined_at is null and expires_at > now()
    and lower(email) = lower(app.my_email())
  for update;
  if not found then raise exception 'invitation not found or expired' using errcode = '42501'; end if;
  insert into app.community_members (community_id, user_id, role)
  values (i.community_id, app.current_user_id(), i.role)
  on conflict (community_id, user_id) do nothing;
  update app.community_invites set accepted_at = now() where id = p_invite;
  return i.community_id;
end
$$;

create function app.decline_invite(p_invite uuid) returns void
language sql security definer set search_path = app, pg_temp as $$
  update app.community_invites set declined_at = now()
  where id = p_invite and accepted_at is null and declined_at is null and lower(email) = lower(app.my_email())
$$;

-- Pending invitations for the signed-in user, with the community's name (they are not a member yet).
create function app.my_invitations()
returns table (id uuid, community_id uuid, community_name text, role text, invited_by text, expires_at timestamptz)
language sql stable security definer set search_path = app, pg_temp as $$
  select i.id, i.community_id, c.name, i.role, u.display_name, i.expires_at
  from app.community_invites i
  join app.communities c on c.id = i.community_id
  join app.users u on u.id = i.invited_by
  where lower(i.email) = lower(app.my_email()) and i.accepted_at is null and i.declined_at is null and i.expires_at > now()
  order by i.created_at
$$;

-- ---------- accounts shared with a community ----------
alter table app.accounts
  add column community_id uuid references app.communities (id) on delete set null,
  add column community_role text not null default 'contributor' check (community_role in ('manager', 'contributor', 'viewer'));
create index accounts_community_idx on app.accounts (community_id) where community_id is not null;

-- A direct membership wins; otherwise community members get the account's community role
-- (community viewers never more than viewer).
create or replace function app.member_role(p_account uuid) returns text
language sql stable security definer set search_path = app, pg_temp as $$
  select coalesce(
    (select role from app.account_members where account_id = p_account and user_id = app.current_user_id()),
    (select case when cm.role = 'viewer' then 'viewer' else a.community_role end
     from app.accounts a
     join app.community_members cm on cm.community_id = a.community_id and cm.user_id = app.current_user_id()
     where a.id = p_account))
$$;

create or replace function app.shares_account_with(p_user uuid) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select exists (
    select 1 from app.account_members m1
    join app.account_members m2 on m2.account_id = m1.account_id
    where m1.user_id = app.current_user_id() and m2.user_id = p_user)
  or exists (
    select 1 from app.community_members c1
    join app.community_members c2 on c2.community_id = c1.community_id
    where c1.user_id = app.current_user_id() and c2.user_id = p_user)
$$;

alter policy accounts_update on app.accounts
  using (app.member_role(id) in ('owner', 'manager'))
  with check (app.member_role(id) in ('owner', 'manager')
              and (community_id is null or app.community_role(community_id) is not null));
alter policy accounts_insert on app.accounts
  with check (owner_id = app.current_user_id()
              and (community_id is null or app.community_role(community_id) in ('owner', 'admin', 'member')));

-- ---------- shared records: personal, an account's members, or a community ----------
create function app.can_view_shared(p_owner uuid, p_account uuid, p_community uuid) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select p_owner = app.current_user_id()
      or (p_account is not null and app.member_role(p_account) is not null)
      or (p_community is not null and app.community_role(p_community) is not null)
$$;

create function app.can_edit_shared(p_owner uuid, p_account uuid, p_community uuid) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select p_owner = app.current_user_id()
      or (p_account is not null and app.member_role(p_account) in ('owner', 'manager', 'contributor'))
      or (p_community is not null and app.community_role(p_community) in ('owner', 'admin', 'member'))
$$;

alter table app.categories add column community_id uuid references app.communities (id) on delete cascade;
alter table app.payees add column community_id uuid references app.communities (id) on delete cascade;
alter table app.locations add column community_id uuid references app.communities (id) on delete cascade;
alter table app.items add column community_id uuid references app.communities (id) on delete cascade;
alter table app.products add column community_id uuid references app.communities (id) on delete cascade;
alter table app.recurring_costs add column community_id uuid references app.communities (id) on delete cascade;
alter table app.shopping_items add column community_id uuid references app.communities (id) on delete cascade;

alter policy categories_select on app.categories using (app.can_view_shared(owner_id, shared_account_id, community_id));
alter policy categories_write on app.categories
  using (app.can_edit_shared(owner_id, shared_account_id, community_id))
  with check (app.can_edit_shared(owner_id, shared_account_id, community_id)
              and (shared_account_id is not null or community_id is not null or owner_id = app.current_user_id()));
alter policy payees_select on app.payees using (app.can_view_shared(owner_id, shared_account_id, community_id));
alter policy payees_write on app.payees
  using (app.can_edit_shared(owner_id, shared_account_id, community_id))
  with check (app.can_edit_shared(owner_id, shared_account_id, community_id)
              and (shared_account_id is not null or community_id is not null or owner_id = app.current_user_id()));
alter policy locations_select on app.locations using (app.can_view_shared(owner_id, shared_account_id, community_id));
alter policy locations_write on app.locations
  using (app.can_edit_shared(owner_id, shared_account_id, community_id))
  with check (app.can_edit_shared(owner_id, shared_account_id, community_id)
              and (shared_account_id is not null or community_id is not null or owner_id = app.current_user_id()));
alter policy items_select on app.items using (app.can_view_shared(owner_id, shared_account_id, community_id));
alter policy items_write on app.items
  using (app.can_edit_shared(owner_id, shared_account_id, community_id))
  with check (app.can_edit_shared(owner_id, shared_account_id, community_id)
              and (shared_account_id is not null or community_id is not null or owner_id = app.current_user_id()));
alter policy products_select on app.products using (app.can_view_shared(owner_id, shared_account_id, community_id));
alter policy products_write on app.products
  using (app.can_edit_shared(owner_id, shared_account_id, community_id))
  with check (app.can_edit_shared(owner_id, shared_account_id, community_id)
              and (shared_account_id is not null or community_id is not null or owner_id = app.current_user_id()));
alter policy recurring_select on app.recurring_costs using (app.can_view_shared(owner_id, shared_account_id, community_id));
alter policy recurring_write on app.recurring_costs
  using (app.can_edit_shared(owner_id, shared_account_id, community_id))
  with check (app.can_edit_shared(owner_id, shared_account_id, community_id)
              and (shared_account_id is not null or community_id is not null or owner_id = app.current_user_id()));
alter policy shopping_select on app.shopping_items using (app.can_view_shared(owner_id, shared_account_id, community_id));
alter policy shopping_write on app.shopping_items
  using (app.can_edit_shared(owner_id, shared_account_id, community_id))
  with check (app.can_edit_shared(owner_id, shared_account_id, community_id)
              and (shared_account_id is not null or community_id is not null or owner_id = app.current_user_id()));

create or replace function app.can_view_product(p_product uuid) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select exists (select 1 from app.products p
                 where p.id = p_product and app.can_view_shared(p.owner_id, p.shared_account_id, p.community_id))
$$;

create or replace function app.can_edit_product(p_product uuid) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select exists (select 1 from app.products p
                 where p.id = p_product and app.can_edit_shared(p.owner_id, p.shared_account_id, p.community_id))
$$;

-- Same as in 0004, but the low-stock shopping item inherits the product's community.
create or replace function app.consume(p_batch uuid, p_qty numeric, p_kind text default 'use', p_reason text default null)
returns numeric
language plpgsql as $$
declare
  b app.stock_batches;
  p app.products;
  v_qty numeric;
  v_value bigint;
begin
  if p_kind not in ('use', 'discard') then raise exception 'kind must be use or discard' using errcode = '22023'; end if;
  select * into b from app.stock_batches where id = p_batch and status = 'active' for update;
  if not found then raise exception 'batch not found' using errcode = '42501'; end if;
  v_qty := least(coalesce(p_qty, b.qty_left), b.qty_left);
  if v_qty <= 0 then raise exception 'quantity must be above zero' using errcode = '22023'; end if;
  v_value := case when b.total_minor is null then null
                  else round(b.total_minor * v_qty / b.qty_initial)::bigint end;

  update app.stock_batches
  set qty_left = qty_left - v_qty,
      status = case when qty_left - v_qty > 0 then 'active' when p_kind = 'discard' then 'discarded' else 'finished' end
  where id = p_batch;
  insert into app.stock_movements (batch_id, kind, qty, value_minor, reason)
  values (p_batch, p_kind, -v_qty, v_value, p_reason);

  select * into p from app.products where id = b.product_id;
  if p.track_mode = 'stock' and p.min_qty is not null
     and app.product_on_hand(p.id) < p.min_qty
     and not exists (select 1 from app.shopping_items s where s.product_id = p.id and s.done_at is null) then
    insert into app.shopping_items (owner_id, shared_account_id, community_id, product_id, text, source)
    values (p.owner_id, p.shared_account_id, p.community_id, p.id, p.name, 'low_stock');
  end if;

  return b.qty_left - v_qty;
end
$$;

-- ---------- row-level security ----------
alter table app.communities enable row level security;
alter table app.community_members enable row level security;
alter table app.community_invites enable row level security;

create policy communities_select on app.communities for select to ctrack_app, ctrack_worker
  using (app.community_role(id) is not null or created_by = app.current_user_id());
create policy communities_insert on app.communities for insert to ctrack_app
  with check (created_by = app.current_user_id());
create policy communities_update on app.communities for update to ctrack_app
  using (app.community_role(id) in ('owner', 'admin')) with check (app.community_role(id) in ('owner', 'admin'));
create policy communities_delete on app.communities for delete to ctrack_app
  using (app.community_role(id) = 'owner');

create policy cmembers_select on app.community_members for select to ctrack_app, ctrack_worker
  using (app.community_role(community_id) is not null);
create policy cmembers_update on app.community_members for update to ctrack_app
  using (role <> 'owner' and app.community_role(community_id) in ('owner', 'admin'))
  with check (role <> 'owner' and app.community_role(community_id) in ('owner', 'admin'));
-- Admins remove members; anyone except the owner may leave.
create policy cmembers_delete on app.community_members for delete to ctrack_app
  using (role <> 'owner' and (app.community_role(community_id) in ('owner', 'admin') or user_id = app.current_user_id()));

create policy invites_select on app.community_invites for select to ctrack_app
  using (app.community_role(community_id) in ('owner', 'admin') or lower(email) = lower(app.my_email()));
create policy invites_insert on app.community_invites for insert to ctrack_app
  with check (app.community_role(community_id) in ('owner', 'admin') and invited_by = app.current_user_id());
create policy invites_delete on app.community_invites for delete to ctrack_app
  using (app.community_role(community_id) in ('owner', 'admin'));

grant select, insert, update, delete on app.communities, app.community_invites to ctrack_app;
grant select, update, delete on app.community_members to ctrack_app;
grant select on app.communities, app.community_members to ctrack_worker;

revoke execute on function app.my_invitations(), app.community_role(uuid), app.my_email(), app.accept_invite(uuid), app.decline_invite(uuid),
  app.can_view_shared(uuid, uuid, uuid), app.can_edit_shared(uuid, uuid, uuid), app.add_community_owner() from public;
grant execute on function app.my_invitations(), app.community_role(uuid), app.my_email(), app.accept_invite(uuid), app.decline_invite(uuid),
  app.can_view_shared(uuid, uuid, uuid), app.can_edit_shared(uuid, uuid, uuid) to ctrack_app;
grant execute on function app.community_role(uuid), app.can_view_shared(uuid, uuid, uuid), app.can_edit_shared(uuid, uuid, uuid)
  to ctrack_worker;
-- ctrack_admin: nothing.
