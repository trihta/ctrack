-- Exchange rates and transfers between currencies (issue #23).
-- The ledger stays as it is: entries and balances are in their account's currency. Conversion happens when a total is shown.
-- Design: docs/superpowers/specs/2026-12-22-exchange-rates-design.md

-- Reference rates of the European Central Bank: how much of a currency one euro was worth that day. Public data about nobody.
create table app.exchange_rates (
  currency char(3) not null references app.currencies (code),
  on_date  date not null,
  per_euro numeric not null check (per_euro > 0),
  source   text not null default 'ecb',
  primary key (currency, on_date)
);
alter table app.exchange_rates enable row level security;
create policy exchange_rates_read on app.exchange_rates for select to ctrack_app, ctrack_admin, ctrack_worker using (true);
create policy exchange_rates_insert on app.exchange_rates for insert to ctrack_worker with check (true);
create policy exchange_rates_update on app.exchange_rates for update to ctrack_worker using (true) with check (true);
grant select on app.exchange_rates to ctrack_app, ctrack_admin;
grant select, insert, update on app.exchange_rates to ctrack_worker;
-- The loader keeps only currencies that cTrack knows.
grant select on app.currencies to ctrack_worker;
create policy currencies_read_worker on app.currencies for select to ctrack_worker using (true);

-- The day whose rate counts for a date: that day, or the last one before it with a rate. Null: none, or the euro itself.
create function app.rate_day(p_currency text, p_on date) returns date
language sql stable as $$
  select max(on_date) from app.exchange_rates where currency = p_currency::char(3) and on_date <= p_on
$$;
create function app.per_euro(p_currency text, p_on date) returns numeric
language sql stable as $$
  select case when p_currency = 'EUR' then 1
    else (select per_euro from app.exchange_rates where currency = p_currency::char(3) and on_date <= p_on order by on_date desc limit 1) end
$$;
-- An amount in another currency, at the rate of a day. Not rounded: totals are added up first and rounded once.
-- Null when one of the two has no rate; whoever adds up has to say so.
create function app.convert(p_minor numeric, p_from text, p_to text, p_on date) returns numeric
language sql stable as $$
  select case when p_from = p_to then p_minor else p_minor * app.per_euro(p_to, p_on) / app.per_euro(p_from, p_on) end
$$;
-- Whether converting would use a rate that was more than ten days old then: the bank publishes on working days, so it had stopped.
create function app.rate_is_old(p_from text, p_to text, p_on date) returns boolean
language sql stable as $$
  select p_from <> p_to and coalesce(least(app.rate_day(p_from, p_on), app.rate_day(p_to, p_on)) < p_on - 10, false)
$$;
revoke execute on function app.rate_is_old(text, text, date), app.rate_day(text, date), app.per_euro(text, date), app.convert(numeric, text, text, date) from public;
grant execute on function app.rate_is_old(text, text, date), app.rate_day(text, date), app.per_euro(text, date), app.convert(numeric, text, text, date) to ctrack_app;

-- ---------- transfers between currencies carry both amounts ----------
-- amount_minor left the account, to_amount_minor arrived in the other one, as the bank did it. Null when both are in one currency:
-- then the same amount arrives, and there is no second number that could disagree.
alter table app.entries add column to_amount_minor bigint check (to_amount_minor > 0);

create or replace function app.check_entry_currency() returns trigger
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  v_from text := (select currency from app.accounts where id = new.account_id);
  v_to   text := (select currency from app.accounts where id = new.to_account_id);
begin
  if new.currency <> v_from then
    raise exception 'The account is in %, not in %', v_from, new.currency using errcode = '23514';
  end if;
  if v_to is distinct from v_from and new.to_account_id is not null then
    if new.to_amount_minor is null then
      raise exception 'These accounts have different currencies (% and %). Enter how much arrived in %.', v_from, v_to, v_to using errcode = '23514';
    end if;
  elsif new.to_amount_minor is not null then
    if new.to_account_id is null or new.to_amount_minor <> new.amount_minor then
      raise exception 'Between accounts in the same currency the same amount arrives' using errcode = '23514';
    end if;
    new.to_amount_minor := null;
  end if;
  return new;
end
$$;
drop trigger entries_currency on app.entries;
create trigger entries_currency before insert or update of account_id, to_account_id, currency, amount_minor, to_amount_minor on app.entries
  for each row execute function app.check_entry_currency();

-- ---------- deleting a community: money that crossed currencies ----------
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
  foreach t in array array['categories', 'payees', 'locations', 'location_types', 'items', 'products', 'recurring_costs', 'shopping_lists', 'shopping_items', 'projects', 'documents'] loop
    execute format('update app.%I set shared_account_id = null where owner_id is not null and shared_account_id = any ($1)', t) using own;
  end loop;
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
