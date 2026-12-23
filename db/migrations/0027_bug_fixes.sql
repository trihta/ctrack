-- Fixes from the review of 2026-12-23. No new tables. ctrack_admin and ctrack_worker: nothing.

-- ---------- deleting a community leaves everyone's own records alone ----------
-- A plan on a category or account that is deleted with its community keeps its amounts, under the name it had.
alter table app.forecast_rows add column label text check (length(trim(label)) > 0);
alter table app.forecast_rows drop constraint forecast_rows_what;
alter table app.forecast_rows add constraint forecast_rows_what check (
  num_nonnulls(category_id, grp, account_id, label) = 1 and (label is not null or (kind = 'saving') = (account_id is not null)));
alter table app.forecast_rows drop constraint forecast_rows_forecast_id_kind_category_id_grp_account_id_key;
create unique index forecast_rows_once on app.forecast_rows (forecast_id, kind, category_id, grp, account_id) nulls not distinct where label is null;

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
  foreach t in array array['categories', 'payees', 'locations', 'location_types', 'items', 'products', 'recurring_costs', 'shopping_lists', 'shopping_items', 'projects', 'documents', 'forecasts'] loop
    execute format('update app.%I set shared_account_id = null where owner_id is not null and shared_account_id = any ($1)', t) using own;
  end loop;
  -- Nor because it was about one of the community's assets, items, categories or accounts.
  update app.recurring_costs r set item_id = null where r.owner_id is not null
    and r.item_id in (select id from app.items where community_id = p_community and owner_id is null);
  update app.recurring_costs r set product_id = null where r.owner_id is not null
    and r.product_id in (select id from app.products where community_id = p_community and owner_id is null);
  update app.shopping_items s set product_id = null where s.owner_id is not null
    and s.product_id in (select id from app.products where community_id = p_community and owner_id is null);
  -- The name only for someone who could still see it.
  update app.forecast_rows r set category_id = null, account_id = null,
    label = case when exists (select 1 from app.community_members m where m.community_id = p_community and m.user_id = f.owner_id)
                 then coalesce(nullif(trim(x.name), ''), 'Deleted') else 'Deleted' end
  from app.forecasts f, (select id, name from app.categories where community_id = p_community and owner_id is null
                         union all select id, name from app.accounts where id = any (own)) x
  where f.id = r.forecast_id and f.owner_id is not null and x.id in (r.category_id, r.account_id);

  update app.accounts set kind = 'real', parent_id = null where parent_id = any (own) and not id = any (own);
  delete from app.entries where account_id = any (own) and (to_account_id is null or to_account_id = any (own));
  update app.entries set kind = 'expense', to_account_id = null, to_amount_minor = null where to_account_id = any (own);
  -- What arrived stays as it arrived, in the currency of the account it came to.
  update app.entries e set kind = 'income', account_id = to_account_id, to_account_id = null, amount_minor = coalesce(to_amount_minor, amount_minor), to_amount_minor = null,
    currency = (select a.currency from app.accounts a where a.id = e.to_account_id)
  where account_id = any (own);
  delete from app.accounts where id = any (own);
  delete from app.communities where id = p_community;
  return true;
end
$$;

-- ---------- a receipt agent that no longer serves someone ----------
-- Disconnected, no longer shared, or its user left the community: they have to choose a reader again, and photos that wait for the
-- agent stop with a hint. They never go to the server's reader by themselves: that can be a cloud service, and whoever chose an
-- agent chose that their photos don't go there. Before, photos waited until they were deleted, new ones went to the server's reader
-- without a word, and the old choice blocked saving any setting.
create function app.leave_agent(p_agent uuid, p_user uuid) returns void
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  -- reader 'agent' without an agent: none chosen (also what deleting an agent leaves behind).
  update app.user_preferences p set receipt_agent_id = null
  where p.receipt_agent_id is not null and (p_agent is null or p.receipt_agent_id = p_agent) and (p_user is null or p.user_id = p_user)
    and not app.agent_serves_user(p.receipt_agent_id, p.user_id);
  update app.receipt_scans s set agent_id = null, lease_until = null, status = 'failed', reader = null, error = app.no_agent_text()
  where s.agent_id is not null and s.status in ('pending', 'reading') and (p_agent is null or s.agent_id = p_agent) and (p_user is null or s.created_by = p_user)
    and not app.agent_serves_user(s.agent_id, s.created_by);
end
$$;
create function app.no_agent_text() returns text language sql immutable as $$
  select 'Your receipt agent is not connected any more. Choose who reads your receipts under Settings, Receipt reading, then read it again.'
$$;
create or replace function app.route_scan(p_scan uuid) returns text
language plpgsql as $$
declare
  v_reader text;
  v_agent uuid;
