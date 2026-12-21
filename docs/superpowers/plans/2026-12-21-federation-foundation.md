# Cross-instance sharing foundation Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Instances that know and trust each other (signed requests, pinned keys, partnerships with aliases), addresses for people and communities, discovery, and community membership across instances, without any financial data leaving an instance.

**Architecture:** A `/federation/*` server-to-server API on each instance, every request signed with the instance's Ed25519 key (RFC 9421) and verified against the key pinned when the partnership was made. Your own instance acts for you; on the community's instance you are a stand-in user, so the existing community RLS applies. Asynchronous messages go through an outbox delivered by the worker; admin actions by remote admins and lookups are synchronous calls from the API.

**Tech Stack:** .NET 10, PostgreSQL RLS, `BouncyCastle.Cryptography` (Ed25519, pure managed), React web app, Razor Pages admin console, xUnit with two in-memory API hosts.

**Spec:** `docs/superpowers/specs/2026-12-21-federation-foundation-design.md` (read it first; this plan does not repeat its rationale).

## Global Constraints

- Prerequisite: PR #12 (`0008_agent_status.sql`) is merged into `main`; work on branch `feature/federation` from `main`. The migration is `db/migrations/0009_federation.sql`; shipped migrations are never edited.
- Federation is off unless `Federation:Enabled=true`: then no `/federation/*`, no `/.well-known/ctrack-instance`, no outbound calls, and `/api/federation/*` answers 404.
- `Federation:InstanceName` matches `^[a-z0-9-]{2,32}$` and is not `local`; aliases and handles follow the same rule for aliases, `^[a-z0-9._-]{2,32}$` for handles.
- The instance private key lives only in `/data/keys/instance-ed25519.key` (path from `Federation:KeyPath`, default `/data/keys/instance-ed25519.key`), created on first start when enabled. Never in the database, never readable by the admin console.
- Signed components: `@method`, `@target-uri`, `content-digest` (sha-256), `date`, `x-ctrack-actor`, `x-ctrack-nonce`; reject `date` more than 5 minutes off, nonces seen in the last 10 minutes, bodies over 64 KB.
- Fingerprint: first 16 bytes of SHA-256 of the raw public key, upper-case hex in groups of 4 joined by `-`.
- HTTPS only between instances; `http://localhost` allowed only in Development and Testing.
- Outbox backoff: 1 min doubling to a maximum of 6 h; after 7 days a message is `failed`. Inbox de-duplication kept 30 days. Old handles redirect for 90 days.
- Synchronous outbound calls time out after 5 seconds.
- Every new table: RLS enabled, policies, explicit grants, a privacy test. `ctrack_admin` gets nothing on user-level federation data. No logs of notes, payees, amounts; federation logs record partner instance, message type and outcome only.
- Owner of a community is always a local user; stand-ins can be `admin`, `member`, `viewer`.
- Update the affected docs in the same commit as the code.

## Review Focus

- The admin console's user list meets stand-in users (null email, no identities): it must not crash and must list local users only. Test in Task 10.
- A message delivered twice (the receiver processed it but the response was lost, so the worker retries): the second delivery is a no-op that answers 200. Test in Task 6.
- An alias that equals `local`, the own instance name, or a name/alias already visible to that user: rejected with 409 and a clear message. Test in Task 4.
- A partner whose well-known document later shows a different key than the pinned one: requests signed with the new key are refused, and the UI/admin shows "key changed, confirm the new fingerprint". Test in Task 4.
- A handle renamed while an invitation is in flight: the old handle still resolves for 90 days, and the membership is stored by ids so it never breaks. Test in Task 5.

---

### Task 1: Migration 0009 — schema, RLS, grants, stand-in isolation

**Files:**
- Create: `db/migrations/0009_federation.sql`
- Create: `tests/Ctrack.Tests/FederationPrivacyTests.cs`

