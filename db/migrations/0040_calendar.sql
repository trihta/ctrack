-- The dates the app knows already, as one list: for the Calendar page and for the feed other calendars read. It runs as whoever asks, so
-- everybody gets what they may see and nothing else.
create function app.calendar(p_from date, p_to date)
returns table (r_kind text, r_id uuid, r_on date, r_title text, r_minor bigint, r_currency text, r_community uuid, r_mine boolean)
language sql stable as $$
  -- Planned costs with their repeats, counted from the first date and on their own day, so that the 31st doesn't creep to the 28th.
  select 'planned', r.id, x.d, r.name, r.expected_minor, r.currency::text, r.community_id, r.owner_id is not distinct from app.current_user_id()
  from app.recurring_costs r
  cross join lateral generate_series(0, case when r.interval_unit is null then 0 else
    greatest(0, (p_to - r.next_due) / (r.interval_count * case r.interval_unit when 'day' then 1 when 'week' then 7 when 'month' then 28 else 365 end)) end) n
  cross join lateral (select case when n = 0 then r.next_due when r.interval_unit = 'day' then r.next_due + n * r.interval_count when r.interval_unit = 'week' then r.next_due + 7 * n * r.interval_count
    else app.day_in_month((date_trunc('month', r.next_due::timestamp) + make_interval(months => n * r.interval_count * case r.interval_unit when 'year' then 12 else 1 end))::date, r.due_day) end as d) x
  where r.active and r.kind = 'cost' and x.d between p_from and p_to
  union all
  select 'loan', a.id, s.r_due, a.name, s.r_instalment, a.currency::text, a.community_id, a.owner_id is not distinct from app.current_user_id()
  from app.loan_terms t join app.accounts a on a.id = t.account_id cross join lateral app.loan_plan(a.id) s
  where not a.archived and s.r_due between p_from and p_to
  union all
  select 'document', d.id, d.valid_until, d.title, null, null, d.community_id, d.owner_id is not distinct from app.current_user_id()
  from app.documents d where d.deleted_at is null and d.valid_until between p_from and p_to
  union all
  select 'notice', d.id, d.valid_until - d.notice_days, d.title, null, null, d.community_id, d.owner_id is not distinct from app.current_user_id()
  from app.documents d where d.deleted_at is null and d.notice_days > 0 and d.valid_until - d.notice_days between p_from and p_to
  union all
  select 'warranty', i.id, i.warranty_until, i.name, null, null, i.community_id, i.owner_id is not distinct from app.current_user_id()
  from app.items i where i.status = 'active' and i.warranty_until between p_from and p_to
  union all
  -- Several packs of the same thing on one day are one line.
  select 'food', p.id, b.best_before, p.name, null, null, p.community_id, p.owner_id is not distinct from app.current_user_id()
  from app.stock_batches b join app.products p on p.id = b.product_id where b.status = 'active' and b.best_before between p_from and p_to
  group by p.id, b.best_before, p.name, p.community_id, p.owner_id
  union all
  select x.kind, p.id, x.d, p.name, null, null, p.community_id, p.owner_id is not distinct from app.current_user_id()
  from app.projects p cross join lateral (values ('project-start', p.starts_on), ('project-end', p.ends_on)) x (kind, d)
  where p.status <> 'done' and x.d between p_from and p_to
$$;
revoke all on function app.calendar(date, date) from public;
grant execute on function app.calendar(date, date) to ctrack_app;

-- One secret address per person, which a phone's or Google's calendar reads without signing in. Whoever has it sees what was chosen here, and
-- those calendars store it: that is why amounts are left out unless wanted. Only the hash of the secret is kept. ctrack_admin and
-- ctrack_worker: nothing.
create table app.calendar_feeds (
  user_id      uuid primary key default app.current_user_id() references app.users (id) on delete cascade,
  token_hash   bytea not null unique check (octet_length(token_hash) = 32),
  kinds        text[] not null check (cardinality(kinds) between 1 and 5 and kinds <@ array['payments', 'documents', 'warranties', 'food', 'projects']),
  amounts      boolean not null default false,
  created_at   timestamptz not null default now(),
  last_read_at timestamptz
);
alter table app.calendar_feeds enable row level security;
create policy calendar_feeds_own on app.calendar_feeds to ctrack_app using (user_id = app.current_user_id()) with check (user_id = app.current_user_id());
grant select (user_id, kinds, amounts, created_at, last_read_at), insert (token_hash, kinds, amounts), update (kinds, amounts), delete on app.calendar_feeds to ctrack_app;

-- For a calendar that has the secret: whose feed it is, and what belongs into it. Nothing for somebody who is disabled.
create function app.calendar_feed_open(p_hash bytea) returns table (r_user uuid, r_kinds text[], r_amounts boolean, r_language text)
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  update app.calendar_feeds f set last_read_at = now()
  where f.token_hash = p_hash and (f.last_read_at is null or f.last_read_at < now() - interval '10 minutes') and exists (select 1 from app.users u where u.id = f.user_id and u.status = 'active');
  return query select f.user_id, f.kinds, f.amounts, case when s.language_forced then s.language else coalesce(p.language, s.language) end
    from app.calendar_feeds f join app.users u on u.id = f.user_id and u.status = 'active'
    cross join app.system_settings s left join app.user_preferences p on p.user_id = f.user_id where f.token_hash = p_hash;
end
$$;
revoke all on function app.calendar_feed_open(bytea) from public;
grant execute on function app.calendar_feed_open(bytea) to ctrack_app;
