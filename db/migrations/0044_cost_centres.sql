-- Cost centres (docs/cost-centres.md): what something costs, such as the household, whoever paid. They hold no money: the payment stays where it was
-- made, and is counted here. ctrack_admin and ctrack_worker: nothing.
create table app.cost_centres (
  id                uuid primary key default gen_random_uuid(),
  owner_id          uuid references app.users (id),
  shared_account_id uuid references app.accounts (id) on delete set null constraint cost_centres_not_on_accounts check (shared_account_id is null), -- only so that the shared rules fit
  community_id      uuid references app.communities (id) on delete cascade,
  name              text not null constraint cost_centres_name_length check (length(trim(name)) between 1 and 100),
  note              text constraint cost_centres_note_length check (length(note) <= 2000),
  currency          char(3) not null references app.currencies (code),
  archived          boolean not null default false,
  created_at        timestamptz not null default now(),
  constraint cost_centres_has_home check (owner_id is not null or community_id is not null)
);
create index cost_centres_owner_idx on app.cost_centres (owner_id);
create index cost_centres_community_idx on app.cost_centres (community_id) where community_id is not null;
create trigger cost_centres_keep_home before update on app.cost_centres for each row execute function app.keep_home();
create trigger cost_centres_check_home before insert on app.cost_centres for each row execute function app.check_new_home();
create trigger cost_centres_created before update of created_at on app.cost_centres for each row execute function app.keep_created();

-- A payment, or a part of it, that counts for a cost centre. amount_minor null: all of it, whatever the payment is changed to later. A receipt can
-- be split among several; together never more than was paid, so money is never counted twice.
create table app.cost_centre_entries (
  entry_id     uuid not null references app.entries (id) on delete cascade,
  centre_id    uuid not null references app.cost_centres (id) on delete cascade,
  amount_minor bigint constraint cost_centre_entries_amount check (amount_minor > 0),
  primary key (entry_id, centre_id)
);
create index cost_centre_entries_centre_idx on app.cost_centre_entries (centre_id);

create function app.can_view_cost_centre(p_centre uuid) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select exists (select 1 from app.cost_centres c where c.id = p_centre and app.can_view_shared(c.owner_id, null, c.community_id))
$$;
create function app.can_edit_cost_centre(p_centre uuid) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select exists (select 1 from app.cost_centres c where c.id = p_centre and app.can_edit_shared(c.owner_id, null, c.community_id))
$$;

-- Checked at the end of the transaction, so that parts can be replaced one by one. Definer: some parts can be in a centre the person doesn't see.
create function app.check_cost_parts() returns trigger
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  v_entry uuid;
  e app.entries;
  n bigint;
  whole bigint;
  parts bigint;
begin
  v_entry := case when tg_table_name = 'entries' then (to_jsonb(new) ->> 'id')::uuid else (to_jsonb(new) ->> 'entry_id')::uuid end;
  select count(*), count(*) filter (where amount_minor is null), coalesce(sum(amount_minor), 0) into n, whole, parts from app.cost_centre_entries where entry_id = v_entry;
  if n = 0 then return null; end if;
  select * into e from app.entries where id = v_entry for no key update; -- two at once would each see only their own part
  if not found then return null; end if;
  select count(*), count(*) filter (where amount_minor is null), coalesce(sum(amount_minor), 0) into n, whole, parts from app.cost_centre_entries where entry_id = v_entry;
  if e.kind = 'transfer' or exists (select 1 from app.cost_centre_entries x join app.cost_centres c on c.id = x.centre_id where x.entry_id = v_entry and c.currency <> e.currency) then
    raise exception 'A cost centre takes expenses and income in its own currency' using errcode = '23514';
  end if;
  if whole > 0 and n > 1 or parts > e.amount_minor then
    raise exception 'The parts for cost centres are more than the amount' using errcode = '23514';
  end if;
  return null;
end
$$;
create constraint trigger cost_centre_entries_parts after insert or update on app.cost_centre_entries deferrable initially deferred for each row execute function app.check_cost_parts();
create constraint trigger entries_cost_parts after update of amount_minor, kind, currency on app.entries deferrable initially deferred for each row execute function app.check_cost_parts();

