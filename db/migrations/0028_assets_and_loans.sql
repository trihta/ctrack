-- What assets are worth over time, and loans with interest.
-- Design: docs/superpowers/specs/2026-12-23-assets-and-loans-design.md

-- ---------- assets: how the value changes ----------
alter table app.items add column yearly_change numeric(6, 3) check (yearly_change between -100 and 100);
alter table app.items drop constraint items_valuation_check;
alter table app.items add constraint items_valuation_check check (valuation in ('manual', 'linear', 'yearly', 'none'));
alter table app.items add constraint items_yearly check (valuation <> 'yearly' or (yearly_change is not null
  and (purchase_minor is not null and purchased_on is not null or current_value_minor is not null and value_as_of is not null)));
-- A value entered beside "loses value evenly" was never used. Now it would be, so it goes: no asset changes its value by this update.
update app.items set current_value_minor = null, value_as_of = null where valuation = 'linear' and current_value_minor is not null;

-- Whole months from one day to another: 14 March to 13 April is none. Never below zero.
create function app.whole_months(p_from date, p_to date) returns int
language sql immutable as $$
  select greatest(0, (extract(year from a) * 12 + extract(month from a))::int) from (select age(p_to::timestamp, p_from::timestamp) as a) x
$$;

-- The value of an asset on a day, while it is owned. It starts from the price, or from the last value somebody entered (an appraisal). Null: no value.
create function app.value_on(i app.items, p_on date) returns bigint
language sql immutable as $$
  select case
    when i.valuation = 'none' or s.start is null then null
    when i.valuation = 'manual' then s.start
    when i.valuation = 'yearly' then least(round(s.start * power(1 + i.yearly_change / 100, app.whole_months(s.since, p_on)::numeric / 12)), 100000000000000)
    -- Evenly: the end of use stays where it was, also after an appraisal; the rest is spread over the months left until then.
    when m.before >= i.useful_life_months then s.start
    when app.whole_months(i.purchased_on, p_on) >= i.useful_life_months then e.low
    else greatest(e.low, round(s.start - (s.start - e.low)::numeric * least(app.whole_months(s.since, p_on), i.useful_life_months - m.before) / (i.useful_life_months - m.before)))
  end::bigint
  from (select coalesce(i.current_value_minor is not null and coalesce(i.value_as_of, i.purchased_on, p_on) <= p_on, false) as appraised) a
  cross join lateral (select case when a.appraised then i.current_value_minor else i.purchase_minor end as start,
                             case when a.appraised then coalesce(i.value_as_of, i.purchased_on, p_on) else coalesce(i.purchased_on, p_on) end as since) s
  cross join lateral (select case when a.appraised then app.whole_months(i.purchased_on, s.since) else 0 end as before) m
  -- Somebody who enters less than the value at the end means it.
  cross join lateral (select case when a.appraised then least(i.residual_minor, s.start) else i.residual_minor end as low) e
$$;

-- Today's value: the one function for the asset page, net worth and copies. Sold or disposed of: 0.
create or replace function app.asset_value(p_item uuid) returns bigint
language sql stable as $$
  select case when i.status <> 'active' then 0 else app.value_on(i, current_date) end from app.items i where i.id = p_item
$$;

-- What an asset loses in value per month now: evenly, over its months of use; by a percentage, what the last months (up to twelve) took on
-- average. A gain is 0 here: it is never set off against costs.
create function app.value_lost(i app.items, p_on date) returns numeric
language sql immutable as $$
  select greatest(0, case
    when i.status <> 'active' or i.purchased_on > p_on then 0
    when i.valuation = 'linear' and app.whole_months(i.purchased_on, p_on) < i.useful_life_months then
      case when a.appraised then (i.current_value_minor - i.residual_minor)::numeric / (i.useful_life_months - app.whole_months(i.purchased_on, i.value_as_of))
           else (i.purchase_minor - i.residual_minor)::numeric / i.useful_life_months end
    when i.valuation = 'yearly' and i.yearly_change < 0 and m.months > 0 then
      (app.value_on(i, (p_on - make_interval(months => least(m.months, 12)))::date) - app.value_on(i, p_on))::numeric / least(m.months, 12)
    else 0 end)
  from (select coalesce(i.current_value_minor is not null and i.value_as_of <= p_on, false) as appraised) a
  cross join lateral (select app.whole_months(case when a.appraised then i.value_as_of else i.purchased_on end, p_on) as months) m
