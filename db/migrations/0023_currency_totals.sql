-- Amounts in several currencies: what an asset costs, prices, waste, receipts and planned costs (issue #23, second part).
-- Everything keeps the currency it was paid in; only what is added up or compared is converted, at the rate of its day (0021).

-- The currency totals are shown in: one's own choice, else the system's.
create function app.my_currency() returns text
language sql stable as $$
  select coalesce((select default_currency from app.user_preferences where user_id = app.current_user_id()), default_currency)::text from app.system_settings
$$;

-- ---------- receipts say what currency their lines are in ----------
-- The entry has the account's currency, which can be another one: a card payment abroad.
-- Accounts from before 0014 may be in a currency that is no longer in use (HRK, BGN). They stay possible: known, but not offered.
insert into app.currencies (code, name, type, decimals, active)
select distinct currency, currency, 'fiat', 2, false from app.accounts where currency ~ '^[A-Z]{3}$' on conflict do nothing;
alter table app.receipts add column currency char(3);
update app.receipts r set currency = e.currency from app.entries e where e.id = r.entry_id;
alter table app.receipts alter column currency set not null;
alter table app.receipts add constraint receipts_currency_known foreign key (currency) references app.currencies (code) not valid; -- like accounts, 0014
-- For the version before this one, which doesn't send it.
create function app.receipt_currency() returns trigger
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  if new.currency is null then new.currency := (select currency from app.entries where id = new.entry_id); end if;
  return new;
end
$$;
create trigger receipts_currency before insert on app.receipts for each row execute function app.receipt_currency();

-- Stock got "EUR" whatever it was paid in. From a receipt: the receipt's. By hand: it was shown in the person's own currency.
update app.stock_batches b set currency = e.currency from app.entries e where e.id = b.entry_id;
update app.stock_batches b set currency = coalesce((select p.default_currency from app.user_preferences p where p.user_id = b.added_by), (select default_currency from app.system_settings))
where b.entry_id is null;

drop function app.add_stock(uuid, numeric, bigint, date, date, uuid, text, uuid, bigint);
create function app.add_stock(
  p_product uuid, p_qty numeric, p_total_minor bigint, p_purchased_on date default current_date,
  p_best_before date default null, p_location uuid default null, p_store text default null,
  p_entry uuid default null, p_receipt_line bigint default null, p_currency text default null)
returns uuid
language plpgsql as $$
declare
  v_batch uuid;
  v_location uuid;
begin
  select coalesce(p_location, default_location_id) into v_location from app.products where id = p_product;
  if not found then raise exception 'product not found' using errcode = '42501'; end if;
  insert into app.stock_batches (product_id, location_id, qty_initial, qty_left, total_minor, purchased_on,
                                 store, best_before, entry_id, receipt_line_id, currency)
  values (p_product, v_location, p_qty, p_qty, p_total_minor, p_purchased_on, p_store, p_best_before, p_entry, p_receipt_line,
          coalesce(p_currency, (select e.currency::text from app.entries e where e.id = p_entry), app.my_currency()))
  returning id into v_batch;
  insert into app.stock_movements (batch_id, kind, qty, value_minor) values (v_batch, 'purchase', p_qty, p_total_minor);
  return v_batch;
end
$$;

create or replace function app.after_line_matched(p_line bigint) returns void
language plpgsql as $$
declare
  l record;
begin
  select rl.id, rl.qty, rl.total_minor, rl.product_id, r.store, r.purchased_on, r.entry_id, r.currency, p.track_mode
  into l
  from app.receipt_lines rl join app.receipts r on r.id = rl.receipt_id join app.products p on p.id = rl.product_id
  where rl.id = p_line;
  if not found then return; end if;

  if l.track_mode = 'stock' and not exists (select 1 from app.stock_batches where receipt_line_id = l.id) then
    perform app.add_stock(l.product_id, l.qty, l.total_minor, l.purchased_on, null, null, l.store, l.entry_id, l.id, l.currency);
  end if;

  update app.shopping_items set done_at = now(), done_by = app.current_user_id()
  where product_id = l.product_id and done_at is null;
end
$$;

drop function app.ingest_receipt(uuid, text, date, bigint, jsonb);
create function app.ingest_receipt(p_entry uuid, p_store text, p_purchased_on date, p_total_minor bigint, p_lines jsonb,
                                   p_currency text default null)
returns uuid
language plpgsql as $$
declare
  v_receipt uuid;
  v_line record;
  v_line_id bigint;
  v_product uuid;
  v_no int := 0;
begin
  insert into app.receipts (entry_id, store, purchased_on, total_minor, currency)
  values (p_entry, coalesce(p_store, ''), p_purchased_on, p_total_minor, coalesce(p_currency, (select e.currency from app.entries e where e.id = p_entry)))
  returning id into v_receipt;

  for v_line in select * from jsonb_to_recordset(p_lines) as x(text text, qty numeric, "totalMinor" bigint) loop
    v_no := v_no + 1;
    v_product := app.match_line(p_store, v_line.text);
    insert into app.receipt_lines (receipt_id, line_no, line_text, qty, total_minor, product_id)
    values (v_receipt, v_no, v_line.text, coalesce(v_line.qty, 1), v_line."totalMinor", v_product)
    returning id into v_line_id;
    if v_product is not null then
      perform app.after_line_matched(v_line_id);
    end if;
  end loop;

  return v_receipt;
end
$$;

-- p_paid_minor: what left the account, when the receipt is in another currency.
drop function app.apply_receipt_scan(uuid, uuid, text, uuid, uuid);
create function app.apply_receipt_scan(p_scan uuid, p_account uuid, p_visibility text default null,
                                       p_category uuid default null, p_card uuid default null,
                                       p_paid_minor bigint default null)
returns uuid
language plpgsql as $$
declare
  s app.receipt_scans;
  v_payee app.payees;
  v_store text;
  v_date date;
  v_total bigint;
  v_entry uuid;
  v_receipt uuid;
  v_currency text;
  v_account text;
begin
  select * into s from app.receipt_scans where id = p_scan for update;
  if not found then raise exception 'scan not found' using errcode = '42501'; end if;
  if s.status <> 'read' then raise exception 'scan is %, not ready to apply', s.status using errcode = '22023'; end if;

  select * into v_payee from app.payees
  where app.normalize_store(name) = app.normalize_store(s.result ->> 'store') and app.normalize_store(name) <> ''
  order by (owner_id = app.current_user_id()) desc limit 1;
  v_store := coalesce(v_payee.name, nullif(trim(s.result ->> 'store'), ''));
  v_date := coalesce((s.result ->> 'purchasedOn')::date, current_date);
  v_total := coalesce((s.result ->> 'totalMinor')::bigint,
                      (select sum((l ->> 'totalMinor')::bigint) from jsonb_array_elements(coalesce(s.result -> 'lines', '[]')) l));
  if v_total is null or v_total <= 0 then raise exception 'receipt has no total' using errcode = '22023'; end if;

  -- What the reader took for a currency counts only when there is one like it.
  v_currency := (select code from app.currencies where code = upper(trim(s.result ->> 'currency')));

  v_entry := s.entry_id;
  if v_entry is null then
    if p_account is null then raise exception 'account is required' using errcode = '22023'; end if;
    v_account := (select currency from app.accounts where id = p_account);
    if v_currency <> v_account and p_paid_minor is null then
      raise exception 'The receipt is in %, the account in %. Enter how much left the account.', v_currency, v_account using errcode = '23514';
    end if;
    insert into app.entries (account_id, created_by, kind, occurred_on, amount_minor, currency, visibility, source)
    select a.id, app.current_user_id(), 'expense', v_date, coalesce(p_paid_minor, v_total), a.currency,
           coalesce(p_visibility, a.default_visibility), 'receipt'
    from app.accounts a where a.id = p_account
    returning id into v_entry;
    if v_entry is null then raise exception 'account not found' using errcode = '42501'; end if;

    insert into app.entry_details (entry_id, card_id, category_id, payee_id, payee_text, classified_by)
    values (v_entry, p_card, coalesce(p_category, v_payee.default_category_id), v_payee.id, v_store,
            case when p_category is not null then 'user' when v_payee.default_category_id is not null then 'rule' end);
    perform app.auto_link_entry(v_entry);
  end if;

  v_receipt := app.ingest_receipt(v_entry, v_store, v_date, v_total, coalesce(s.result -> 'lines', '[]'), v_currency);
  update app.receipt_scans set status = 'applied', entry_id = v_entry, receipt_id = v_receipt, applied_at = now()
  where id = p_scan;
  return v_receipt;
end
$$;

-- ---------- planned costs ----------
-- They too said "EUR", but were typed and paid in the currency of the loan or the account they are paid from.
update app.recurring_costs r set currency = a.currency from app.accounts a
where a.id = coalesce(r.to_account_id, r.account_id) and r.project_line_id is null and r.currency <> a.currency;

-- ---------- asset costs, prices and waste ----------
-- All in the asset's currency. left_out names currencies without a rate, old_rates those whose rate had stopped by then.
drop function app.item_costs(uuid);
create function app.item_costs(p_item uuid)
returns table (item_id uuid, purchase_minor bigint, attached_minor bigint, attached_12m_minor bigint,
               monthly_12m_minor bigint, sold_minor bigint, total_cost_minor bigint, value_minor bigint, left_out text[], old_rates text[])
language sql stable as $$
  with recursive root as (select currency::text as currency from app.items where id = p_item),
  tree as (
    select id from app.items where id = p_item
    union
    select c.id from app.items c join tree t on c.parent_id = t.id
  ),
  parts as (
    select 'attached' as what, coalesce(l.share_minor, e.amount_minor) as minor, e.currency::text as currency, e.occurred_on as on_date
    from app.entry_item_links l join app.entries e on e.id = l.entry_id
    where l.item_id in (select id from tree) and e.kind = 'expense'
    union all
    select 'purchase', i.purchase_minor, i.currency::text, coalesce(i.purchased_on, current_date) from app.items i where i.id in (select id from tree) and i.purchase_minor is not null
    union all
    select 'sold', i.sold_minor, i.currency::text, coalesce(i.sold_on, current_date) from app.items i where i.id in (select id from tree) and i.sold_minor is not null
  ),
  converted as (
    select p.what, p.on_date, p.currency, app.convert(p.minor, p.currency, r.currency, p.on_date) as minor, app.rate_is_old(p.currency, r.currency, p.on_date) as old
    from parts p, root r where p.minor is not null
  ),
  sums as (
    select coalesce(sum(minor) filter (where what = 'purchase'), 0) as purchase,
           coalesce(sum(minor) filter (where what = 'attached'), 0) as attached,
           coalesce(sum(minor) filter (where what = 'attached' and on_date > current_date - 365), 0) as year,
           coalesce(sum(minor) filter (where what = 'sold'), 0) as sold,
           coalesce(array_agg(distinct currency) filter (where minor is null), '{}') as left_out,
           coalesce(array_agg(distinct currency) filter (where minor is not null and old), '{}') as old_rates
    from converted
  )
  select p_item, round(s.purchase)::bigint, round(s.attached)::bigint, round(s.year)::bigint, round(s.year / 12)::bigint, round(s.sold)::bigint,
         round(s.purchase + s.attached - s.sold)::bigint, app.asset_value(p_item), s.left_out, s.old_rates
  from sums s where exists (select 1 from root)
$$;

create or replace view app.product_prices with (security_invoker = true) as
  select l.product_id, r.purchased_on as observed_on, r.store, l.qty, l.total_minor, r.currency
  from app.receipt_lines l join app.receipts r on r.id = l.receipt_id
  where l.product_id is not null
  union all
  select b.product_id, b.purchased_on, b.store, b.qty_initial, b.total_minor, b.currency
  from app.stock_batches b
  where b.receipt_line_id is null and b.total_minor is not null;

-- In the caller's currency. A price without a rate is null: it can't be compared.
create or replace function app.store_prices(p_since date default current_date - 180)
returns table (product_id uuid, store text, observed_on date, price_per_base_minor bigint)
language sql stable as $$
  select distinct on (pp.product_id, pp.store)
         pp.product_id, pp.store, pp.observed_on,
         round(app.convert(pp.total_minor / (pp.qty * app.base_factor(p.unit)), pp.currency::text, app.my_currency(), pp.observed_on))::bigint
  from app.product_prices pp join app.products p on p.id = pp.product_id
  where pp.observed_on >= p_since and pp.store is not null and pp.store <> ''
  order by pp.product_id, pp.store, pp.observed_on desc
$$;

create or replace function app.basket_index(p_base_from date, p_base_to date, p_cmp_from date, p_cmp_to date)
returns numeric
language sql stable as $$
  with obs as (
    select pp.product_id, pp.observed_on, pp.qty * app.base_factor(p.unit) as base_qty,
           app.convert(pp.total_minor, pp.currency::text, app.my_currency(), pp.observed_on) as minor
    from app.product_prices pp join app.products p on p.id = pp.product_id
  ),
  base as (
    select product_id, sum(base_qty) as q0, sum(minor) / sum(base_qty) as p0
    from obs where minor is not null and observed_on >= p_base_from and observed_on < p_base_to group by product_id
  ),
  cmp as (
    select product_id, sum(minor) / sum(base_qty) as p1
    from obs where minor is not null and observed_on >= p_cmp_from and observed_on < p_cmp_to group by product_id
  )
  select round(100 * sum(b.q0 * c.p1) / nullif(sum(b.q0 * b.p0), 0), 1)
  from base b join cmp c using (product_id)
$$;

create or replace function app.waste_minor(p_from date, p_to date) returns bigint
language sql stable as $$
  select coalesce(round(sum(app.convert(m.value_minor, b.currency::text, app.my_currency(), m.at::date))), 0)::bigint
  from app.stock_movements m join app.stock_batches b on b.id = m.batch_id
  where m.kind = 'discard' and m.at >= p_from and m.at < p_to
$$;

-- No new tables. New functions are for the API's role only.
revoke execute on function app.my_currency(), app.receipt_currency(), app.item_costs(uuid),
  app.add_stock(uuid, numeric, bigint, date, date, uuid, text, uuid, bigint, text), app.ingest_receipt(uuid, text, date, bigint, jsonb, text),
  app.apply_receipt_scan(uuid, uuid, text, uuid, uuid, bigint) from public;
grant execute on function app.my_currency(), app.item_costs(uuid),
  app.add_stock(uuid, numeric, bigint, date, date, uuid, text, uuid, bigint, text), app.ingest_receipt(uuid, text, date, bigint, jsonb, text),
  app.apply_receipt_scan(uuid, uuid, text, uuid, uuid, bigint) to ctrack_app;
-- ctrack_admin: nothing.
