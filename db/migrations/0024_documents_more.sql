-- Documents, second part: pages written in cTrack, searching inside files, and receipts kept as documents.

-- Receipts have a list of their own, so they don't bury the contracts.
alter table app.documents add column source text not null default 'user' check (source in ('user', 'receipt'));

-- The text in a file, for searching. Encrypted with the file's own key like the file itself: the database alone tells nothing.
-- text_at without text_sealed: looked at, no text in it (a scan, a picture).
alter table app.document_versions add column text_sealed bytea, add column text_at timestamptz;

-- Versions never change; only this is added once, by someone who may edit the document.
create function app.set_version_text(p_version uuid, p_sealed bytea) returns boolean
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  update app.document_versions v set text_sealed = p_sealed, text_at = now()
  where v.id = p_version and v.text_at is null and app.can_edit_document(v.document_id);
  return found;
end
$$;
revoke execute on function app.set_version_text(uuid, bytea) from public;
grant execute on function app.set_version_text(uuid, bytea) to ctrack_app;

-- A receipt's photo is deleted 30 days after it was booked (0009); kept as a document, it stays.
alter table app.receipt_scans add column document_id uuid references app.documents (id) on delete set null;
alter table app.user_preferences add column keep_receipts boolean not null default false;
-- No new tables. ctrack_admin and ctrack_worker: nothing.