$$;

-- As in 0026. Per month: the value lost, and the other costs of the last twelve months over the months it was owned in them, a begun one included (1 to 12).
drop function app.item_costs(uuid);
create function app.item_costs(p_item uuid)
returns table (item_id uuid, purchase_minor bigint, attached_minor bigint, attached_12m_minor bigint, monthly_12m_minor bigint, sold_minor bigint, total_cost_minor bigint,
               value_minor bigint, left_out text[], old_rates text[], lost_monthly_minor bigint, other_monthly_minor bigint, gained_minor bigint)
language sql stable as $$
  with recursive root as (
    select i.*, least(12, 1 + app.whole_months(greatest(i.purchased_on, (current_date - interval '12 months')::date), case when i.status = 'active' then current_date else least(i.sold_on, current_date) end - 1)) as owned
    from app.items i where i.id = p_item),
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
    union all
    select 'lost', app.value_lost(i, current_date), i.currency::text, current_date from app.items i where i.id in (select id from tree) and app.value_lost(i, current_date) > 0
  ),
  converted as (
    select p.what, p.on_date, p.currency, app.convert(p.minor, p.currency, r.currency::text, p.on_date) as minor, app.rate_is_old(p.currency, r.currency::text, p.on_date) as old
    from parts p, root r where p.on_date <= current_date
  ),
  sums as (
    select coalesce(sum(minor) filter (where what = 'purchase'), 0) as purchase,
           coalesce(sum(minor) filter (where what = 'attached'), 0) as attached,
           coalesce(sum(minor) filter (where what = 'attached' and on_date > current_date - interval '12 months'), 0) as year,
           coalesce(sum(minor) filter (where what = 'sold'), 0) as sold,
           coalesce(sum(minor) filter (where what = 'lost'), 0) as lost,
           coalesce(array_agg(distinct currency) filter (where minor is null), '{}') as left_out,
           coalesce(array_agg(distinct currency) filter (where minor is not null and old), '{}') as old_rates
    from converted
  )
  select p_item, round(s.purchase)::bigint, round(s.attached)::bigint, round(s.year)::bigint, (round(s.lost) + round(s.year / r.owned))::bigint, round(s.sold)::bigint,
         round(s.purchase + s.attached - s.sold)::bigint, v.value, s.left_out, s.old_rates, round(s.lost)::bigint, round(s.year / r.owned)::bigint,
         case when r.status = 'active' and v.value > r.purchase_minor then v.value - r.purchase_minor else 0 end
  from sums s cross join root r cross join lateral (select app.asset_value(p_item) as value) v
$$;

-- ---------- loans ----------
-- What is owed is always the account's balance. These three say how it is paid back.
create table app.loan_terms (
  account_id           uuid primary key references app.accounts (id) on delete cascade,
  kind                 text not null default 'annuity' check (kind in ('annuity', 'principal')), -- the same instalment, or the same part of the debt every month
  first_due            date not null,                                     -- where the plan starts; earlier instalments are history
  due_day              smallint not null check (due_day between 1 and 31), -- comes back after shorter months
  months               int not null check (months between 1 and 1200),
  part_minor           bigint check (part_minor > 0),                     -- the instalment, or its part of the debt; null: worked out from what is owed
  part_from            date,                                              -- the due date it was worked out for: a rate that starts later changes it
  interest_category_id uuid references app.categories (id) on delete set null,
  item_id              uuid references app.items (id) on delete set null,  -- what it paid for
  pay_account_id       uuid references app.accounts (id) on delete set null,
  created_at           timestamptz not null default now(),
  constraint loan_terms_part_minor_limit check (part_minor <= 100000000000000)
);
create index loan_terms_item_idx on app.loan_terms (item_id) where item_id is not null;
create table app.loan_rates (
  account_id uuid not null references app.loan_terms (account_id) on delete cascade,
  valid_from date not null,
  rate       numeric(7, 4) not null check (rate between 0 and 100), -- % a year
  primary key (account_id, valid_from)
);
-- Which entries paid an instalment. One of them can be missing: no interest at 0 %.
create table app.loan_payments (
  account_id         uuid not null references app.accounts (id) on delete cascade,
  due_on             date not null,
  principal_entry_id uuid unique references app.entries (id) on delete cascade,
  interest_entry_id  uuid unique references app.entries (id) on delete cascade,
  primary key (account_id, due_on),
  check (principal_entry_id is not null or interest_entry_id is not null)
);

