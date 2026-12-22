-- What the app fills in for a user: defaults for new records and how numbers and dates look.
-- user_preferences already has row-level security (own row only) and grants (0007).
alter table app.user_preferences
  add column default_currency     char(3) not null default 'EUR' check (default_currency ~ '^[A-Z]{3}$'),
  add column default_visibility   text check (default_visibility in ('account', 'amount_only')),   -- null: as each account is set
  add column default_account_id   uuid references app.accounts (id) on delete set null,
  add column default_community_id uuid references app.communities (id) on delete set null,           -- null: only me
  add column ledger_shows_all     boolean not null default false,
  add column locale               text check (locale ~ '^[a-z]{2}-[A-Z]{2}$');                       -- null: as the browser is set