**Interfaces:**
- Produces (tables, all in schema `app`):
  - `instance_settings(key text pk, value jsonb not null)`; seeded `('federation.user_partnerships', 'true')`.
  - `instances(id uuid pk, name text, url text unique, key_id text, public_key bytea, fingerprint text, pending_public_key bytea, first_seen_at, last_ok_at, last_error_at)`.
  - `partnerships(id uuid pk, instance_id fk, scope text check in ('instance','user'), user_id uuid null fk users, alias text null, status text check in ('pending','active','suspended'), created_at)`; unique `(instance_id, scope, coalesce(user_id, '00000000-0000-0000-0000-000000000000'))`; check `(scope='instance') = (user_id is null)`.
  - `users` gains `kind text not null default 'local' check in ('local','remote')`, `instance_id uuid null fk instances`, `remote_user_id uuid null`, `remote_handle text null`, `handle text null`, `discoverable_by_partners bool not null default false`, `active bool not null default true`; `email` drops not null with check `kind = 'remote' or email is not null`; unique `(instance_id, remote_user_id)` where remote.
  - `communities` gains `handle text`, `discoverable_by_partners bool not null default false`.
  - `handles(handle text pk, user_id uuid null, community_id uuid null, retired_at timestamptz null)`: one namespace; current handles have `retired_at is null`; retired rows resolve for 90 days. Existing users/communities get handles (email local part / name, lower-cased, invalid characters → `-`, deduplicated with `-2`, `-3`…).
  - `community_invites` gains `invitee_instance_id`, `invitee_remote_user_id`, `invitee_handle`; check: exactly one of `email` / `invitee_instance_id` set (drop not null on `email`).
  - `community_members`: trigger refuses `role = 'owner'` for a remote user.
  - `remote_invitations(id uuid pk, user_id, instance_id, remote_invite_id uuid, remote_community_id uuid, community_name, community_handle, role, invited_by_name, expires_at, received_at, answered_at)`.
  - `remote_memberships(user_id, instance_id, remote_community_id, name, handle, role, joined_at, last_synced_at, pk(user_id, instance_id, remote_community_id))`.
  - `federation_outbox(id uuid pk = message id, instance_id, type text, actor_user_id uuid null, payload jsonb, status text check in ('queued','held','delivered','failed') default 'queued', attempts int, next_attempt_at, created_at, delivered_at, last_error text)`.
  - `federation_inbox_seen(message_id uuid pk, instance_id, received_at)`.
