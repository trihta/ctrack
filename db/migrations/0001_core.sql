-- ctrack core schema: users, accounts, sharing, entries.
-- Runs as the schema owner (ctrack_owner in production). Roles ctrack_app, ctrack_worker
-- and ctrack_admin must already exist (deploy/postgres/init-roles.sh creates them).
-- Encryption-ready: every table that will hold end-to-end encrypted data has an enc_* column
-- and a key_version, so phase 2 (see docs/security-privacy.md) needs no restructuring.

create schema app;
grant usage on schema app to ctrack_app, ctrack_worker, ctrack_admin;

-- The signed-in user for this transaction. Set by the API/worker with
-- select set_config('app.user_id', '<uuid>', true)
create function app.current_user_id() returns uuid
language sql stable as $$
  select nullif(current_setting('app.user_id', true), '')::uuid
$$;

create table app.users (
  id                  uuid primary key default gen_random_uuid(),
  email               text not null,
  display_name        text not null default '',
  status              text not null default 'active' check (status in ('active', 'disabled')),
  created_at          timestamptz not null default now(),
  last_seen_at        timestamptz,
  -- Phase 2 (end-to-end encryption): the user's public key, and their private key
  -- wrapped by a passkey/passphrase-derived key. The server can never unwrap it.
  public_key          bytea,
  wrapped_private_key bytea,
  key_version         smallint not null default 0
);
create index users_email_idx on app.users (lower(email));

create table app.user_identities (
  provider   text not null,             -- 'google' | 'entra'
  subject    text not null,             -- stable id from the identity provider
  user_id    uuid not null references app.users (id) on delete cascade,
  created_at timestamptz not null default now(),
  primary key (provider, subject)
);
create index user_identities_user_idx on app.user_identities (user_id);

create table app.accounts (
  id                 uuid primary key default gen_random_uuid(),
  owner_id           uuid not null references app.users (id),
  name               text not null,
  kind               text not null default 'real' check (kind in ('real', 'virtual')),
  type               text not null default 'checking'
                     check (type in ('checking', 'savings', 'cash', 'credit', 'investment', 'loan')),
  currency           char(3) not null default 'EUR',
  parent_id          uuid references app.accounts (id),
  opening_minor      bigint not null default 0,
  default_visibility text not null default 'account' check (default_visibility in ('account', 'amount_only')),
  archived           boolean not null default false,
  created_at         timestamptz not null default now(),
  enc_meta           bytea,               -- phase 2: encrypted name/notes
  key_version        smallint not null default 0,
  check (kind = 'real' or parent_id is not null)
);

create table app.account_members (
  account_id          uuid not null references app.accounts (id) on delete cascade,
  user_id             uuid not null references app.users (id) on delete cascade,
  role                text not null check (role in ('owner', 'manager', 'contributor', 'viewer')),
  wrapped_account_key bytea,              -- phase 2: account key sealed to this member's public key
  added_at            timestamptz not null default now(),
  primary key (account_id, user_id)
);
create index account_members_user_idx on app.account_members (user_id);

create table app.cards (
  id                 uuid primary key default gen_random_uuid(),
  account_id         uuid not null references app.accounts (id) on delete cascade,
  owner_id           uuid not null references app.users (id),
  name               text not null,
  kind               text not null check (kind in ('debit', 'credit')),
  credit_limit_minor bigint,
  statement_day      smallint check (statement_day between 1 and 31),
  archived           boolean not null default false,
  created_at         timestamptz not null default now()
);

-- Personal when shared_account_id is null; otherwise visible to that account's members.
create table app.categories (
  id                   uuid primary key default gen_random_uuid(),
  owner_id             uuid not null references app.users (id),
  shared_account_id    uuid references app.accounts (id) on delete cascade,
  name                 text not null,
  kind                 text not null default 'expense' check (kind in ('expense', 'income')),
  grp                  text not null default '',
  monthly_budget_minor bigint,
  color                text,
  archived             boolean not null default false,
  enc_meta             bytea,
  key_version          smallint not null default 0
);

create table app.payees (
  id                  uuid primary key default gen_random_uuid(),
  owner_id            uuid not null references app.users (id),
  shared_account_id   uuid references app.accounts (id) on delete cascade,
  name                text not null,
  default_category_id uuid references app.categories (id) on delete set null,
  enc_meta            bytea,
  key_version         smallint not null default 0
);

-- An entry is split in two tables so row-level security can hide details
-- while everyone on the account still sees the amount (and balances add up).
create table app.entries (
  id            uuid primary key default gen_random_uuid(),
  account_id    uuid not null references app.accounts (id),
  to_account_id uuid references app.accounts (id),
  created_by    uuid not null references app.users (id),
  kind          text not null check (kind in ('expense', 'income', 'transfer')),
  occurred_on   date not null,
  amount_minor  bigint check (amount_minor > 0),  -- null once amounts are end-to-end encrypted
  enc_amount    bytea,                            -- phase 2: amount sealed with the account key
  currency      char(3) not null default 'EUR',
  visibility    text not null default 'account' check (visibility in ('account', 'amount_only', 'custom')),
  source        text not null default 'manual' check (source in ('manual', 'bank', 'receipt', 'import')),
  source_ref    text,
  created_at    timestamptz not null default now(),
  updated_at    timestamptz not null default now(),
  key_version   smallint not null default 0,
  check (amount_minor is not null or enc_amount is not null),
  check ((kind = 'transfer') = (to_account_id is not null)),
  check (to_account_id is null or to_account_id <> account_id)
);
create index entries_account_date_idx on app.entries (account_id, occurred_on);
create index entries_to_account_idx on app.entries (to_account_id) where to_account_id is not null;
create unique index entries_source_ref_idx on app.entries (account_id, source, source_ref) where source_ref is not null;

create table app.entry_details (
  entry_id      uuid primary key references app.entries (id) on delete cascade,
  card_id       uuid references app.cards (id) on delete set null,
  category_id   uuid references app.categories (id) on delete set null,
  payee_id      uuid references app.payees (id) on delete set null,
  payee_text    text,
  note          text,
  tags          text[] not null default '{}',
  classified_by text check (classified_by in ('user', 'rule', 'model')),
  enc_details   bytea                     -- phase 2: all of the above, sealed with a per-entry key
);

-- For visibility = 'custom': who besides the author may see details.
create table app.entry_viewers (
  entry_id          uuid not null references app.entries (id) on delete cascade,
  user_id           uuid not null references app.users (id) on delete cascade,
  wrapped_entry_key bytea,                -- phase 2: per-entry key sealed to this viewer
  primary key (entry_id, user_id)
);

create table app.entry_splits (
  entry_id    uuid not null references app.entries (id) on delete cascade,
  user_id     uuid not null references app.users (id),
  share_minor bigint not null check (share_minor >= 0),
  settled_at  timestamptz,
  primary key (entry_id, user_id)
);
