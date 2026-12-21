# Cross-instance sharing: the foundation

Date: 2026-12-21 · Status: draft for approval (questions answered 2026-12-21: remote admins yes, remote owner no; no person named when connecting)

## Intent

People should be able to keep their data on an instance they control (their own server, a family server) and still share a community with people on other instances. This should work for a few independent servers run by friends and also for a large distributed network. This step builds the **foundation only**: instances know and trust each other, people and communities have addresses across instances, and people on partner instances can be found and invited into a community. Sharing accounts, entries, pantry, inventory or receipt agents across instances is the next step and builds on this. A global address book comes after that.

## Decisions taken

- **Where data lives:** each record stays on the instance of the person who created it. A community lives on the instance of its creator (owner). Its home instance keeps the community, its members, their roles and which instance each member is on. Shared views (next step) are put together by asking the members' instances.
- **How instances talk (approach A):** a server-to-server API on each instance. Every request is signed with the sending instance's Ed25519 key (HTTP Message Signatures, RFC 9421). You only ever sign in to your own instance, and it acts for you towards other instances. On another instance you appear as a stand-in member, so the existing community roles and row-level security apply to you.
- **Addresses:** the user's own instance is `/local`. Everything else is `/<name>`:
  - `/local/janez`, `/local/communityx`: a user and a community on my instance.
  - `/ins123/janez`: the same user as seen from another instance, where `ins123` is the instance's own name.
  - A partner keeps its own name by default; when two partners have the same name (or the user just wants to), the partnership gets an alias, e.g. `/ins123a`. Aliases are labels only: every instance is identified by its key.
- **Partnerships:** an admin can add a partnership for the whole instance; a user can add one for themselves only. An admin setting can turn off user partnerships, so only admins can add them.
- **Address book (later):** listing is opt-in, per instance and per user. It holds only names, instance addresses and public keys.
- **Scope now:** option 1 = the foundation. Cross-instance accounts and entries come next.

## Approaches considered

- **A. Own server-to-server API, signed requests, your instance speaks for you (chosen).** Fits "data stays with its owner" and keeps PostgreSQL RLS as the final check on every instance. Cost: we own the protocol; an instance must trust its partner about who that partner's users are (that is what a partnership means).
- **B. ActivityPub.** Ready-made keys and addressing, but built around delivering posts to inboxes; assembling a private ledger view on request fits it badly.
- **C. Users sign in to each partner instance (instances as OIDC providers for each other).** Less server-to-server trust, but sessions on many servers and views stitched in the browser; your own instance no longer holds and protects your view.

## Goals

1. Every instance has a name and an Ed25519 key pair, and publishes them.
2. Admins add, view, suspend and remove instance-wide partnerships (admin console); users do the same for their own partnerships (web app), unless the admin has disabled user partnerships.
3. Aliases resolve name conflicts; addresses like `/local/x` and `/alias/x` work in the UI and the API.
4. Users and communities have a handle, unique on their instance.
5. A user can look up people and communities on partner instances by handle (exact lookup and prefix search, opt-in visibility).
6. A community owner or admin (local or remote) can invite a person on a partner instance by address; the invitation appears on that person's own instance; accepting makes them a member (stand-in on the community's instance). Members can leave, admins can remove them, roles can change.
7. A user sees all communities they belong to, local and remote, on the Communities page, with the instance shown.
8. Everything works when a partner is offline: messages are queued and retried; the UI says what is waiting.

## Non-goals (this step)

- Sharing accounts, entries, categories, inventory, pantry, shopping list or receipt agents across instances.
- The global address book service.
- Moving a community to another instance.
- End-to-end encryption across instances (phase 2 encryption must remain possible: see Constraints).
- Federation with non-ctrack software (ActivityPub, Matrix).

## Anti-goals (failure even if it works)

- Any financial data leaving an instance in this step. The foundation exchanges only: instance name and key, user and community handles and display names, membership and role, invitations.
- A partner being able to act as anyone other than its own users, or to touch anything outside the communities those users belong to.
- The admin console gaining read access to financial tables, or to users' personal partnerships and remote memberships (who knows whom is personal).
- Trust being based on DNS or TLS alone: keys are pinned at partnership time.
- An instance becoming reachable by strangers: the federation API answers only partners.

## Constraints

