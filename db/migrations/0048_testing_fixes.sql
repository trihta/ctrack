-- What testing brought up: inactive accounts, notes on purchase lists.

-- A few words about a line: the brand, the size, for whom. Whoever sees the line sees them.
alter table app.shopping_items add column note text constraint shopping_items_note_length check (length(note) <= 500);

-- An inactive account keeps its entries, which can still be corrected, but gets no new ones: not by hand, a bank or an import.
create function app.keep_inactive() returns trigger
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  if exists (select 1 from app.accounts a where a.archived and a.id in (new.account_id, new.to_account_id)
             and (tg_op = 'INSERT' or a.id not in (old.account_id, coalesce(old.to_account_id, old.account_id)))) then
    raise exception 'This account is inactive. Reactivate it before adding entries.' using errcode = '23514';
  end if;
  return new;
end $$;
revoke execute on function app.keep_inactive() from public;
create trigger entries_keep_inactive before insert or update of account_id, to_account_id on app.entries for each row execute function app.keep_inactive();
