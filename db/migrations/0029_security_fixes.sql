-- Stricter rules from the security review of 2026-12-23. No new tables. ctrack_admin: nothing new.
-- (0028 belongs to assets and loans; the two don't depend on each other.)

-- ---------- who a record is shared with is its owner's choice ----------
-- Now also for the account a record is shared on, not only for the community. What a community owns is never shared on an account.
create or replace function app.keep_home() returns trigger
language plpgsql as $$
begin
  if current_user not in ('ctrack_app', 'ctrack_worker') then return new; end if; -- inside our own definer functions
  if new.owner_id is distinct from old.owner_id then
    raise exception 'the owner changes only by handing over' using errcode = '42501';
  end if;
  if old.owner_id is null then
    new.community_id := old.community_id;
  elsif new.community_id is distinct from old.community_id then
    if old.owner_id is distinct from app.current_user_id() then
      raise exception 'only its owner decides who this is shared with' using errcode = '42501';
    end if;
    if not app.may_share(null, new.community_id) then raise exception 'not a community of yours' using errcode = '42501'; end if;
  end if;
  if tg_table_name = 'accounts' then
    if new.community_owned_since is distinct from old.community_owned_since then
      raise exception 'set only by handing over' using errcode = '42501';
    end if;
    -- What the community's members may do on it is part of sharing it. member_role is 'owner' for the community's admins when it owns the account.
    if new.community_role is distinct from old.community_role and app.member_role(old.id) is distinct from 'owner' then
      raise exception 'only its owner decides who this is shared with' using errcode = '42501';
    end if;
    return new;
  end if;
  if old.owner_id is null then
    new.shared_account_id := null;
  elsif new.shared_account_id is distinct from old.shared_account_id then
    if old.owner_id is distinct from app.current_user_id() then
      raise exception 'only its owner decides who this is shared with' using errcode = '42501';
    end if;
    if not app.may_share(new.shared_account_id, null) then raise exception 'not an account you can share on' using errcode = '42501'; end if;
  end if;
  return new;
end
$$;

-- A new record is the person's own, or the community's; never somebody else's.
-- (The triggers' name sorts before shopping_items_line_home, which then gives a line its list's home.)
create function app.check_new_home() returns trigger
language plpgsql as $$
begin
  if current_user not in ('ctrack_app', 'ctrack_worker') then return new; end if;
  if new.owner_id is not null and new.owner_id is distinct from app.current_user_id() then
    raise exception 'a new record belongs to who makes it' using errcode = '42501';
  end if;
  if tg_table_name = 'accounts' then new.community_owned_since := null; end if;
  return new;
end
$$;

-- May this person share something on this account? The same rules as app.member_role, but for anybody.
create function app.may_share_as(p_user uuid, p_account uuid) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select exists (select 1 from app.account_members m where m.account_id = p_account and m.user_id = p_user and m.role in ('owner', 'manager', 'contributor'))
      or exists (select 1 from app.accounts a join app.community_members cm on cm.community_id = a.community_id and cm.user_id = p_user
                 where a.id = p_account and cm.role <> 'viewer'
                   and (a.community_role <> 'viewer' or (a.owner_id is null and cm.role in ('owner', 'admin')))
                   -- Somebody who is on the account by name has that role, unless the community owns the account.
                   and (a.owner_id is null or not exists (select 1 from app.account_members m where m.account_id = p_account and m.user_id = p_user)))
$$;

-- Takes records off accounts their owners can't share on (any more). What the owner chose and still may choose stays.
create function app.drop_foreign_shares() returns void
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  t text;
begin
  -- Lists before their lines: a line follows its list.
  foreach t in array array['categories', 'payees', 'locations', 'location_types', 'items', 'products', 'recurring_costs', 'shopping_lists', 'shopping_items', 'projects', 'documents', 'forecasts'] loop
    execute format('update app.%I r set shared_account_id = null from app.accounts a where a.id = r.shared_account_id
                    and (r.owner_id is null or not app.may_share_as(r.owner_id, r.shared_account_id))', t);
  end loop;
end
$$;
select app.drop_foreign_shares();

do $$
declare
  t text;
begin
  foreach t in array array['categories', 'payees', 'locations', 'location_types', 'items', 'products', 'recurring_costs', 'shopping_lists', 'shopping_items', 'projects', 'documents', 'forecasts'] loop
    execute format('alter table app.%I add constraint %I check (owner_id is not null or shared_account_id is null)', t, t || '_one_home');
    execute format('create trigger %I before insert on app.%I for each row execute function app.check_new_home()', t || '_check_home', t);
  end loop;
end
$$;
create trigger accounts_check_home before insert on app.accounts for each row execute function app.check_new_home();

-- Whoever leaves takes along what they shared, also what they shared on single accounts.
create or replace function app.member_left() returns trigger
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  perform app.release_shared(old.community_id, old.user_id);
  perform app.leave_agent(null, old.user_id);
  perform app.drop_foreign_shares();
  return old;
end
$$;
create function app.account_left() returns trigger
language plpgsql security definer set search_path = app, pg_temp as $$ begin perform app.drop_foreign_shares(); return null; end $$;
create trigger account_members_release after delete on app.account_members for each statement execute function app.account_left();
create trigger accounts_release after update of community_id on app.accounts
  for each row when (new.community_id is distinct from old.community_id) execute function app.account_left();
revoke execute on function app.check_new_home(), app.may_share_as(uuid, uuid), app.drop_foreign_shares(), app.account_left() from public;

-- The line for something that runs low belongs to who the product belongs to, whoever used it up: the one case where the app makes a
-- record for somebody else. Only this line, and only once.
create function app.add_low_stock(p_product uuid) returns void
language sql security definer set search_path = app, pg_temp as $$
  insert into app.shopping_items (owner_id, shared_account_id, community_id, product_id, text, source)
  select p.owner_id, p.shared_account_id, p.community_id, p.id, p.name, 'low_stock' from app.products p
  where p.id = p_product and p.track_mode = 'stock' and p.min_qty is not null and app.can_edit_product(p.id)
    and not exists (select 1 from app.shopping_items s where s.product_id = p.id and s.source = 'low_stock' and s.done_at is null)
$$;
revoke execute on function app.add_low_stock(uuid) from public;
grant execute on function app.add_low_stock(uuid) to ctrack_app;
-- As in 0026, with that.
create or replace function app.consume(p_batch uuid, p_qty numeric, p_kind text DEFAULT 'use'::text, p_reason text DEFAULT NULL::text)
 RETURNS numeric
 LANGUAGE plpgsql
as $$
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
    perform app.add_low_stock(p.id);
  end if;

  return b.qty_left - v_qty;
end
$$;

-- ---------- details for chosen people ----------
-- Being chosen counts only while they can see the entry itself.
create or replace function app.can_see_details(p_entry uuid) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select exists (
    select 1 from app.entries e
    where e.id = p_entry
      and (e.created_by = app.current_user_id()
           or ((e.visibility = 'account'
                or (e.visibility = 'custom'
                    and exists (select 1 from app.entry_viewers v
                                where v.entry_id = e.id and v.user_id = app.current_user_id())))
               and (app.member_role(e.account_id) is not null
                    or (e.to_account_id is not null and app.member_role(e.to_account_id) is not null)))
           or exists (select 1 from app.accounts a
                      where a.id in (e.account_id, e.to_account_id) and a.owner_id is null
                        and e.created_at >= a.community_owned_since
                        and app.community_role(a.community_id) in ('owner', 'admin')))
  )
$$;

-- ---------- when something was made is not for the app to say ----------
create function app.keep_created() returns trigger
language plpgsql as $$
begin
  if current_user not in ('ctrack_app', 'ctrack_worker') then return new; end if;
  if tg_op = 'INSERT' then new.created_at := now();
  elsif new.created_at is distinct from old.created_at then raise exception 'when it was made stays' using errcode = '42501';
  end if;
  return new;
end
$$;
revoke execute on function app.keep_created() from public;
do $$
declare
  t text;
begin
  for t in select c.relname from pg_class c join pg_attribute a on a.attrelid = c.oid and a.attname = 'created_at'
           where c.relnamespace = 'app'::regnamespace and c.relkind = 'r' and has_column_privilege('ctrack_app', c.oid, a.attnum, 'update') loop
    execute format('create trigger %I before update of created_at on app.%I for each row execute function app.keep_created()', t || '_created', t);
  end loop;
end
$$;
create trigger entries_made before insert on app.entries for each row execute function app.keep_created();

-- ---------- shares of an entry ----------
-- Only its author splits an entry. Who has a share still sees it.
drop policy splits_write on app.entry_splits;
create policy splits_write on app.entry_splits for all to ctrack_app
  using (app.is_entry_author(entry_id)) with check (app.is_entry_author(entry_id));

-- ---------- what a private purchase leaves behind ----------
-- Do all who see something shared on this account or with this community also see the details of this entry?
create function app.entry_open_to(p_entry uuid, p_account uuid, p_community uuid) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select exists (
    select 1 from app.entries e
    where e.id = p_entry and e.visibility = 'account'
      and (p_account is null or p_account in (e.account_id, e.to_account_id))
      and (p_community is null or exists (select 1 from app.accounts a where a.id in (e.account_id, e.to_account_id) and a.community_id = p_community)))
$$;

-- How a shop writes a product, learned from a receipt others can't see, helps only the person it came from. Empty: everybody who sees the product.
alter table app.product_aliases add column learned_by uuid references app.users(id) on delete cascade;
alter table app.product_aliases drop constraint product_aliases_product_id_store_line_text_key;
create unique index product_aliases_once on app.product_aliases (product_id, store, line_text, learned_by) nulls not distinct;
-- Those there are already: private when every receipt they can come from is.
update app.product_aliases a set learned_by = x.by
from (select l.product_id, l.line_text, (array_agg(e.created_by order by l.id))[1] as by
      from app.receipt_lines l join app.receipts r on r.id = l.receipt_id join app.entries e on e.id = r.entry_id join app.products p on p.id = l.product_id
      group by l.product_id, l.line_text
      having not bool_or(coalesce(p.shared_account_id, p.community_id) is not null and app.entry_open_to(e.id, p.shared_account_id, p.community_id))) x
where x.product_id = a.product_id and x.line_text = a.line_text;

-- For the app: answers only about entries the person sees.
create or replace function app.entry_open_to(p_entry uuid, p_account uuid, p_community uuid) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select app.can_see_entry(p_entry) and exists (
    select 1 from app.entries e
    where e.id = p_entry and e.visibility = 'account'
      and (p_account is null or p_account in (e.account_id, e.to_account_id))
      and (p_community is null or exists (select 1 from app.accounts a where a.id in (e.account_id, e.to_account_id) and a.community_id = p_community)))
$$;
revoke execute on function app.entry_open_to(uuid, uuid, uuid) from public;
grant execute on function app.entry_open_to(uuid, uuid, uuid) to ctrack_app;

alter policy aliases_select on app.product_aliases using (app.can_view_product(product_id) and (learned_by is null or learned_by = app.current_user_id()));
alter policy aliases_write on app.product_aliases
  using (app.can_edit_product(product_id) and (learned_by is null or learned_by = app.current_user_id()))
  with check (app.can_edit_product(product_id) and (learned_by is null or learned_by = app.current_user_id()));

-- As in 0026, except who learns the name.
create or replace function app.match_receipt_line(p_line bigint, p_product uuid, p_learn boolean default true, p_pack numeric default null) returns void
language plpgsql as $$
declare
  v_store text;
  v_entry uuid;
  l app.receipt_lines;
  p app.products;
begin
  select * into p from app.products where id = p_product;
  if not found then raise exception 'product not found' using errcode = '42501'; end if;
  select * into l from app.receipt_lines where id = p_line;
  if not found then raise exception 'line not found' using errcode = '42501'; end if;
  if l.total_minor <= 0 then raise exception 'A discount or a returned deposit is not an item' using errcode = '23514'; end if;
  update app.receipt_lines set product_id = p_product,
    pack_qty = case when p.unit <> 'pcs' then coalesce(p_pack, app.pack_size(l.line_text, p.unit, l.qty)) end
  where id = p_line returning * into l;
  if not found then raise exception 'line not found' using errcode = '42501'; end if;
  if p_learn then
    select r.store, r.entry_id into v_store, v_entry from app.receipts r where r.id = l.receipt_id;
    insert into app.product_aliases (product_id, store, line_text, pack_qty, learned_by)
    values (p_product, coalesce(v_store, ''), l.line_text, l.pack_qty,
      case when coalesce(p.shared_account_id, p.community_id) is not null and app.entry_open_to(v_entry, p.shared_account_id, p.community_id)
           then null else app.current_user_id() end)
    on conflict (product_id, store, line_text, learned_by) do update set pack_qty = coalesce(excluded.pack_qty, product_aliases.pack_qty);
  end if;
  perform app.after_line_matched(p_line);
end
$$;

-- As in 0026; the person's own name for it wins over everybody's.
create or replace function app.match_alias(p_store text, p_text text) returns table (product_id uuid, pack_qty numeric)
language sql stable as $$
  select a.product_id, a.pack_qty
  from app.product_aliases a join app.products p on p.id = a.product_id
  where not p.archived
    and app.normalize_store(a.store) in (app.normalize_store(p_store), '')
    and (lower(a.line_text) = lower(p_text)
         or (app.similarity(lower(a.line_text), lower(p_text)) >= 0.5 and app.numbers_in(a.line_text) = app.numbers_in(p_text)))
  order by (lower(a.line_text) = lower(p_text)) desc,
           (app.normalize_store(a.store) = app.normalize_store(p_store)) desc,
           app.similarity(lower(a.line_text), lower(p_text)) desc, (a.learned_by is null), a.id
  limit 1
$$;

-- As in 0026, except that a line others see is ticked off only by an entry they see too.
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

  update app.shopping_items s set done_at = now(), done_by = app.current_user_id()
  where s.product_id = l.product_id and s.done_at is null
    and ((s.shared_account_id is null and s.community_id is null) or app.entry_open_to(l.entry_id, s.shared_account_id, s.community_id));
end
$$;

-- ---------- the words of a file take space too ----------
create or replace function app.file_bytes(p_document uuid default null, p_lock boolean default false) returns bigint
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  v_owner uuid := app.current_user_id();
  v_community uuid;
begin
  if p_document is not null then
    if not app.can_view_document(p_document) then return 0; end if;
    select owner_id, case when owner_id is null then community_id end into v_owner, v_community from app.documents where id = p_document;
  end if;
  if p_lock then perform pg_advisory_xact_lock(hashtextextended('files:' || coalesce(v_owner, v_community)::text, 0)); end if;
  return (select coalesce(sum(v.bytes + coalesce(octet_length(v.text_sealed), 0)), 0) from app.document_versions v join app.documents d on d.id = v.document_id
          where d.owner_id = v_owner or (d.owner_id is null and d.community_id = v_community));
end
$$;

-- ---------- texts have a limit ----------
-- Not valid: what is there already stays and can't stop the migration; from now on every row that is written is checked.
-- The names end in _length: the API makes "A text is too long" of them.
do $$
declare
  c record;
begin
  for c in select * from (values
    ('accounts', 'name', 200), ('cards', 'name', 200), ('categories', 'name', 200), ('categories', 'grp', 100), ('categories', 'color', 50),
    ('payees', 'name', 300), ('locations', 'name', 200), ('location_types', 'name', 200), ('communities', 'name', 200), ('community_invites', 'email', 320),
    ('users', 'email', 320), ('users', 'display_name', 300),
    ('items', 'name', 300), ('items', 'category', 200), ('items', 'serial', 200), ('items', 'notes', 10000),
    ('products', 'name', 300), ('products', 'brand', 300), ('products', 'category', 200), ('products', 'barcode', 100),
    ('product_aliases', 'store', 300), ('product_aliases', 'line_text', 500), ('barcode_cache', 'name', 500), ('barcode_cache', 'brand', 500),
    ('barcode_cache', 'category', 500), ('barcode_cache', 'quantity', 500),
    ('entries', 'source_ref', 500), ('entry_details', 'payee_text', 300), ('entry_details', 'note', 10000),
    ('receipts', 'store', 300), ('receipt_lines', 'line_text', 500), ('stock_batches', 'store', 300),
    ('recurring_costs', 'name', 300), ('recurring_costs', 'payee_text', 300), ('recurring_costs', 'note', 10000), ('recurring_costs', 'iban', 100), ('recurring_costs', 'reference', 200),
    ('shopping_items', 'text', 500), ('projects', 'note', 10000), ('project_lines', 'contact', 1000), ('project_lines', 'link', 2000), ('project_lines', 'note', 10000),
    ('project_offers', 'link', 2000), ('forecast_rows', 'label', 300),
    ('ocr_agents', 'name', 200), ('ocr_agent_pairings', 'name', 200), ('backup_agents', 'name', 200), ('backup_agent_pairings', 'name', 200)) x(tbl, col, most)
  loop
    execute format('alter table app.%I add constraint %I check (length(%I) <= %s) not valid', c.tbl, c.tbl || '_' || c.col || '_length', c.col, c.most);
  end loop;
end
$$;
alter table app.entry_details add constraint entry_details_tags_length check (cardinality(tags) <= 100 and length(array_to_string(tags, ',')) <= 5000) not valid;
alter table app.documents add constraint documents_tags_length check (cardinality(tags) <= 100 and length(array_to_string(tags, ',')) <= 5000) not valid;
alter table app.receipt_scans add constraint receipt_scans_result_length check (octet_length(result::text) <= 1000000) not valid;

-- ---------- the server's own tables ----------
-- The grants said already who may do what. Now a wrong grant alone opens nothing.
alter table app.audit_log enable row level security;
alter table app.jobs enable row level security;
alter table app.import_staging enable row level security;
alter table app.barcode_cache enable row level security;
-- The app writes for the person who is signed in, or, for the server's own backup program, for the system.
create policy audit_app on app.audit_log for insert to ctrack_app
  with check (case actor_kind when 'user' then actor = app.current_user_id()::text else actor_kind = 'system' and app.current_user_id() is null end);
create policy audit_worker on app.audit_log for insert to ctrack_worker with check (actor_kind = 'system');
create policy audit_admin on app.audit_log for insert to ctrack_admin with check (actor_kind = 'admin');
create policy audit_admin_read on app.audit_log for select to ctrack_admin using (true);
create policy jobs_app on app.jobs for insert to ctrack_app with check (kind in ('barcode.lookup', 'receipt.scan'));
create policy jobs_worker on app.jobs for all to ctrack_worker using (true) with check (true);
create policy jobs_admin on app.jobs for select to ctrack_admin using (true);
create policy staging_worker on app.import_staging for all to ctrack_worker using (true) with check (true);
create policy barcodes_app on app.barcode_cache for select to ctrack_app using (true);
create policy barcodes_worker on app.barcode_cache for all to ctrack_worker using (true) with check (true);
