-- Signing in: methods managed in the console, local accounts with a second factor, sessions as rows (docs/auth.md).
--
-- Who may do what:
--   ctrack_admin  writes methods and invitations, and never reads a secret, a hash, a factor, a session or the token of a link. It has
--                 no way to tie a way of signing in to a person: identities are written by functions that only the app may call.
--   ctrack_app    reads methods. Everything about a person's own way in goes through the functions below; directly it reads only the
--                 signed-in person's own rows, and never a hash.
--   ctrack_owner  (the server's own command, src/Ctrack.Migrator) makes the links that set a new password, and approves client ids.

-- ---------- methods ----------
create table app.sign_in_methods (
  id                uuid primary key default gen_random_uuid(),
  kind              text not null check (kind in ('google', 'entra', 'oidc', 'local')),   -- as in the code (SignInKinds); a new kind comes with a migration
  name              text not null check (length(name) between 1 and 60),
  position          int not null default 0,
  enabled           boolean not null default false,
  settings          jsonb not null default '{}' check (jsonb_typeof(settings) = 'object' and octet_length(settings::text) <= 4000),
  -- Sealed for the API with the public half of its key; bound to kind, issuer and client id, so it opens for nothing else.
  secret_sealed     bytea check (octet_length(secret_sealed) between 1 and 2000),
  has_secret        boolean generated always as (secret_sealed is not null) stored,
  test_requested_at timestamptz,
  tested_at         timestamptz,
  test_result       jsonb check (octet_length(test_result::text) <= 4000),
  created_at        timestamptz not null default now(),
  updated_at        timestamptz not null default now()
);
create unique index sign_in_methods_once on app.sign_in_methods (kind) where kind in ('google', 'entra', 'local');
create unique index sign_in_methods_issuer on app.sign_in_methods ((settings ->> 'issuer')) where kind = 'oidc';

-- Another issuer is another method: whoever was known to the old one is a stranger to the new one.
create function app.keep_method() returns trigger
language plpgsql as $$
begin
  if new.kind is distinct from old.kind or new.settings ->> 'issuer' is distinct from old.settings ->> 'issuer' then
    raise exception 'another kind or issuer is another method' using errcode = '42501';
  end if;
  if (new.name, new.position, new.enabled, new.settings, new.secret_sealed) is distinct from (old.name, old.position, old.enabled, old.settings, old.secret_sealed) then
    new.updated_at := now();
  end if;
  return new;
end
$$;
create trigger sign_in_methods_keep before update on app.sign_in_methods for each row execute function app.keep_method();

-- Who may join. Empty: as the server's .env says.
create table app.sign_in_settings (
  only_row          boolean primary key default true check (only_row),
  open_registration boolean,
  allowed_emails    text[] check (cardinality(allowed_emails) <= 1000 and length(array_to_string(allowed_emails, ',')) <= 50000),
  server_kinds      text[] not null default '{}',   -- methods that .env has; the API writes them here, so that the rule below knows them
  updated_at        timestamptz not null default now()
);
insert into app.sign_in_settings default values;

-- The last method stays on, also when two are switched off at the same moment or somebody writes past the console's page.
create function app.keep_one_method() returns trigger
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  v_server text[];
begin
  -- One change after the other. What the others have changed is seen after the wait.
  select server_kinds into v_server from app.sign_in_settings for update;
  if tg_op = 'INSERT' and (new.enabled or new.kind <> all (v_server)) then return null; end if;
  if tg_op = 'UPDATE' and (new.enabled or not old.enabled) then return null; end if;
  if tg_op = 'DELETE' and not old.enabled then return null; end if;
  if not exists (select 1 from app.sign_in_methods where enabled)
     and not exists (select 1 from unnest(v_server) k where not exists (select 1 from app.sign_in_methods m where m.kind = k)) then
    raise exception 'the last way to sign in stays on' using errcode = '23514', constraint = 'sign_in_methods_last';
  end if;
  return null;
end
$$;
create trigger sign_in_methods_last after insert or update or delete on app.sign_in_methods for each row execute function app.keep_one_method();
revoke execute on function app.keep_one_method() from public;

-- A provider gives a person the same subject for every client. So a client id that somebody put in place of the known one could be their
-- own, and the only thing between them and people's accounts would be the provider's own checks. Known people get in with another
-- client only when it is approved: what .env has is, everything else by the server's command.
create table app.sign_in_clients (
  provider  text not null check (length(provider) <= 320),
  client_id text not null check (length(client_id) <= 300),
  added_at  timestamptz not null default now(),
  primary key (provider, client_id)
);

-- ---------- a person's ways in ----------
-- provider: 'google', 'entra', 'local', or 'oidc:' and the issuer exactly as the API has checked it. Never a method's name or id.
alter table app.user_identities add column label text check (length(label) <= 320);   -- the address there, only for the person to recognise it
alter table app.user_identities add column client_id text check (length(client_id) <= 300); -- the client they last came with; empty: before this was kept
-- Which provider vouched for users.email. Only that one may change it, and when it is disconnected the address counts no more.
alter table app.users add column email_from text;
update app.users u set email_from = (select i.provider from app.user_identities i where i.user_id = u.id order by i.created_at limit 1) where email_verified;

create table app.local_accounts (
  user_id            uuid primary key references app.users (id) on delete cascade,
  email              text not null check (length(email) between 3 and 320),   -- a name to sign in with, not proof of owning the address
  password_hash      text not null check (length(password_hash) <= 400),
  password_set_at    timestamptz not null default now(),
  totp_pending       bytea check (octet_length(totp_pending) <= 200),         -- being set up, no code seen yet
  totp_sealed        bytea check (octet_length(totp_sealed) <= 200),
  totp_since         timestamptz,
  totp_last_step     bigint not null default 0,                               -- a code works once
  reset_by_server_at timestamptz,                                             -- shown to the person until they have read it
  created_at         timestamptz not null default now()
);
create unique index local_accounts_email on app.local_accounts (lower(email));

create table app.recovery_codes (
  user_id   uuid not null references app.local_accounts (user_id) on delete cascade,
  code_hash bytea not null check (octet_length(code_hash) = 32),
  used_at   timestamptz,
  primary key (user_id, code_hash)
);

-- Links with 256 random bits. 'invite' makes a new account; 'reset' sets a password for a person there is, and only the server's owner makes one.
create table app.sign_in_links (
  id                  uuid primary key default gen_random_uuid(),
  token_hash          bytea not null unique check (octet_length(token_hash) = 32),
  kind                text not null check (kind in ('invite', 'reset')),
  email               text not null check (length(email) between 3 and 320),
  name                text not null default '' check (length(name) <= 300),
  user_id             uuid references app.users (id) on delete cascade,
  clear_second_factor boolean not null default false,
  created_at          timestamptz not null default now(),
  expires_at          timestamptz not null default now() + interval '7 days',
  opened_at           timestamptz,                    -- an hour is left from then on: the address may stay in a browser's history
  used_at             timestamptz,
  withdrawn_at        timestamptz,
  check ((kind = 'reset') = (user_id is not null)),
  check (kind = 'reset' or not clear_second_factor)
);

create table app.sessions (
  id           uuid primary key default gen_random_uuid(),   -- to point at it; opens nothing
  token_hash   bytea not null unique check (octet_length(token_hash) = 32),
  user_id      uuid not null references app.users (id) on delete cascade,
  method       text not null check (length(method) <= 60),
  device       text not null default '' check (length(device) <= 100),
  created_at   timestamptz not null default now(),
  last_used_at timestamptz not null default now(),
  proved_at    timestamptz not null default now()            -- when the person last showed that it is them
);
create index sessions_user_idx on app.sessions (user_id);
create index sessions_used_idx on app.sessions (last_used_at);

-- Tries per account, device and network. The keys are keyed hashes: neither addresses nor networks can be read here.
create table app.sign_in_tries (
  key     bytea primary key check (octet_length(key) = 32),
  tries   int not null default 0,
  last_at timestamptz not null default now(),
  next_at timestamptz
);
create index sign_in_tries_last_idx on app.sign_in_tries (last_at);

-- ---------- row-level security and grants ----------
alter table app.sign_in_methods enable row level security;
alter table app.sign_in_settings enable row level security;
alter table app.sign_in_clients enable row level security;
alter table app.local_accounts enable row level security;
alter table app.recovery_codes enable row level security;
alter table app.sign_in_links enable row level security;
alter table app.sessions enable row level security;
alter table app.sign_in_tries enable row level security;

create policy methods_app on app.sign_in_methods for select to ctrack_app using (true);
create policy methods_app_test on app.sign_in_methods for update to ctrack_app using (true) with check (true);
create policy methods_admin_read on app.sign_in_methods for select to ctrack_admin using (true);
create policy methods_admin_add on app.sign_in_methods for insert to ctrack_admin with check (true);
create policy methods_admin_change on app.sign_in_methods for update to ctrack_admin using (true) with check (true);
create policy methods_admin_delete on app.sign_in_methods for delete to ctrack_admin using (kind = 'oidc' and not enabled);
grant select on app.sign_in_methods to ctrack_app;
grant update (tested_at, test_result) on app.sign_in_methods to ctrack_app;
grant select (id, kind, name, position, enabled, settings, has_secret, test_requested_at, tested_at, test_result, created_at, updated_at) on app.sign_in_methods to ctrack_admin;
grant insert (id, kind, name, position, enabled, settings, secret_sealed), update (name, position, enabled, settings, secret_sealed, test_requested_at), delete on app.sign_in_methods to ctrack_admin;

create policy sign_in_settings_app on app.sign_in_settings for select to ctrack_app using (true);
create policy sign_in_settings_admin_read on app.sign_in_settings for select to ctrack_admin using (true);
create policy sign_in_settings_admin on app.sign_in_settings for update to ctrack_admin using (true) with check (true);
create policy sign_in_settings_server on app.sign_in_settings for update to ctrack_app using (true) with check (true);
grant select on app.sign_in_settings to ctrack_app, ctrack_admin;
grant update (server_kinds) on app.sign_in_settings to ctrack_app;
create policy sign_in_clients_app on app.sign_in_clients for select to ctrack_app using (true);
create policy sign_in_clients_env on app.sign_in_clients for insert to ctrack_app with check (provider in ('google', 'entra'));
grant select, insert (provider, client_id) on app.sign_in_clients to ctrack_app; -- the ones in .env. ctrack_admin: nothing
grant update (open_registration, allowed_emails, updated_at) on app.sign_in_settings to ctrack_admin;

-- One's own, and never a hash or a sealed secret.
create policy local_accounts_own on app.local_accounts for select to ctrack_app using (user_id = app.current_user_id());
create policy recovery_codes_own on app.recovery_codes for select to ctrack_app using (user_id = app.current_user_id());
create policy sessions_own on app.sessions for select to ctrack_app using (user_id = app.current_user_id());
grant select (user_id, email, password_set_at, totp_since, reset_by_server_at, created_at) on app.local_accounts to ctrack_app;
grant select (user_id, used_at) on app.recovery_codes to ctrack_app;
grant select (id, user_id, method, device, created_at, last_used_at, proved_at) on app.sessions to ctrack_app;
-- sign_in_links and sign_in_tries: functions only. ctrack_worker: nothing in this file.

-- ---------- sessions ----------
-- Whoever is disabled is signed out, and isn't signed in again when they are enabled.
create function app.user_disabled() returns trigger
language plpgsql security definer set search_path = app, pg_temp as $$ begin delete from app.sessions where user_id = new.id; return null; end $$;
create trigger users_disabled after update of status on app.users for each row when (new.status <> 'active') execute function app.user_disabled();
revoke execute on function app.user_disabled() from public;

create function app.end_sessions(p_user uuid, p_keep bytea) returns void
language sql security definer set search_path = app, pg_temp as $$
  delete from app.sessions where user_id = p_user and token_hash is distinct from p_keep
$$;

create function app.session_start(p_user uuid, p_hash bytea, p_method text, p_device text) returns uuid
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  v_id uuid;
begin
  if not exists (select 1 from app.users where id = p_user and status = 'active') then
    raise exception 'user is disabled' using errcode = '28000';
  end if;
  delete from app.sessions where last_used_at < now() - interval '8 hours' or created_at < now() - interval '30 days';
  insert into app.sessions (token_hash, user_id, method, device) values (p_hash, p_user, left(p_method, 60), left(p_device, 100)) returning id into v_id;
  update app.users set last_seen_at = now() where id = p_user;
  return v_id;
end
$$;

-- Is this session good? 8 hours without use end it, and 30 days in any case.
create function app.session_use(p_hash bytea, p_user uuid) returns boolean
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  update app.sessions s set last_used_at = now()
  where s.token_hash = p_hash and s.user_id = p_user and s.last_used_at > now() - interval '8 hours' and s.created_at > now() - interval '30 days'
    and exists (select 1 from app.users u where u.id = p_user and u.status = 'active');
  return found;
end
$$;

create function app.session_of(p_hash bytea) returns table (id uuid, user_id uuid, proved_at timestamptz)
language sql stable security definer set search_path = app, pg_temp as $$
  select s.id, s.user_id, s.proved_at from app.sessions s
  where s.token_hash = p_hash and s.last_used_at > now() - interval '8 hours' and s.created_at > now() - interval '30 days'
$$;

create function app.session_prove(p_session uuid, p_user uuid) returns boolean
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  update app.sessions set proved_at = now() where id = p_session and user_id = p_user;
  return found;
end
$$;

create function app.session_end(p_hash bytea) returns void
language sql security definer set search_path = app, pg_temp as $$ delete from app.sessions where token_hash = p_hash $$;

-- One of one's own, or all but the one that asks.
create function app.sessions_end_mine(p_id uuid, p_keep bytea) returns int
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  n int;
begin
  delete from app.sessions where user_id = app.current_user_id() and case when p_id is null then token_hash is distinct from p_keep else id = p_id end;
  get diagnostics n = row_count;
  if n > 0 then insert into app.audit_log (actor_kind, actor, action) values ('user', app.current_user_id()::text, 'sign_in.sessions_ended'); end if;
  return n;
end
$$;

-- ---------- guessing ----------
-- Counts the try before it is made, so that many at once don't get past. Returns the seconds to wait; 0: go on.
-- The first p_free are free, then the pause doubles up to p_cap seconds. A refused try counts for nothing: nobody can make it longer by asking.
-- p_total counts one account's tries from everywhere. It never makes anybody wait by itself, or anybody could keep the person out from
-- anywhere. After p_many of them every network gets only two free tries for the first key, and longer pauses.
create function app.sign_in_try(p_keys bytea[], p_free int[], p_cap int[], p_total bytea default null, p_many int default 0) returns int
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  v_now timestamptz;
  v_until timestamptz;
  v_total int;
begin
  delete from app.sign_in_tries where key in (select key from app.sign_in_tries where last_at < now() - interval '1 day' limit 100 for update skip locked);
  insert into app.sign_in_tries (key) select k from unnest(array_remove(p_keys || p_total, null)) k order by k on conflict do nothing;
  perform 1 from app.sign_in_tries where key = any (p_keys || p_total) order by key for update;
  v_now := clock_timestamp();
  select max(next_at) into v_until from app.sign_in_tries where key = any (p_keys);
  if v_until > v_now then return ceil(extract(epoch from v_until - v_now))::int; end if;
  update app.sign_in_tries set tries = tries + 1, last_at = v_now where key = p_total returning tries into v_total;
  if v_total > p_many then
    p_free[1] := least(p_free[1], 2);
    p_cap[1] := greatest(p_cap[1], 3600);
  end if;
  update app.sign_in_tries t set tries = t.tries + 1, last_at = v_now,
    next_at = case when t.tries + 1 > x.free then v_now + make_interval(secs => least(x.cap, power(2, least(t.tries + 1 - x.free, 20)))) end
  from (select k, f as free, c as cap from unnest(p_keys, p_free, p_cap) as u (k, f, c)) x
  where t.key = x.k;
  return 0;
end
$$;

-- It was right: the account's and the device's tries are forgotten. A network's only by this one, or signing in to one's own
-- account in between would make guessing others free.
create function app.sign_in_right(p_forget bytea[], p_undo bytea[]) returns void
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  delete from app.sign_in_tries where key = any (p_forget);
  update app.sign_in_tries set tries = greatest(tries - 1, 0), next_at = null where key = any (p_undo);
end
$$;

-- ---------- local accounts ----------
create function app.local_find(p_email text, p_user uuid)
returns table (user_id uuid, email text, name text, active boolean, password_hash text, password_set_at timestamptz, totp_sealed bytea, totp_pending bytea)
language sql stable security definer set search_path = app, pg_temp as $$
  select l.user_id, l.email, u.display_name, u.status = 'active', l.password_hash, l.password_set_at, l.totp_sealed, l.totp_pending
  from app.local_accounts l join app.users u on u.id = l.user_id
  where case when p_user is null then lower(l.email) = lower(p_email) else l.user_id = p_user end
$$;

-- Which keys they were made with, so that a server with another key says so.
create function app.password_keys() returns text[]
language sql stable security definer set search_path = app, pg_temp as $$
  select coalesce(array_agg(distinct substr(split_part(password_hash, '$', 2), 3)), '{}') from app.local_accounts
$$;

create function app.recovery_codes_new(p_user uuid, p_codes bytea[]) returns void
language sql security definer set search_path = app, pg_temp as $$
  delete from app.recovery_codes where user_id = p_user;
  insert into app.recovery_codes (user_id, code_hash) select p_user, c from unnest(p_codes) c;
$$;

create function app.recovery_code_use(p_user uuid, p_hashes bytea[], p_spend boolean) returns boolean
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  if not p_spend then return exists (select 1 from app.recovery_codes where user_id = p_user and code_hash = any (p_hashes) and used_at is null); end if;
  update app.recovery_codes set used_at = now() where user_id = p_user and code_hash = any (p_hashes) and used_at is null;
  return found;
end
$$;

create function app.password_set(p_user uuid, p_hash text, p_keep bytea) returns void
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  update app.local_accounts set password_hash = p_hash, password_set_at = now() where user_id = p_user;
  if not found then raise exception 'no local account' using errcode = '42501'; end if;
  perform app.end_sessions(p_user, p_keep);
  insert into app.audit_log (actor_kind, actor, action) values ('user', p_user::text, 'sign_in.password');
end
$$;

-- The same password with newer parameters. Only when nobody has changed it meanwhile.
create function app.password_rehash(p_user uuid, p_old text, p_new text) returns void
language sql security definer set search_path = app, pg_temp as $$
  update app.local_accounts set password_hash = p_new where user_id = p_user and password_hash = p_old
$$;

-- Forgotten: a recovery code and a new password. A second factor stays on.
create function app.password_recover(p_user uuid, p_code_hashes bytea[], p_hash text) returns boolean
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  if not app.recovery_code_use(p_user, p_code_hashes, true) then return false; end if;
  perform app.password_set(p_user, p_hash, null);
  return true;
end
$$;

-- A password for somebody who signs in another way so far, for the address a provider has confirmed. Any provider can claim any address,
-- so with another one somebody could sit on it, and the server's command would take them for its owner.
create function app.local_add(p_user uuid, p_hash text, p_codes bytea[], p_keep bytea) returns void
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  insert into app.local_accounts (user_id, email, password_hash) select id, email, p_hash from app.users where id = p_user and email_verified;
  if not found then raise exception 'no confirmed address' using errcode = '42501'; end if;
  insert into app.user_identities (provider, subject, user_id) values ('local', p_user::text, p_user);
  perform app.recovery_codes_new(p_user, p_codes);
  perform app.end_sessions(p_user, p_keep);
  insert into app.audit_log (actor_kind, actor, action) values ('user', p_user::text, 'sign_in.connected');
end
$$;

-- Only while there is none: replacing one means switching it off first.
create function app.totp_begin(p_user uuid, p_sealed bytea) returns boolean
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  update app.local_accounts set totp_pending = p_sealed where user_id = p_user and totp_sealed is null;
  return found;
end
$$;

create function app.totp_on(p_user uuid, p_pending bytea, p_step bigint, p_codes bytea[], p_keep bytea) returns boolean
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  update app.local_accounts set totp_sealed = totp_pending, totp_pending = null, totp_since = now(), totp_last_step = p_step
  where user_id = p_user and totp_sealed is null and totp_pending = p_pending;
  if not found then return false; end if;
  perform app.recovery_codes_new(p_user, p_codes);
  perform app.end_sessions(p_user, p_keep);
  insert into app.audit_log (actor_kind, actor, action) values ('user', p_user::text, 'sign_in.second_factor_on');
  return true;
end
$$;

-- A code works once, also when it is sent twice at the same moment.
create function app.totp_use(p_user uuid, p_step bigint) returns boolean
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  update app.local_accounts set totp_last_step = p_step where user_id = p_user and totp_sealed is not null and totp_last_step < p_step;
  return found;
end
$$;

create function app.totp_off(p_user uuid, p_keep bytea) returns void
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  update app.local_accounts set totp_sealed = null, totp_pending = null, totp_since = null where user_id = p_user;
  perform app.end_sessions(p_user, p_keep);
  insert into app.audit_log (actor_kind, actor, action) values ('user', p_user::text, 'sign_in.second_factor_off');
end
$$;

create function app.reset_seen() returns void
language sql security definer set search_path = app, pg_temp as $$
  update app.local_accounts set reset_by_server_at = null where user_id = app.current_user_id()
$$;

-- ---------- identities ----------
-- As in 0009, except: 'local' never comes this way, only the provider that vouched for the address may change it, and the label is kept.
create or replace function app.resolve_user(p_provider text, p_subject text, p_email text, p_name text, p_email_verified boolean)
returns uuid
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  uid uuid;
begin
  if p_provider = 'local' then raise exception 'not this way' using errcode = '42501'; end if;
  select user_id into uid from app.user_identities where provider = p_provider and subject = p_subject;
  if uid is null then
    insert into app.users (email, display_name, email_verified, email_from)
    values (p_email, coalesce(p_name, ''), coalesce(p_email_verified, false), case when p_email_verified then p_provider end)
    returning id into uid;
    insert into app.user_identities (provider, subject, user_id, label) values (p_provider, p_subject, uid, left(p_email, 320));
  else
    if p_email_verified then
      -- Keep a verified address current (people change their Google address).
      update app.users set email = p_email, email_verified = true, email_from = p_provider
      where id = uid and (not email_verified or email_from is null or email_from = p_provider);
    end if;
    update app.user_identities set label = left(p_email, 320) where provider = p_provider and subject = p_subject and label is distinct from left(p_email, 320);
  end if;
  if (select status from app.users where id = uid) <> 'active' then
    raise exception 'user is disabled' using errcode = '28000';
  end if;
  update app.users set last_seen_at = now() where id = uid;
  return uid;
end
$$;

-- Whose identity it is, and whether they may come with this client: the one they came with before, or an approved one.
create function app.identity_find(p_provider text, p_subject text, p_client text) returns table (user_id uuid, client_ok boolean)
language sql stable security definer set search_path = app, pg_temp as $$
  select i.user_id, i.client_id is not distinct from p_client or exists (select 1 from app.sign_in_clients c where c.provider = p_provider and c.client_id = p_client)
  from app.user_identities i where i.provider = p_provider and i.subject = p_subject
$$;

-- Written down after they have come in with it.
create function app.identity_came(p_provider text, p_subject text, p_client text) returns void
language sql security definer set search_path = app, pg_temp as $$
  update app.user_identities set client_id = p_client where provider = p_provider and subject = p_subject and client_id is distinct from p_client
$$;

-- One of each provider per person. An identity that belongs to somebody stays theirs: accounts are never joined.
create function app.identity_connect(p_user uuid, p_session uuid, p_provider text, p_subject text, p_label text, p_email_verified boolean, p_client text) returns text
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  v_owner uuid;
begin
  -- The session that asked must still be there, and its person must have shown shortly before that it is them.
  if not exists (select 1 from app.sessions s join app.users u on u.id = s.user_id
                 where s.id = p_session and s.user_id = p_user and u.status = 'active' and s.proved_at > now() - interval '15 minutes') then return 'session'; end if;
  if p_provider = 'local' then raise exception 'not this way' using errcode = '42501'; end if;
  perform 1 from app.users where id = p_user for update;
  select user_id into v_owner from app.user_identities where provider = p_provider and subject = p_subject;
  if v_owner = p_user then return 'ok'; end if;
  if v_owner is not null then return 'taken'; end if;
  if exists (select 1 from app.user_identities where provider = p_provider and user_id = p_user) then return 'other'; end if;
  insert into app.user_identities (provider, subject, user_id, label, client_id) values (p_provider, p_subject, p_user, left(p_label, 320), p_client);
  if p_email_verified then
    update app.users set email = p_label, email_verified = true, email_from = p_provider where id = p_user and not email_verified;
  end if;
  delete from app.sessions where user_id = p_user and id <> p_session;
  insert into app.audit_log (actor_kind, actor, action) values ('user', p_user::text, 'sign_in.connected');
  return 'ok';
exception when unique_violation then return 'taken'; -- two at the same moment
end
$$;

-- p_working: the providers a person can sign in with now. Without one of them left, the last way in stays.
create function app.identity_disconnect(p_user uuid, p_provider text, p_working text[], p_keep bytea) returns text
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  perform 1 from app.users where id = p_user for update; -- two at once must not take the last two
  if not exists (select 1 from app.user_identities where user_id = p_user and provider = p_provider) then return 'none'; end if;
  if not exists (select 1 from app.user_identities where user_id = p_user and provider <> p_provider and provider = any (p_working)) then return 'last'; end if;
  delete from app.user_identities where user_id = p_user and provider = p_provider;
  if p_provider = 'local' then delete from app.local_accounts where user_id = p_user; end if;
  update app.users set email_verified = false, email_from = null where id = p_user and email_from = p_provider;
  perform app.end_sessions(p_user, p_keep);
  insert into app.audit_log (actor_kind, actor, action) values ('user', p_user::text, 'sign_in.disconnected');
  return 'ok';
end
$$;

-- ---------- links ----------
create function app.link_good(l app.sign_in_links) returns boolean
language sql stable as $$
  select l.used_at is null and l.withdrawn_at is null and l.expires_at > now() and (l.opened_at is null or l.opened_at > now() - interval '1 hour')
$$;

create function app.link_find(p_hash bytea) returns table (kind text, email text, name text, user_name text)
language sql security definer set search_path = app, pg_temp as $$
  update app.sign_in_links l set opened_at = now() where l.token_hash = p_hash and l.opened_at is null and app.link_good(l);
  select l.kind, l.email, l.name, u.display_name from app.sign_in_links l left join app.users u on u.id = l.user_id
  where l.token_hash = p_hash and app.link_good(l) and (u.id is null or u.status = 'active')
$$;

-- Uses the link up and gives back whose account it is; null when it is no good (any more).
create function app.link_accept(p_hash bytea, p_name text, p_password text, p_codes bytea[]) returns uuid
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  l app.sign_in_links;
  uid uuid;
begin
  select * into l from app.sign_in_links where token_hash = p_hash for update;
  if not found or not app.link_good(l) then return null; end if;
  if l.kind = 'invite' then
    if exists (select 1 from app.local_accounts where lower(email) = lower(l.email)) then return null; end if;
    -- The address is what the console typed: never trusted, so it opens no invitation to a household.
    insert into app.users (email, display_name, email_verified, last_seen_at) values (l.email, left(p_name, 300), false, now()) returning id into uid;
    insert into app.local_accounts (user_id, email, password_hash) values (uid, l.email, p_password);
    insert into app.user_identities (provider, subject, user_id) values ('local', uid::text, uid);
    insert into app.audit_log (actor_kind, actor, action) values ('user', uid::text, 'sign_in.joined');
  else
    uid := l.user_id;
    if not exists (select 1 from app.users where id = uid and status = 'active') then return null; end if;
    insert into app.local_accounts (user_id, email, password_hash, reset_by_server_at) values (uid, l.email, p_password, now())
    on conflict (user_id) do update set password_hash = excluded.password_hash, password_set_at = now(), reset_by_server_at = now(),
      totp_sealed = case when l.clear_second_factor then null else local_accounts.totp_sealed end,
      totp_since = case when l.clear_second_factor then null else local_accounts.totp_since end, totp_pending = null;
    insert into app.user_identities (provider, subject, user_id) values ('local', uid::text, uid) on conflict do nothing;
    delete from app.sessions where user_id = uid;
    insert into app.audit_log (actor_kind, actor, action) values ('user', uid::text, 'sign_in.reset_by_server');
  end if;
  perform app.recovery_codes_new(uid, p_codes);
  update app.sign_in_links set used_at = now() where id = l.id;
  return uid;
end
$$;

-- For the console: only invitations, which make a new and empty account. The link's kind is not for the caller to choose.
create function app.invite_local(p_hash bytea, p_email text, p_name text) returns uuid
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  v_id uuid;
begin
  if exists (select 1 from app.local_accounts where lower(email) = lower(p_email)) then
    raise exception 'this address has a local account' using errcode = '23505';
  end if;
  update app.sign_in_links set withdrawn_at = now() where kind = 'invite' and lower(email) = lower(p_email) and used_at is null and withdrawn_at is null;
  insert into app.sign_in_links (token_hash, kind, email, name) values (p_hash, 'invite', p_email, p_name) returning id into v_id;
  return v_id;
end
$$;

create function app.sign_in_invitations() returns table (id uuid, email text, name text, created_at timestamptz, expires_at timestamptz, state text)
language sql stable security definer set search_path = app, pg_temp as $$
  select l.id, l.email, l.name, l.created_at, l.expires_at,
         case when l.used_at is not null then 'used' when l.withdrawn_at is not null then 'withdrawn' when not app.link_good(l) then 'expired' else 'open' end
  from app.sign_in_links l where l.kind = 'invite' and l.created_at > now() - interval '90 days' order by l.created_at desc limit 200
$$;

create function app.withdraw_invitation(p_id uuid) returns boolean
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  update app.sign_in_links set withdrawn_at = now() where id = p_id and kind = 'invite' and used_at is null and withdrawn_at is null;
  return found;
end
$$;

revoke execute on function app.keep_method(), app.link_good(app.sign_in_links), app.end_sessions(uuid, bytea), app.session_start(uuid, bytea, text, text), app.session_use(bytea, uuid), app.session_of(bytea),
  app.session_prove(uuid, uuid), app.session_end(bytea), app.sessions_end_mine(uuid, bytea), app.sign_in_try(bytea[], int[], int[], bytea, int), app.sign_in_right(bytea[], bytea[]),
  app.local_find(text, uuid), app.password_keys(), app.recovery_codes_new(uuid, bytea[]), app.recovery_code_use(uuid, bytea[], boolean), app.password_set(uuid, text, bytea),
  app.password_rehash(uuid, text, text), app.password_recover(uuid, bytea[], text), app.local_add(uuid, text, bytea[], bytea), app.totp_begin(uuid, bytea),
  app.totp_on(uuid, bytea, bigint, bytea[], bytea), app.totp_use(uuid, bigint), app.totp_off(uuid, bytea), app.reset_seen(), app.identity_find(text, text, text), app.identity_came(text, text, text),
  app.identity_connect(uuid, uuid, text, text, text, boolean, text), app.identity_disconnect(uuid, text, text[], bytea), app.link_find(bytea),
  app.link_accept(bytea, text, text, bytea[]), app.invite_local(bytea, text, text), app.sign_in_invitations(), app.withdraw_invitation(uuid) from public;
grant execute on function app.session_start(uuid, bytea, text, text), app.session_use(bytea, uuid), app.session_of(bytea),
  app.session_prove(uuid, uuid), app.session_end(bytea), app.sessions_end_mine(uuid, bytea), app.sign_in_try(bytea[], int[], int[], bytea, int), app.sign_in_right(bytea[], bytea[]),
  app.local_find(text, uuid), app.password_keys(), app.recovery_codes_new(uuid, bytea[]), app.recovery_code_use(uuid, bytea[], boolean), app.password_set(uuid, text, bytea),
  app.password_rehash(uuid, text, text), app.password_recover(uuid, bytea[], text), app.local_add(uuid, text, bytea[], bytea), app.totp_begin(uuid, bytea),
  app.totp_on(uuid, bytea, bigint, bytea[], bytea), app.totp_use(uuid, bigint), app.totp_off(uuid, bytea), app.reset_seen(), app.identity_find(text, text, text), app.identity_came(text, text, text),
  app.identity_connect(uuid, uuid, text, text, text, boolean, text), app.identity_disconnect(uuid, text, text[], bytea), app.link_find(bytea),
  app.link_accept(bytea, text, text, bytea[]) to ctrack_app;
grant execute on function app.invite_local(bytea, text, text), app.sign_in_invitations(), app.withdraw_invitation(uuid) to ctrack_admin;
