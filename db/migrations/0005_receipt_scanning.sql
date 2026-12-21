-- Receipt scanning: photos are uploaded by the user, read by the worker (OCR provider),
-- reviewed by the user, then applied: an entry is created (or an existing one used) and the
-- lines go through app.ingest_receipt. Store names and line texts are matched tolerantly,
-- because OCR rarely reads a receipt exactly the same way twice.

create extension if not exists pg_trgm with schema app;

create table app.receipt_scans (
  id           uuid primary key default gen_random_uuid(),
  created_by   uuid not null references app.users (id) default app.current_user_id(),
  entry_id     uuid references app.entries (id) on delete set null,  -- attach to this entry instead of creating one
  content_type text not null
               check (content_type in ('image/jpeg', 'image/png', 'image/heif', 'image/tiff', 'application/pdf')),
  image        bytea not null check (octet_length(image) <= 10485760),
  status       text not null default 'pending' check (status in ('pending', 'reading', 'read', 'failed', 'applied')),
  reader       text,
  result       jsonb,   -- {"store", "purchasedOn", "totalMinor", "currency", "lines": [{"text", "qty", "totalMinor"}]}
  error        text,
  receipt_id   uuid references app.receipts (id) on delete set null,
  created_at   timestamptz not null default now(),
  read_at      timestamptz,
  applied_at   timestamptz
);
create index receipt_scans_creator_idx on app.receipt_scans (created_by, created_at desc);

alter table app.receipt_scans enable row level security;
-- A scan is private to whoever uploaded it until it is applied (then the entry's visibility rules take over).
create policy scans_owner on app.receipt_scans for all to ctrack_app
  using (created_by = app.current_user_id()) with check (created_by = app.current_user_id());
create policy scans_worker on app.receipt_scans for all to ctrack_worker using (true) with check (true);

grant select, insert, update, delete on app.receipt_scans to ctrack_app;
grant select (id, content_type, image, status, entry_id, reader, result, error, read_at) on app.receipt_scans to ctrack_worker;
grant update (status, reader, result, error, read_at) on app.receipt_scans to ctrack_worker;
-- ctrack_admin: nothing.

-- "MERCATOR, D.D." and "Mercator" are the same store.
create function app.normalize_store(p text) returns text
language sql immutable as $$
  select trim(regexp_replace(
           regexp_replace(
             regexp_replace(lower(coalesce(p, '')), '[[:space:],]*(d\.?\s*d\.?|d\.?\s*o\.?\s*o\.?|s\.?\s*p\.?|gmbh|ltd\.?|inc\.?)[[:space:].]*$', ''),
             '[^[:alnum:]]+', ' ', 'g'),
           '\s+', ' ', 'g'))
$$;

-- Finds the product for a receipt line: an exact alias for this store first, then the most
-- similar alias (trigram similarity), so "MLEKO 3.5% 1L" still matches "MLEKO 3,5% 1L".
create function app.match_line(p_store text, p_text text) returns uuid
language sql stable as $$
  select p.id
  from app.product_aliases a join app.products p on p.id = a.product_id
  where not p.archived
    and app.normalize_store(a.store) in (app.normalize_store(p_store), '')
    and (lower(a.line_text) = lower(p_text) or app.similarity(lower(a.line_text), lower(p_text)) >= 0.5)
  order by (lower(a.line_text) = lower(p_text)) desc,
           (app.normalize_store(a.store) = app.normalize_store(p_store)) desc,
           app.similarity(lower(a.line_text), lower(p_text)) desc
  limit 1
$$;

-- Same as in 0004, but matching through app.match_line.
create or replace function app.ingest_receipt(p_entry uuid, p_store text, p_purchased_on date, p_total_minor bigint, p_lines jsonb)
returns uuid
language plpgsql as $$
declare
  v_receipt uuid;
  v_line record;
  v_line_id bigint;
  v_product uuid;
  v_no int := 0;
begin
  insert into app.receipts (entry_id, store, purchased_on, total_minor)
  values (p_entry, coalesce(p_store, ''), p_purchased_on, p_total_minor)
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

-- Turns a read (and possibly corrected) scan into ledger data. Creates an expense on p_account
-- unless the scan was attached to an existing entry. Uses a known payee's name and default
-- category when the store matches one. Returns the receipt id.
create function app.apply_receipt_scan(p_scan uuid, p_account uuid, p_visibility text default null,
                                       p_category uuid default null, p_card uuid default null)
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

  v_entry := s.entry_id;
  if v_entry is null then
    if p_account is null then raise exception 'account is required' using errcode = '22023'; end if;
    insert into app.entries (account_id, created_by, kind, occurred_on, amount_minor, currency, visibility, source)
    select a.id, app.current_user_id(), 'expense', v_date, v_total, a.currency,
           coalesce(p_visibility, a.default_visibility), 'receipt'
    from app.accounts a where a.id = p_account
    returning id into v_entry;
    if v_entry is null then raise exception 'account not found' using errcode = '42501'; end if;

    insert into app.entry_details (entry_id, card_id, category_id, payee_id, payee_text, classified_by)
    values (v_entry, p_card, coalesce(p_category, v_payee.default_category_id), v_payee.id, v_store,
            case when p_category is not null then 'user' when v_payee.default_category_id is not null then 'rule' end);
    perform app.auto_link_entry(v_entry);
  end if;

  v_receipt := app.ingest_receipt(v_entry, v_store, v_date, v_total, coalesce(s.result -> 'lines', '[]'));
  update app.receipt_scans set status = 'applied', entry_id = v_entry, receipt_id = v_receipt, applied_at = now()
  where id = p_scan;
  return v_receipt;
end
$$;

revoke execute on function app.normalize_store(text), app.match_line(text, text),
  app.apply_receipt_scan(uuid, uuid, text, uuid, uuid) from public;
grant execute on function app.normalize_store(text), app.match_line(text, text),
  app.ingest_receipt(uuid, text, date, bigint, jsonb), app.apply_receipt_scan(uuid, uuid, text, uuid, uuid)
  to ctrack_app;
