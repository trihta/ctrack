-- Fixes from the code and security review of 2026-12-21 (CODE_REVIEW.md).
--
-- F-01  Email addresses are trusted only when the identity provider vouches for them, and an email never
--       links a new sign-in to an existing account. Before, an unverified Entra email could create a user
--       row that a later, verified Google sign-in with the same email would be linked to (account takeover),
--       and an unverified email could accept invitations and be added to accounts.
-- F-02  A community viewer can no longer attach an account to that community.
-- F-03  Disabled users are refused on every request (API middleware) and their receipt agents stop working.
-- F-04  Receipt photos can be deleted by the uploader and are purged automatically (retention).

-- ---------- F-01: verified emails, no linking by email ----------
alter table app.users add column email_verified boolean not null default false;
-- Accounts created through Google so far had a verified email (sign-in required email_verified for linking).
update app.users u set email_verified = true
where exists (select 1 from app.user_identities i where i.user_id = u.id and i.provider = 'google');

-- Maps an identity-provider login to a ctrack user, creating one on first sign-in. Every identity gets
-- its own user: accounts are never merged by email (a provider's email claim is not proof of identity
-- for another provider's account). p_email_verified records whether the provider vouched for the email.
create or replace function app.resolve_user(p_provider text, p_subject text, p_email text, p_name text, p_email_verified boolean)
returns uuid
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  uid uuid;
begin
  select user_id into uid from app.user_identities where provider = p_provider and subject = p_subject;
  if uid is null then
    insert into app.users (email, display_name, email_verified)
    values (p_email, coalesce(p_name, ''), coalesce(p_email_verified, false))
    returning id into uid;
    insert into app.user_identities (provider, subject, user_id) values (p_provider, p_subject, uid);
  elsif p_email_verified then
    -- Keep a verified address current (people change their Google address).
    update app.users set email = p_email, email_verified = true where id = uid;
  end if;
  if (select status from app.users where id = uid) <> 'active' then
    raise exception 'user is disabled' using errcode = '28000';
  end if;
  update app.users set last_seen_at = now() where id = uid;
  return uid;
end
$$;

-- Adding someone to an account by email: only verified addresses, and never a guess between two accounts.
create or replace function app.find_user_by_email(p_email text) returns uuid
language plpgsql stable security definer set search_path = app, pg_temp as $$
declare
  ids uuid[];
begin
  select array_agg(id) into ids from app.users
  where lower(email) = lower(p_email) and email_verified and status = 'active';
  if coalesce(array_length(ids, 1), 0) > 1 then
    raise exception 'several ctrack accounts use this email; ask the person which one to add'
      using errcode = '22023';
  end if;
  return ids[1];
end
$$;

-- Email invitations (community invites) match only a verified address.
create or replace function app.my_email() returns text
language sql stable security definer set search_path = app, pg_temp as $$
  select email from app.users where id = app.current_user_id() and email_verified
$$;

-- ---------- F-02: viewers cannot share accounts with a community ----------
alter policy accounts_update on app.accounts
  using (app.member_role(id) in ('owner', 'manager'))
  with check (app.member_role(id) in ('owner', 'manager')
              and (community_id is null or app.community_role(community_id) in ('owner', 'admin', 'member')));

-- ---------- F-03: disabled users ----------
-- Checked by the API on every signed-in request.
create function app.session_user_active(p_user uuid) returns boolean
language sql stable security definer set search_path = app, pg_temp as $$
  select exists (select 1 from app.users where id = p_user and status = 'active')
$$;

-- An agent works only while its owner is active.
create or replace function app.agent_authenticate(p_token_hash bytea, p_version text) returns uuid
language sql security definer set search_path = app, pg_temp as $$
  update app.ocr_agents a set last_seen_at = now(), version = coalesce(p_version, a.version)
  where a.token_hash = p_token_hash and a.revoked_at is null
    and exists (select 1 from app.users u where u.id = a.owner_id and u.status = 'active')
  returning a.id
$$;

-- ---------- F-04: receipt photo retention ----------
alter table app.receipt_scans alter column image drop not null;
alter table app.receipt_scans add column image_purged_at timestamptz;
alter table app.receipt_scans add constraint receipt_scans_image_or_purged
  check (image is not null or image_purged_at is not null);

-- Run by the worker: photos of applied scans are removed after p_keep_applied_days (the receipt, its lines
-- and the entry stay); scans never applied are deleted after p_keep_unapplied_days.
create function app.purge_receipt_scans(p_keep_applied_days int, p_keep_unapplied_days int)
returns table (photos_purged int, scans_deleted int)
language plpgsql security definer set search_path = app, pg_temp as $$
declare
  n_purged int;
  n_deleted int;
begin
  update app.receipt_scans set image = null, image_purged_at = now()
  where status = 'applied' and image is not null
    and applied_at < now() - make_interval(days => greatest(p_keep_applied_days, 0));
  get diagnostics n_purged = row_count;

  delete from app.receipt_scans
  where status <> 'applied' and created_at < now() - make_interval(days => greatest(p_keep_unapplied_days, 1));
  get diagnostics n_deleted = row_count;

  return query select n_purged, n_deleted;
end
$$;

revoke execute on function app.session_user_active(uuid), app.purge_receipt_scans(int, int) from public;
grant execute on function app.session_user_active(uuid) to ctrack_app;
grant execute on function app.purge_receipt_scans(int, int) to ctrack_worker;
grant select (image_purged_at) on app.receipt_scans to ctrack_worker;
-- ctrack_admin: nothing.