alter table app.loan_terms enable row level security;
alter table app.loan_rates enable row level security;
alter table app.loan_payments enable row level security;
-- The rights of the account: who sees it sees them, who may add entries to it may change them.
create policy loan_terms_select on app.loan_terms for select to ctrack_app using (app.member_role(account_id) is not null);
create policy loan_terms_write on app.loan_terms for all to ctrack_app
  using (app.member_role(account_id) in ('owner', 'manager', 'contributor'))
  with check (app.member_role(account_id) in ('owner', 'manager', 'contributor'));
create policy loan_rates_select on app.loan_rates for select to ctrack_app using (app.member_role(account_id) is not null);
create policy loan_rates_write on app.loan_rates for all to ctrack_app
  using (app.member_role(account_id) in ('owner', 'manager', 'contributor'))
  with check (app.member_role(account_id) in ('owner', 'manager', 'contributor'));
create policy loan_payments_select on app.loan_payments for select to ctrack_app using (app.member_role(account_id) is not null);
create policy loan_payments_insert on app.loan_payments for insert to ctrack_app
  with check (app.member_role(account_id) in ('owner', 'manager', 'contributor')
              and (principal_entry_id is null or app.is_entry_author(principal_entry_id)) and (interest_entry_id is null or app.is_entry_author(interest_entry_id)));
grant select, insert, update, delete on app.loan_terms, app.loan_rates to ctrack_app;
grant select, insert on app.loan_payments to ctrack_app; -- they go with their entries
grant update (interest_entry_id) on app.loan_payments to ctrack_app;
create policy loan_payments_update on app.loan_payments for update to ctrack_app
  using (app.is_entry_author(principal_entry_id)) with check (app.is_entry_author(principal_entry_id) and app.is_entry_author(interest_entry_id));

create function app.check_loan_terms() returns trigger
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  if (select type from app.accounts where id = new.account_id) is distinct from 'loan' then
    raise exception 'Only a loan has instalments' using errcode = '23514';
  end if;
  if new.pay_account_id = new.account_id then
    raise exception 'Pay a loan from another account' using errcode = '23514';
  end if;
  if tg_op = 'INSERT' or new.due_day is null or new.first_due <> app.day_in_month(new.first_due, new.due_day) then
    new.due_day := extract(day from new.first_due);
  end if;
  return new;
end
$$;
create trigger loan_terms_check before insert or update on app.loan_terms for each row execute function app.check_loan_terms();

-- An instalment is one thing: when one of its entries is deleted, the other goes too. When the loan's account is deleted, both stay.
create function app.forget_loan_payment() returns trigger
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  if (old.principal_entry_id is not null and not exists (select 1 from app.entries where id = old.principal_entry_id))
     or (old.interest_entry_id is not null and not exists (select 1 from app.entries where id = old.interest_entry_id)) then
    delete from app.entries where id in (old.principal_entry_id, old.interest_entry_id);
  end if;
  return null;
end
$$;
create trigger loan_payments_forget after delete on app.loan_payments for each row execute function app.forget_loan_payment();

-- The smallest amount of a currency, in the hundredths everything is kept in: a whole yen is 100.
create function app.smallest_amount(p_currency text) returns int
language sql stable as $$
  select case when (select decimals from app.currencies where code = p_currency::char(3)) = 0 then 100 else 1 end
$$;