- Every new table: RLS, policies, grants, a privacy test; `ctrack_admin` gets nothing on user-level data (CLAUDE.md).
- Shipped migrations are not edited; this is `0009_federation.sql`, written after PR #12 (which adds `0008_agent_status.sql`: agent settings, heartbeat status, pause) is merged. `app.instance_settings` doesn't exist yet: 0009 creates it as a key/value table (`key text primary key, value jsonb`), writable by `ctrack_admin`, readable by `ctrack_app` and `ctrack_worker`.
- No logging of notes, payees, amounts; federation logs record instance, message type and outcome only.
- Federation is **off by default** (`Federation:Enabled=false`): no endpoints, no well-known document, no outbound calls. Existing single-instance installs are unchanged.
- The instance private key is never in the database and never visible to the admin console: a file in the persisted keys volume (`/data/keys/instance-ed25519.key`), created on first start with `Federation:Enabled=true`.
- HTTPS only between instances (plain http only for `localhost` in Development).
- Phase 2 encryption: stand-in users get a `public_key` column like local users, filled from their home instance, so community keys can later be wrapped for remote members.

## Design

### Identity and keys

- Config: `Federation:Enabled`, `Federation:InstanceName` (lower-case `[a-z0-9-]{2,32}`, not `local`), `Federation:PublicUrl` (e.g. `https://ctrack.example.si`).
- `GET /.well-known/ctrack-instance` (public): `{ name, url, keys: [{ id, alg: "ed25519", publicKey }], protocol: 1 }`. Several keys allow rotation; a new key is announced signed by the old one (rotation tooling itself can come later, but the format allows it).
- The key fingerprint (first 16 bytes of SHA-256 of the public key, shown in groups like `3F9A-…`) is shown on both sides when adding a partnership so people can compare it out of band.

### Signed requests

- All `/federation/*` calls are signed per RFC 9421 with `ed25519`, covering `@method`, `@target-uri`, `content-digest`, `date`, and a `x-ctrack-actor` header (the handle of the user the instance acts for, or empty for the instance itself).
- The receiver rejects: unknown or suspended partner keys; `date` more than 5 minutes off; a nonce (`x-ctrack-nonce`, 128-bit random) seen in the last 10 minutes; a body whose digest doesn't match.
- Bodies are JSON, at most 64 KB. Rate limit per partner.

### Partnerships

`app.instances`: one row per known remote instance (`id`, `name` as it calls itself, `url`, `public_key`, `key_id`, `fingerprint`, `first_seen_at`, `last_ok_at`, `last_error_at`). Shared by global and personal partnerships.

