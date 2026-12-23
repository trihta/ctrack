-- Calculation fixes (review of 2026-12-23): what an asset costs, receipts with discounts and packs, prices, deleted purchases,
-- rounding and limits. Nothing here changes an entry. What changes for data that is there already is said at each place.

-- ---------- refunds ----------
-- Money that came back for something bought: income of the account, but in reports it lowers the spending. It is on the entry, not among
-- its details: everyone who sees the entry adds up the same totals, and it tells no more than "income" and the amount already do.
alter table app.entries add column refund boolean not null default false;
alter table app.entries add constraint entries_refund_is_income check (not refund or kind = 'income');

-- As in 0022, with refunds taken off the spending.
create or replace function app.forecast_actuals(p_forecast uuid, p_from date, p_months int)
returns table (r_kind text, r_category uuid, r_hidden boolean, r_open boolean, r_month int, r_currency text, r_old boolean, r_minor numeric)
language sql stable as $$
  select x.kind, x.category_id, x.hidden, x.open, x.month, x.currency, app.rate_is_old(x.currency, x.target, x.occurred_on), sum(app.convert(x.minor, x.currency, x.target, x.occurred_on))
  from (
    select k.kind, d.category_id, d.entry_id is null as hidden, e.visibility = 'account' as open, e.occurred_on, e.currency::text as currency, f.currency::text as target,
           sum(case when e.refund then -e.amount_minor else e.amount_minor end) as minor,
           ((extract(year from e.occurred_on) - extract(year from p_from)) * 12 + extract(month from e.occurred_on) - extract(month from p_from))::int + 1 as month
    from app.forecasts f join app.forecast_accounts fa on fa.forecast_id = f.id join app.entries e on e.account_id = fa.account_id
    cross join lateral (select case when e.refund then 'expense' else e.kind end as kind) k
    left join app.entry_details d on d.entry_id = e.id
    where f.id = p_forecast and e.kind in ('income', 'expense') and e.amount_minor is not null
      and e.occurred_on >= p_from and e.occurred_on < p_from + make_interval(months => p_months) and e.occurred_on <= current_date
    group by k.kind, d.category_id, d.entry_id is null, e.visibility, e.occurred_on, e.currency, f.currency) x
  group by x.kind, x.category_id, x.hidden, x.open, x.month, x.currency, app.rate_is_old(x.currency, x.target, x.occurred_on), app.convert(1, x.currency, x.target, x.occurred_on) is null
$$;

-- ---------- exchange rates ----------
-- A day still to come has the newest rate; that alone doesn't make the rate old.
create or replace function app.rate_is_old(p_from text, p_to text, p_on date) returns boolean
language sql stable as $$
  select p_from <> p_to and coalesce(least(app.rate_day(p_from, p_on), app.rate_day(p_to, p_on)) < least(p_on, current_date) - 10, false)
$$;

-- ---------- assets: the purchase counts once ----------
-- Which attached expense is the purchase itself. It is on the link, which is among the entry's details: who may not see an entry must not
-- learn from the asset what it was for. (items.purchase_entry_id, from 0004, is shown only to who sees that entry.)
alter table app.entry_item_links add column is_purchase boolean not null default false;

-- An expense that is exactly the asset's price, within 31 days of the purchase, is taken for the purchase. Its author can change that.
create function app.note_purchase() returns trigger
language plpgsql as $$
begin
  new.is_purchase := new.is_purchase or exists (
    select 1 from app.items i join app.entries e on e.id = new.entry_id
    where i.id = new.item_id and e.kind = 'expense' and e.amount_minor = i.purchase_minor and e.currency = i.currency and coalesce(new.share_minor, e.amount_minor) = e.amount_minor
      and (i.purchased_on is null or abs(e.occurred_on - i.purchased_on) <= 31));
  return new;
end
$$;
create trigger entry_item_links_purchase before insert on app.entry_item_links for each row execute function app.note_purchase();