create type app.loan_row as (due date, rate numeric, owed bigint, interest bigint, principal bigint, instalment bigint, "left" bigint, part bigint);
-- The plan: what each due date pays. A calculation only, nothing of it is stored.
-- Interest of a month is what is owed times the rate / 12, rounded once to the smallest amount (so multiplied first, then divided). p_part: the instalment (annuity) or its part of the
-- debt (principal) that is in use since p_part_from. It is worked out anew when a rate has started since, when there is none, or when it would
-- leave far too much for the end. The last instalment takes what is left, so the plan ends at exactly 0.
create function app.loan_schedule(p_owed bigint, p_kind text, p_dues date[], p_from date[], p_rates numeric[], p_unit int, p_part bigint default null, p_part_from date default null)
returns table (r_due date, r_rate numeric, r_owed bigint, r_interest bigint, r_principal bigint, r_instalment bigint, r_left bigint, r_part bigint)
language plpgsql immutable as $$
declare
  n int := coalesce(cardinality(p_dues), 0);
  v_try int;
  v_part numeric;
  v_left numeric;
  v_rate numeric;
  v_since date;
  v_i numeric(40, 30);
  v_q numeric;
  v_interest numeric;
  v_principal numeric;
  v_rows app.loan_row[];
  k int;
  j int;
begin
  if p_owed is null or p_owed <= 0 or n = 0 then return; end if;
  for v_try in 1 .. 3 loop
    continue when v_try = 1 and p_part is null;
    v_part := case when v_try = 1 then p_part end; -- then a new one, then a new one rounded up
    v_left := p_owed;
    v_rows := '{}';
    for k in 1 .. n loop
      exit when v_left <= 0;
      -- The rate of the due date: the last one that has started, else the first there is.
      select f, r into v_since, v_rate from unnest(p_from, p_rates) x(f, r) order by f <= p_dues[k] desc, case when f <= p_dues[k] then f end desc, f limit 1;
      v_i := v_rate / 1200;
      v_interest := round(v_left * v_rate / (1200 * p_unit)) * p_unit;
      if v_part is null or (p_kind = 'annuity' and v_since <= p_dues[k] and v_since > case when k = 1 then coalesce(p_part_from, p_dues[1]) else p_dues[k - 1] end) then
        j := n - k + 1;
        if p_kind = 'principal' or v_i = 0 then
          v_part := v_left / j;
        else
          v_q := power(1 + v_i, j);
          v_part := v_left * v_i * v_q / (v_q - 1);
        end if;
        v_part := (case when v_try = 3 then ceil(v_part / p_unit) else round(v_part / p_unit) end) * p_unit;
        v_part := greatest(v_part, p_unit + case when p_kind = 'principal' then 0 else v_interest end);
      end if;
      v_principal := case when p_kind = 'principal' then v_part else v_part - v_interest end;
      if k = n or v_principal >= v_left then v_principal := v_left; end if;
      exit when v_principal <= 0;
      v_rows := v_rows || row(p_dues[k], v_rate, v_left, v_interest, v_principal, v_interest + v_principal, v_left - v_principal, v_part)::app.loan_row;
      v_left := v_left - v_principal;
    end loop;
    exit when v_left = 0 and (v_rows[cardinality(v_rows)]).principal <= 1.5 * v_part + p_unit * n;
  end loop;
  return query select (x).* from unnest(v_rows) x;
end
$$;

-- The due dates that are not paid yet, in order.
create function app.loan_dues(p_account uuid) returns date[]
language sql stable as $$
  select array_agg(d order by d) from app.loan_terms t
  cross join lateral generate_series(0, t.months - 1) k
  cross join lateral (select app.day_in_month((date_trunc('month', t.first_due::timestamp) + make_interval(months => k))::date, t.due_day) as d) x
  where t.account_id = p_account and not exists (select 1 from app.loan_payments p where p.account_id = t.account_id and p.due_on = x.d)
$$;

-- What is owed, with everything that is entered: a payment dated ahead has already been taken from the plan.
create function app.loan_owed(p_account uuid) returns bigint
language sql stable as $$
  select -app.balance_before(p_account, 'infinity')
$$;

