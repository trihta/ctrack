-- The key to one's bank on one's own computer instead of on the server (docs/bank-plugin.md, "On one's own computer"). The program there,
-- ctrack-bank, fetches questions and answers them; the server never gets a key and nothing listens at home.

-- One computer per person. First a code to pair with, then the program's token; only their hashes. ctrack_admin: nothing but sums (agent_builds).
create table app.bank_agents (
  user_id         uuid primary key default app.current_user_id() references app.users (id) on delete cascade,
  code_hash       bytea unique,
  code_expires_at timestamptz,
  token_hash      bytea unique check (octet_length(token_hash) = 32),
  name            text constraint bank_agents_name_length check (length(name) <= 100),
  version         text constraint bank_agents_version_length check (length(version) <= 40),
  ready           boolean not null default false,       -- the application at the bank service is set up
  paired_at       timestamptz,
  last_seen_at    timestamptz,
  created_at      timestamptz not null default now()
);

-- A question and its answer, for as long as somebody waits for it. The answer holds what the bank said, so it is deleted when it is read.
create table app.bank_questions (
  id          uuid primary key default gen_random_uuid(),
  user_id     uuid not null default app.current_user_id() references app.users (id) on delete cascade,
  what        text not null check (what in ('status', 'application', 'banks', 'start', 'finish', 'read', 'forget')),
  body        jsonb not null constraint bank_questions_body_length check (length(body::text) <= 16000),
  asked_at    timestamptz not null default now(),
  taken_at    timestamptz,
  status      int,
  answer      text constraint bank_questions_answer_length check (octet_length(answer) <= 20000000)
);
create index bank_questions_waiting_idx on app.bank_questions (user_id, asked_at) where taken_at is null;

alter table app.bank_agents enable row level security;
alter table app.bank_questions enable row level security;
create policy bank_agents_own on app.bank_agents to ctrack_app using (user_id = app.current_user_id()) with check (user_id = app.current_user_id());
create policy bank_agents_worker on app.bank_agents for select to ctrack_worker using (user_id = app.current_user_id());
create policy bank_questions_own on app.bank_questions to ctrack_app, ctrack_worker using (user_id = app.current_user_id()) with check (user_id = app.current_user_id());
grant select (user_id, code_expires_at, name, version, ready, paired_at, last_seen_at), insert (code_hash, code_expires_at, name), update (ready), delete on app.bank_agents to ctrack_app;
grant select (user_id, paired_at, last_seen_at) on app.bank_agents to ctrack_worker;
grant select, insert (what, body), delete on app.bank_questions to ctrack_app, ctrack_worker;

-- ---------- the program's side: it is not a user, these functions check its token instead ----------
create function app.bank_agent_pair(p_code bytea, p_token bytea, p_name text) returns boolean
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  update app.bank_agents a set token_hash = p_token, code_hash = null, code_expires_at = null, paired_at = now(), name = coalesce(nullif(trim(a.name), ''), left(nullif(trim(p_name), ''), 100), 'Computer')
  where a.code_hash = p_code and a.code_expires_at > now() and a.token_hash is null and exists (select 1 from app.users u where u.id = a.user_id and u.status = 'active');
  return found;
end
$$;

-- Whose program this is; active is false for an account that is switched off, which can end again. No row: disconnected for good.
-- What waited for the computer is read as soon as it is back.
create function app.bank_agent_seen(p_token bytea, p_version text) returns table (r_user uuid, r_active boolean)
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  me uuid;
  ok boolean;
begin
  update app.bank_agents a set last_seen_at = now(), version = coalesce(p_version, a.version) where a.token_hash = p_token returning a.user_id into me;
  if me is null then return; end if;
  select u.status = 'active' into ok from app.users u where u.id = me;
  if ok then update app.integration_connections c set next_sync_at = now(), last_error = null where c.user_id = me and c.last_error = 'away' and c.next_sync_at is not null; end if;
  delete from app.bank_questions q where q.asked_at < now() - interval '15 minutes';
  return query select me, ok;
end
$$;

create function app.bank_agent_next(p_token bytea) returns table (r_id uuid, r_what text, r_body text)
language sql security definer set search_path = app, pg_temp as $$
  update app.bank_questions q set taken_at = now()
  where q.id = (select w.id from app.bank_questions w join app.bank_agents a on a.user_id = w.user_id join app.users u on u.id = a.user_id and u.status = 'active'
                where a.token_hash = p_token and w.taken_at is null and w.asked_at > now() - interval '5 minutes' order by w.asked_at for update of w skip locked limit 1)
  returning q.id, q.what, q.body::text
$$;

create function app.bank_agent_answer(p_token bytea, p_id uuid, p_status int, p_answer text) returns boolean
language plpgsql security definer set search_path = app, pg_temp as $$
begin
  update app.bank_questions q set status = p_status, answer = p_answer from app.bank_agents a
  where q.id = p_id and q.user_id = a.user_id and a.token_hash = p_token and q.taken_at is not null and q.status is null;
  return found;
end
$$;
revoke all on function app.bank_agent_pair(bytea, bytea, text), app.bank_agent_seen(bytea, text), app.bank_agent_next(bytea), app.bank_agent_answer(bytea, uuid, int, text) from public;
grant execute on function app.bank_agent_pair(bytea, bytea, text), app.bank_agent_seen(bytea, text), app.bank_agent_next(bytea), app.bank_agent_answer(bytea, uuid, int, text) to ctrack_app;

-- One place for a key, not two.
create function app.one_bank_key() returns trigger language plpgsql security definer set search_path = app, pg_temp as $$
begin
  if exists (select 1 from app.bank_boxes where user_id = new.user_id) and tg_table_name = 'bank_agents' or exists (select 1 from app.bank_agents where user_id = new.user_id) and tg_table_name = 'bank_boxes' then
    raise exception 'there is a bank connection already' using errcode = '23505';
  end if;
  return new;
end
$$;
create trigger one_bank_key before insert on app.bank_boxes for each row execute function app.one_bank_key();
create trigger one_bank_key before insert on app.bank_agents for each row execute function app.one_bank_key();

-- As in 0032, with the new program.
create or replace function app.agent_builds() returns table (r_agent text, r_version text, r_computers bigint)
language sql stable security definer set search_path = app, pg_temp as $$
  -- What a program calls itself is its own text: anything that doesn't look like a version is not shown.
  select a.agent, case when a.version ~ '^(dev|[0-9]{1,6}([.][0-9]{1,6}){0,3})$' then a.version end, count(*)
  from (select 'ocr-agent' as agent, version, last_seen_at as seen from app.ocr_agents where revoked_at is null
        union all
        select 'backup-agent', version, last_heartbeat_at from app.backup_agents where revoked_at is null
        union all
        select 'bank-agent', version, last_seen_at from app.bank_agents where token_hash is not null) a
  where a.seen > now() - interval '30 days'
  group by 1, 2
$$;