-- The same exact rule for what is attached already. Everything else stays as it is.
update app.entry_item_links l set is_purchase = true
from app.items i, app.entries e
where i.id = l.item_id and e.id = l.entry_id and i.purchase_entry_id is null and i.purchase_minor > 0
  and e.kind = 'expense' and e.amount_minor = i.purchase_minor and e.currency = i.currency and coalesce(l.share_minor, e.amount_minor) = e.amount_minor
  and (i.purchased_on is null or abs(e.occurred_on - i.purchased_on) <= 31);

-- The purchase among the entries the caller may see: one, the earliest, even when several fit (a price that is also paid monthly).
create function app.purchase_entry(p_item uuid) returns uuid
language sql stable as $$
  select e.id from app.entry_item_links l join app.entries e on e.id = l.entry_id join app.items i on i.id = l.item_id
  where l.item_id = p_item and e.kind = 'expense' and (l.is_purchase or e.id = i.purchase_entry_id)
  order by e.id is not distinct from i.purchase_entry_id desc, e.occurred_on, e.created_at, e.id limit 1
$$;
revoke execute on function app.note_purchase(), app.purchase_entry(uuid) from public;
grant execute on function app.purchase_entry(uuid) to ctrack_app;

-- What a sale or a price typed on the asset already says is not counted again from its entry. Money that came back counts against the
-- costs. An entry on several parts of one asset counts once, and never with more than its amount. Up to today, like every "now".
create or replace function app.item_costs(p_item uuid)
returns table (item_id uuid, purchase_minor bigint, attached_minor bigint, attached_12m_minor bigint,
               monthly_12m_minor bigint, sold_minor bigint, total_cost_minor bigint, value_minor bigint, left_out text[], old_rates text[])
