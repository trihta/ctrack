#!/bin/sh
# Runs once, on the first start of the postgres container (docker-entrypoint-initdb.d).
# Creates the login roles and the two databases. Each service gets its own role:
#   ctrack_owner           owns the schema, used only by the migrator
#   ctrack_app             the public API; subject to row-level security
#   ctrack_worker          integrations and jobs; acts as a user for ledger writes
#   ctrack_admin           admin console's view of the user database (directory and health only)
#   ctrack_admin_identity  owns the separate admin-accounts database
set -eu

psql -v ON_ERROR_STOP=1 --username "$POSTGRES_USER" --dbname "$POSTGRES_DB" \
  -v owner_pw="$CTRACK_OWNER_PASSWORD" \
  -v app_pw="$CTRACK_APP_PASSWORD" \
  -v worker_pw="$CTRACK_WORKER_PASSWORD" \
  -v admin_pw="$CTRACK_ADMIN_DB_PASSWORD" \
  -v admin_identity_pw="$CTRACK_ADMIN_IDENTITY_PASSWORD" <<'SQL'
create role ctrack_owner login password :'owner_pw';
create role ctrack_app login password :'app_pw';
create role ctrack_worker login password :'worker_pw';
create role ctrack_admin login password :'admin_pw';
create role ctrack_admin_identity login password :'admin_identity_pw';

-- The admin console's Database page asks functions of ctrack_owner what these two are doing (0025_admin_operations.sql).
grant ctrack_app, ctrack_worker to ctrack_owner with inherit true, set false;

create database ctrack owner ctrack_owner;
create database ctrack_admin owner ctrack_admin_identity;

revoke all on database ctrack from public;
grant connect on database ctrack to ctrack_app, ctrack_worker, ctrack_admin;
revoke all on database ctrack_admin from public;

\connect ctrack
revoke create on schema public from public;
grant create on database ctrack to ctrack_owner;
SQL