create function app.loan_plan(p_account uuid)
returns table (r_due date, r_rate numeric, r_owed bigint, r_interest bigint, r_principal bigint, r_instalment bigint, r_left bigint, r_part bigint)
language sql stable as $$
  select s.* from app.loan_terms t join app.accounts a on a.id = t.account_id
  cross join lateral (select array_agg(valid_from order by valid_from) as f, array_agg(rate order by valid_from) as r from app.loan_rates where account_id = t.account_id) x
  cross join lateral app.loan_schedule(app.loan_owed(t.account_id), t.kind, app.loan_dues(t.account_id), x.f, x.r, app.smallest_amount(a.currency::text), t.part_minor, t.part_from) s
  where t.account_id = p_account
$$;

-- How many months a loan takes with an instalment. Null: the instalment doesn't cover the interest, or it would take over a hundred years.
create function app.loan_months(p_owed bigint, p_kind text, p_rate numeric, p_unit int, p_instalment bigint) returns int
language plpgsql immutable as $$
declare
  v_left numeric := p_owed;
  v_interest numeric := round(v_left * p_rate / (1200 * p_unit)) * p_unit;
  v_principal numeric := p_instalment - v_interest; -- with equal parts of the debt, the first instalment says how large they are
  n int := 0;
begin
  while v_left > 0 loop
    if v_principal <= 0 or n = 1200 then return null; end if;
    v_left := v_left - v_principal;
    n := n + 1;
    if p_kind = 'annuity' then v_principal := p_instalment - round(v_left * p_rate / (1200 * p_unit)) * p_unit; end if;
  end loop;
  return n;
end
$$;

-- Sets or changes the terms. Exactly one of p_months and p_instalment, or neither to leave the length as it is.
create function app.loan_set_terms(p_account uuid, p_kind text, p_first date, p_rate numeric, p_months int, p_instalment bigint, p_category uuid, p_item uuid, p_pay uuid) returns void
language plpgsql as $$
declare
  a app.accounts;
  t app.loan_terms;
  v_owed bigint;
  v_unit int;
  v_months int := p_months;
  v_part bigint;
  v_rate_from date;
begin
  select * into a from app.accounts where id = p_account;
  if not found or coalesce(app.member_role(p_account) in ('owner', 'manager', 'contributor'), false) is not true then raise exception 'not allowed' using errcode = '42501'; end if;
  v_owed := app.loan_owed(p_account);
  if v_owed <= 0 then raise exception 'Nothing is owed on this loan' using errcode = '23514'; end if;
  if p_item is not null and not exists (select 1 from app.items where id = p_item) or p_pay is not null and not exists (select 1 from app.accounts where id = p_pay)
     or p_category is not null and not exists (select 1 from app.categories where id = p_category) then raise exception 'not allowed' using errcode = '42501'; end if;
  v_unit := app.smallest_amount(a.currency::text);
  select * into t from app.loan_terms where account_id = p_account for update;
  if p_instalment is not null then
    v_months := app.loan_months(v_owed, p_kind, p_rate, v_unit, p_instalment);
    if v_months is null then
      if p_instalment <= round(v_owed * p_rate / (1200 * v_unit)) * v_unit then raise exception 'This instalment doesn''t cover the interest, so the loan would never end. Enter more.' using errcode = '23514'; end if;
      raise exception 'With this instalment the loan would take more than 100 years. Enter more.' using errcode = '23514';
    end if;
    v_part := p_instalment - case when p_kind = 'principal' then round(v_owed * p_rate / (1200 * v_unit)) * v_unit else 0 end;
  end if;
  if t.account_id is null then
    if v_months is null then raise exception 'Enter how long the loan runs, or the instalment' using errcode = '23514'; end if;
    insert into app.loan_terms (account_id, kind, first_due, due_day, months, part_minor, part_from, interest_category_id, item_id, pay_account_id)
    values (p_account, p_kind, p_first, 1, v_months, v_part, case when v_part is not null then p_first end, p_category, p_item, p_pay);
    insert into app.loan_rates (account_id, valid_from, rate) values (p_account, least(p_first, current_date), p_rate);
    return;
  end if;
  -- What the person can't see was not in the form, so an empty field doesn't take it away.
  p_pay := coalesce(p_pay, case when app.member_role(t.pay_account_id) is null then t.pay_account_id end);
  p_item := coalesce(p_item, case when not exists (select 1 from app.items where id = t.item_id) then t.item_id end);
  p_category := coalesce(p_category, case when not exists (select 1 from app.categories where id = t.interest_category_id) then t.interest_category_id end);
  -- The rate in the form is the one of the next instalment: changing it there corrects it. A new rate from a day on has a row of its own.
  select valid_from into v_rate_from from app.loan_rates where account_id = p_account order by valid_from <= p_first desc, case when valid_from <= p_first then valid_from end desc, valid_from limit 1;
  v_months := coalesce(v_months, t.months);
  if v_part is null and t.kind = p_kind and t.first_due = p_first and t.months = v_months and (select rate from app.loan_rates where account_id = p_account and valid_from = v_rate_from) = p_rate then
    v_part := t.part_minor; -- nothing about the amounts changed
  else
    t.part_from := p_first;
  end if;
  update app.loan_rates set rate = p_rate where account_id = p_account and valid_from = v_rate_from;
  update app.loan_terms set kind = p_kind, first_due = p_first, months = v_months, part_minor = v_part, part_from = case when v_part is not null then t.part_from end,
    interest_category_id = p_category, item_id = p_item, pay_account_id = p_pay where account_id = p_account;
