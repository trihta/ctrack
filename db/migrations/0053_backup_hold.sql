-- The nightly backup (deploy/backup.sh) dumps the database first and packs the documents afterwards. In between, the daily tidying must not
-- delete a file that the dump still knows. A copy asked for by the backup program has always held it off (0020); now the nightly one does too.
alter table app.file_settings add column kept_until timestamptz;
comment on column app.file_settings.kept_until is 'No stored file is deleted before this. Set by deploy/backup.sh.';

create or replace function app.orphaned_files(p_keys uuid[]) returns setof uuid
language sql stable security definer set search_path = app, pg_temp as $$
  select k from unnest(p_keys) k
  where not exists (select 1 from app.document_versions v where v.storage_key = k)
    and not exists (select 1 from app.system_backups b where b.created_at is null and b.error is null and b.requested_at > now() - interval '2 hours')
    and not exists (select 1 from app.file_settings s where s.kept_until > now())
$$;