- Produces (functions):
  - `app.current_user_is_local() returns boolean`.
  - `app.partnership_covers(p_instance uuid, p_local_user uuid) returns boolean` (security definer): an active `instance` partnership with that instance, or an active `user` partnership by that user, and `federation.user_partnerships` is true for user scope.
  - `app.resolve_instance_name(p_name text) returns uuid` (current user's view): `local`/own name → null with a marker handled by the API; then the user's own partnership aliases, then instance-wide aliases, then instances' own names among partners visible to the user.
  - `app.federation_enqueue(p_instance uuid, p_type text, p_payload jsonb) returns uuid` (security definer, callable by `ctrack_app`): inserts into the outbox, `status = 'held'` if no active partnership covers it.
  - `app.outbox_health() returns table(instance_id uuid, name text, queued bigint, held bigint, failed bigint, last_ok_at timestamptz)` for `ctrack_admin` (instance-scope partners only).
- Stand-in isolation: replace every 0004–0008 helper or policy that grants access to community-shared records through `community_members` (at least `member_role`, `shares_account_with`, `can_view_shared`, `can_edit_shared`, `can_view_product`, `can_edit_product`, `can_use_agent`, `agent_serves_user`, `agent_stats`; grep `community_members` in 0004–0008 for direct policy uses) so they also require `app.current_user_is_local()`. `community_role` keeps returning the role for stand-ins, but only when `users.active` is true.
- Grants: `ctrack_app` — select on `instances` (not `pending_public_key`), `instance_settings`; select/insert/update/delete own user-scope `partnerships` (RLS: `scope='user' and user_id = current_user_id()`), select instance-scope ones; own `remote_invitations`, `remote_memberships` (RLS by user); select/update own `handle`, `discoverable_by_partners` on `users`; execute on the functions above. `ctrack_worker` — select/update `federation_outbox`, `instances`; insert/select/delete `federation_inbox_seen`. `ctrack_admin` — all on `instances` and `instance_settings`; select/insert/update/delete on `partnerships` with RLS `scope = 'instance'`; execute `outbox_health`; nothing else new.

- [ ] **Step 1: Write the failing privacy tests** in `FederationPrivacyTests` (pattern: `PrivacyTests.cs`, a fresh `TestDatabase`, `Q.Exec`/`Q.Scalar` as each role):
  - `Admin_cannot_read_user_partnerships_or_remote_memberships`: as `ctrack_admin`, `select count(*) from app.partnerships where scope='user'` returns 0 rows visible though one exists; selecting `remote_memberships`, `remote_invitations`, `federation_outbox`, `handles` throws `42501`.
  - `User_sees_only_own_partnerships_and_remote_memberships`: Ana and Luka each have one; each sees 1.
  - `Stand_in_sees_no_shared_records`: a stand-in member of a community that shares an account, an entry, a category, a product, a stock batch, a shopping item and an agent: as the stand-in, every one of those tables returns 0 rows, `app.community_role` returns `'member'`.
  - `Remote_user_cannot_be_owner`: inserting a remote member with role `owner` throws.
  - `Inactive_stand_in_has_no_role`: after `active = false`, `community_role` returns null.
  - `Enqueue_is_held_without_partnership`: `federation_enqueue` to an instance with no active partnership yields `status = 'held'`.
  - `Handles_are_one_namespace`: a community cannot take a user's handle (unique violation).

- [ ] **Step 2: Run** `dotnet test ctrack.slnx --filter FederationPrivacyTests` — expected: FAIL (tables missing).

- [ ] **Step 3: Write `0009_federation.sql`** with the tables, functions, helper replacements and grants above. Use explicit function lists for grants (no `on all functions`).

- [ ] **Step 4: Run** `dotnet test ctrack.slnx` — expected: all tests pass, including the existing privacy, inventory and community tests.

- [ ] **Step 5: Commit** `git add db/migrations/0009_federation.sql tests/Ctrack.Tests/FederationPrivacyTests.cs && git commit -m "Federation schema: instances, partnerships, handles, stand-ins, outbox"`

### Task 2: Core — instance key, signatures, addresses

**Files:**
- Create: `src/Ctrack.Core/Federation/InstanceKey.cs`, `HttpSignatures.cs`, `Address.cs`
- Modify: `src/Ctrack.Core/Ctrack.Core.csproj`, `Directory.Packages.props` (add `BouncyCastle.Cryptography` 2.6.x)
- Test: `tests/Ctrack.Tests/FederationCoreTests.cs`

**Interfaces:**
- Produces:
  - `sealed class InstanceKey { string KeyId; byte[] PublicKey; string Fingerprint; static InstanceKey LoadOrCreate(string path); static InstanceKey FromPrivate(byte[] seed); byte[] Sign(byte[] data); static bool Verify(byte[] publicKey, byte[] data, byte[] signature); static string FingerprintOf(byte[] publicKey); }` — file holds the 32-byte seed, created with mode 0600; `KeyId` = first 8 bytes of SHA-256 of the public key, hex.
  - `static class HttpSignatures { void Sign(HttpRequestMessage req, InstanceKey key, string? actor); SignedParts Read(string method, Uri target, IReadOnlyDictionary<string,string> headers, byte[] body); bool Verify(SignedParts parts, byte[] publicKey, DateTimeOffset now, out string error); }` with `record SignedParts(string KeyId, byte[] Signature, string SignatureBase, DateTimeOffset Date, string Nonce, string? Actor)`. `Sign` sets `Date`, `X-Ctrack-Nonce` (16 random bytes, base64url), `X-Ctrack-Actor` (if any), `Content-Digest: sha-256=:<b64>:`, `Signature-Input: sig1=("@method" "@target-uri" "content-digest" "date" "x-ctrack-actor" "x-ctrack-nonce");keyid="<id>";alg="ed25519";created=<unix>` and `Signature: sig1=:<b64>:`, with the signature base built as RFC 9421 §2.5.
  - `readonly record struct Address(string Instance, string Handle) { static bool TryParse(string s, out Address a); override string ToString(); }` — accepts `/name/handle` only.

- [ ] **Step 1: Write failing tests**: `Signed_request_verifies`; `Tampered_body_fails` (error contains "digest"); `Old_date_fails` (now + 6 min → error contains "date"); `Wrong_key_fails`; `Key_file_is_created_once_and_reloaded` (same `PublicKey` on second load, file length 32); `Fingerprint_format` (`^([0-9A-F]{4}-){7}[0-9A-F]{4}$`); `Address_parsing` (`/local/janez` ok, `/ins123/kotnik-family` ok, `janez`, `/a/b/c`, `/A/b`, `/local/` rejected).
- [ ] **Step 2: Run** `dotnet test --filter FederationCoreTests` — expected: FAIL (types missing).
- [ ] **Step 3: Implement** the three files.
- [ ] **Step 4: Run** the same — expected: PASS.
- [ ] **Step 5: Commit** "Federation core: instance key, HTTP message signatures, addresses".

### Task 3: API plumbing — options, well-known, verification, outbound client, two-instance test harness

**Files:**
- Create: `src/Ctrack.Api/Federation/FederationOptions.cs`, `FederationAuth.cs`, `FederationClient.cs`, `FederationEndpoints.cs`
- Modify: `src/Ctrack.Api/Program.cs`, `src/Ctrack.Api/Endpoints.cs`
- Modify: `tests/Ctrack.Tests/HttpTestSupport.cs` (ApiFactory takes extra config and a replaceable federation `HttpMessageHandler`)
- Create: `tests/Ctrack.Tests/FederationTestSupport.cs`, `tests/Ctrack.Tests/FederationHttpTests.cs`

**Interfaces:**
- Consumes: Task 1 tables, Task 2 types.
- Produces:
  - `sealed class FederationOptions { bool Enabled; string InstanceName; string PublicUrl; string KeyPath = "/data/keys/instance-ed25519.key"; }` bound from `Federation`; validated at startup when enabled.
  - `GET /.well-known/ctrack-instance` → `{ name, url, protocol: 1, keys: [{ id, alg: "ed25519", publicKey: base64 }] }`.
  - `app.MapGroup("/federation")` with endpoint filter `FederationAuth` that reads the signature, finds `instances` by `key_id`, verifies, checks the nonce against an in-memory cache (10 min) and that the instance has an active partnership from this side (`app.partnership_covers` with any user, or instance scope), then puts `FederationCaller(Guid InstanceId, string? ActorHandle, Guid? ActorRemoteUserId)` in `HttpContext.Items`. Exceptions: `POST /federation/hello` only needs a valid signature from the key in the body's well-known URL. Failures → 401 with a short reason; no body logging.
  - `sealed class FederationClient(HttpClient http, InstanceKey key, FederationOptions o)`: `Task<WellKnown> FetchWellKnownAsync(string url, CancellationToken ct)`; `Task<HttpResponseMessage> SendAsync(Guid instanceId, string url, HttpMethod m, object? body, string? actorHandle, Guid? actorUserId, CancellationToken ct)` (5 s timeout; sets `X-Ctrack-Actor` to `handle` and `X-Ctrack-Actor-Id` to the user id, both signed — add `x-ctrack-actor-id` to the covered components in Task 2's list if not already).
  - Test harness `TwoInstances : IAsyncDisposable` with `ApiFactory A, B`, names `ins-a`, `ins-b`, URLs `http://ins-a.test`, `http://ins-b.test`, and a routing handler that sends `ins-a.test` requests to `A.Server.CreateHandler()` and vice versa; helper `Task ConnectAsync(scope)` that creates mutual partnerships through the real endpoints (available after Task 4).

- [ ] **Step 1: Write failing tests** in `FederationHttpTests`: `Disabled_instance_hides_federation` (well-known and `/federation/hello` → 404 when `Federation:Enabled` is false); `Well_known_publishes_name_and_key`; `Unsigned_request_is_refused` (401); `Signed_request_from_stranger_is_refused` (valid signature, no partnership → 401 "not a partner"); `Replayed_nonce_is_refused`.
- [ ] **Step 2: Run** `dotnet test --filter FederationHttpTests` — FAIL.
- [ ] **Step 3: Implement** options, well-known, `FederationAuth`, `FederationClient` (named `HttpClient` "federation"), harness.
- [ ] **Step 4: Run** — PASS; full `dotnet test ctrack.slnx` still passes.
- [ ] **Step 5: Commit** "Federation API plumbing: well-known, signed request verification, outbound client".

### Task 4: Partnerships and aliases

**Files:**
- Create: `src/Ctrack.Api/Federation/PartnershipEndpoints.cs`
- Create: `src/Ctrack.Worker/FederationJobs.cs` (job `federation.fetch_instance`)
- Modify: `src/Ctrack.Worker/Program.cs` (mount key read-only path option, register client and job)
- Test: `tests/Ctrack.Tests/FederationHttpTests.cs`

**Interfaces:**
- Consumes: `FederationClient`, `app.instances`, `app.partnerships`, `app.resolve_instance_name`.
- Produces:
  - `POST /federation/hello` body `{ url }`: records/updates the sender in `instances` (never overwrites a pinned `public_key`: a different key goes to `pending_public_key`), returns `{ name, partnered: bool }`.
  - `GET /api/federation/connections` → `{ instance: { name, fingerprint, enabled }, userPartnershipsAllowed, partnerships: [{ id, scope, name, alias, url, fingerprint, status, keyChanged }] }` (own user ones plus instance-wide ones, read-only).
  - `POST /api/federation/connections/preview` `{ url }` → `{ name, url, fingerprint, conflict: bool, coveredByInstance: bool }` (fetch well-known synchronously).
  - `POST /api/federation/connections` `{ url, alias?, fingerprint }` → creates user-scope partnership; 409 when the fingerprint no longer matches, the name/alias conflicts, or user partnerships are disabled; 409 "already connected for everyone" when an active instance-scope partnership exists. Sends hello. Status `active` at once if the other side answered `partnered: true`, else `pending`.
  - `PUT /api/federation/connections/{id}` `{ alias }`, `DELETE /api/federation/connections/{id}`, `POST /api/federation/connections/{id}/accept-key` (moves `pending_public_key` to `public_key` after the user re-confirms the fingerprint; user scope only; instance scope via admin).
  - Activation: whenever a hello arrives or a partnership is added, pending partnerships with that instance become `active` if the other side reports `partnered: true` (stored from hello responses) — implement as `app.instances.peer_partnered bool` set from hello responses (add to 0009 if Task 1 is not committed yet, else `0010`; prefer adding to 0009 before the branch is merged).
  - Worker job `federation.fetch_instance` payload `{ url }`: fetch well-known, upsert `instances` (pending key handling as above), send hello as the instance (no actor).

- [ ] **Step 1: Write failing tests**: `Personal_connection_is_pending_until_the_other_side_connects`; `Personal_connection_is_active_at_once_when_other_side_connected_everyone`; `Cannot_add_personal_connection_when_instance_wide_exists`; `Alias_conflicts_are_rejected` (`local`, own instance name, an existing alias → 409); `User_partnerships_can_be_disabled` (setting false → 409 on add, existing ones report `suspended` in the list); `Changed_key_is_not_trusted_until_confirmed` (B rotates its key: A refuses B's requests, list shows `keyChanged: true`; after accept-key requests work).
- [ ] **Step 2: Run** — FAIL.
- [ ] **Step 3: Implement** endpoints, activation, worker job.
- [ ] **Step 4: Run** — PASS.
- [ ] **Step 5: Commit** "Federation partnerships: personal connections, aliases, key pinning".

### Task 5: Handles, addresses and directory lookup

**Files:**
- Create: `src/Ctrack.Api/Federation/DirectoryEndpoints.cs`
- Modify: `src/Ctrack.Api/CommunityEndpoints.cs` (community handle + discoverable in create/update and list)
- Test: `tests/Ctrack.Tests/FederationHttpTests.cs`

**Interfaces:**
- Produces:
  - `PUT /api/me/handle` `{ handle }` (409 if taken; old handle retired, resolves 90 days); `PUT /api/me/discoverable` `{ value }`; `/api/me` includes `handle`, `address` (`/local/<handle>`), `discoverable`.
  - Community create/update accept `handle`, `discoverable`; list returns `address`.
  - `GET /federation/directory/{handle}` → `{ kind: "user"|"community", handle, name, remoteId, members? }` or 404; a user is returned only if discoverable; a community is returned by exact handle always (so admins can invite by address); retired handles answer with the current one.
  - `GET /federation/directory?q=` → up to 20 discoverable users and communities whose handle starts with `q` (min 2 chars), visible only within the partnership scope (user-scope partnership by Ana: only Ana and communities she owns/administers).
  - `GET /api/federation/resolve?address=/alias/handle` and `GET /api/federation/search?q=&instance=<alias>` (instance omitted = all partners visible to the user, in parallel, partial results with `unreachable: [names]`). `/local/...` resolves locally without network.

- [ ] **Step 1: Write failing tests**: `Undiscoverable_user_is_not_found_but_community_is_by_exact_handle`; `Search_returns_only_discoverable_and_in_scope`; `Renamed_handle_still_resolves`; `Local_address_resolves_without_network`; `Unreachable_partner_is_reported_not_fatal`.
- [ ] **Step 2: Run** — FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** — PASS.
- [ ] **Step 5: Commit** "Federation handles, addresses and directory".

### Task 6: Outbox delivery and inbox

**Files:**
- Create: `src/Ctrack.Worker/FederationDelivery.cs` (`BackgroundService` plus a public `DeliverDueAsync`)
- Create: `src/Ctrack.Api/Federation/InboxEndpoints.cs` (`POST /federation/inbox` dispatcher)
- Test: `tests/Ctrack.Tests/FederationHttpTests.cs`

**Interfaces:**
- Produces:
  - Envelope `{ id: uuid, type: string, payload: object }` posted to `POST /federation/inbox`, signed with the actor when there is one.
  - `IFederationMessageHandler { string Type; Task<IResult> HandleAsync(FederationCaller caller, JsonElement payload, Db db, CancellationToken ct) }`, registered by type; unknown type → 400.
  - Inbox: insert into `federation_inbox_seen` first; a duplicate id returns 200 without running the handler.
  - `sealed class FederationDelivery { Task<int> DeliverDueAsync(CancellationToken ct) }`: delivers `queued` messages whose `next_attempt_at <= now()`, re-checks coverage (→ `held` if none), 2xx → `delivered`, 4xx other than 401/429 → `failed`, other → backoff per Global Constraints, `failed` after 7 days. Held messages return to `queued` when coverage returns (checked each pass).

- [ ] **Step 1: Write failing tests**: `Duplicate_message_is_processed_once` (deliver, then reset to queued and deliver again: handler effect once, both 200); `Offline_partner_is_retried_with_backoff` (routing handler returns 503: `attempts = 1`, `next_attempt_at` ≈ now + 1 min; then online: delivered); `Message_without_partnership_is_held_then_sent`.
- [ ] **Step 2: Run** — FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** — PASS.
- [ ] **Step 5: Commit** "Federation outbox delivery and inbox de-duplication".

### Task 7: Invitations and membership across instances

**Files:**
- Create: `src/Ctrack.Api/Federation/MembershipMessages.cs` (handlers), modify `src/Ctrack.Api/CommunityEndpoints.cs`
- Test: `tests/Ctrack.Tests/FederationMembershipTests.cs`

**Interfaces:**
- Consumes: Task 5 resolve, Task 6 envelope/handlers, `app.federation_enqueue`.
- Produces (message types and payloads, ids are the sender's uuids):
  - `invite` `{ inviteId, communityId, communityName, communityHandle, role, invitedByName, expiresAt, inviteeRemoteUserId }` → row in invitee's `remote_invitations`.
  - `invite.accept` / `invite.decline` `{ inviteId }` (actor = invitee) → on accept: find/create stand-in (`kind='remote'`, `instance_id`, `remote_user_id`, `remote_handle`, `display_name`), insert member with the invited role, mark invite accepted, then enqueue `member.joined` back `{ communityId, role, name, handle }` → invitee's `remote_memberships` row.
  - `member.role` `{ communityId, role }`, `member.removed` `{ communityId }`, `member.leave` `{ communityId }` (actor = leaver), `community.updated` `{ communityId, name, handle }`, `community.deleted` `{ communityId }`.
  - `GET /federation/communities/{id}/membership` (actor) → `{ role, name, handle }` or 404.
  - API: `POST /api/communities/{id}/invites` accepts `{ address, role }` as well as `{ email, role }`; `GET /api/invitations` includes remote ones with `remote: true, instance: <name or alias>`; accept/decline of a remote one enqueues the answer; `GET /api/communities` includes remote memberships with `address`, `instance`, `remote: true`, `pending: [message types waiting]`; `POST /api/communities/remote/{instanceId}/{communityId}/refresh`; `DELETE /api/communities/remote/{instanceId}/{communityId}` = leave.

- [ ] **Step 1: Write failing tests** (TwoInstances, connected instance-wide): `Invite_by_address_round_trip` (Ana on A invites `/ins-b/janez`; Janez sees it; accepts; A has a stand-in member with role member; Janez's list shows the community with address `/ins-a/home`); `Decline_removes_invitation_on_both_sides`; `Role_change_and_removal_reach_the_member`; `Leave_removes_stand_in_membership`; `Community_rename_updates_member_cache`; `No_financial_fields_in_any_message` (capture every envelope in the routing handler; assert none contains keys `amount`, `amountMinor`, `payee`, `note`, `balance`).
- [ ] **Step 2: Run** — FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** — PASS.
- [ ] **Step 5: Commit** "Community invitations and membership across instances".

### Task 8: Remote admins

**Files:**
- Create: `src/Ctrack.Api/Federation/RemoteAdminEndpoints.cs`
- Test: `tests/Ctrack.Tests/FederationMembershipTests.cs`

**Interfaces:**
- Produces:
  - Synchronous `POST /federation/communities/{id}/admin` body `{ action: "invite"|"member.role"|"member.remove"|"invite.cancel", ... }` executed with `app.user_id` = the actor's stand-in; existing role rules decide (403 otherwise). `invite` takes `{ email }` or `{ address, role }`; a remote address on a third instance requires `app.partnership_covers(C, community owner)` on this instance, else 409 "this community's instance is not connected to <name>".
  - API for the remote admin's browser: `POST /api/communities/remote/{instanceId}/{communityId}/invites`, `PUT …/members/{remoteMemberId}` `{ role }`, `DELETE …/members/{remoteMemberId}`, `DELETE …/invites/{inviteId}`, `GET …/members` (list: name, address, role) — forwarded synchronously; 503 "ins-a is not reachable" when offline.

- [ ] **Step 1: Write failing tests** (three instances where needed: extend harness to `ThreeInstances`): `Remote_admin_invites_and_removes`; `Remote_member_cannot_admin` (403); `Remote_admin_cannot_change_owner` (403); `Invite_to_third_instance_requires_community_instance_partnership` (409, then works after A–C connected); `Remote_admin_gets_clear_error_when_offline` (503).
- [ ] **Step 2: Run** — FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** — PASS.
- [ ] **Step 5: Commit** "Remote community admins".

### Task 9: Withdrawn trust

**Files:**
- Modify: `src/Ctrack.Api/Federation/FederationAuth.cs`, `PartnershipEndpoints.cs`, `db/migrations/0009_federation.sql` (trigger on `partnerships`/`instance_settings` that sets `users.active` for stand-ins of that instance from `partnership_covers`) — or `0010_…` if 0009 is already merged
- Test: `tests/Ctrack.Tests/FederationMembershipTests.cs`

**Interfaces:**
- Produces: suspending/removing a partnership, disabling user partnerships, or the covering user leaving makes the affected stand-ins `active = false` (no role, no access), holds their outbox messages, and the federation endpoints answer 403 `{ reason: "not accepting requests from this instance" }`; the member's instance shows that reason on the community card (`unavailableReason`). Restoring coverage reactivates everything. Nothing is deleted.

- [ ] **Step 1: Write failing tests**: `Suspended_partnership_makes_membership_inactive_and_restores`; `Disabling_user_partnerships_deactivates_their_members`; `Removal_keeps_rows`.
- [ ] **Step 2: Run** — FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** — PASS.
- [ ] **Step 5: Commit** "Withdrawn trust deactivates remote memberships without losing data".

### Task 10: Admin console — Federation page

**Files:**
- Create: `src/Ctrack.Admin/Pages/Federation.cshtml`, `Federation.cshtml.cs`
- Modify: `src/Ctrack.Admin/AdminData.cs` (new methods; `UsersAsync` filters `kind = 'local'`), `Pages/Shared/_Layout.cshtml` (nav link)
- Test: `tests/Ctrack.Tests/AdminHttpTests.cs`

**Interfaces:**
- Produces: `AdminData.InstancePartnershipsAsync()`, `SuggestionsAsync()` (instances that said hello without an instance-scope partnership here), `AddInstancePartnershipAsync(string url, string? alias)` (enqueues `federation.fetch_instance`; partnership row `pending` until fetched, then the page asks to confirm the fingerprint), `ConfirmAsync(Guid id, string fingerprint)`, `SetAliasAsync`, `SuspendAsync`, `RemoveAsync`, `SetUserPartnershipsAllowedAsync(bool)`, `OutboxHealthAsync()`. The page shows the instance name and fingerprint (read from the public key file's `.pub` companion written by the API — `InstanceKey.LoadOrCreate` also writes `<path>.pub`; mount only the `.pub` read-only into the admin container).

- [ ] **Step 1: Write failing tests**: `Admin_user_list_ignores_stand_ins` (a remote user with null email exists: page loads 200, shows no remote row); `Admin_adds_instance_partnership_and_confirms_fingerprint`; `Admin_switches_off_user_partnerships`; `Admin_sees_no_personal_partnerships` (page HTML has none of a user's alias).
- [ ] **Step 2: Run** — FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** — PASS.
- [ ] **Step 5: Commit** "Admin console: federation partnerships and delivery health".

### Task 11: Web app — Connections page and communities across instances

**Files:**
- Create: `web/src/pages/Connections.tsx`
- Modify: `web/src/api.ts` (types `Connection`, `ConnectionsInfo`, `DirectoryEntry`, extend `Community`, `Invitation`, `Me`), `web/src/App.tsx` (route `/connections`, nav link), `web/src/pages/Communities.tsx`
- Test: `web/e2e/smoke.spec.ts` (only the non-federated parts: handle and discoverable switch, since e2e runs one instance)

**Interfaces:**
- Consumes: endpoints from Tasks 4, 5, 7, 8.
- Produces:
  - Connections page: "Your address" (`/local/<handle>`, edit), "Let people on connected instances find me" switch; "Connected for everyone" (read-only); "Your connections" (address/name, alias, fingerprint, status chip pending/active/suspended/key changed, rename alias, remove); "Connect an instance" (URL → preview with name and fingerprint and "Compare this fingerprint with the other instance's admin or owner" → alias field shown when `conflict` → Connect). Hidden form with an explanation when `userPartnershipsAllowed` is false.
  - Communities page: each card shows its address; remote cards show "on <instance>", role, `pending` chips ("waiting for <instance>"), `unavailableReason`; invite field accepts an email or an address with live resolve (shows the name found); search box across partners with partial results and "<name> not reachable"; remote admins get the same member/invite controls through the remote endpoints.
- [ ] **Step 1: Extend the e2e smoke test**: on `/connections`, set handle `carol-x`, expect `/local/carol-x`; toggle the switch; reload; state kept.
- [ ] **Step 2: Run** `npm run build` (must pass) — the e2e runs in CI.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** `npm run build` — PASS; push and check the CI `e2e` job passes.
- [ ] **Step 5: Commit** "Web: connections page and communities across instances".

### Task 12: Deployment and docs

**Files:**
- Modify: `deploy/docker-compose.yml` (API and worker mount the keys volume, worker read-only; admin mounts only `instance-ed25519.key.pub`; worker on a network with egress; `Federation__*` env vars from `.env`), `deploy/.env.example` (`CTRACK_FEDERATION_ENABLED=false`, `CTRACK_INSTANCE_NAME=`, `CTRACK_PUBLIC_URL=`), `deploy/Caddyfile` (`/federation/*` and `/.well-known/ctrack-instance` to the API; `form-action` unchanged)
- Create: `docs/federation.md`, `docs/decisions/0010-federation.md`
- Modify: `docs/README.md`, `docs/sharing.md`, `docs/security-privacy.md` (roles, threat model rows: compromised partner, key change, replay), `docs/data-model.md`, `docs/admin.md`, `docs/install.md` (enabling federation, choosing the name), `docs/deployment.md`, `docs/testing.md`, `docs/CHANGELOG.md`

- [ ] **Step 1:** Validate compose with `docker compose -f deploy/docker-compose.yml config` (expected: no errors) and Caddyfile with `docker run --rm -v $PWD/deploy:/etc/caddy caddy:2 caddy validate --config /etc/caddy/Caddyfile` (expected: "Valid configuration").
- [ ] **Step 2:** Write the docs (federation.md: concepts, addresses, connecting, scope rules, messages table, withdrawal, operations; ADR 0010: approach A vs B vs C from the spec).
- [ ] **Step 3:** Full `dotnet test ctrack.slnx` and `cd web && npm run build` — PASS.
- [ ] **Step 4: Commit** "Federation: deployment and docs"; open the PR; CI green.