end
$$;

-- Paying more than planned ends the loan earlier. That is then its end: a new rate or a lower instalment is worked out up to there.
create function app.loan_keep_end(p_loan uuid) returns void
language sql as $$
  update app.loan_terms t set months = (extract(year from x.last) - extract(year from t.first_due)) * 12 + extract(month from x.last) - extract(month from t.first_due) + 1
  from (select max(r_due) as last from app.loan_plan(p_loan)) x where t.account_id = p_loan and x.last is not null
$$;

-- One payment between an account and the loan: what arrived is in the loan's currency, what left in the account's.
create function app.loan_transfer(p_loan uuid, p_account uuid, p_on date, p_arrived bigint, p_left bigint, p_visibility text, p_note text) returns uuid
language plpgsql as $$
declare
  v_id uuid;
begin
  insert into app.entries (account_id, to_account_id, created_by, kind, occurred_on, amount_minor, to_amount_minor, currency, visibility)
  select a.id, p_loan, app.current_user_id(), 'transfer', p_on, case when a.currency = l.currency then p_arrived else p_left end, case when a.currency <> l.currency then p_arrived end,
         a.currency, coalesce(p_visibility, a.default_visibility)
  from app.accounts a, app.accounts l where a.id = p_account and l.id = p_loan returning id into v_id;
  if v_id is null then raise exception 'account not found' using errcode = '42501'; end if;
  insert into app.entry_details (entry_id, payee_text, note) select v_id, l.name, p_note from app.accounts l where l.id = p_loan;
  return v_id;
end
$$;

-- Pays the next instalment: a transfer for the debt, an expense for the interest. p_amount and p_interest are in the loan's currency,
-- p_left is what left the account when it has another. False: this due date is paid already, or isn't the next one.
create function app.loan_pay(p_loan uuid, p_due date, p_account uuid, p_on date, p_amount bigint, p_interest bigint default null, p_left bigint default null, p_visibility text default null)
returns boolean
language plpgsql as $$
declare
  t app.loan_terms;
  s record;
  v_same boolean;
  v_interest bigint;
  v_interest_left bigint;
  v_owed bigint;
  v_principal_entry uuid;
  v_interest_entry uuid;
