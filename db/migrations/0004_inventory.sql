-- Inventory: assets with attached costs, consumables and food stock, receipts with line items,
-- shopping list. Everything follows the same sharing model as categories: an owner, optionally
-- shared with the members of one account (the household). Anything bought through an entry the
-- viewer may not see the details of stays hidden, so private purchases never leak through stock.

-- ---------- scope helpers ----------
create function app.can_view_scope(p_owner uuid, p_shared uuid) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select p_owner = app.current_user_id()
      or (p_shared is not null and app.member_role(p_shared) is not null)
$$;

create function app.can_edit_scope(p_owner uuid, p_shared uuid) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select p_owner = app.current_user_id()
      or (p_shared is not null and app.member_role(p_shared) in ('owner', 'manager', 'contributor'))
$$;

-- ---------- places ----------
create table app.locations (
  id                uuid primary key default gen_random_uuid(),
  owner_id          uuid not null references app.users (id),
  shared_account_id uuid references app.accounts (id) on delete cascade,
  name              text not null,
  kind              text not null default 'other'
                    check (kind in ('fridge', 'freezer', 'pantry', 'bathroom', 'garage', 'other')),
  enc_meta          bytea,
  key_version       smallint not null default 0
);

-- ---------- assets ----------
create table app.items (
  id                  uuid primary key default gen_random_uuid(),
  owner_id            uuid not null references app.users (id),
  shared_account_id   uuid references app.accounts (id) on delete cascade,
  parent_id           uuid references app.items (id) on delete set null,
  name                text not null,
  category            text not null default '',
  location_id         uuid references app.locations (id) on delete set null,
  status              text not null default 'active' check (status in ('active', 'sold', 'disposed')),
  purchased_on        date,
  purchase_minor      bigint check (purchase_minor >= 0),
  currency            char(3) not null default 'EUR',
  purchase_entry_id   uuid references app.entries (id) on delete set null,
  valuation           text not null default 'manual' check (valuation in ('manual', 'linear', 'none')),
  current_value_minor bigint,
  value_as_of         date,
  useful_life_months  int check (useful_life_months > 0),
  residual_minor      bigint not null default 0,
  warranty_until      date,
  serial              text,
  loan_account_id     uuid references app.accounts (id) on delete set null,
  sold_on             date,
  sold_minor          bigint,
  sold_entry_id       uuid references app.entries (id) on delete set null,
  notes               text,
  created_at          timestamptz not null default now(),
  enc_meta            bytea,
  key_version         smallint not null default 0,
  check (parent_id is null or parent_id <> id),
  check (valuation <> 'linear' or (purchase_minor is not null and purchased_on is not null and useful_life_months is not null))
);
create index items_parent_idx on app.items (parent_id);

-- An expense attached to one or more items, optionally split (share_minor null = the whole amount).
create table app.entry_item_links (
  entry_id    uuid not null references app.entries (id) on delete cascade,
  item_id     uuid not null references app.items (id) on delete cascade,
  share_minor bigint check (share_minor >= 0),
  primary key (entry_id, item_id)
);
create index entry_item_links_item_idx on app.entry_item_links (item_id);

alter table app.payees add column default_item_id uuid references app.items (id) on delete set null;

-- ---------- consumables and food ----------
create table app.products (
  id                  uuid primary key default gen_random_uuid(),
  owner_id            uuid not null references app.users (id),
  shared_account_id   uuid references app.accounts (id) on delete cascade,
  name                text not null,
  brand               text,
  category            text not null default '',
  is_food             boolean not null default true,
  unit                text not null default 'pcs' check (unit in ('pcs', 'g', 'kg', 'ml', 'l')),
  track_mode          text not null default 'spending' check (track_mode in ('stock', 'spending')),
  min_qty             numeric(12, 3) check (min_qty >= 0),
  default_location_id uuid references app.locations (id) on delete set null,
  keeps_opened_days   int check (keeps_opened_days > 0),
  barcode             text,
  archived            boolean not null default false,
  created_at          timestamptz not null default now(),
  enc_meta            bytea,
  key_version         smallint not null default 0
);
create index products_barcode_idx on app.products (barcode) where barcode is not null;