create function app.keep_centre_currency() returns trigger
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  if exists (select 1 from app.cost_centre_entries where centre_id = new.id) then
    raise exception 'The currency can''t change while payments are counted here' using errcode = '23514';
  end if;
  return new;
end
$$;
create trigger cost_centres_currency before update of currency on app.cost_centres for each row when (new.currency is distinct from old.currency) execute function app.keep_centre_currency();

alter table app.cost_centres enable row level security;
alter table app.cost_centre_entries enable row level security;
create policy cost_centres_select on app.cost_centres for select to ctrack_app using (app.can_view_shared(owner_id, null, community_id));
create policy cost_centres_insert on app.cost_centres for insert to ctrack_app
  with check (owner_id = app.current_user_id() and (community_id is null or app.community_role(community_id) in ('owner', 'admin', 'member')));
create policy cost_centres_update on app.cost_centres for update to ctrack_app
  using (app.can_edit_shared(owner_id, null, community_id)) with check (app.can_edit_shared(owner_id, null, community_id));
create policy cost_centres_delete on app.cost_centres for delete to ctrack_app
  using (owner_id = app.current_user_id() or (owner_id is null and app.community_role(community_id) in ('owner', 'admin')));

create policy cost_centre_entries_select on app.cost_centre_entries for select to ctrack_app using (app.can_view_cost_centre(centre_id));
-- Only one's own payments: everyone who sees the cost centre then sees their date and amount.
create policy cost_centre_entries_insert on app.cost_centre_entries for insert to ctrack_app
  with check (app.can_edit_cost_centre(centre_id) and exists (select 1 from app.entries e where e.id = entry_id and e.created_by = app.current_user_id()));
create policy cost_centre_entries_delete on app.cost_centre_entries for delete to ctrack_app
  using (app.can_edit_cost_centre(centre_id) or exists (select 1 from app.entries e where e.id = entry_id and e.created_by = app.current_user_id()));
grant select, insert, delete on app.cost_centres to ctrack_app;
grant update (name, note, currency, archived, community_id) on app.cost_centres to ctrack_app;
grant select, insert, delete on app.cost_centre_entries to ctrack_app;

-- What counts for a cost centre, for everyone who sees it: date, amount and who paid always; the rest only for those who may see that payment's
-- details anyway. Money that came back counts against it. "part": not all of the payment, said only to who may see the payment.
create function app.cost_centre_spending(p_centre uuid, p_from date, p_to date)
returns table (entry_id uuid, occurred_on date, minor bigint, part boolean, payer uuid, paid_by text, mine boolean, contact text, category text, account text, details_hidden boolean)
language sql stable security definer set search_path = app, pg_temp as $$
  select e.id, e.occurred_on, case when e.kind = 'income' then -1 else 1 end * coalesce(x.amount_minor, e.amount_minor),
         s.seen and x.amount_minor < e.amount_minor, u.id, coalesce(nullif(u.display_name, ''), u.email::text), e.created_by = app.current_user_id(),
         case when s.seen then d.payee_text end, case when s.seen then c.name end, case when app.member_role(e.account_id) is not null then a.name end, not s.seen
  from app.cost_centre_entries x
  join app.entries e on e.id = x.entry_id
  join app.accounts a on a.id = e.account_id
  join app.users u on u.id = e.created_by
  cross join lateral (select app.can_see_details(e.id) as seen) s
  left join app.entry_details d on d.entry_id = e.id
  left join app.categories c on c.id = d.category_id
  where x.centre_id = p_centre and e.occurred_on between p_from and p_to and app.can_view_cost_centre(p_centre)
$$;
revoke all on function app.can_view_cost_centre(uuid), app.can_edit_cost_centre(uuid), app.check_cost_parts(), app.keep_centre_currency(), app.cost_centre_spending(uuid, date, date) from public;
grant execute on function app.can_view_cost_centre(uuid), app.can_edit_cost_centre(uuid), app.cost_centre_spending(uuid, date, date) to ctrack_app;

-- ---------- as before, with cost centres: handing over, leaving, starting again ----------
CREATE OR REPLACE FUNCTION app.hand_over(p_kind text, p_id uuid, p_community uuid)
 RETURNS boolean
 LANGUAGE plpgsql
 SECURITY DEFINER
 SET search_path TO 'app', 'pg_temp'