begin
  select receipt_reader, receipt_agent_id into v_reader, v_agent from app.user_preferences
  where user_id = app.current_user_id();
  if v_reader = 'agent' then
    -- A paused agent keeps its receipts waiting: whoever shares it can't send other people's photos elsewhere by pausing.
    if v_agent is not null and app.agent_serves_user(v_agent, app.current_user_id()) then
      update app.receipt_scans set agent_id = v_agent where id = p_scan;
      return 'agent';
    end if;
    update app.receipt_scans set status = 'failed', error = app.no_agent_text() where id = p_scan;
    return 'none';
  end if;
  insert into app.jobs (kind, payload) values ('receipt.scan', jsonb_build_object('scanId', p_scan::text));
  return 'server';
end
$$;
create function app.agent_changed() returns trigger
language plpgsql security definer set search_path = app, pg_temp as $$ begin perform app.leave_agent(new.id, null); return null; end $$;
create trigger ocr_agents_leave after update of revoked_at, community_id on app.ocr_agents
  for each row when (new.revoked_at is distinct from old.revoked_at or new.community_id is distinct from old.community_id) execute function app.agent_changed();

create or replace function app.member_left() returns trigger
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  perform app.release_shared(old.community_id, old.user_id);
  perform app.leave_agent(null, old.user_id);
  return old;
end
$$;
revoke execute on function app.leave_agent(uuid, uuid), app.agent_changed(), app.no_agent_text() from public;
grant execute on function app.no_agent_text() to ctrack_app;
-- A paused agent is no reason to refuse other settings.
alter policy preferences_own on app.user_preferences
  with check (user_id = app.current_user_id() and (receipt_agent_id is null or app.agent_serves_user(receipt_agent_id, app.current_user_id())));
-- Those who are in this state already.
select app.leave_agent(null, null);

-- ---------- a project's amounts are in its currency ----------
create function app.keep_project_currency() returns trigger
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  if exists (select 1 from app.project_entries where project_id = new.id)
     or exists (select 1 from app.project_lines l where l.project_id = new.id
                and (l.unit_price_minor is not null or exists (select 1 from app.project_offers o where o.line_id = l.id)
                     or exists (select 1 from app.recurring_costs r where r.project_line_id = l.id))) then
    raise exception 'The currency can''t change while the project has prices, planned payments or spending' using errcode = '23514';
  end if;
  return new;
end
$$;
create trigger projects_currency before update of currency on app.projects
  for each row when (new.currency is distinct from old.currency) execute function app.keep_project_currency();
revoke execute on function app.keep_project_currency() from public;

-- ---------- the server's backup says how many documents it lacks ----------
drop function app.system_backup_prepare(uuid);
create function app.system_backup_prepare(p_agent uuid)
returns table (r_state text, r_id uuid, r_bytes bigint, r_sha256 text, r_error text, r_missing int)
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  b app.system_backups;
begin
  if not exists (select 1 from app.backup_agents where id = p_agent and owner_id is null and revoked_at is null) then
    raise exception 'not the server''s backup' using errcode = '42501';
  end if;
  update app.system_backups set error = 'other', finished_at = now() where created_at is null and error is null and requested_at < now() - interval '2 hours';
  select * into b from app.system_backups order by requested_at desc limit 1;
  if b.id is null or b.finished_at < now() - interval '10 minutes' then
    insert into app.system_backups default values on conflict do nothing;
    delete from app.system_backups where requested_at < now() - interval '90 days';
    return query select 'waiting', null::uuid, null::bigint, null::text, null::text, 0;
  else
    return query select case when b.error is not null then 'failed' when b.created_at is not null then 'ready' else 'waiting' end, b.id, b.bytes, b.sha256, b.error, b.missing_files;
  end if;
end
$$;
revoke execute on function app.system_backup_prepare(uuid) from public;
grant execute on function app.system_backup_prepare(uuid) to ctrack_app;

-- ---------- speed ----------
-- The newest entries first, without looking at all of them.
create index entries_newest_idx on app.entries (occurred_on desc, created_at desc);
-- Names in entries whose details the caller may see. Every name is looked up until one such entry is found; before, every entry was checked.
create index entry_details_payee_idx on app.entry_details (lower(trim(payee_text))) where trim(payee_text) <> '';
create function app.contact_names() returns setof text
language sql stable security definer set search_path = app, pg_temp as $$
  select v.name from (select distinct lower(trim(payee_text)) as k from app.entry_details where trim(payee_text) <> '') n
  cross join lateral (select trim(d.payee_text) as name from app.entry_details d
                      where trim(d.payee_text) <> '' and lower(trim(d.payee_text)) = n.k and app.can_see_details(d.entry_id) limit 1) v
$$;
revoke execute on function app.contact_names() from public;
grant execute on function app.contact_names() to ctrack_app;