create function app.can_view_product(p_product uuid) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select exists (select 1 from app.products p where p.id = p_product and app.can_view_scope(p.owner_id, p.shared_account_id))
$$;

create function app.can_edit_product(p_product uuid) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select exists (select 1 from app.products p where p.id = p_product and app.can_edit_scope(p.owner_id, p.shared_account_id))
$$;

-- How a store prints a product on its receipt ("MLEKO 3,5% 1L"), learned once and matched afterwards.
create table app.product_aliases (
  id         bigserial primary key,
  product_id uuid not null references app.products (id) on delete cascade,
  store      text not null default '',
  line_text  text not null,
  unique (product_id, store, line_text)
);
create index product_aliases_lookup_idx on app.product_aliases (lower(store), lower(line_text));

-- ---------- receipts ----------
create table app.receipts (
  id           uuid primary key default gen_random_uuid(),
  entry_id     uuid not null references app.entries (id) on delete cascade,
  store        text not null default '',
  purchased_on date not null,
  total_minor  bigint,
  created_by   uuid not null references app.users (id) default app.current_user_id(),
  created_at   timestamptz not null default now()
);
create index receipts_entry_idx on app.receipts (entry_id);

create table app.receipt_lines (
  id          bigserial primary key,
  receipt_id  uuid not null references app.receipts (id) on delete cascade,
  line_no     int not null,
  line_text   text not null,
  qty         numeric(12, 3) not null default 1 check (qty > 0),
  total_minor bigint not null,
  product_id  uuid references app.products (id) on delete set null,
  unique (receipt_id, line_no)
);

create function app.can_see_receipt(p_receipt uuid) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select exists (select 1 from app.receipts r where r.id = p_receipt and app.can_see_details(r.entry_id))
$$;

create function app.is_receipt_author(p_receipt uuid) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select exists (select 1 from app.receipts r where r.id = p_receipt and app.is_entry_author(r.entry_id))
$$;

-- ---------- stock ----------
create table app.stock_batches (
  id               uuid primary key default gen_random_uuid(),
  product_id       uuid not null references app.products (id) on delete cascade,
  location_id      uuid references app.locations (id) on delete set null,
  qty_initial      numeric(12, 3) not null check (qty_initial > 0),
  qty_left         numeric(12, 3) not null check (qty_left >= 0),
  total_minor      bigint check (total_minor >= 0),
  currency         char(3) not null default 'EUR',
  purchased_on     date not null default current_date,
  store            text,
  best_before      date,
  opened_on        date,
  status           text not null default 'active' check (status in ('active', 'finished', 'discarded')),
  entry_id         uuid references app.entries (id) on delete set null,
  receipt_line_id  bigint references app.receipt_lines (id) on delete set null,
  added_by         uuid not null references app.users (id) default app.current_user_id(),
  created_at       timestamptz not null default now(),
  check (qty_left <= qty_initial)
);
create index stock_batches_product_idx on app.stock_batches (product_id) where status = 'active';

create function app.can_view_batch(p_batch uuid) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select exists (select 1 from app.stock_batches b
                 where b.id = p_batch and app.can_view_product(b.product_id)
                   and (b.entry_id is null or app.can_see_details(b.entry_id)))
$$;

create function app.can_edit_batch(p_batch uuid) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select exists (select 1 from app.stock_batches b
                 where b.id = p_batch and app.can_edit_product(b.product_id)
                   and (b.entry_id is null or app.can_see_details(b.entry_id)))
$$;

create table app.stock_movements (
  id          bigserial primary key,
  batch_id    uuid not null references app.stock_batches (id) on delete cascade,
  kind        text not null check (kind in ('purchase', 'use', 'discard', 'adjust')),
  qty         numeric(12, 3) not null,          -- signed: + into stock, - out of stock
  value_minor bigint,                           -- money value of the moved quantity
  reason      text check (reason is null or reason in ('expired', 'spoiled', 'damaged', 'other')),
  at          timestamptz not null default now(),
  by_user     uuid not null references app.users (id) default app.current_user_id()
);
create index stock_movements_batch_idx on app.stock_movements (batch_id);
create index stock_movements_at_idx on app.stock_movements (at);

