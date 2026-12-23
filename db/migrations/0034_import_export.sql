-- Importing lists and bank statements: what each import made, so that it can be undone, and which of the bank's lines are in the ledger already.
-- ctrack_admin: nothing.

create table app.imports (
  id         uuid primary key default gen_random_uuid(),
  user_id    uuid not null default app.current_user_id() references app.users (id) on delete cascade,
  list       text not null check (length(list) <= 40),
  account_id uuid references app.accounts (id) on delete set null, -- of a bank statement
  format     text not null check (length(format) <= 40),
  made       int not null default 0,
  linked     int not null default 0,
  created_at timestamptz not null default now(),
  undone_at  timestamptz,
  kept       int
);
create index imports_user_idx on app.imports (user_id, created_at desc);

-- What it made, and a mark of how that was, to see whether somebody has changed it since.
create table app.import_rows (
  id        bigserial primary key,
  import_id uuid not null references app.imports (id) on delete cascade,
  tbl       text not null, -- a table, 'link' (an entry that was there got the bank's reference) or 'join' (a payment became a transfer)
  record_id uuid not null,
  mark      text,
  was       jsonb
);
create index import_rows_import_idx on app.import_rows (import_id);

-- The bank's name for a line, or one made of what it says, with the entry it stands for. No entry: it was deleted here, so it doesn't return by itself.
-- One entry can have several: a transfer one on each account, and one from every kind of file.
create table app.bank_refs (
  account_id uuid not null references app.accounts (id) on delete cascade,
  ref        text not null check (length(ref) between 1 and 200),
  entry_id   uuid references app.entries (id) on delete set null,
  import_id  uuid references app.imports (id) on delete set null,
  created_by uuid not null default app.current_user_id() references app.users (id) on delete cascade,
  primary key (account_id, ref)
);
create index bank_refs_entry_idx on app.bank_refs (entry_id) where entry_id is not null;
create index bank_refs_import_idx on app.bank_refs (import_id) where import_id is not null;
insert into app.bank_refs (account_id, ref, entry_id, created_by)
select account_id, left(source_ref, 200), id, created_by from app.entries where source = 'bank' and source_ref is not null and source_ref <> '' on conflict do nothing;

-- What the person has told once: which column is what in files with these headings, and which of their accounts has this number.
create table app.import_memory (
  user_id uuid not null default app.current_user_id() references app.users (id) on delete cascade,
  kind    text not null check (kind in ('layout', 'iban')),
  key     text not null check (length(key) <= 200),
  value   jsonb not null check (octet_length(value::text) <= 10000),
  primary key (user_id, kind, key)
);

alter table app.imports enable row level security;
alter table app.import_rows enable row level security;
alter table app.bank_refs enable row level security;
alter table app.import_memory enable row level security;
create policy imports_own on app.imports for all to ctrack_app, ctrack_worker using (user_id = app.current_user_id()) with check (user_id = app.current_user_id());
create policy import_rows_own on app.import_rows for all to ctrack_app, ctrack_worker
  using (exists (select 1 from app.imports i where i.id = import_id)) with check (exists (select 1 from app.imports i where i.id = import_id));
-- Others on the account learn through the functions below only that a line is known, never the bank's reference.
create policy bank_refs_own on app.bank_refs for select to ctrack_app using (created_by = app.current_user_id());
create policy bank_refs_delete on app.bank_refs for delete to ctrack_app using (created_by = app.current_user_id());
create policy import_memory_own on app.import_memory for all to ctrack_app, ctrack_worker using (user_id = app.current_user_id()) with check (user_id = app.current_user_id());
grant select, insert on app.imports to ctrack_app;
grant update (made, linked, undone_at, kept) on app.imports to ctrack_app;
grant select, insert, update (mark) on app.import_rows to ctrack_app;
grant usage on sequence app.import_rows_id_seq to ctrack_app;
grant select, delete on app.bank_refs to ctrack_app;
grant select, insert, update, delete on app.import_memory to ctrack_app;
-- The worker posts what a bank connection brings as the person whose connection it is, in the same way.
grant select, insert, update (made, linked) on app.imports to ctrack_worker;
grant select, insert, update (mark) on app.import_rows to ctrack_worker;
grant usage on sequence app.import_rows_id_seq to ctrack_worker;
grant select on app.import_memory to ctrack_worker;

-- ---------- what the ledger knows ----------
-- The given references, and those of entries in these days, on accounts where the person may add entries.
create function app.bank_refs_known(p_accounts uuid[], p_refs text[], p_from date, p_to date) returns table (r_account uuid, r_ref text, r_entry uuid)
language sql stable security definer set search_path = app, pg_temp as $$
  with mine as (select a from unnest(p_accounts) a where app.member_role(a) in ('owner', 'manager', 'contributor'))
  select b.account_id, b.ref, b.entry_id from app.bank_refs b join mine on mine.a = b.account_id where b.ref = any (p_refs)
  union
  select b.account_id, b.ref, b.entry_id from app.bank_refs b join mine on mine.a = b.account_id join app.entries e on e.id = b.entry_id where e.occurred_on between p_from and p_to
$$;

-- Gives a reference to an entry. False: it stands for another one already.
create function app.take_bank_ref(p_account uuid, p_ref text, p_entry uuid, p_import uuid) returns boolean
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  if coalesce(app.member_role(p_account) in ('owner', 'manager', 'contributor'), false) is not true
     or not exists (select 1 from app.entries where id = p_entry and p_account in (account_id, to_account_id))
     or not exists (select 1 from app.imports where id = p_import and user_id = app.current_user_id()) then raise exception 'not allowed' using errcode = '42501'; end if;
  insert into app.bank_refs as b (account_id, ref, entry_id, import_id) values (p_account, p_ref, p_entry, p_import)
  on conflict (account_id, ref) do update set entry_id = excluded.entry_id, import_id = excluded.import_id, created_by = excluded.created_by where b.entry_id is null;
  return found;
end
$$;

-- The entries of these days as each account sees them (money that left is negative): on the given accounts, and the person's own payments on their
-- others in the same currency, which can be the other half of a transfer. A loan's instalment is one line at the bank and two entries here.
create function app.import_candidates(p_accounts uuid[], p_from date, p_to date)
returns table (r_entry uuid, r_account uuid, r_on date, r_minor bigint, r_name text, r_kind text, r_mine boolean)
language sql stable security definer set search_path = app, pg_temp as $$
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
         s.created_by = app.current_user_id() and not exists (select 1 from app.receipts r where r.entry_id = s.id) and not exists (select 1 from app.project_entries x where x.entry_id = s.id)
         and not exists (select 1 from app.loan_payments l where s.id in (l.principal_entry_id, l.interest_entry_id))
  from seen s join acc on acc.id = s.acc left join app.entry_details d on d.entry_id = s.id
  where acc.given or (s.kind <> 'transfer' and s.created_by = app.current_user_id())
$$;

-- ---------- marks ----------
-- How a record is now. Moving a line in its list is no change of it.
create function app.import_mark(p_tbl text, p_id uuid) returns text
language plpgsql stable as $$
declare
  v text;
begin
  if p_tbl in ('entries', 'link', 'join') then
    select md5(concat_ws('|', (to_jsonb(e) - 'updated_at')::text, to_jsonb(d)::text,
                         (select string_agg(item_id::text, ',' order by item_id) from app.entry_item_links where entry_id = e.id)))
    into v from app.entries e left join app.entry_details d on d.entry_id = e.id where e.id = p_id;
  elsif p_tbl in ('categories', 'payees', 'products', 'stock_batches', 'shopping_lists', 'shopping_items', 'recurring_costs', 'items', 'projects', 'project_sections', 'project_lines',
                  'forecasts', 'forecast_rows') then
    execute format('select md5((to_jsonb(x) - ''position'')::text) from app.%I x where id = $1', p_tbl) into v using p_id;
  end if;
  return v;
end
$$;

-- Does anything point to it, whoever's that is? Only for what one's own import made. Its own parts don't count.
create function app.import_used(p_tbl text, p_id uuid) returns boolean
language plpgsql stable security definer set search_path = app, pg_temp as $$
declare
  f record;
  v boolean;
begin
  if not exists (select 1 from app.import_rows r join app.imports i on i.id = r.import_id where r.record_id = p_id and i.user_id = app.current_user_id()) then return true; end if;
  for f in select c.conrelid::regclass as tbl, a.attname as col from pg_constraint c join pg_attribute a on a.attrelid = c.conrelid and a.attnum = c.conkey[1]
           where c.contype = 'f' and c.confrelid = format('app.%I', p_tbl)::regclass
             and c.conrelid not in ('app.entry_details'::regclass, 'app.entry_item_links'::regclass, 'app.bank_refs'::regclass, 'app.import_staging'::regclass, 'app.stock_movements'::regclass, 'app.project_sections'::regclass) loop
    execute format('select exists (select 1 from %s where %I = $1)', f.tbl, f.col) into v using p_id;
    if v then return true; end if;
  end loop;
  return p_tbl = 'items' and exists (select 1 from app.entry_item_links where item_id = p_id);
end
$$;

-- ---------- saving entries ----------
-- Rows as the person has agreed to them, seen from the account: money that left is negative. action: new, link (the entry is there; it only gets the
-- reference) or join (the entry is the other half; together they are a transfer). All of them or none. Returns the import.
create function app.import_entries(p_rows jsonb, p_format text, p_visibility text default null, p_account uuid default null) returns uuid
language plpgsql as $$
declare
  r record;
  a app.accounts;
  o app.accounts;
  e app.entries;
  v_payee app.payees;
  v_import uuid;
  v_entry uuid;
  v_category uuid;
  v_same boolean;
  v_made int := 0;
  v_linked int := 0;
begin
  insert into app.imports (list, account_id, format) values ('ledger', p_account, p_format) returning id into v_import;
  -- Two people importing the same statement take turns, always in the same order.
  perform pg_advisory_xact_lock(hashtextextended('import:' || x.id, 0)) from (select distinct value ->> 'account' as id from jsonb_array_elements(p_rows) order by 1) x;
  for r in
    with x as materialized (select * from jsonb_to_recordset(p_rows) as x(n int, account uuid, ref text, "on" date, minor bigint, payee text, note text, tags text[], category uuid, refund boolean, action text, entry uuid, other uuid, arrived bigint)),
         k as materialized (select k.* from app.bank_refs_known((select array_agg(distinct account) from x), (select array_agg(ref) from x), 'infinity', '-infinity') k where k.r_entry is not null)
    select x.* from x left join k on k.r_account = x.account and k.r_ref = x.ref where k.r_ref is null order by x.n -- somebody may have imported some since this was looked at
  loop
    begin
      if a.id is distinct from r.account then select * into a from app.accounts where id = r.account; end if;
      if a.id is null then raise exception 'account not found' using errcode = '42501'; end if;
      if r.minor is null or r.minor = 0 or r."on" is null then raise exception 'An entry needs a day and an amount' using errcode = '23514'; end if;

      if r.action = 'link' then
        if r.ref is null then continue; end if;
        if not app.take_bank_ref(r.account, r.ref, r.entry, v_import) then continue; end if;
        insert into app.import_rows (import_id, tbl, record_id) values (v_import, 'link', r.entry);
        v_linked := v_linked + 1;
        continue;
      end if;

      if r.action = 'join' then
        select * into e from app.entries where id = r.entry for update;
        if e.id is null or e.created_by <> app.current_user_id() or e.kind = 'transfer' or e.account_id = r.account
           or e.amount_minor <> abs(r.minor) or (e.kind = 'expense') <> (r.minor > 0) or e.currency <> a.currency then
          raise exception 'An entry has been changed meanwhile. Read the file again.' using errcode = '23514';
        end if;
        insert into app.import_rows (import_id, tbl, record_id, was)
        select v_import, 'join', e.id, jsonb_build_object('kind', e.kind, 'refund', e.refund, 'account', e.account_id, 'category', d.category_id) from app.entry_details d where d.entry_id = e.id;
        update app.entries set kind = 'transfer', refund = false, account_id = case when e.kind = 'expense' then e.account_id else r.account end,
          to_account_id = case when e.kind = 'expense' then r.account else e.account_id end where id = e.id;
        update app.entry_details set category_id = null, classified_by = null where entry_id = e.id;
        if r.ref is not null then perform app.take_bank_ref(r.account, r.ref, e.id, v_import); end if;
        v_linked := v_linked + 1;
        continue;
      end if;

      if r.other is not null then
        select * into o from app.accounts where id = r.other;
        if o.id is null then raise exception 'account not found' using errcode = '42501'; end if;
        v_same := o.currency = a.currency;
        if not v_same and coalesce(r.arrived, 0) <= 0 then raise exception 'A transfer to another currency needs both amounts' using errcode = '23514'; end if;
        if r.minor < 0 then
          insert into app.entries (account_id, to_account_id, created_by, kind, occurred_on, amount_minor, to_amount_minor, currency, visibility, source)
          values (a.id, o.id, app.current_user_id(), 'transfer', r."on", -r.minor, case when not v_same then r.arrived end, a.currency, coalesce(p_visibility, a.default_visibility), case when p_format in ('Excel', 'CSV') then 'import' else 'bank' end)
          returning id into v_entry;
        else
          insert into app.entries (account_id, to_account_id, created_by, kind, occurred_on, amount_minor, to_amount_minor, currency, visibility, source)
          values (o.id, a.id, app.current_user_id(), 'transfer', r."on", case when v_same then r.minor else r.arrived end, case when not v_same then r.minor end, o.currency, coalesce(p_visibility, a.default_visibility), case when p_format in ('Excel', 'CSV') then 'import' else 'bank' end)
          returning id into v_entry;
        end if;
      else
        insert into app.entries (account_id, created_by, kind, occurred_on, amount_minor, currency, visibility, refund, source)
        values (a.id, app.current_user_id(), case when r.minor < 0 then 'expense' else 'income' end, r."on", abs(r.minor), a.currency, coalesce(p_visibility, a.default_visibility),
                coalesce(r.refund, false) and r.minor > 0, case when p_format in ('Excel', 'CSV') then 'import' else 'bank' end)
        returning id into v_entry;
      end if;

      v_payee := null;
      v_category := null;
      if r.other is null then
        if r.category is not null and not exists (select 1 from app.categories where id = r.category) then raise exception 'not allowed' using errcode = '42501'; end if;
        select * into v_payee from app.payees where lower(trim(name)) = lower(trim(r.payee)) order by (owner_id = app.current_user_id()) is true desc, id limit 1;
        -- Nobody looks at what a bank connection brings, so the contact's usual category is taken.
        v_category := coalesce(r.category, case when p_format = 'Bank connection' then v_payee.default_category_id end);
      end if;
      insert into app.entry_details (entry_id, category_id, payee_id, payee_text, note, tags, classified_by)
      values (v_entry, v_category, v_payee.id, left(nullif(trim(r.payee), ''), 300), left(nullif(trim(r.note), ''), 10000), coalesce(r.tags, '{}'), case when v_category is not null then case when r.category is null then 'rule' else 'user' end end);
      perform app.auto_link_entry(v_entry);
      if r.ref is not null then perform app.take_bank_ref(r.account, r.ref, v_entry, v_import); end if;
      insert into app.import_rows (import_id, tbl, record_id) values (v_import, 'entries', v_entry);
      v_made := v_made + 1;
    exception
      when check_violation or invalid_parameter_value then raise exception 'Row %: %', r.n, case when sqlerrm like '%check constraint%' then 'a value isn''t allowed' else sqlerrm end using errcode = '23514';
    end;
  end loop;
  update app.import_rows set mark = app.import_mark(tbl, record_id) where import_id = v_import and tbl <> 'link';
  update app.imports set made = v_made, linked = v_linked where id = v_import;
  return v_import;
end
$$;

-- ---------- saving lists ----------
create function app.import_named(p_tbl text, p_name text, p_kind text default null) returns uuid
language plpgsql stable as $$
declare
  v uuid;
begin
  if nullif(trim(p_name), '') is null then return null; end if;
  if p_tbl not in ('categories', 'locations', 'products', 'shopping_lists') then raise exception 'unknown'; end if;
  execute format('select id from app.%I x where lower(trim(name)) = lower(trim($1)) and ($2 is null or to_jsonb(x) ->> ''kind'' = $2) and coalesce((to_jsonb(x) ->> ''archived'')::boolean, false) = false
                  order by (owner_id = app.current_user_id()) is true desc, id limit 1', p_tbl) into v using p_name, p_kind;
  return v;
end
$$;

-- What a forecast's row is about: an account, a category, a group of categories, or nothing cTrack knows (then only its name).
create function app.forecast_target(p_kind text, p_name text) returns table (r_category uuid, r_grp text, r_account uuid, r_label text)
language sql stable as $$
  select case when p_kind <> 'saving' then c.id end, case when p_kind <> 'saving' and c.id is null then g.grp end, case when p_kind = 'saving' then a.id end,
         case when (p_kind = 'saving' and a.id is null) or (p_kind <> 'saving' and c.id is null and g.grp is null) then trim(p_name) end
  from (select app.import_named('categories', p_name, case when p_kind <> 'saving' then p_kind end) as id) c
  left join lateral (select grp from app.categories where lower(grp) = lower(trim(p_name)) and kind = p_kind and not archived limit 1) g on true
  left join lateral (select id from app.accounts where lower(name) = lower(trim(p_name)) and not archived order by id limit 1) a on true
$$;

-- For every row: is there one like it already, what will be different from what the file says, and why it can't be taken.
create function app.import_known(p_list text, p_rows jsonb, p_into uuid default null) returns table (r_n int, r_known boolean, r_hint text, r_problem text)
language plpgsql stable as $$
#variable_conflict use_column
begin
  if p_list = 'contacts' then
    return query select x.n, exists (select 1 from app.payees p where lower(trim(p.name)) = lower(trim(x.name))),
      case when x.category is not null and app.import_named('categories', x.category) is null then format('There is no category "%s", so it stays empty', x.category) end, null::text
    from jsonb_to_recordset(p_rows) as x(n int, name text, category text);
  elsif p_list = 'categories' then
    return query select x.n, exists (select 1 from app.categories c where lower(trim(c.name)) = lower(trim(x.name)) and c.kind = coalesce(x.kind, 'expense')), null::text, null::text
    from jsonb_to_recordset(p_rows) as x(n int, name text, kind text);
  elsif p_list = 'products' then
    return query select x.n, exists (select 1 from app.products p where lower(trim(p.name)) = lower(trim(x.name))),
      case when x.location is not null and app.import_named('locations', x.location) is null then format('There is no location "%s", so it stays empty', x.location) end,
      case when x.minimum < 0 then 'The minimum is below zero' when x.keeps <= 0 or x.keeps <> trunc(x.keeps) then 'The days it keeps are a whole number' end
    from jsonb_to_recordset(p_rows) as x(n int, name text, location text, minimum numeric, keeps numeric);
  elsif p_list = 'stock' then
    return query select x.n, exists (select 1 from app.stock_batches b where b.product_id = app.import_named('products', x.item) and b.status = 'active' and b.qty_left = x.qty
        and b.purchased_on = coalesce(x.bought, current_date) and b.best_before is not distinct from x.best),
      concat_ws('. ', case when app.import_named('products', x.item) is null then format('"%s" becomes a new item', x.item) end,
        case when x.location is not null and app.import_named('locations', x.location) is null then format('There is no location "%s", so it stays empty', x.location) end),
      case when x.qty <= 0 then 'The quantity must be above zero' when x.price < 0 then 'The price is below zero'
           when x.currency is not null and not exists (select 1 from app.currencies where code = x.currency and active) then format('There is no currency "%s"', x.currency) end
    from jsonb_to_recordset(p_rows) as x(n int, item text, qty numeric, best date, bought date, location text, price bigint, currency text);
  elsif p_list = 'shopping' then
    return query select x.n, exists (select 1 from app.shopping_items s left join app.shopping_lists l on l.id = s.list_id where lower(trim(s.text)) = lower(trim(x.what)) and s.done_at is null = not coalesce(x.done, false)
        and lower(coalesce(l.name, 'General')) = lower(coalesce(nullif(trim(x.list), ''), 'General'))),
      case when lower(trim(x.list)) <> 'general' and app.import_named('shopping_lists', x.list) is null then format('"%s" becomes a new list', x.list) end,
      case when x.qty <= 0 then 'The quantity must be above zero' when length(trim(x.list)) > 100 then 'The name of the list is too long' end
    from jsonb_to_recordset(p_rows) as x(n int, list text, what text, qty numeric, done boolean);
  elsif p_list = 'planned' then
    return query select x.n, exists (select 1 from app.recurring_costs r where r.active and lower(trim(r.name)) = lower(trim(x.name)) and r.next_due = x.due),
      concat_ws('. ', case when x.category is not null and app.import_named('categories', x.category, 'expense') is null then format('There is no category "%s", so it stays empty', x.category) end,
        case when x.account is not null and not exists (select 1 from app.accounts a where lower(a.name) = lower(trim(x.account)) and a.currency = coalesce(x.currency, app.my_currency()))
             then format('There is no account "%s" in this currency, so it stays empty', x.account) end),
      case when x.amount < 0 then 'The amount is below zero' when x.every <= 0 or x.every <> trunc(x.every) then 'How often it repeats is a whole number'
           when x.currency is not null and not exists (select 1 from app.currencies where code = x.currency and active) then format('There is no currency "%s"', x.currency) end
    from jsonb_to_recordset(p_rows) as x(n int, name text, due date, amount bigint, currency text, every numeric, category text, account text);
  elsif p_list = 'assets' then
    return query select x.n, exists (select 1 from app.items i where lower(trim(i.name)) = lower(trim(x.name)) and i.purchased_on is not distinct from x.bought),
      concat_ws('. ', case when x.location is not null and app.import_named('locations', x.location) is null then format('There is no location "%s", so it stays empty', x.location) end,
        case when (x.change = 'linear' and (x.price is null or x.bought is null or x.life is null)) or (x.change = 'yearly' and (x.yearly is null or x.price is null or x.bought is null))
             then 'Its value stays the same, because something it is worked out from is missing' end),
      case when x.price < 0 or x.residual < 0 then 'A price is below zero' when x.life <= 0 or x.life <> trunc(x.life) then 'The months of use are a whole number'
           when x.yearly not between -100 and 1000 then 'The change a year is between -100 and 1000 %'
           when x.currency is not null and not exists (select 1 from app.currencies where code = x.currency and active) then format('There is no currency "%s"', x.currency) end
    from jsonb_to_recordset(p_rows) as x(n int, name text, bought date, price bigint, location text, change text, yearly numeric, life numeric, residual bigint, currency text);
  elsif p_list = 'projects' then
    return query select x.n, exists (select 1 from app.projects p where lower(trim(p.name)) = lower(trim(x.name))), null::text,
      case when length(trim(x.name)) > 100 then 'The name is too long' when x.budget < 0 then 'The budget is below zero' when x.reserve not between 0 and 100 then 'The reserve is between 0 and 100 %'
           when x.starts > x.ends then 'The end is before the start'
           when x.currency is not null and not exists (select 1 from app.currencies where code = x.currency and active) then format('There is no currency "%s"', x.currency) end
    from jsonb_to_recordset(p_rows) as x(n int, name text, budget bigint, reserve numeric, starts date, ends date, currency text);
  elsif p_list = 'project-lines' then
    return query select x.n, exists (select 1 from app.project_lines l join app.project_sections s on s.id = l.section_id where l.project_id = p_into and lower(trim(l.text)) = lower(trim(x.what))
        and lower(trim(s.name)) = lower(coalesce(nullif(trim(x.section), ''), 'General'))),
      case when not exists (select 1 from app.project_sections s where s.project_id = p_into and lower(trim(s.name)) = lower(coalesce(nullif(trim(x.section), ''), 'General')))
           then format('"%s" becomes a new section', coalesce(nullif(trim(x.section), ''), 'General')) end,
      case when x.qty <= 0 then 'The quantity must be above zero' when x.price < 0 then 'The price is below zero' when length(trim(x.section)) > 100 then 'The name of the section is too long'
           when length(trim(x.unit)) > 20 then 'The unit is too long' when x.link is not null and x.link !~ '^https?://' then 'A link starts with https://' end
    from jsonb_to_recordset(p_rows) as x(n int, section text, what text, qty numeric, unit text, price bigint, link text);
  elsif p_list = 'forecasts' then
    return query select x.n, exists (select 1 from app.forecasts f where lower(trim(f.name)) = lower(trim(x.name)) and f.starts_on = date_trunc('month', x.starts)::date), null::text,
      case when length(trim(x.name)) > 100 then 'The name is too long' when length(x.note) > 2000 then 'The note is too long'
           when x.months not between 1 and 60 or x.months <> trunc(x.months) or coalesce(x.parts, x.months) not between 1 and 60 or coalesce(x.parts, x.months) <> trunc(coalesce(x.parts, x.months))
             or mod(x.months, coalesce(x.parts, x.months)) <> 0 then 'A forecast has 1 to 60 months, and every part one or more whole months'
           when x.currency is not null and not exists (select 1 from app.currencies where code = x.currency and active) then format('There is no currency "%s"', x.currency) end
    from jsonb_to_recordset(p_rows) as x(n int, name text, currency text, starts date, months numeric, parts numeric, note text);
  elsif p_list = 'forecast-rows' then
    return query select x.n, exists (select 1 from app.forecast_rows f where f.forecast_id = p_into and f.kind = x.kind and f.category_id is not distinct from t.r_category
        and f.grp is not distinct from t.r_grp and f.account_id is not distinct from t.r_account and lower(f.label) is not distinct from lower(t.r_label)),
      case when t.r_label is not null then 'No category, group or account has this name, so it is only compared by you' end,
      case when x.kind <> 'saving' and exists (select 1 from unnest(x.amounts) m where m < 0) then 'An amount is below zero' end
    from jsonb_to_recordset(p_rows) as x(n int, kind text, name text, amounts bigint[]) cross join lateral app.forecast_target(x.kind, x.name) t;
  else raise exception 'unknown list' using errcode = '23514';
  end if;
end
$$;

-- Adds the rows of a list. The names and rules are those of the forms; what isn't allowed is refused by the tables as there. p_community: shared with it.
create function app.import_list(p_list text, p_rows jsonb, p_format text, p_community uuid default null, p_into uuid default null) returns uuid
language plpgsql as $$
declare
  me uuid := app.current_user_id();
  v_import uuid;
  v uuid;
  v_parent uuid;
  v_ids uuid[] := '{}';
  v_n int;
  v_made int := 0;
  x record;
begin
  insert into app.imports (list, format) values (p_list, p_format) returning id into v_import;
  for x in select * from jsonb_to_recordset(p_rows) as r(n int, name text, kind text, category text, "group" text, brand text, food boolean, unit text, mode text, minimum numeric, keeps numeric, barcode text,
      location text, item text, qty numeric, best date, bought date, shop text, price bigint, currency text, list text, what text, done boolean, due date, amount bigint, every numeric, period text, account text,
      note text, iban text, reference text, change text, yearly numeric, life numeric, residual bigint, warranty date, serial text, status text, budget bigint, reserve numeric, starts date, ends date,
      section text, contact text, link text, state text, months numeric, parts numeric, amounts bigint[]) order by r.n loop
    v_n := x.n;
    if p_list = 'contacts' then
      insert into app.payees (owner_id, community_id, name, default_category_id) values (me, p_community, trim(x.name), app.import_named('categories', x.category)) returning id into v;
      insert into app.import_rows (import_id, tbl, record_id) values (v_import, 'payees', v);
    elsif p_list = 'categories' then
      insert into app.categories (owner_id, community_id, name, kind, grp) values (me, p_community, trim(x.name), coalesce(x.kind, 'expense'), coalesce(trim(x."group"), '')) returning id into v;
      insert into app.import_rows (import_id, tbl, record_id) values (v_import, 'categories', v);
    elsif p_list = 'products' then
      insert into app.products (owner_id, community_id, name, brand, category, is_food, unit, track_mode, min_qty, default_location_id, keeps_opened_days, barcode)
      values (me, p_community, trim(x.name), x.brand, coalesce(x.category, ''), coalesce(x.food, true), coalesce(x.unit, 'pcs'), coalesce(x.mode, 'spending'), x.minimum, app.import_named('locations', x.location), x.keeps::int, x.barcode)
      returning id into v;
      insert into app.import_rows (import_id, tbl, record_id) values (v_import, 'products', v);
    elsif p_list = 'stock' then
      v_parent := app.import_named('products', x.item);
      if v_parent is null then
        insert into app.products (owner_id, community_id, name, is_food, unit, track_mode) values (me, p_community, trim(x.item), coalesce(x.food, true), coalesce(x.unit, 'pcs'), 'stock') returning id into v_parent;
        insert into app.import_rows (import_id, tbl, record_id) values (v_import, 'products', v_parent);
      end if;
      v := app.add_stock(v_parent, x.qty, x.price, coalesce(x.bought, current_date), x.best, app.import_named('locations', x.location), x.shop, null, null, x.currency);
      insert into app.import_rows (import_id, tbl, record_id) values (v_import, 'stock_batches', v);
    elsif p_list = 'shopping' then
      v_parent := case when lower(trim(coalesce(x.list, ''))) not in ('', 'general') then app.import_named('shopping_lists', x.list) end;
      if v_parent is null and lower(trim(coalesce(x.list, ''))) not in ('', 'general') then
        insert into app.shopping_lists (owner_id, community_id, name) values (me, p_community, trim(x.list)) returning id into v_parent;
        insert into app.import_rows (import_id, tbl, record_id) values (v_import, 'shopping_lists', v_parent);
      end if;
      insert into app.shopping_items (owner_id, community_id, text, qty, list_id, done_at, done_by)
      values (me, p_community, trim(x.what), x.qty, v_parent, case when x.done then now() end, case when x.done then me end) returning id into v;
      insert into app.import_rows (import_id, tbl, record_id) values (v_import, 'shopping_items', v);
    elsif p_list = 'planned' then
      insert into app.recurring_costs (owner_id, community_id, name, kind, interval_unit, interval_count, next_due, expected_minor, currency, category_id, account_id, note, iban, reference)
      values (me, p_community, trim(x.name), 'cost', x.period, coalesce(x.every, 1)::int, x.due, x.amount, coalesce(x.currency, app.my_currency()), app.import_named('categories', x.category, 'expense'),
              (select a.id from app.accounts a where lower(a.name) = lower(trim(x.account)) and a.currency = coalesce(x.currency, app.my_currency()) order by a.id limit 1), x.note, replace(x.iban, ' ', ''), x.reference)
      returning id into v;
      insert into app.import_rows (import_id, tbl, record_id) values (v_import, 'recurring_costs', v);
    elsif p_list = 'assets' then
      insert into app.items (owner_id, community_id, name, category, location_id, purchased_on, purchase_minor, currency, valuation, yearly_change, useful_life_months, residual_minor, warranty_until, serial, notes)
      values (me, p_community, trim(x.name), coalesce(x.category, ''), app.import_named('locations', x.location), x.bought, x.price, coalesce(x.currency, app.my_currency()),
              case when x.change = 'linear' and x.price is not null and x.bought is not null and x.life is not null then 'linear'
                   when x.change = 'yearly' and x.price is not null and x.bought is not null and x.yearly is not null then 'yearly' else 'manual' end,
              x.yearly, x.life::int, coalesce(x.residual, 0), x.warranty, x.serial, x.note) returning id into v;
      insert into app.import_rows (import_id, tbl, record_id) values (v_import, 'items', v);
    elsif p_list = 'projects' then
      insert into app.projects (owner_id, community_id, name, note, currency, budget_minor, reserve_percent, starts_on, ends_on)
      values (me, p_community, trim(x.name), x.note, coalesce(x.currency, app.my_currency()), x.budget, coalesce(x.reserve, 10), x.starts, x.ends) returning id into v;
      insert into app.import_rows (import_id, tbl, record_id) values (v_import, 'projects', v);
      insert into app.project_sections (project_id, name) values (v, 'General'); -- a part of the project, like when it is made in the app
      if x.status in ('active', 'done') then update app.projects set status = x.status where id = v; end if;
    elsif p_list = 'project-lines' then
      select id into v_parent from app.project_sections where project_id = p_into and lower(trim(name)) = lower(coalesce(nullif(trim(x.section), ''), 'General')) order by position limit 1;
      if v_parent is null then
        insert into app.project_sections (project_id, name) values (p_into, coalesce(nullif(trim(x.section), ''), 'General')) returning id into v_parent;
        insert into app.import_rows (import_id, tbl, record_id) values (v_import, 'project_sections', v_parent);
      end if;
      insert into app.project_lines (project_id, section_id, text, qty, unit, unit_price_minor, contact, link, note, state)
      values (p_into, v_parent, trim(x.what), coalesce(x.qty, 1), nullif(trim(x.unit), ''), x.price, x.contact, x.link, x.note, coalesce(x.state, 'idea')) returning id into v;
      insert into app.import_rows (import_id, tbl, record_id) values (v_import, 'project_lines', v);
    elsif p_list = 'forecasts' then
      insert into app.forecasts (owner_id, community_id, name, note, currency, starts_on, months, parts)
      values (me, p_community, trim(x.name), x.note, coalesce(x.currency, app.my_currency()), date_trunc('month', x.starts)::date, x.months::int, coalesce(x.parts, x.months)::int) returning id into v;
      insert into app.import_rows (import_id, tbl, record_id) values (v_import, 'forecasts', v);
    elsif p_list = 'forecast-rows' then
      if cardinality(x.amounts) <> (select parts from app.forecasts where id = p_into) then raise exception 'The forecast has another number of periods' using errcode = '23514'; end if;
      insert into app.forecast_rows (forecast_id, kind, category_id, grp, account_id, label, amounts)
      select p_into, x.kind, t.r_category, t.r_grp, t.r_account, t.r_label, x.amounts from app.forecast_target(x.kind, x.name) t returning id into v;
      insert into app.import_rows (import_id, tbl, record_id) values (v_import, 'forecast_rows', v);
    else raise exception 'unknown list' using errcode = '23514';
    end if;
    v_made := v_made + 1;
  end loop;
  update app.import_rows set mark = app.import_mark(tbl, record_id) where import_id = v_import;
  update app.imports set made = v_made where id = v_import;
  return v_import;
exception
  when check_violation or invalid_parameter_value or unique_violation or numeric_value_out_of_range then
    -- The limits keep their own names, which the app turns into words.
    raise exception 'Row %: %', v_n, case when sqlerrm like '%check constraint%' then 'a value isn''t allowed' else sqlerrm end using errcode = '23514';
end
$$;

-- ---------- taking it back ----------
-- Deletes what the import made and nobody has changed or used since; the rest stays and is named. Null: no such import, or undone before.
create function app.undo_import(p_import uuid) returns jsonb
language plpgsql as $$
declare
  i app.imports;
  r app.import_rows;
  e app.entries;
  v_gone int := 0;
  v_kept jsonb := '[]';
  v_count int := 0;
  v_name text;
  n int;
begin
  select * into i from app.imports where id = p_import for update;
  if i.id is null or i.undone_at is not null then return null; end if;
  -- The newest first: lines go before what they stand in.
  for r in select * from app.import_rows where import_id = p_import order by id desc loop
    continue when r.tbl = 'link' or app.import_mark(r.tbl, r.record_id) is null; -- only a reference, or it is gone already
    if r.tbl = 'join' then
      if app.import_mark('join', r.record_id) = r.mark then
        select * into e from app.entries where id = r.record_id;
        update app.entries set kind = r.was ->> 'kind', refund = (r.was ->> 'refund')::boolean, account_id = (r.was ->> 'account')::uuid, to_account_id = null where id = r.record_id;
        get diagnostics n = row_count;
        if n > 0 then
          update app.entry_details set category_id = (select id from app.categories where id = (r.was ->> 'category')::uuid) where entry_id = r.record_id;
          delete from app.bank_refs where import_id = p_import and entry_id = r.record_id;
          v_gone := v_gone + 1;
          continue;
        end if;
      end if;
    elsif app.import_mark(r.tbl, r.record_id) = r.mark and not app.import_used(r.tbl, r.record_id) then
      -- First the reference, or it would stay behind and say that somebody deleted the entry.
      if r.tbl = 'entries' then delete from app.bank_refs where import_id = p_import and entry_id = r.record_id; end if;
      execute format('delete from app.%I where id = $1', r.tbl) using r.record_id;
      get diagnostics n = row_count;
      if n > 0 then v_gone := v_gone + 1; continue; end if;
    end if;
    v_count := v_count + 1;
    if v_count <= 20 then
      if r.tbl in ('entries', 'join') then
        select concat_ws(' ', x.occurred_on, d.payee_text, trim(to_char(x.amount_minor / 100.0, '999999999999990.00')), x.currency) into v_name from app.entries x left join app.entry_details d on d.entry_id = x.id where x.id = r.record_id;
      elsif r.tbl = 'stock_batches' then
        select p.name into v_name from app.stock_batches b join app.products p on p.id = b.product_id where b.id = r.record_id;
      else execute format('select coalesce(to_jsonb(x) ->> ''name'', to_jsonb(x) ->> ''text'', to_jsonb(x) ->> ''label'', ''A row'') from app.%I x where id = $1', r.tbl) into v_name using r.record_id;
      end if;
      v_kept := v_kept || to_jsonb(v_name);
    end if;
  end loop;
  -- The entries that were only linked lose the reference; those that stay keep it.
  delete from app.bank_refs b where b.import_id = p_import and exists (select 1 from app.import_rows x where x.import_id = p_import and x.tbl = 'link' and x.record_id = b.entry_id);
  update app.imports set undone_at = now(), kept = v_count where id = p_import;
  return jsonb_build_object('removed', v_gone, 'kept', v_count, 'names', v_kept);
end
$$;

revoke execute on function app.bank_refs_known(uuid[], text[], date, date), app.take_bank_ref(uuid, text, uuid, uuid), app.import_candidates(uuid[], date, date), app.import_mark(text, uuid),
  app.import_used(text, uuid), app.import_entries(jsonb, text, text, uuid), app.import_named(text, text, text), app.forecast_target(text, text), app.import_known(text, jsonb, uuid),
  app.import_list(text, jsonb, text, uuid, uuid), app.undo_import(uuid) from public;
grant execute on function app.bank_refs_known(uuid[], text[], date, date), app.take_bank_ref(uuid, text, uuid, uuid), app.import_candidates(uuid[], date, date), app.import_mark(text, uuid),
  app.import_used(text, uuid), app.import_entries(jsonb, text, text, uuid), app.import_named(text, text, text), app.forecast_target(text, text), app.import_known(text, jsonb, uuid),
  app.import_list(text, jsonb, text, uuid, uuid), app.undo_import(uuid) to ctrack_app;
grant execute on function app.bank_refs_known(uuid[], text[], date, date), app.take_bank_ref(uuid, text, uuid, uuid), app.import_candidates(uuid[], date, date), app.import_mark(text, uuid),
  app.import_entries(jsonb, text, text, uuid) to ctrack_worker;