begin
  -- Two people paying at the same moment take turns; the second one sees the next due date.
  select * into t from app.loan_terms where account_id = p_loan for update;
  if not found then raise exception 'not allowed' using errcode = '42501'; end if;
  select * into s from app.loan_plan(p_loan) order by r_due limit 1;
  if s.r_due is distinct from p_due then return false; end if;
  select a.currency = l.currency into v_same from app.accounts a, app.accounts l where a.id = p_account and l.id = p_loan;
  if v_same is null then raise exception 'account not found' using errcode = '42501'; end if;
  if not v_same and p_left is null then raise exception 'Enter how much left the account' using errcode = '23514'; end if;
  v_owed := s.r_owed;
  v_interest := least(coalesce(p_interest, s.r_interest), p_amount);
  if v_interest < 0 then raise exception 'Interest can''t be below zero' using errcode = '23514'; end if;
  if p_amount - v_interest > v_owed then raise exception 'That is more than what is owed with its interest' using errcode = '23514'; end if;
  -- What left the account is shared like the amounts in the loan's currency.
  v_interest_left := case when v_same then v_interest else round(p_left::numeric * v_interest / p_amount) end;
  if v_interest_left > 0 then
    insert into app.entries (account_id, created_by, kind, occurred_on, amount_minor, currency, visibility)
    select a.id, app.current_user_id(), 'expense', p_on, v_interest_left, a.currency, coalesce(p_visibility, a.default_visibility) from app.accounts a where a.id = p_account returning id into v_interest_entry;
    insert into app.entry_details (entry_id, category_id, payee_text, note, classified_by)
    select v_interest_entry, t.interest_category_id, l.name, 'Interest', case when t.interest_category_id is not null then 'rule' end from app.accounts l where l.id = p_loan;
  end if;
  if p_amount > v_interest then
    if not v_same and p_left <= v_interest_left then raise exception 'Enter how much left the account' using errcode = '23514'; end if;
    v_principal_entry := app.loan_transfer(p_loan, p_account, p_on, p_amount - v_interest, p_left - v_interest_left, p_visibility, 'Instalment');
  end if;
  insert into app.loan_payments (account_id, due_on, principal_entry_id, interest_entry_id) values (p_loan, p_due, v_principal_entry, v_interest_entry);
  -- The instalment that was in use goes on, so that it doesn't change by a cent every month.
  update app.loan_terms set part_minor = s.r_part, part_from = p_due where account_id = p_loan;
  if p_amount - v_interest > s.r_principal then perform app.loan_keep_end(p_loan); end if;
  return true;
end
$$;

-- Corrects how a paid instalment is shared, to match the bank's letter. The amount that left the account stays. In the paying account's currency.
create function app.loan_split(p_loan uuid, p_due date, p_interest bigint) returns void
language plpgsql as $$
declare
  p app.loan_payments;
  e app.entries;
  v_old bigint;
begin
  select * into p from app.loan_payments where account_id = p_loan and due_on = p_due for update;
  if not found or not coalesce(app.is_entry_author(p.principal_entry_id), false) then raise exception 'Only who entered the payment can change it' using errcode = '23514'; end if;
  select * into e from app.entries where id = p.principal_entry_id;
  v_old := coalesce((select amount_minor from app.entries where id = p.interest_entry_id), 0);
  if p_interest <= 0 or p_interest >= e.amount_minor + v_old then raise exception 'The interest is above zero and below the whole instalment' using errcode = '23514'; end if;
  update app.entries set amount_minor = e.amount_minor + v_old - p_interest,
    to_amount_minor = case when e.to_amount_minor is not null then greatest(1, round(e.to_amount_minor::numeric * (e.amount_minor + v_old - p_interest) / e.amount_minor)) end
  where id = e.id;
  if p.interest_entry_id is not null then
    update app.entries set amount_minor = p_interest where id = p.interest_entry_id;
  else
    insert into app.entries (account_id, created_by, kind, occurred_on, amount_minor, currency, visibility)
    values (e.account_id, app.current_user_id(), 'expense', e.occurred_on, p_interest, e.currency, e.visibility) returning id into p.interest_entry_id;
    insert into app.entry_details (entry_id, category_id, payee_text, note) select p.interest_entry_id, t.interest_category_id, l.name, 'Interest'
    from app.accounts l left join app.loan_terms t on t.account_id = l.id where l.id = p_loan;
    update app.loan_payments set interest_entry_id = p.interest_entry_id where account_id = p_loan and due_on = p_due;
  end if;
end
$$;

-- More than the instalment, on any day. p_shorter: the same instalment and fewer months; else the same end and a lower instalment.
create function app.loan_repay(p_loan uuid, p_account uuid, p_on date, p_amount bigint, p_left bigint, p_shorter boolean, p_visibility text default null) returns uuid
language plpgsql as $$
declare
  t app.loan_terms;
  v_part bigint;
  v_next date;
  v_id uuid;