-- ---------- recurring costs and scheduled replacements ----------
create table app.recurring_costs (
  id                uuid primary key default gen_random_uuid(),
  owner_id          uuid not null references app.users (id),
  shared_account_id uuid references app.accounts (id) on delete cascade,
  item_id           uuid references app.items (id) on delete cascade,
  product_id        uuid references app.products (id) on delete cascade,
  name              text not null,
  kind              text not null default 'cost' check (kind in ('cost', 'replace')),
  interval_unit     text not null check (interval_unit in ('day', 'week', 'month', 'year')),
  interval_count    int not null default 1 check (interval_count > 0),
  next_due          date not null,
  expected_minor    bigint check (expected_minor >= 0),
  currency          char(3) not null default 'EUR',
  category_id       uuid references app.categories (id) on delete set null,
  payee_text        text,
  active            boolean not null default true,
  created_at        timestamptz not null default now()
);

-- ---------- shopping list ----------
create table app.shopping_items (
  id                uuid primary key default gen_random_uuid(),
  owner_id          uuid not null references app.users (id),
  shared_account_id uuid references app.accounts (id) on delete cascade,
  product_id        uuid references app.products (id) on delete cascade,
  text              text not null,
  qty               numeric(12, 3),
  source            text not null default 'manual' check (source in ('manual', 'low_stock', 'recurring')),
  added_by          uuid not null references app.users (id) default app.current_user_id(),
  created_at        timestamptz not null default now(),
  done_at           timestamptz,
  done_by           uuid references app.users (id)
);
create index shopping_items_open_idx on app.shopping_items (product_id) where done_at is null;

-- Public product data looked up by barcode (Open Food Facts). Holds no user data.
create table app.barcode_cache (
  barcode    text primary key,
  found      boolean not null,
  name       text,
  brand      text,
  category   text,
  quantity   text,
  fetched_at timestamptz not null default now()
);

-- ---------- row-level security ----------
alter table app.locations enable row level security;
alter table app.items enable row level security;
alter table app.entry_item_links enable row level security;
alter table app.products enable row level security;
alter table app.product_aliases enable row level security;
alter table app.receipts enable row level security;
alter table app.receipt_lines enable row level security;
alter table app.stock_batches enable row level security;
alter table app.stock_movements enable row level security;
alter table app.recurring_costs enable row level security;
alter table app.shopping_items enable row level security;

create policy locations_select on app.locations for select to ctrack_app using (app.can_view_scope(owner_id, shared_account_id));
create policy locations_write on app.locations for all to ctrack_app
  using (app.can_edit_scope(owner_id, shared_account_id))
  with check (app.can_edit_scope(owner_id, shared_account_id)
              and (shared_account_id is not null or owner_id = app.current_user_id()));

create policy items_select on app.items for select to ctrack_app, ctrack_worker using (app.can_view_scope(owner_id, shared_account_id));
create policy items_write on app.items for all to ctrack_app
  using (app.can_edit_scope(owner_id, shared_account_id))
  with check (app.can_edit_scope(owner_id, shared_account_id)
              and (shared_account_id is not null or owner_id = app.current_user_id()));

-- A link is part of the entry's details: hidden whenever the details are.
create policy links_select on app.entry_item_links for select to ctrack_app, ctrack_worker
  using (app.can_see_details(entry_id)
         and exists (select 1 from app.items i where i.id = item_id));
create policy links_write on app.entry_item_links for all to ctrack_app, ctrack_worker
  using (app.is_entry_author(entry_id))
  with check (app.is_entry_author(entry_id) and exists (select 1 from app.items i where i.id = item_id));

