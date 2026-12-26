-- Somebody whose loan says which account it is paid from could not reset their data or delete their account: both accounts go in one step,
-- and emptying the one field asked for the type of a loan that was gone already. Such a row is about to go too; nothing is left to check.
create or replace function app.check_loan_terms() returns trigger
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  if tg_op = 'UPDATE' and not exists (select 1 from app.accounts where id = new.account_id) then return new; end if;
  if (select type from app.accounts where id = new.account_id) is distinct from 'loan' then
    raise exception 'Instalments are available only for loans' using errcode = '23514';
  end if;
  if new.pay_account_id = new.account_id then
    raise exception 'Select a different account for paying this loan' using errcode = '23514';
  end if;
  if tg_op = 'INSERT' or new.due_day is null or new.first_due <> app.day_in_month(new.first_due, new.due_day) then
    new.due_day := extract(day from new.first_due);
  end if;
  return new;
end
$$;
