-- Analytics (docs/analytics.md): views a person has saved. The figures themselves are not stored: they come from the entries each time.
create table app.analytics_views (
  id         uuid primary key default gen_random_uuid(),
  owner_id   uuid not null default app.current_user_id() references app.users (id) on delete cascade,
  name       text not null constraint analytics_views_name_length check (length(trim(name)) between 1 and 100),
  -- What the page needs to show it again: the filters with their names, the grouping and the period. Never an amount that was added up.
  query      jsonb not null constraint analytics_views_query_size check (jsonb_typeof(query) = 'object' and length(query::text) <= 20000),
  created_at timestamptz not null default now()
);
create unique index analytics_views_name_idx on app.analytics_views (owner_id, lower(trim(name)));
alter table app.analytics_views enable row level security;
create policy analytics_views_own on app.analytics_views for all to ctrack_app using (owner_id = app.current_user_id()) with check (owner_id = app.current_user_id());
grant select, insert, update, delete on app.analytics_views to ctrack_app;

-- They name shops and categories, so they go with everything else one owns.
do $do$
declare f text := pg_get_functiondef('app.reset_my_data()'::regprocedure);
begin
  if strpos(f, $t$'cost_centres', 'projects', 'recurring_costs'$t$) = 0 then raise exception 'reset_my_data has another list'; end if;
  execute replace(f, $t$'cost_centres', 'projects', 'recurring_costs'$t$, $t$'cost_centres', 'analytics_views', 'projects', 'recurring_costs'$t$);
end $do$;