create policy products_select on app.products for select to ctrack_app using (app.can_view_scope(owner_id, shared_account_id));
create policy products_write on app.products for all to ctrack_app
  using (app.can_edit_scope(owner_id, shared_account_id))
  with check (app.can_edit_scope(owner_id, shared_account_id)
              and (shared_account_id is not null or owner_id = app.current_user_id()));

create policy aliases_select on app.product_aliases for select to ctrack_app using (app.can_view_product(product_id));
create policy aliases_write on app.product_aliases for all to ctrack_app
  using (app.can_edit_product(product_id)) with check (app.can_edit_product(product_id));

create policy receipts_select on app.receipts for select to ctrack_app using (app.can_see_details(entry_id));
create policy receipts_write on app.receipts for all to ctrack_app
  using (app.is_entry_author(entry_id)) with check (app.is_entry_author(entry_id) and created_by = app.current_user_id());

create policy lines_select on app.receipt_lines for select to ctrack_app using (app.can_see_receipt(receipt_id));
create policy lines_write on app.receipt_lines for all to ctrack_app
  using (app.is_receipt_author(receipt_id)) with check (app.is_receipt_author(receipt_id));

create policy batches_select on app.stock_batches for select to ctrack_app
  using (app.can_view_product(product_id) and (entry_id is null or app.can_see_details(entry_id)));
create policy batches_write on app.stock_batches for all to ctrack_app
  using (app.can_edit_product(product_id) and (entry_id is null or app.can_see_details(entry_id)))
  with check (app.can_edit_product(product_id) and (entry_id is null or app.is_entry_author(entry_id) or app.can_see_details(entry_id)));

create policy movements_select on app.stock_movements for select to ctrack_app using (app.can_view_batch(batch_id));
create policy movements_insert on app.stock_movements for insert to ctrack_app
  with check (app.can_edit_batch(batch_id) and by_user = app.current_user_id());

create policy recurring_select on app.recurring_costs for select to ctrack_app using (app.can_view_scope(owner_id, shared_account_id));
create policy recurring_write on app.recurring_costs for all to ctrack_app
  using (app.can_edit_scope(owner_id, shared_account_id))
  with check (app.can_edit_scope(owner_id, shared_account_id)
              and (shared_account_id is not null or owner_id = app.current_user_id()));

create policy shopping_select on app.shopping_items for select to ctrack_app using (app.can_view_scope(owner_id, shared_account_id));
create policy shopping_write on app.shopping_items for all to ctrack_app
  using (app.can_edit_scope(owner_id, shared_account_id))
  with check (app.can_edit_scope(owner_id, shared_account_id)
              and (shared_account_id is not null or owner_id = app.current_user_id()));

-- ---------- functions (security invoker: row-level security applies to the caller) ----------

-- Multiplier from a product unit to its base unit for price comparison (kg, l, pcs).
create function app.base_factor(p_unit text) returns numeric
language sql immutable as $$
  select case p_unit when 'g' then 0.001 when 'ml' then 0.001 else 1 end
$$;

create function app.product_on_hand(p_product uuid) returns numeric
language sql stable as $$
  select coalesce(sum(qty_left), 0) from app.stock_batches where product_id = p_product and status = 'active'
$$;

-- Adds a batch to stock and records the purchase movement. Returns the batch id.
create function app.add_stock(
  p_product uuid, p_qty numeric, p_total_minor bigint, p_purchased_on date default current_date,
  p_best_before date default null, p_location uuid default null, p_store text default null,
  p_entry uuid default null, p_receipt_line bigint default null)
returns uuid
language plpgsql as $$
declare
  v_batch uuid;
  v_location uuid;
begin
  select coalesce(p_location, default_location_id) into v_location from app.products where id = p_product;
  if not found then raise exception 'product not found' using errcode = '42501'; end if;
  insert into app.stock_batches (product_id, location_id, qty_initial, qty_left, total_minor, purchased_on,
                                 store, best_before, entry_id, receipt_line_id)
  values (p_product, v_location, p_qty, p_qty, p_total_minor, p_purchased_on, p_store, p_best_before, p_entry, p_receipt_line)
  returning id into v_batch;
  insert into app.stock_movements (batch_id, kind, qty, value_minor) values (v_batch, 'purchase', p_qty, p_total_minor);
  return v_batch;