`app.partnerships`: `id`, `instance_id`, `scope` (`instance` | `user`), `user_id` (null for instance scope), `alias` (null = use the instance's own name), `status` (`pending` | `active` | `suspended`), `created_by_admin`, `created_at`.

Adding a partnership (admin console for scope `instance`, web app for scope `user`):
1. Enter the remote URL. The instance fetches its well-known document and shows its name, URL and fingerprint, plus an alias field (required when the name collides with `local`, another partner's name or alias visible to that user).
2. On confirm, the instance sends a signed `POST /federation/hello` so the other side knows the key. The other side records the instance in `app.instances` but treats it as a stranger until it has an active partnership of its own with it.
3. **Partnerships are mutual:** requests are served only when *both* sides have an active partnership with each other (see "Who has to agree" below). Until then, status is `pending` and the UI says "waiting for ins123". Incoming hellos are shown as suggestions ("ins123 would like to connect") to B's admins in the admin console. They are not shown to individual users on B, since no user was named.

Who has to agree (decided): Janez on A connecting his own account to B never names a person on B. If B already has an active instance-wide partnership with A, Janez's personal partnership becomes active at once and nobody on B is asked. Otherwise it stays `pending` until B's admin adds A instance-wide, or any B user adds A for themselves. The same holds in reverse: if A already has an instance-wide partnership with B, Janez needs no personal one (the Connections page shows B as connected for everyone and doesn't offer to add it).

Scope rules (what a partnership lets through):
- An **instance-scope** partnership on B with A: all B users may interact with all A users.
- A **user-scope** partnership by Ana on B with A: only Ana interacts with A. Requests from A are accepted only when they concern Ana or communities Ana owns or administers on B; A users can find only Ana and those communities.
- A request from A is accepted when B has *any* active partnership with A that covers both the actor on A's side (by A's own rules, which A enforces before sending) and the target on B's side.
- Turning off user partnerships (admin setting `federation.user_partnerships` in `app.instance_settings`) suspends existing user-scope partnerships (kept, not deleted) and hides the option in the web app.

### Handles and addresses

- `app.users.handle` and `app.communities.handle`: `[a-z0-9._-]{2,32}`, one namespace per instance (a user and a community can't share a handle). Existing users get a handle derived from their email's local part (deduplicated with a number); existing communities from their name. Users can change their own handle; owners can change a community's. Old handles are kept as redirects for 90 days so invitations in flight still resolve.
- An address is `/<instance>/<handle>`. In the API, addresses are always passed whole (`"/ins123/janez"`); the server resolves `local`, the instance's own name, aliases (the user's own partnerships first, then instance-wide), and returns `404` for anything else.
- Stored references use instance ids, never names or aliases, so renaming or re-aliasing never breaks a membership.

### Stand-in users

- `app.users` gets `kind` (`local` | `remote`, default `local`), `instance_id` (null for local), `remote_handle`, `remote_user_id` (the uuid on their home instance). `email` becomes nullable for remote users (check constraint: local users must have one).
- A stand-in can't sign in (no identities; `resolve_user` and the session code reject `kind = 'remote'`).
- When B handles a request from A acting for `janez`, it finds or creates the stand-in for (A, janez's remote_user_id), then runs the query with `app.user_id` set to the stand-in. All community RLS rules then apply unchanged.
- Stand-ins are created only when a remote person accepts an invitation to a community on this instance, never just by being looked up.

### Lookup

- `GET /federation/directory?q=<prefix>` and `GET /federation/directory/<handle>` on the remote side, called by the user's own instance on their behalf (`/api/federation/search?q=…&instance=<alias>` and `/api/federation/resolve?address=…` for the browser).
- Results: handle, display name, kind (user or community), and for communities the member count. Nothing else.
- Visibility: a new per-user setting `discoverable_by_partners` (default off) and a per-community setting (default off). Exact handle lookup of a user finds them only if discoverable; a community admin can always invite by exact address. Prefix search returns only discoverable entries. This is also the opt-in that the address book will use later.

### Remote invitations and membership

Messages (all signed, all idempotent by message id, all retried by the worker):

| Message | From → to | Effect |
|---|---|---|
| `invite` | community's instance → invitee's instance | invitee sees it on their Communities page |
| `invite.accept` / `invite.decline` | invitee's → community's | accept: stand-in created, member added with the invited role |
| `member.role` | community's → member's | role shown updated |
| `member.removed` | community's → member's | membership gone from their list |
| `member.leave` | member's → community's | stand-in membership deleted |
| `community.updated` | community's → members' instances | cached name/handle refreshed |
| `community.deleted` | community's → members' | membership gone |

Remote admins (decided): a stand-in can hold the `admin` role, never `owner` (database check: an owner must be `kind = 'local'`). A remote admin acts through their own instance with these extra messages, from the admin's instance to the community's instance, executed there as the admin's stand-in so RLS and the existing role rules decide:

| Message | Effect on the community's instance |
|---|---|
| `admin.invite` | creates an invitation (local email, local handle, or a remote address) |
| `admin.member.role` | changes a member's role (same rules as a local admin: can't touch the owner) |
| `admin.member.remove` | removes a member |
| `admin.invite.cancel` | withdraws a pending invitation |

The community's instance then sends the usual `invite` / `member.*` messages. Inviting someone on a third instance C works only if the community's instance itself has an active partnership with C that covers the community (instance-wide, or personal by the community's owner); otherwise the remote admin gets "this community's instance is not connected to C". Admin requests are synchronous (the admin waits for the answer) and fail clearly when the community's instance is offline.

- On the invitee's instance: `app.remote_invitations` and `app.remote_memberships` (`user_id`, `instance_id`, `remote_community_id`, cached `name`, `handle`, `role`, `joined_at`, `last_synced_at`). RLS: only that user.
- On the community's instance: invitations by address go in `app.community_invites` with `email` null and `invitee_instance_id` + `invitee_remote_user_id` set (constraint: one or the other).
- Outbox: `app.federation_outbox` (message id, partner instance, type, payload, attempts, next_attempt_at, delivered_at, last_error). The worker delivers with backoff (1 min → 6 h, give up after 7 days and mark failed). Inbox de-duplication: `app.federation_inbox_seen` (message id, received_at), pruned after 30 days.
- The community's instance is the source of truth for membership. A member's instance can ask `GET /federation/communities/<id>/membership` for the current role (also used on demand by the UI's refresh).

### What the user sees (web app)

- **Communities page:** each community shows its address (`/local/home`, `/ins123/kotnik-family`); remote ones show "on ins123" and whether that instance is reachable. Invite field accepts an email (local, as today) or an address. Pending outgoing messages show "waiting for ins123".
- **New "Connections" page** (under the user menu): my partnerships (address, alias, fingerprint, status), add one, rename alias, remove; instance-wide partnerships listed read-only; my handle and "let people on connected instances find me" switch.
- **Admin console:** Federation page: on/off status, instance name and fingerprint, instance-wide partnerships (add, alias, suspend, remove), incoming suggestions, the user-partnerships switch, delivery health per partner (counts of queued and failed messages, last success). No user names or user-scope partnerships.

### Where federation traffic comes from

- The **API** and the **worker** mount the keys volume (read-only for the worker) and may make outbound HTTPS calls. The API makes the synchronous ones a user waits for (search, resolve, membership refresh), with a 5-second timeout; the worker delivers the outbox.
- The **admin console** never holds the key and has no internet access (it stays on `adminnet`). Adding a partnership there enqueues a job (`federation.fetch_instance`); the worker fetches the well-known document and sends the signed `hello`; the admin page shows "fetching…" and then the name and fingerprint to confirm.

### When trust is withdrawn

- Suspending or removing a partnership, turning off user partnerships, or the person whose user-scope partnership let a remote member in leaving: memberships and stand-ins are **kept but inactive**. Requests from that instance for them are refused, the shared-record helpers ignore them, and their outbox messages are held, not dropped. Restoring the partnership makes everything work again; nothing is lost.
- The member's instance learns this from the refused requests and shows "ins123 is not accepting requests from this instance".
- Removing a member stays an explicit action by a community admin.

### Stand-ins and shared records (defence in depth)

In this step, stand-ins must not reach anything a community shares (accounts, entries, categories, payees, inventory, pantry, shopping list, agents), even though no endpoint exposes those yet. 0009 replaces the helpers from 0006 (`can_view_shared`, `can_edit_shared` and any others that read `community_members`) so that they ignore members whose user is `kind = 'remote'`; `community_role` itself still sees them, for membership. The next step relaxes this deliberately, with its own tests. Privacy tests check that a stand-in sees no shared record.

### Security and privacy

- `ctrack_admin`: select/insert/update/delete on `app.instances`, on `app.partnerships` **where scope = 'instance'** (RLS), and on `app.instance_settings`; select on outbox counts through a security-definer function that returns aggregates only. Nothing on remote memberships, invitations, user partnerships, handles' owners.
- `ctrack_app`: own user-scope partnerships, own remote invitations/memberships, read instance-scope partnerships (to resolve aliases), stand-in membership through the existing community policies.
- `ctrack_worker`: outbox and inbox tables only.
- The federation endpoints run as `ctrack_app` with `app.user_id` set to the stand-in (or to no user for instance-level calls such as hello), so RLS is the final check there too.
- Threat notes: a compromised partner can impersonate its own users inside communities they belong to (accepted: that's the trust a partnership grants; mitigated by suspend/remove); it can't reach users or communities outside its scope. Key pinning prevents a DNS/TLS takeover from impersonating a partner.

## Left to the builder

- Library for Ed25519 and RFC 9421 (e.g. NSec or `System.Security.Cryptography` if Ed25519 is available in .NET 10; a small own implementation of the signature base is fine).
- Exact JSON shapes, error codes, page layout within the existing UI style.
- Handle derivation details for existing rows.
- Tests: two API instances in one test (two `WebApplicationFactory` hosts on two databases, with an `HttpMessageHandler` that routes between them) covering partnership handshake, scope rules, invitation round trip, offline retry, replay and bad signatures, and the admin role's lack of access; Playwright is not required for federation in this step.
- Docs: new `docs/federation.md`, ADR 0010, updates to sharing.md, security-privacy.md, data-model.md, admin.md, install.md (how to enable).

## My calls (please check)

- Partnerships are mutual: nothing is served until both sides have added each other; an existing instance-wide partnership counts as agreement.
- Federation is off by default; enabling it is a config change by the server operator.
- Handles are one namespace per instance for users and communities; users can rename theirs; old handles redirect for 90 days.
- Discoverability (by partners and, later, the address book) is off by default for users and communities.
- Stand-ins are created only on accepting an invitation.
- The admin console sees instance-wide partnerships and delivery health, never users' personal partnerships or memberships.
- Only the API and worker hold the instance key and talk to other instances; the admin console works through a job.
- Withdrawn trust makes memberships inactive instead of deleting them.
- Stand-ins can't reach community-shared records until the next step.
