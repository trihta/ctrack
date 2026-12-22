-- Rules that keep balances right, held by the database so that no caller can get around them.

-- ---------- one currency per account ----------
-- Balances add up amounts, so an entry has its account's currency, and money moves only between accounts with the same one.
-- (Moving between currencies needs an amount on each side; that comes with exchange rates.) Rows from before are not touched.
create function app.check_entry_currency() returns trigger
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  v_from text := (select currency from app.accounts where id = new.account_id);
  v_to   text := (select currency from app.accounts where id = new.to_account_id);
begin
  if new.to_account_id is not null and v_to <> v_from then
    raise exception 'These accounts have different currencies (% and %). Record an expense in one and an income in the other.', v_from, v_to using errcode = '23514';
  end if;
  if new.currency <> v_from then
    raise exception 'The account is in %, not in %', v_from, new.currency using errcode = '23514';
  end if;
  return new;
end
$$;
create trigger entries_currency before insert or update of account_id, to_account_id, currency on app.entries
  for each row execute function app.check_entry_currency();

create function app.keep_account_currency() returns trigger
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  if exists (select 1 from app.entries where account_id = new.id or to_account_id = new.id) then
    raise exception 'The currency of an account with entries can''t change' using errcode = '23514';
  end if;
  return new;
end
$$;
create trigger accounts_currency before update of currency on app.accounts
  for each row when (new.currency is distinct from old.currency) execute function app.keep_account_currency();

-- ---------- the day of the month stays ----------
-- A bill due on the 31st is due on the last day of shorter months, and on the 31st again after them. Before, one February moved
-- it to the 28th for good. due_day remembers the day; it changes only when someone sets a date that doesn't fit it.
alter table app.recurring_costs add column due_day smallint check (due_day between 1 and 31);
update app.recurring_costs set due_day = extract(day from next_due);
alter table app.recurring_costs alter column due_day set not null;

create function app.day_in_month(p_month date, p_day int) returns date
language sql immutable as $$
  select (date_trunc('month', p_month) + make_interval(days => least(p_day,
    extract(day from date_trunc('month', p_month) + interval '1 month' - interval '1 day')::int) - 1))::date
$$;

create function app.keep_due_day() returns trigger
language plpgsql as $$
begin
  if tg_op = 'INSERT' or new.due_day is null or new.next_due <> app.day_in_month(new.next_due, new.due_day) then
    new.due_day := extract(day from new.next_due);
  end if;
  return new;
end
$$;
create trigger recurring_due_day before insert or update of next_due, due_day on app.recurring_costs
  for each row execute function app.keep_due_day();

create or replace function app.advance_recurring(p_id uuid) returns date
language sql as $$
  update app.recurring_costs
  set active   = active and interval_unit is not null,
      next_due = case
        when interval_unit in ('month', 'year')
          then app.day_in_month((date_trunc('month', next_due) + make_interval(months => interval_count * case interval_unit when 'year' then 12 else 1 end))::date, due_day)
        when interval_unit in ('day', 'week') then next_due + interval_count * case interval_unit when 'week' then 7 else 1 end
        else next_due end
  where id = p_id
  returning next_due
$$;
-- No new tables, so no new grants. ctrack_admin: nothing.
