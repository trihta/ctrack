-- Projects (issue #56), first step: estimating what something bigger will cost before the money is spent.
-- Nothing here changes an account's balance. Design: docs/superpowers/specs/2026-12-22-projects-design.md

create table app.projects (
  id                uuid primary key default gen_random_uuid(),
  owner_id          uuid references app.users (id),
  shared_account_id uuid references app.accounts (id) on delete cascade, -- not offered in the app; keeps the shared rules uniform
  community_id      uuid references app.communities (id) on delete cascade,
  name              text not null check (length(trim(name)) between 1 and 100),
  note              text,
  currency          char(3) not null references app.currencies (code),
  budget_minor      bigint check (budget_minor >= 0),
  reserve_percent   numeric(5, 2) not null default 10 check (reserve_percent between 0 and 100),
  starts_on         date,
  ends_on           date,
  status            text not null default 'planning' check (status in ('planning', 'active', 'done')),
  created_at        timestamptz not null default now(),
  constraint projects_has_home check (owner_id is not null or community_id is not null),
  constraint projects_dates check (ends_on is null or starts_on is null or ends_on >= starts_on)
);

create table app.project_sections (
  id         uuid primary key default gen_random_uuid(),
  project_id uuid not null references app.projects (id) on delete cascade,
  name       text not null check (length(trim(name)) between 1 and 100),
  position   double precision not null default extract(epoch from clock_timestamp()),
  unique (id, project_id)
);

-- What is needed. Its price is its own, or that of the chosen offer when there are offers.
create table app.project_lines (
  id               uuid primary key default gen_random_uuid(),
  project_id       uuid not null references app.projects (id) on delete cascade,
  section_id       uuid not null,
  text             text not null check (length(trim(text)) between 1 and 300),
  qty              numeric(12, 3) not null default 1 check (qty > 0),
  unit             text check (length(unit) <= 20),
  unit_price_minor bigint check (unit_price_minor >= 0), -- null: not known yet
  contact          text,
  link             text check (link ~ '^https?://'),
  note             text,
  state            text not null default 'idea' check (state in ('idea', 'decided', 'bought')),
  position         double precision not null default extract(epoch from clock_timestamp()),
  -- A line's section is always one of its own project.
  foreign key (section_id, project_id) references app.project_sections (id, project_id) on delete cascade
);
create index project_lines_project_idx on app.project_lines (project_id, section_id, position);

-- Alternatives for one line, per unit like the line's own price. Exactly one is chosen.
create table app.project_offers (
  id               uuid primary key default gen_random_uuid(),
  line_id          uuid not null references app.project_lines (id) on delete cascade,
  name             text not null check (length(trim(name)) between 1 and 200),
  unit_price_minor bigint not null check (unit_price_minor >= 0),
  link             text check (link ~ '^https?://'),
  chosen           boolean not null default false,
  position         int not null default 0
);
create index project_offers_line_idx on app.project_offers (line_id);
create unique index project_offers_one_chosen on app.project_offers (line_id) where chosen;

create trigger projects_keep_home before update on app.projects for each row execute function app.keep_home();

-- ---------- access ----------
create function app.can_view_project(p_project uuid) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select exists (select 1 from app.projects p where p.id = p_project and app.can_view_shared(p.owner_id, p.shared_account_id, p.community_id))
$$;
-- A finished project is read-only until it is opened again.
create function app.can_edit_project(p_project uuid) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select exists (select 1 from app.projects p where p.id = p_project and p.status <> 'done' and app.can_edit_shared(p.owner_id, p.shared_account_id, p.community_id))
$$;
create function app.project_of_line(p_line uuid) returns uuid
language sql stable security definer set search_path = app, pg_temp as $$
  select project_id from app.project_lines where id = p_line
$$;

alter table app.projects enable row level security;
alter table app.project_sections enable row level security;
alter table app.project_lines enable row level security;
alter table app.project_offers enable row level security;

create policy projects_select on app.projects for select to ctrack_app using (app.can_view_shared(owner_id, shared_account_id, community_id));
create policy projects_insert on app.projects for insert to ctrack_app
  with check (owner_id = app.current_user_id() and shared_account_id is null
              and (community_id is null or app.community_role(community_id) in ('owner', 'admin', 'member')));
create policy projects_update on app.projects for update to ctrack_app
  using (app.can_edit_shared(owner_id, shared_account_id, community_id))
  with check (app.can_edit_shared(owner_id, shared_account_id, community_id));
create policy projects_delete on app.projects for delete to ctrack_app
  using (owner_id = app.current_user_id() or (owner_id is null and app.community_role(community_id) in ('owner', 'admin')));

create policy project_sections_select on app.project_sections for select to ctrack_app using (app.can_view_project(project_id));
create policy project_sections_write on app.project_sections for all to ctrack_app
  using (app.can_edit_project(project_id)) with check (app.can_edit_project(project_id));
create policy project_lines_select on app.project_lines for select to ctrack_app using (app.can_view_project(project_id));
create policy project_lines_write on app.project_lines for all to ctrack_app
  using (app.can_edit_project(project_id)) with check (app.can_edit_project(project_id));
create policy project_offers_select on app.project_offers for select to ctrack_app using (app.can_view_project(app.project_of_line(line_id)));
create policy project_offers_write on app.project_offers for all to ctrack_app
  using (app.can_edit_project(app.project_of_line(line_id))) with check (app.can_edit_project(app.project_of_line(line_id)));

grant select, insert, update, delete on app.projects, app.project_sections, app.project_lines, app.project_offers to ctrack_app;

-- ---------- totals: one place that knows how they are counted ----------
create view app.project_line_totals with (security_invoker = true) as
  select l.id, l.project_id, l.section_id, l.state,
         round(l.qty * coalesce(o.chosen, l.unit_price_minor))::bigint as chosen_minor,
         round(l.qty * coalesce(o.low, l.unit_price_minor))::bigint as low_minor,
         round(l.qty * coalesce(o.high, l.unit_price_minor))::bigint as high_minor
  from app.project_lines l
  left join lateral (select min(unit_price_minor) as low, max(unit_price_minor) as high, max(unit_price_minor) filter (where chosen) as chosen
                     from app.project_offers where line_id = l.id) o on true;
create view app.project_totals with (security_invoker = true) as
  select p.id as project_id,
         coalesce(sum(t.chosen_minor), 0)::bigint as chosen_minor, coalesce(sum(t.low_minor), 0)::bigint as low_minor, coalesce(sum(t.high_minor), 0)::bigint as high_minor,
         coalesce(sum(t.chosen_minor) filter (where t.state in ('decided', 'bought')), 0)::bigint as decided_minor,
         coalesce(sum(t.chosen_minor) filter (where t.state = 'bought'), 0)::bigint as bought_minor,
         round(coalesce(sum(t.chosen_minor), 0) * (1 + p.reserve_percent / 100))::bigint as with_reserve_minor,
         count(t.id)::int as lines, (count(t.id) filter (where t.chosen_minor is null))::int as unpriced
  from app.projects p left join app.project_line_totals t on t.project_id = p.id
  group by p.id, p.reserve_percent;
grant select on app.project_line_totals, app.project_totals to ctrack_app;

-- ---------- handing over, leaving, deleting: now with projects ----------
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
    when 'shopping-list' then 'shopping_lists' when 'project' then 'projects' end;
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
  foreach t in array array['accounts', 'categories', 'payees', 'locations', 'location_types', 'items', 'products', 'recurring_costs', 'shopping_lists', 'shopping_items', 'projects', 'ocr_agents'] loop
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
  foreach t in array array['categories', 'payees', 'locations', 'location_types', 'items', 'products', 'recurring_costs', 'shopping_lists', 'shopping_items', 'projects'] loop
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

revoke execute on function app.can_view_project(uuid), app.can_edit_project(uuid), app.project_of_line(uuid) from public;
grant execute on function app.can_view_project(uuid), app.can_edit_project(uuid), app.project_of_line(uuid) to ctrack_app;
-- ctrack_admin and ctrack_worker: nothing.