AS $function$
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
    when 'document' then 'documents' when 'forecast' then 'forecasts' when 'cost-centre' then 'cost_centres' end;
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
$function$;

CREATE OR REPLACE FUNCTION app.release_shared(p_community uuid, p_user uuid)
 RETURNS void
 LANGUAGE plpgsql
 SECURITY DEFINER
 SET search_path TO 'app', 'pg_temp'
AS $function$
declare
  t text;
begin
  foreach t in array array['accounts', 'categories', 'payees', 'locations', 'location_types', 'items', 'products', 'recurring_costs', 'shopping_lists', 'shopping_items', 'projects', 'documents', 'forecasts', 'cost_centres', 'ocr_agents'] loop
    execute format('update app.%I set community_id = null where community_id = $1 and owner_id is not null and ($2 is null or owner_id = $2)', t)
      using p_community, p_user;
  end loop;
end
$function$;

CREATE OR REPLACE FUNCTION app.reset_my_data()
 RETURNS void
 LANGUAGE plpgsql
 SECURITY DEFINER
 SET search_path TO 'app', 'pg_temp'
AS $function$
declare
  me uuid := app.current_user_id();
  own uuid[];
  t text;
begin
  if me is null then raise exception 'not allowed' using errcode = '42501'; end if;
  select coalesce(array_agg(id), '{}') into own from app.accounts where owner_id = me;

  -- Other people's and communities' records don't go along because they are shared on, or about, something that goes.
  foreach t in array array['categories', 'payees', 'locations', 'location_types', 'items', 'products', 'recurring_costs', 'shopping_lists', 'shopping_items', 'projects', 'documents', 'forecasts'] loop
    execute format('update app.%I set shared_account_id = null where owner_id is distinct from $2 and shared_account_id = any ($1)', t) using own, me;
  end loop;
  update app.recurring_costs r set item_id = null where r.owner_id is distinct from me and r.item_id in (select id from app.items where owner_id = me);
  update app.recurring_costs r set product_id = null where r.owner_id is distinct from me and r.product_id in (select id from app.products where owner_id = me);
  update app.shopping_items s set product_id = null where s.owner_id is distinct from me and s.product_id in (select id from app.products where owner_id = me);
  update app.forecast_rows r set category_id = null, account_id = null, label = 'Deleted'
  from app.forecasts f
  where f.id = r.forecast_id and f.owner_id is distinct from me
    and (r.category_id in (select id from app.categories where owner_id = me) or r.account_id = any (own));

  -- Accounts with their entries.
  delete from app.loan_payments p where p.account_id = any (own)
    or exists (select 1 from app.entries e where e.id in (p.principal_entry_id, p.interest_entry_id) and e.account_id = any (own));
  update app.accounts set kind = 'real', parent_id = null where parent_id = any (own) and not id = any (own);
  delete from app.entries where account_id = any (own) and (to_account_id is null or to_account_id = any (own));
  update app.entries set kind = 'expense', to_account_id = null, to_amount_minor = null where to_account_id = any (own);
  update app.entries e set kind = 'income', account_id = to_account_id, to_account_id = null, amount_minor = coalesce(to_amount_minor, amount_minor), to_amount_minor = null,
    currency = (select a.currency from app.accounts a where a.id = e.to_account_id)
  where account_id = any (own);
  delete from app.accounts where id = any (own);

  -- Everything else one owns, and what only served one's own work. A line one put on somebody else's list stays on it.
  delete from app.receipt_scans where created_by = me;
  delete from app.shopping_items s where s.owner_id = me and (s.list_id is null or s.list_id in (select id from app.shopping_lists where owner_id = me));
  foreach t in array array['documents', 'forecasts', 'cost_centres', 'projects', 'recurring_costs', 'shopping_lists', 'items', 'products', 'locations', 'location_types', 'payees', 'categories', 'cards', 'plugin_records'] loop
    execute format('delete from app.%I where owner_id = $1', t) using me;
  end loop;
  delete from app.imports where user_id = me;
  delete from app.import_memory where user_id = me;
  delete from app.integration_connections where user_id = me;
  delete from app.product_aliases where learned_by = me;
end
$function$;