begin
  select * into t from app.loan_terms where account_id = p_loan for update;
  if not found then raise exception 'not allowed' using errcode = '42501'; end if;
  if p_amount > app.loan_owed(p_loan) then raise exception 'That is more than what is owed' using errcode = '23514'; end if;
  select r_due, r_part into v_next, v_part from app.loan_plan(p_loan) order by r_due limit 1;
  if not p_shorter then perform app.loan_keep_end(p_loan); end if; -- the end it has now
  v_id := app.loan_transfer(p_loan, p_account, p_on, p_amount, p_left, p_visibility, 'Extra repayment');
  if v_next is null then return v_id; end if;
  update app.loan_terms set part_minor = case when p_shorter then v_part end, part_from = case when p_shorter then v_next end where account_id = p_loan;
  if p_shorter then perform app.loan_keep_end(p_loan); end if;
  return v_id;
end
$$;

-- A new rate from a day on (null: that one is taken back). Rates that the next instalment already uses change it; later ones when they start.
create function app.loan_set_rate(p_loan uuid, p_from date, p_rate numeric) returns void
language plpgsql as $$
declare
  v_next date;
begin
  perform 1 from app.loan_terms where account_id = p_loan for update;
  if not found then raise exception 'not allowed' using errcode = '42501'; end if;
  if p_rate is not null then
    insert into app.loan_rates (account_id, valid_from, rate) values (p_loan, p_from, p_rate) on conflict (account_id, valid_from) do update set rate = excluded.rate;
  else
    if (select count(*) from app.loan_rates where account_id = p_loan) < 2 then raise exception 'A loan needs a rate' using errcode = '23514'; end if;
    delete from app.loan_rates where account_id = p_loan and valid_from = p_from;
  end if;
  v_next := (app.loan_dues(p_loan))[1];
  update app.loan_terms set part_minor = null, part_from = null where account_id = p_loan and p_from <= v_next;
end
$$;

revoke execute on function app.whole_months(date, date), app.value_on(app.items, date), app.value_lost(app.items, date), app.item_costs(uuid), app.check_loan_terms(), app.forget_loan_payment(),
  app.smallest_amount(text), app.loan_schedule(bigint, text, date[], date[], numeric[], int, bigint, date), app.loan_dues(uuid), app.loan_owed(uuid), app.loan_plan(uuid),
  app.loan_months(bigint, text, numeric, int, bigint), app.loan_set_terms(uuid, text, date, numeric, int, bigint, uuid, uuid, uuid),
  app.loan_keep_end(uuid), app.loan_transfer(uuid, uuid, date, bigint, bigint, text, text), app.loan_pay(uuid, date, uuid, date, bigint, bigint, bigint, text), app.loan_split(uuid, date, bigint),
  app.loan_repay(uuid, uuid, date, bigint, bigint, boolean, text), app.loan_set_rate(uuid, date, numeric) from public;
grant execute on function app.whole_months(date, date), app.value_on(app.items, date), app.value_lost(app.items, date), app.item_costs(uuid),
  app.smallest_amount(text), app.loan_schedule(bigint, text, date[], date[], numeric[], int, bigint, date), app.loan_dues(uuid), app.loan_owed(uuid), app.loan_plan(uuid),
  app.loan_months(bigint, text, numeric, int, bigint), app.loan_set_terms(uuid, text, date, numeric, int, bigint, uuid, uuid, uuid),
  app.loan_keep_end(uuid), app.loan_transfer(uuid, uuid, date, bigint, bigint, text, text), app.loan_pay(uuid, date, uuid, date, bigint, bigint, bigint, text), app.loan_split(uuid, date, bigint),
  app.loan_repay(uuid, uuid, date, bigint, bigint, boolean, text), app.loan_set_rate(uuid, date, numeric) to ctrack_app;

-- ---------- deleting a community ----------
-- As in 0027, with loans.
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

  -- A paid instalment is no longer one when one of its accounts goes; both entries still exist now, so what stays, stays as it is.
  delete from app.loan_payments p where p.account_id = any (own)
    or exists (select 1 from app.entries e where e.id in (p.principal_entry_id, p.interest_entry_id) and e.account_id = any (own));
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
-- Leaving and handing over: the terms belong to the account and go where it goes. ctrack_admin and ctrack_worker: nothing.