end
$$;

-- Takes quantity out of a batch ('use' or 'discard'). Adds the product to the shopping list
-- when its stock falls below the minimum. Returns the quantity left in the batch.
create function app.consume(p_batch uuid, p_qty numeric, p_kind text default 'use', p_reason text default null)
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
  v_value := case when b.total_minor is null then null
                  else round(b.total_minor * v_qty / b.qty_initial)::bigint end;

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
    insert into app.shopping_items (owner_id, shared_account_id, product_id, text, source)
    values (p.owner_id, p.shared_account_id, p.id, p.name, 'low_stock');
  end if;

  return b.qty_left - v_qty;
end
$$;

-- Marks a batch opened; its best-before moves up to the product's "keeps once opened" days.
create function app.open_batch(p_batch uuid) returns date
language plpgsql as $$
declare
  v_keep int;
  v_best date;
begin
  select p.keeps_opened_days into v_keep
  from app.stock_batches b join app.products p on p.id = b.product_id where b.id = p_batch;
  if not found then raise exception 'batch not found' using errcode = '42501'; end if;
  update app.stock_batches
  set opened_on = coalesce(opened_on, current_date),
      best_before = case when v_keep is null then best_before
                         else least(coalesce(best_before, current_date + v_keep), current_date + v_keep) end
  where id = p_batch
  returning best_before into v_best;
  return v_best;
end
$$;

-- Attaches an entry to the default item of its payee ("Elektro Ljubljana" -> Apartment).
create function app.auto_link_entry(p_entry uuid) returns int
language plpgsql as $$
declare
  n int;
begin
  insert into app.entry_item_links (entry_id, item_id)
  select d.entry_id, py.default_item_id
  from app.entry_details d
  join app.payees py on lower(py.name) = lower(d.payee_text) and py.default_item_id is not null
  where d.entry_id = p_entry
  on conflict do nothing;
  get diagnostics n = row_count;
  return n;
end
$$;

-- Value of an asset today: manual value, straight-line depreciation, or none. Sold/disposed = 0.
create function app.asset_value(p_item uuid) returns bigint
language sql stable as $$
  select (case
    when i.status <> 'active' then 0
    when i.valuation = 'manual' then coalesce(i.current_value_minor, i.purchase_minor)
    when i.valuation = 'linear' then greatest(
        i.residual_minor,
        i.purchase_minor - ((i.purchase_minor - i.residual_minor)
          * least(i.useful_life_months,
                  (extract(year from age(current_date, i.purchased_on)) * 12
                   + extract(month from age(current_date, i.purchased_on)))::int)
          / i.useful_life_months))
    else null end)::bigint
  from app.items i where i.id = p_item
$$;

-- Cost of owning an item and everything inside it: purchase + attached costs - sale.
create function app.item_costs(p_item uuid)
returns table (item_id uuid, purchase_minor bigint, attached_minor bigint, attached_12m_minor bigint,
               monthly_12m_minor bigint, sold_minor bigint, total_cost_minor bigint, value_minor bigint)
language sql stable as $$
  with recursive tree as (
    select id from app.items where id = p_item
    union all
    select c.id from app.items c join tree t on c.parent_id = t.id
  ),
  costs as (
    select coalesce(l.share_minor, e.amount_minor) as amount, e.occurred_on
    from app.entry_item_links l
    join app.entries e on e.id = l.entry_id
    where l.item_id in (select id from tree) and e.kind = 'expense'
  ),
  money as (
    select coalesce(sum(i.purchase_minor), 0)::bigint as purchase,
           coalesce(sum(i.sold_minor), 0)::bigint as sold
    from app.items i where i.id in (select id from tree)
  )
  select p_item,
         m.purchase,
         coalesce((select sum(amount) from costs), 0)::bigint,
         coalesce((select sum(amount) from costs where occurred_on > current_date - 365), 0)::bigint,
         (coalesce((select sum(amount) from costs where occurred_on > current_date - 365), 0) / 12)::bigint,
         m.sold,
         (m.purchase + coalesce((select sum(amount) from costs), 0) - m.sold)::bigint,
         app.asset_value(p_item)
  from money m
  where exists (select 1 from app.items where id = p_item)
