-- Plugins (docs/plugins.md). Which ones the admin has installed, and which each person has switched on, with what they allowed it.

create table app.plugins (
  id           text primary key check (id ~ '^[a-z][a-z0-9]{1,29}$'),
  state        text not null default 'on' check (state in ('on', 'off', 'removed')), -- removed: uninstalled, but people's settings and data were kept
  installed_at timestamptz not null default now(),
  changed_at   timestamptz not null default now()
);

create table app.plugin_people (
  user_id uuid not null default app.current_user_id() references app.users (id) on delete cascade,
  plugin  text not null references app.plugins (id) on delete cascade,
  allowed text[] not null default '{}' check (cardinality(allowed) <= 20), -- the rights as they were when the person agreed: a plugin that wants more asks again
  since   timestamptz not null default now(),
  primary key (user_id, plugin)
);
create index plugin_people_plugin_idx on app.plugin_people (plugin);

alter table app.plugins enable row level security;
alter table app.plugin_people enable row level security;
create policy plugins_read on app.plugins for select to ctrack_app, ctrack_worker, ctrack_admin using (true);
create policy plugins_admin on app.plugins for all to ctrack_admin using (true) with check (true);
-- Only while it is installed can it be switched on.
create policy plugin_people_own on app.plugin_people to ctrack_app using (user_id = app.current_user_id())
  with check (user_id = app.current_user_id() and exists (select 1 from app.plugins p where p.id = plugin and p.state = 'on'));
create policy plugin_people_worker on app.plugin_people for select to ctrack_worker using (user_id = app.current_user_id());

grant select on app.plugins to ctrack_app, ctrack_worker, ctrack_admin;
grant insert (id, state), update (state, changed_at), delete on app.plugins to ctrack_admin;
grant select, insert (plugin, allowed), update (allowed, since), delete on app.plugin_people to ctrack_app;
grant select on app.plugin_people to ctrack_worker;

-- The console: how many people use a plugin, never who.
create function app.plugin_use() returns table (r_plugin text, r_people bigint)
language sql stable security definer set search_path = app, pg_temp as $$
  select p.plugin, count(*) from app.plugin_people p join app.users u on u.id = p.user_id and u.status = 'active' group by p.plugin
$$;
revoke all on function app.plugin_use() from public;
grant execute on function app.plugin_use() to ctrack_admin;
