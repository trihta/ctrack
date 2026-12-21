-- Background jobs, integrations and the audit log.

create table app.jobs (
  id           bigserial primary key,
  kind         text not null,
  payload      jsonb not null default '{}',
  status       text not null default 'queued' check (status in ('queued', 'running', 'done', 'failed')),
  run_at       timestamptz not null default now(),
  attempts     int not null default 0,
  max_attempts int not null default 5,
  locked_at    timestamptz,
  locked_by    text,
  last_error   text,
  created_at   timestamptz not null default now(),
  finished_at  timestamptz
);
create index jobs_queued_idx on app.jobs (run_at) where status = 'queued';

create table app.integration_connections (
  id                 uuid primary key default gen_random_uuid(),
  user_id            uuid not null references app.users (id) on delete cascade,
  account_id         uuid references app.accounts (id) on delete set null,
  provider           text not null,
  status             text not null default 'pending'
                     check (status in ('pending', 'active', 'expired', 'error', 'revoked')),
  enc_credentials    bytea,             -- provider tokens, encrypted by the worker (never plain text)
  consent_expires_at timestamptz,
  last_sync_at       timestamptz,
  last_error         text,
  created_at         timestamptz not null default now()
);
create index integration_connections_user_idx on app.integration_connections (user_id);

-- Raw imported transactions wait here until they are matched and posted to the ledger.
create table app.import_staging (
  id            bigserial primary key,
  connection_id uuid not null references app.integration_connections (id) on delete cascade,
  account_id    uuid not null references app.accounts (id) on delete cascade,
  external_id   text not null,
  payload       jsonb,
  enc_payload   bytea,
  status        text not null default 'new' check (status in ('new', 'posted', 'duplicate', 'ignored', 'error')),
  entry_id      uuid references app.entries (id) on delete set null,
  error         text,
  received_at   timestamptz not null default now(),
  unique (connection_id, external_id)
);
create index import_staging_new_idx on app.import_staging (connection_id) where status = 'new';

-- Append-only: nobody gets update or delete.
create table app.audit_log (
  id         bigserial primary key,
  at         timestamptz not null default now(),
  actor_kind text not null check (actor_kind in ('user', 'admin', 'system')),
  actor      text not null,
  action     text not null,
  target     text,
  meta       jsonb not null default '{}'
);
create index audit_log_at_idx on app.audit_log (at desc);

alter table app.integration_connections enable row level security;
create policy connections_user on app.integration_connections for all to ctrack_app
  using (user_id = app.current_user_id()) with check (user_id = app.current_user_id());
create policy connections_worker on app.integration_connections for all to ctrack_worker
  using (true) with check (true);
create policy connections_admin on app.integration_connections for select to ctrack_admin using (true);

grant select, insert, update, delete on app.integration_connections to ctrack_app;
grant select, update on app.integration_connections to ctrack_worker;
grant select, insert, update on app.import_staging to ctrack_worker;
grant usage on sequence app.import_staging_id_seq to ctrack_worker;

grant insert on app.jobs to ctrack_app;
grant select, insert, update on app.jobs to ctrack_worker;
grant usage on sequence app.jobs_id_seq to ctrack_app, ctrack_worker;

grant insert on app.audit_log to ctrack_app, ctrack_worker, ctrack_admin;
grant select on app.audit_log to ctrack_admin;
grant usage on sequence app.audit_log_id_seq to ctrack_app, ctrack_worker, ctrack_admin;

-- Admin sees integration health, never credentials.
grant select (id, user_id, provider, status, consent_expires_at, last_sync_at, last_error, created_at)
  on app.integration_connections to ctrack_admin;
grant select (id, kind, status, run_at, attempts, max_attempts, last_error, created_at, finished_at)
  on app.jobs to ctrack_admin;