$$;

-- Every price seen for a product: receipt lines plus batches added by hand.
create view app.product_prices with (security_invoker = true) as
  select l.product_id, r.purchased_on as observed_on, r.store, l.qty, l.total_minor
  from app.receipt_lines l join app.receipts r on r.id = l.receipt_id
  where l.product_id is not null
  union all
  select b.product_id, b.purchased_on, b.store, b.qty_initial, b.total_minor
  from app.stock_batches b
  where b.receipt_line_id is null and b.total_minor is not null;

-- Latest price per base unit (kg, l or piece) for each product at each store.
create function app.store_prices(p_since date default current_date - 180)
returns table (product_id uuid, store text, observed_on date, price_per_base_minor bigint)
language sql stable as $$
  select distinct on (pp.product_id, pp.store)
         pp.product_id, pp.store, pp.observed_on,
         round(pp.total_minor / (pp.qty * app.base_factor(p.unit)))::bigint
  from app.product_prices pp join app.products p on p.id = pp.product_id
  where pp.observed_on >= p_since and pp.store is not null and pp.store <> ''
  order by pp.product_id, pp.store, pp.observed_on desc
$$;

-- Personal inflation: Laspeyres index of the products bought in both periods,
-- weighted by base-period quantities. 100 = no change.
create function app.basket_index(p_base_from date, p_base_to date, p_cmp_from date, p_cmp_to date)
returns numeric
language sql stable as $$
  with obs as (
    select pp.product_id, pp.observed_on, pp.qty * app.base_factor(p.unit) as base_qty, pp.total_minor
    from app.product_prices pp join app.products p on p.id = pp.product_id
  ),
  base as (
    select product_id, sum(base_qty) as q0, sum(total_minor) / sum(base_qty) as p0
    from obs where observed_on >= p_base_from and observed_on < p_base_to group by product_id
  ),
  cmp as (
    select product_id, sum(total_minor) / sum(base_qty) as p1
    from obs where observed_on >= p_cmp_from and observed_on < p_cmp_to group by product_id
  )
  select round(100 * sum(b.q0 * c.p1) / nullif(sum(b.q0 * b.p0), 0), 1)
  from base b join cmp c using (product_id)
$$;

-- Money thrown away (discarded stock) in a period.
create function app.waste_minor(p_from date, p_to date) returns bigint
language sql stable as $$
  select coalesce(sum(value_minor), 0)::bigint from app.stock_movements
  where kind = 'discard' and at >= p_from and at < p_to
$$;

-- Moves a recurring cost to its next due date.
create function app.advance_recurring(p_id uuid) returns date
language sql as $$
  update app.recurring_costs
  set next_due = next_due + make_interval(
        days   => case interval_unit when 'day' then interval_count when 'week' then 7 * interval_count else 0 end,
        months => case interval_unit when 'month' then interval_count when 'year' then 12 * interval_count else 0 end)
  where id = p_id
  returning next_due
$$;

-- Stores a receipt for an entry, matches lines to products through learned aliases, adds stock
-- for products tracked in stock, and ticks matching items off the shopping list.
-- p_lines: [{"text": "MLEKO 3,5% 1L", "qty": 2, "totalMinor": 238}, ...]
create function app.ingest_receipt(p_entry uuid, p_store text, p_purchased_on date, p_total_minor bigint, p_lines jsonb)
returns uuid
language plpgsql as $$
declare
  v_receipt uuid;
  v_line record;
  v_line_id bigint;
  v_product app.products;
  v_no int := 0;