CREATE OR REPLACE FUNCTION app.my_data_counts()
 RETURNS TABLE(accounts bigint, entries bigint, others bigint, planned bigint, assets bigint, documents bigint, projects bigint, lists bigint, shared bigint)
 LANGUAGE sql
 STABLE SECURITY DEFINER
 SET search_path TO 'app', 'pg_temp'
AS $function$
  with own as (select id, community_id from app.accounts where owner_id = app.current_user_id()),
       gone as (select e.created_by from app.entries e where e.account_id in (select id from own) and (e.to_account_id is null or e.to_account_id in (select id from own)))
  select (select count(*) from own), (select count(*) from gone), (select count(*) from gone where created_by <> app.current_user_id()),
         (select count(*) from app.recurring_costs where owner_id = app.current_user_id()), (select count(*) from app.items where owner_id = app.current_user_id()),
         (select count(*) from app.documents where owner_id = app.current_user_id()), (select count(*) from app.projects where owner_id = app.current_user_id()),
         (select count(*) from app.shopping_lists where owner_id = app.current_user_id()),
         (select count(*) from own o where o.community_id is not null or exists (select 1 from app.account_members m where m.account_id = o.id and m.user_id <> app.current_user_id()))
           + (select count(*) from (select owner_id, community_id, shared_account_id from app.items union all select owner_id, community_id, shared_account_id from app.products
                union all select owner_id, community_id, shared_account_id from app.recurring_costs union all select owner_id, community_id, shared_account_id from app.projects
                union all select owner_id, community_id, shared_account_id from app.documents union all select owner_id, community_id, shared_account_id from app.shopping_lists
                union all select owner_id, community_id, shared_account_id from app.forecasts union all select owner_id, community_id, shared_account_id from app.categories
                union all select owner_id, community_id, shared_account_id from app.payees union all select owner_id, community_id, shared_account_id from app.cost_centres) x
              where x.owner_id = app.current_user_id() and (x.community_id is not null or x.shared_account_id is not null))
$function$;

-- An expense that counts for a cost centre never becomes half of a transfer by itself.
CREATE OR REPLACE FUNCTION app.import_candidates(p_accounts uuid[], p_from date, p_to date)
 RETURNS TABLE(r_entry uuid, r_account uuid, r_on date, r_minor bigint, r_name text, r_kind text, r_mine boolean)
 LANGUAGE sql
 STABLE SECURITY DEFINER
 SET search_path TO 'app', 'pg_temp'
AS $function$
  with acc as (select a.id, a.id = any (p_accounts) as given from app.accounts a
               where (a.id = any (p_accounts) or a.currency in (select currency from app.accounts where id = any (p_accounts) and app.member_role(id) is not null))
                 and app.member_role(a.id) in ('owner', 'manager', 'contributor')),
  seen as (
    select e.id, e.account_id as acc, e.occurred_on, case when e.kind = 'income' then e.amount_minor else -e.amount_minor end as minor, e.kind, e.created_by
    from app.entries e where e.occurred_on between p_from and p_to and e.account_id in (select id from acc)
    union all
    select e.id, e.to_account_id, e.occurred_on, coalesce(e.to_amount_minor, e.amount_minor), e.kind, e.created_by
    from app.entries e where e.occurred_on between p_from and p_to and e.to_account_id in (select id from acc)
    union all
    select e.id, e.account_id, e.occurred_on, -e.amount_minor - i.amount_minor, 'transfer', e.created_by
    from app.loan_payments p join app.entries e on e.id = p.principal_entry_id join app.entries i on i.id = p.interest_entry_id
    where e.occurred_on between p_from and p_to and e.account_id = any (p_accounts) and i.account_id = e.account_id and app.can_see_details(e.id)
  )
  select s.id, s.acc, s.occurred_on, s.minor, case when app.can_see_details(s.id) then d.payee_text end, s.kind,
         s.created_by = app.current_user_id() and not exists (select 1 from app.receipts r where r.entry_id = s.id) and not exists (select 1 from app.project_entries x where x.entry_id = s.id) and not exists (select 1 from app.cost_centre_entries k where k.entry_id = s.id)
         and not exists (select 1 from app.loan_payments l where s.id in (l.principal_entry_id, l.interest_entry_id))
  from seen s join acc on acc.id = s.acc left join app.entry_details d on d.entry_id = s.id
  where acc.given or (s.kind <> 'transfer' and s.created_by = app.current_user_id())
$function$;
