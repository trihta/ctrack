-- Starting again: deletes everything that belongs to the person who asks. What stays: the account itself (sign-in, settings, agents), the
-- communities with what belongs to them, what other people own, and what the person entered on other people's or communities' accounts.
-- Others keep their figures: a transfer between a deleted account and one that stays becomes an expense or an income there, as in
-- app.delete_community, whose rules are the same.
create function app.reset_my_data() returns void
language plpgsql security definer set search_path = app, pg_temp as $$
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
  foreach t in array array['documents', 'forecasts', 'projects', 'recurring_costs', 'shopping_lists', 'items', 'products', 'locations', 'location_types', 'payees', 'categories', 'cards'] loop
    execute format('delete from app.%I where owner_id = $1', t) using me;
  end loop;
  delete from app.imports where user_id = me;
  delete from app.import_memory where user_id = me;
  delete from app.integration_connections where user_id = me;
  delete from app.product_aliases where learned_by = me;
end
$$;

-- What would go, so that one sees it before. "others" counts entries by other people on one's accounts, which go too; "shared" what others can use now.
create function app.my_data_counts() returns table (accounts bigint, entries bigint, others bigint, planned bigint, assets bigint, documents bigint, projects bigint, lists bigint, shared bigint)
language sql stable security definer set search_path = app, pg_temp as $$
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
                union all select owner_id, community_id, shared_account_id from app.payees) x
              where x.owner_id = app.current_user_id() and (x.community_id is not null or x.shared_account_id is not null))
$$;
revoke all on function app.reset_my_data(), app.my_data_counts() from public;
grant execute on function app.reset_my_data(), app.my_data_counts() to ctrack_app;