language sql stable as $$
  with recursive root as (select currency::text as currency from app.items where id = p_item),
  tree as (
    select id from app.items where id = p_item
    union
    select c.id from app.items c join tree t on c.parent_id = t.id
  ),
  mine as (select i.id, i.currency, i.purchase_minor, i.sold_minor, i.sold_entry_id, app.purchase_entry(i.id) as bought from app.items i where i.id in (select id from tree)),
  links as (
    select e.id, e.kind, e.amount_minor, e.currency::text as currency, e.occurred_on, coalesce(l.share_minor, e.amount_minor) as minor,
           case when e.id = i.bought and e.kind = 'expense' then i.purchase_minor when e.id = i.sold_entry_id and e.kind = 'income' then i.sold_minor end as typed,
           i.currency = e.currency as same
    from app.entry_item_links l join app.entries e on e.id = l.entry_id join mine i on i.id = l.item_id
    where e.kind in ('expense', 'income') and e.amount_minor is not null
  ),
  -- What the asset itself says about an entry is taken off what the entry can still add to the other parts.
  entries as (
    select kind, currency, occurred_on, least(coalesce(sum(minor) filter (where typed is null), 0), greatest(max(amount_minor) - coalesce(sum(typed) filter (where same), 0), 0)) as minor
    from links group by id, kind, currency, occurred_on
  ),
  parts as (
    select 'attached' as what, case kind when 'income' then -minor else minor end as minor, currency, occurred_on as on_date from entries where minor <> 0
    union all
    select 'purchase', i.purchase_minor, i.currency::text, coalesce(i.purchased_on, current_date) from app.items i where i.id in (select id from tree) and i.purchase_minor is not null
    union all
    select 'sold', i.sold_minor, i.currency::text, coalesce(i.sold_on, current_date) from app.items i where i.id in (select id from tree) and i.sold_minor is not null
  ),
  converted as (
    select p.what, p.on_date, p.currency, app.convert(p.minor, p.currency, r.currency, p.on_date) as minor, app.rate_is_old(p.currency, r.currency, p.on_date) as old
    from parts p, root r where p.on_date <= current_date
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

-- As before, but something bought on a day still to come has not gained value until then.
create or replace function app.asset_value(p_item uuid) returns bigint
language sql stable as $$
  select (case
    when i.status <> 'active' then 0
    when i.valuation = 'manual' then coalesce(i.current_value_minor, i.purchase_minor)
    when i.valuation = 'linear' then greatest(
        i.residual_minor,
        i.purchase_minor - ((i.purchase_minor - i.residual_minor)::numeric
          * greatest(0, least(i.useful_life_months,
                  (extract(year from age(current_date::timestamp, i.purchased_on::timestamp)) * 12
                   + extract(month from age(current_date::timestamp, i.purchased_on::timestamp)))::int))
          / i.useful_life_months))
    else null end)::bigint
  from app.items i where i.id = p_item
$$;

-- One contact, even when several with the same name have a default item: the entry's own contact, then one's own, then the oldest id.
create or replace function app.auto_link_entry(p_entry uuid) returns int
language plpgsql as $$
declare
  n int;
begin
  insert into app.entry_item_links (entry_id, item_id)
  select d.entry_id, py.default_item_id
  from app.entry_details d
  join app.payees py on lower(py.name) = lower(d.payee_text) and py.default_item_id is not null
  where d.entry_id = p_entry
  order by (py.id = d.payee_id) is true desc, (py.owner_id = app.current_user_id()) is true desc, py.id
  limit 1
  on conflict do nothing;
  get diagnostics n = row_count;
  return n;
end
$$;

-- ---------- receipts: packs, discounts and names that only look alike ----------
-- How much of the item's unit one piece on the receipt is: 250 for butter counted in grams. Null: not known, it counts as 1.
alter table app.product_aliases add column pack_qty numeric(12, 3) check (pack_qty > 0);
alter table app.receipt_lines
  add column pack_qty numeric(12, 3) check (pack_qty > 0),
  -- A line below zero right after an item is its discount: it lowers that item's price.
  add column discount_of bigint references app.receipt_lines (id) on delete set null;
create index receipt_lines_discount_idx on app.receipt_lines (discount_of) where discount_of is not null;

-- The numbers in a text, in order of size: "MLEKO 3,5% 1L" has 1 and 3.5.
create function app.numbers_in(p_text text) returns numeric[]
language sql immutable as $$
  select coalesce(array_agg(n order by n), '{}') from (select (regexp_matches(replace(p_text, ',', '.'), '\d{1,30}(?:\.\d{1,30})?', 'g'))[1]::numeric as n) x
$$;

-- The size of a pack written in a receipt line, in a unit: "MASLO 250G" in g is 250, "PIVO 6X0,5L" in l is 3. Null when there is none, or
-- it measures something else. "BANANE 1,254 KG" bought as 1.254 is weighed: one of it is a kilogram.
create function app.pack_size(p_text text, p_unit text, p_qty numeric default null) returns numeric
language sql immutable as $$
  select nullif(round(case when p_qty <> trunc(p_qty) and p_qty = size then 1 else size * coalesce(before, 1) * coalesce(after, 1) end * f.base / u.base, 3), 0)
  from (select m[1]::numeric as before, m[2]::numeric as size, m[3] as unit, m[4]::numeric as after
        from regexp_match(replace(lower(p_text), ',', '.'), '(?:(\d{1,3})\s*[x*]\s*)?(?<![\d.])(\d{1,6}(?:\.\d{1,3})?)\s*(kg|dag|dkg|g|gr|ml|cl|dl|l|lit)\M(?:\s*[x*]\s*(\d{1,3}))?') m) t
  join (values ('kg', 'mass', 1000.0), ('dag', 'mass', 10), ('dkg', 'mass', 10), ('g', 'mass', 1), ('gr', 'mass', 1),
               ('l', 'volume', 1000), ('lit', 'volume', 1000), ('dl', 'volume', 100), ('cl', 'volume', 10), ('ml', 'volume', 1)) f(unit, of, base) on f.unit = t.unit
  join (values ('kg', 'mass', 1000.0), ('g', 'mass', 1), ('l', 'volume', 1000), ('ml', 'volume', 1)) u(unit, of, base) on u.unit = p_unit and u.of = f.of
  where t.size > 0
$$;

-- The learned text a receipt line belongs to. Texts that only look alike must have the same numbers: 1L is not 0,5L.
create function app.match_alias(p_store text, p_text text) returns table (product_id uuid, pack_qty numeric)
language sql stable as $$
  select a.product_id, a.pack_qty
  from app.product_aliases a join app.products p on p.id = a.product_id
  where not p.archived
    and app.normalize_store(a.store) in (app.normalize_store(p_store), '')
    and (lower(a.line_text) = lower(p_text)
         or (app.similarity(lower(a.line_text), lower(p_text)) >= 0.5 and app.numbers_in(a.line_text) = app.numbers_in(p_text)))
  order by (lower(a.line_text) = lower(p_text)) desc,
           (app.normalize_store(a.store) = app.normalize_store(p_store)) desc,
           app.similarity(lower(a.line_text), lower(p_text)) desc, a.id
  limit 1
$$;
create or replace function app.match_line(p_store text, p_text text) returns uuid
language sql stable as $$
  select product_id from app.match_alias(p_store, p_text)
$$;

-- What was paid for a line after its discounts.
create function app.line_net(p_line bigint) returns bigint
language sql stable as $$
  select l.total_minor + coalesce((select sum(d.total_minor) from app.receipt_lines d where d.discount_of = l.id), 0)::bigint from app.receipt_lines l where l.id = p_line
$$;

-- Stock from a matched line, in the item's unit and at the price really paid. A line of zero or less is no purchase.
create or replace function app.after_line_matched(p_line bigint) returns void
language plpgsql as $$
declare
  l record;
begin
  select rl.id, rl.qty * coalesce(rl.pack_qty, 1) as qty, rl.total_minor, app.line_net(rl.id) as net, rl.product_id, r.store, r.purchased_on, r.entry_id, r.currency, p.track_mode
  into l
  from app.receipt_lines rl join app.receipts r on r.id = rl.receipt_id join app.products p on p.id = rl.product_id
  where rl.id = p_line;
  if not found or l.total_minor <= 0 then return; end if;

  if l.track_mode = 'stock' and not exists (select 1 from app.stock_batches where receipt_line_id = l.id) then
    perform app.add_stock(l.product_id, l.qty, greatest(l.net, 0), l.purchased_on, null, null, l.store, l.entry_id, l.id, l.currency);
  end if;

  update app.shopping_items set done_at = now(), done_by = app.current_user_id()
  where product_id = l.product_id and done_at is null;
end
$$;

create or replace function app.ingest_receipt(p_entry uuid, p_store text, p_purchased_on date, p_total_minor bigint, p_lines jsonb,
                                   p_currency text default null)
returns uuid
language plpgsql as $$
declare
  v_receipt uuid;
  v_line record;
  v_line_id bigint;
  v_product uuid;
  v_pack numeric;
  v_qty numeric;
  v_no int := 0;
  v_last bigint;     -- the item a discount right after it belongs to
  v_left bigint := 0; -- and what is left of its price
  v_of bigint;
begin
  -- Sent twice, it must not fill the stock twice.
  perform 1 from app.entries where id = p_entry for update;
  if exists (select 1 from app.receipts where entry_id = p_entry) then
    raise exception 'This entry already has a receipt' using errcode = '23514';
  end if;
  insert into app.receipts (entry_id, store, purchased_on, total_minor, currency)
  values (p_entry, coalesce(p_store, ''), p_purchased_on, p_total_minor, coalesce(p_currency, (select e.currency from app.entries e where e.id = p_entry)))
  returning id into v_receipt;

  for v_line in select * from jsonb_to_recordset(p_lines) as x(text text, qty numeric, "totalMinor" bigint) loop
    v_no := v_no + 1;
    v_qty := coalesce(nullif(round(abs(v_line.qty), 3), 0), 1); -- something given back is minus one of it
    v_product := null; v_pack := null; v_of := null;
    if v_line."totalMinor" > 0 then
      select m.product_id, case when p.unit <> 'pcs' then coalesce(m.pack_qty, app.pack_size(v_line.text, p.unit, v_qty)) end into v_product, v_pack
      from app.match_alias(p_store, v_line.text) m join app.products p on p.id = m.product_id;
    elsif v_line."totalMinor" < 0 then
      -- Returned deposits and what is taken off the whole receipt are not a discount of the item above them.
      if v_last is not null and v_left + v_line."totalMinor" >= 0
         and v_line.text !~* '(kav[cč]ij|embala|povratn|vra[cč]il|pfand|leergut|deposit|skupaj|ra[cč]un|total|kartic)' then
        v_of := v_last;
        v_left := v_left + v_line."totalMinor";
      else
        v_last := null;
      end if;
    end if;
    insert into app.receipt_lines (receipt_id, line_no, line_text, qty, total_minor, product_id, pack_qty, discount_of)
    values (v_receipt, v_no, v_line.text, v_qty, v_line."totalMinor", v_product, v_pack, v_of)
    returning id into v_line_id;
    if v_line."totalMinor" > 0 then
      v_last := v_line_id;
      v_left := v_line."totalMinor";
    end if;
  end loop;

  -- Only now, when the discounts are known.
  perform app.after_line_matched(id) from app.receipt_lines where receipt_id = v_receipt and product_id is not null order by line_no;
  return v_receipt;
end
$$;

-- p_pack: how much of the item's unit one piece on the receipt is; left out, it is read from the text.
drop function app.match_receipt_line(bigint, uuid, boolean);
create function app.match_receipt_line(p_line bigint, p_product uuid, p_learn boolean default true, p_pack numeric default null) returns void
language plpgsql as $$
declare
  v_store text;
  l app.receipt_lines;
  v_unit text;
begin
  select unit into v_unit from app.products where id = p_product;
  if not found then raise exception 'product not found' using errcode = '42501'; end if;
  select * into l from app.receipt_lines where id = p_line;
  if not found then raise exception 'line not found' using errcode = '42501'; end if;
  if l.total_minor <= 0 then raise exception 'A discount or a returned deposit is not an item' using errcode = '23514'; end if;
  update app.receipt_lines set product_id = p_product,
    pack_qty = case when v_unit <> 'pcs' then coalesce(p_pack, app.pack_size(l.line_text, v_unit, l.qty)) end
  where id = p_line returning * into l;
  if not found then raise exception 'line not found' using errcode = '42501'; end if;
  if p_learn then
    select r.store into v_store from app.receipts r where r.id = l.receipt_id;
    insert into app.product_aliases (product_id, store, line_text, pack_qty) values (p_product, coalesce(v_store, ''), l.line_text, l.pack_qty)
    on conflict (product_id, store, line_text) do update set pack_qty = coalesce(excluded.pack_qty, product_aliases.pack_qty);
  end if;
  perform app.after_line_matched(p_line);
end
$$;

-- Prices: in the item's unit, after the discount, and only of what was paid for. Lines of zero or less that counted before no longer do.
drop view app.product_prices;
create view app.product_prices with (security_invoker = true) as
  select l.product_id, r.purchased_on as observed_on, r.store, l.qty * coalesce(l.pack_qty, 1) as qty, app.line_net(l.id) as total_minor, r.currency
  from app.receipt_lines l join app.receipts r on r.id = l.receipt_id
  where l.product_id is not null and l.total_minor > 0 and app.line_net(l.id) > 0
  union all
  select b.product_id, b.purchased_on, b.store, b.qty_initial, b.total_minor, b.currency
  from app.stock_batches b
  where b.receipt_line_id is null and b.total_minor > 0;
grant select on app.product_prices to ctrack_app;

-- As before; two prices on the same day: the lower one, always the same.
create or replace function app.store_prices(p_since date default current_date - 180)
returns table (product_id uuid, store text, observed_on date, price_per_base_minor bigint)
language sql stable as $$
  select distinct on (x.product_id, x.store) x.product_id, x.store, x.observed_on, round(x.price)::bigint
  from (select pp.product_id, pp.store, pp.observed_on,
               app.convert(pp.total_minor / (pp.qty * app.base_factor(p.unit)), pp.currency::text, app.my_currency(), pp.observed_on) as price
        from app.product_prices pp join app.products p on p.id = pp.product_id
        where pp.observed_on >= p_since and pp.store is not null and pp.store <> '') x
  order by x.product_id, x.store, x.observed_on desc, x.price nulls last
$$;

-- ---------- a deleted purchase leaves nothing behind ----------
-- Before, the stock from it stayed without its entry, and what had been private was visible to everyone who sees the item.
create function app.forget_purchase() returns trigger
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  delete from app.stock_batches b
  where b.entry_id = old.id
     or b.receipt_line_id in (select l.id from app.receipt_lines l join app.receipts r on r.id = l.receipt_id where r.entry_id = old.id);
  return old;
end
$$;
create trigger entries_forget_purchase before delete on app.entries for each row execute function app.forget_purchase();
revoke execute on function app.forget_purchase() from public;

-- Stock that was left behind like that. It is recognised by the scan it came from: written in the same moment, by the same person. The rest
-- can't be told from stock added by hand. Store, price and the value of what was used go; the quantity stays.
create temporary table left_behind on commit drop as
  select b.id from app.stock_batches b
  where b.entry_id is null and b.receipt_line_id is null
    and exists (select 1 from app.receipt_scans s where s.status = 'applied' and s.receipt_id is null and s.created_by = b.added_by and s.applied_at = b.created_at);
update app.stock_movements set value_minor = null where batch_id in (select id from left_behind);
update app.stock_batches set store = null, total_minor = null where id in (select id from left_behind);
drop table left_behind;

-- ---------- using up a batch piece by piece adds up to its price ----------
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
  -- The price of what was left before, minus that of what is left now.
  v_value := case when b.total_minor is null then null
                  else round(b.total_minor * b.qty_left / b.qty_initial) - round(b.total_minor * (b.qty_left - v_qty) / b.qty_initial) end;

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

-- ---------- projects ----------
-- As in 0017, but "spent" stops at today. What is dated ahead is beside it (ahead_minor) and counts in the forecast, because it will be
-- spent. Money that came back doesn't make more open than the estimate, and one absurd line can't make every project unreadable.
drop view app.project_totals;
drop view app.project_line_totals;
create view app.project_line_totals with (security_invoker = true) as
  select x.id, x.project_id, x.section_id, x.state, x.chosen_minor, x.low_minor, x.high_minor, x.spent_minor,
         case when x.state = 'bought' and x.spent_minor + x.ahead_minor > 0 then x.spent_minor + x.ahead_minor
              else greatest(coalesce(x.chosen_minor, 0), x.spent_minor + x.ahead_minor) end as forecast_minor,
         case when x.state = 'bought' then 0 else greatest(coalesce(x.chosen_minor, 0) - greatest(x.spent_minor + x.ahead_minor, 0), 0) end as open_minor,
         x.ahead_minor
  from (
    select l.id, l.project_id, l.section_id, l.state,
           case when l.qty * coalesce(o.chosen, l.unit_price_minor) > 100000000000000 then 100000000000000 else round(l.qty * coalesce(o.chosen, l.unit_price_minor)) end::bigint as chosen_minor,
           case when l.qty * coalesce(o.low, l.unit_price_minor) > 100000000000000 then 100000000000000 else round(l.qty * coalesce(o.low, l.unit_price_minor)) end::bigint as low_minor,
           case when l.qty * coalesce(o.high, l.unit_price_minor) > 100000000000000 then 100000000000000 else round(l.qty * coalesce(o.high, l.unit_price_minor)) end::bigint as high_minor,
           coalesce(s.minor, 0)::bigint as spent_minor, coalesce(s.ahead, 0)::bigint as ahead_minor
    from app.project_lines l
    left join lateral (select min(unit_price_minor) as low, max(unit_price_minor) as high, max(unit_price_minor) filter (where chosen) as chosen
                       from app.project_offers where line_id = l.id) o on true
    left join (select p.id as project_id, g.line_id, sum(g.minor) filter (where g.occurred_on <= current_date) as minor, sum(g.minor) filter (where g.occurred_on > current_date) as ahead
               from app.projects p cross join lateral app.project_spending(p.id) g group by 1, 2) s
      on s.project_id = l.project_id and s.line_id = l.id) x;

create view app.project_totals with (security_invoker = true) as
  select p.id as project_id, t.chosen_minor, t.low_minor, t.high_minor, t.decided_minor, t.bought_minor, t.lines, t.unpriced,
         g.spent_minor, (t.forecast_minor + g.loose_minor)::bigint as forecast_minor,
         (t.forecast_minor + g.loose_minor + round(t.open_minor * p.reserve_percent / 100))::bigint as with_reserve_minor, g.ahead_minor
  from app.projects p
  cross join lateral (
    select coalesce(sum(chosen_minor), 0)::bigint as chosen_minor, coalesce(sum(low_minor), 0)::bigint as low_minor, coalesce(sum(high_minor), 0)::bigint as high_minor,
           coalesce(sum(chosen_minor) filter (where state in ('decided', 'bought')), 0)::bigint as decided_minor,
           coalesce(sum(chosen_minor) filter (where state = 'bought'), 0)::bigint as bought_minor,
           count(*)::int as lines, (count(*) filter (where chosen_minor is null and spent_minor = 0 and ahead_minor = 0))::int as unpriced,
           coalesce(sum(forecast_minor), 0) as forecast_minor, coalesce(sum(open_minor), 0) as open_minor
    from app.project_line_totals where project_id = p.id) t
  cross join lateral (
    select coalesce(sum(minor) filter (where occurred_on <= current_date), 0)::bigint as spent_minor, coalesce(sum(minor) filter (where occurred_on > current_date), 0)::bigint as ahead_minor,
           coalesce(sum(minor) filter (where line_id is null), 0)::bigint as loose_minor from app.project_spending(p.id)) g;
grant select on app.project_line_totals, app.project_totals to ctrack_app;

-- ---------- amounts have a limit ----------
-- 1,000,000,000,000.00, like forecasts: sums of any number of them still fit. Rows from before are not checked,
-- and this comes last, because changing a row checks it.
do $$
declare
  c record;
begin
  for c in select * from (values
      ('accounts', 'opening_minor'), ('entries', 'amount_minor'), ('entries', 'to_amount_minor'), ('entry_item_links', 'share_minor'),
      ('items', 'purchase_minor'), ('items', 'current_value_minor'), ('items', 'residual_minor'), ('items', 'sold_minor'),
      ('recurring_costs', 'expected_minor'), ('stock_batches', 'total_minor'), ('receipts', 'total_minor'), ('receipt_lines', 'total_minor'),
      ('projects', 'budget_minor'), ('project_lines', 'unit_price_minor'), ('project_offers', 'unit_price_minor')) v(tbl, col)
  loop
    execute format('alter table app.%I add constraint %I check (%I between -100000000000000 and 100000000000000) not valid', c.tbl, c.tbl || '_' || c.col || '_limit', c.col);
  end loop;
end
$$;

-- ---------- grants ----------
revoke execute on function app.numbers_in(text), app.pack_size(text, text, numeric), app.match_alias(text, text), app.line_net(bigint),
  app.match_receipt_line(bigint, uuid, boolean, numeric) from public;
grant execute on function app.numbers_in(text), app.pack_size(text, text, numeric), app.match_alias(text, text), app.line_net(bigint),
  app.match_receipt_line(bigint, uuid, boolean, numeric) to ctrack_app;
-- No new tables. ctrack_admin and ctrack_worker: nothing.
