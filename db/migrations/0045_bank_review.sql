-- After the review of 25 December (docs/reviews): payments a source brings that aren't clear wait for the person, balances have a day, and what
-- helps to recognise a payment outlives whoever imported it. ctrack_admin: nothing new.

-- ---------- payments that wait for a decision ----------
-- ask: kept with its contents until the person has decided. reason: same (an entry could be this one), transfer (an entry could be its other half) or
-- currency (it is in another one than the account).
alter table app.import_staging drop constraint import_staging_status_check;
alter table app.import_staging
  add constraint import_staging_status_check check (status in ('new', 'ask', 'posted', 'duplicate', 'ignored', 'error')),
  add column reason text check (reason in ('same', 'transfer', 'currency')),
  add column suggested uuid references app.entries (id) on delete set null,
  add constraint import_staging_ask check (status <> 'ask' or (payload is not null and reason is not null));
create index import_staging_ask_idx on app.import_staging (connection_id) where status = 'ask';
create index import_staging_suggested_idx on app.import_staging (suggested) where suggested is not null;
create policy staging_own on app.import_staging for select to ctrack_app using (exists (select 1 from app.integration_connections c where c.id = connection_id and c.user_id = app.current_user_id()));
create policy staging_decide on app.import_staging for update to ctrack_app
  using (exists (select 1 from app.integration_connections c where c.id = connection_id and c.user_id = app.current_user_id()))
  with check (exists (select 1 from app.integration_connections c where c.id = connection_id and c.user_id = app.current_user_id()));
grant select, update (status, payload, reason, suggested, entry_id) on app.import_staging to ctrack_app;

-- ---------- a balance is that of a day ----------
alter table app.integration_connections add column source_balance_on date;
-- What the account had here at the end of that day.
create function app.balance_on(p_account uuid, p_day date) returns bigint
language sql stable security definer set search_path = app, pg_temp as $$
  select a.opening_minor + coalesce((select sum(m.minor) from (
      select case e.kind when 'income' then e.amount_minor else -e.amount_minor end as minor from app.entries e where e.account_id = a.id and e.occurred_on <= p_day
      union all select coalesce(e.to_amount_minor, e.amount_minor) from app.entries e where e.to_account_id = a.id and e.occurred_on <= p_day) m), 0)
  from app.accounts a where a.id = p_account and app.member_role(a.id) is not null
$$;
revoke all on function app.balance_on(uuid, date) from public;
grant execute on function app.balance_on(uuid, date) to ctrack_app, ctrack_worker;

-- As in 0043, for the day the balance is of, and not while payments wait: they would be missing in it.
create or replace function app.match_source_balance(p_connection uuid) returns boolean
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  c record;
begin
  select x.account_id, x.source_balance_minor, x.source_balance_on into c from app.integration_connections x
  where x.id = p_connection and x.user_id = app.current_user_id() and x.source_balance_minor is not null and x.source_balance_on is not null and app.member_role(x.account_id) = 'owner'
    and not exists (select 1 from app.import_staging s where s.connection_id = x.id and s.status = 'ask');
  if not found then return false; end if;
  perform 1 from app.accounts where id = c.account_id for update;
  update app.accounts set opening_minor = opening_minor + c.source_balance_minor - app.balance_on(id, c.source_balance_on) where id = c.account_id;
  return true;
end
$$;

-- ---------- a payment is recognised also when whoever imported it is gone ----------
alter table app.bank_refs alter column created_by drop not null;
alter table app.bank_refs drop constraint bank_refs_created_by_fkey;
alter table app.bank_refs add constraint bank_refs_created_by_fkey foreign key (created_by) references app.users (id) on delete set null;

-- ---------- questions for somebody's computer don't outlive the pairing ----------
create function app.forget_plugin_questions() returns trigger
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  delete from app.plugin_questions q where q.user_id = old.user_id and q.plugin = old.plugin;
  return null;
end
$$;
revoke all on function app.forget_plugin_questions() from public;
create trigger plugin_computers_questions after delete on app.plugin_computers for each row execute function app.forget_plugin_questions();
-- As in 0043, and it tidies up the questions nobody waits for.
CREATE OR REPLACE FUNCTION app.queue_source_reads()
 RETURNS integer
 LANGUAGE sql
 SECURITY DEFINER
 SET search_path TO 'app', 'pg_temp'
AS $function$
  delete from app.plugin_questions where asked_at < now() - interval '15 minutes'; -- also when no computer asks any more
  with due as (
    update app.integration_connections c set next_sync_at = now() + interval '12 hours'
    where c.plugin is not null and c.next_sync_at <= now() and c.status in ('pending', 'active') and c.account_id is not null
      and exists (select 1 from app.users u join app.plugin_people m on m.user_id = u.id join app.plugins p on p.id = m.plugin and p.state = 'on'
                  where u.id = c.user_id and u.status = 'active' and m.plugin = c.plugin and 'add:entries' = any (m.allowed))
    returning c.id),
  queued as (insert into app.jobs (kind, payload) select 'integration.sync', jsonb_build_object('connectionId', id) from due returning 1)
  select count(*)::integer from queued
$function$;