begin
  insert into app.receipts (entry_id, store, purchased_on, total_minor)
  values (p_entry, coalesce(p_store, ''), p_purchased_on, p_total_minor)
  returning id into v_receipt;

  for v_line in select * from jsonb_to_recordset(p_lines) as x(text text, qty numeric, "totalMinor" bigint) loop
    v_no := v_no + 1;
    select p.* into v_product
    from app.product_aliases a join app.products p on p.id = a.product_id
    where lower(a.line_text) = lower(v_line.text) and lower(a.store) in (lower(coalesce(p_store, '')), '')
      and not p.archived
    order by (lower(a.store) = lower(coalesce(p_store, ''))) desc
    limit 1;

    insert into app.receipt_lines (receipt_id, line_no, line_text, qty, total_minor, product_id)
    values (v_receipt, v_no, v_line.text, coalesce(v_line.qty, 1), v_line."totalMinor", v_product.id)
    returning id into v_line_id;

    if v_product.id is not null then
      perform app.after_line_matched(v_line_id);
    end if;
    v_product := null;
  end loop;

  return v_receipt;
end
$$;

-- Stock and shopping-list effects of a receipt line that is matched to a product.
create function app.after_line_matched(p_line bigint) returns void
language plpgsql as $$
declare
  l record;
begin
  select rl.id, rl.qty, rl.total_minor, rl.product_id, r.store, r.purchased_on, r.entry_id, p.track_mode
  into l
  from app.receipt_lines rl join app.receipts r on r.id = rl.receipt_id join app.products p on p.id = rl.product_id
  where rl.id = p_line;
  if not found then return; end if;

  if l.track_mode = 'stock' and not exists (select 1 from app.stock_batches where receipt_line_id = l.id) then
    perform app.add_stock(l.product_id, l.qty, l.total_minor, l.purchased_on, null, null, l.store, l.entry_id, l.id);
  end if;

  update app.shopping_items set done_at = now(), done_by = app.current_user_id()
  where product_id = l.product_id and done_at is null;
end
$$;

-- Links an unmatched receipt line to a product and, if asked, learns the alias for next time.
create function app.match_receipt_line(p_line bigint, p_product uuid, p_learn boolean default true) returns void
language plpgsql as $$
declare
  v_store text;
  v_text text;
begin
  update app.receipt_lines set product_id = p_product where id = p_line
  returning line_text into v_text;
  if not found then raise exception 'line not found' using errcode = '42501'; end if;
  if p_learn then
    select r.store into v_store from app.receipt_lines l join app.receipts r on r.id = l.receipt_id where l.id = p_line;
    insert into app.product_aliases (product_id, store, line_text) values (p_product, coalesce(v_store, ''), v_text)
    on conflict do nothing;
  end if;
  perform app.after_line_matched(p_line);
end
$$;

-- ---------- grants ----------
-- New functions are callable by the API role only (PUBLIC gets nothing).
revoke execute on all functions in schema app from public;
grant execute on all functions in schema app to ctrack_app;
grant execute on function app.current_user_id(), app.member_role(uuid), app.is_entry_author(uuid),
  app.can_see_entry(uuid), app.can_see_details(uuid), app.shares_account_with(uuid),
  app.can_view_scope(uuid, uuid), app.auto_link_entry(uuid)
  to ctrack_worker;

grant select, insert, update, delete on app.locations, app.items, app.entry_item_links, app.products,
  app.product_aliases, app.receipts, app.receipt_lines, app.stock_batches, app.recurring_costs, app.shopping_items
  to ctrack_app;
grant select, insert on app.stock_movements to ctrack_app;
grant select on app.product_prices, app.barcode_cache to ctrack_app;
grant usage on sequence app.product_aliases_id_seq, app.receipt_lines_id_seq, app.stock_movements_id_seq to ctrack_app;

grant select on app.items to ctrack_worker;
grant select, insert on app.entry_item_links to ctrack_worker;
grant select, insert, update on app.barcode_cache to ctrack_worker;
-- ctrack_admin: deliberately nothing.
