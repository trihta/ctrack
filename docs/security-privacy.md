# Security and privacy
Summary: Each service has its own database role; row-level security decides row access per user; entry details are a separate table so they can be hidden while amounts stay visible. Admins have no grants on financial data. End-to-end encryption is designed in and comes in phase 2.
Code: db/migrations/0002_security.sql, 0003_ops.sql, 0004_inventory.sql, 0006_communities.sql, 0007_receipt_agents.sql, 0008_agent_status.sql, 0009_review_fixes.sql, 0013_community_ownership.sql, src/Ctrack.Core/Db.cs
Related: auth.md, admin.md, data-model.md
Last updated: 2026-12-23

## Database roles

| Role | Used by | Can |
|---|---|---|
| `ctrack_owner` | migrator | owns the schema; bypasses RLS as owner; never used by a running service |
| `ctrack_app` | API | read/write financial tables, always filtered by RLS |
| `ctrack_worker` | worker | job queue, integrations, staging; writes entries *as the connection's user* under RLS |
| `ctrack_admin` | admin console | user directory columns, user status, job and integration health, audit log; **nothing financial** |
| `ctrack_admin_identity` | admin console | owns the separate `ctrack_admin` database of admin accounts |

## How RLS knows the user

`Db.AsUserAsync` opens a transaction and runs `set_config('app.user_id', <uuid>, true)`. Policies call `app.current_user_id()`. The setting is transaction-local, so pooled connections cannot leak it. Helper functions (`member_role`, `can_see_details`, …) are `SECURITY DEFINER` with a fixed `search_path`, so policies can check membership without recursion.

## Who sees what

- Account rows, members, cards: members of the account.
- Entry rows (amount, date, author, visibility, whether income is a refund): every member of the account (or of the transfer's target account). This keeps shared balances correct.
- Entry details: the author always; everyone on the account when `visibility = 'account'`; listed people when `custom`; nobody else when `amount_only`.
- Writes: only as yourself (`created_by = current user`); contributors and up may add entries; owners/managers manage members but can never change the owner row.
- Categories and payees: yours, or shared with an account you are on.
- Users: yourself and people you share an account or a community with.
- Communities: members see the community and its members; owners/admins manage members and invitations; invitations are visible to the invitee's email. Community membership extends `member_role` (accounts shared with the community) and `can_view_shared`/`can_edit_shared` (shared records). See sharing.md.
- Community-owned records (`owner_id` empty, 0013): the community's roles alone decide; see sharing.md. Owner and home change only through `app.hand_over` (the record's owner, once), enforced by the `keep_home` trigger, not just the API; only a personal record's owner changes who it is shared with. On an account the community owns, its owner and admins see entry details from the hand-over on (`accounts.community_owned_since`), not earlier hidden ones.
- Camera: allowed for this site only (`Permissions-Policy: camera=(self)`), used on the Scan page and off when it closes or the app goes to the background. Pictures are looked at on the device; only a photo the user sends leaves it. Files shared from other apps wait in the browser's cache until the app takes them (at most a day, gone on sign-out), and are uploaded only after the user confirms, because another website could post to the same address; nothing else is cached there.
- Projects: an entry assigned to a project shows its date, amount and author to everyone who sees the project, even without access to the account; nothing else of it (`app.project_spending`, 0017). Only its author can assign it, and the form says who will see it.
- Forecasts (forecasts.md): the planned amounts are visible to everyone who sees the forecast. Real amounts are added up as the person who looks: only accounts they see, and entries marked amount only as one sum without a category.
- Loans (loans.md): terms, rates and plan follow the account. The interest entry stays with the account it was paid from, and an amount-only one is not said to be a loan's interest; the API and copies name neither it nor the paying account, asset or category to who can't see them.
- Documents (documents.md): the owner, and the community it is shared with or belongs to; in the bin only who may delete it. A link to an entry or another record shows only to who may see that record too. Files are encrypted with a key each, wrapped by the server's key; they are sent through the API only, after row-level security has said yes. The console sees sums, never names. File names stay out of addresses and logs. Words found inside a file are stored encrypted with that file's key, and a search opens only the texts the person may read; the words searched for travel in the request's body. PDFs are taken apart in the browser of the person, not on the server.
- The server's backup (backups.md): made and encrypted by a service of its own for the key in `.env`; neither the API nor the admin console can make, open or re-key it. The console sees only the server's backup program, not users' own.
- A user's own backup (backups.md): the token of a paired computer fetches everything its owner could export, with ids, and nothing else. Both hold what the owner's communities own, seen as that member. It is stored as a hash, ends when the computer is disconnected or the account disabled, and every download is in the audit log. The copy is not encrypted; the page says so.
- Export (`GET /api/export`, `ExportEndpoints.cs`): a ZIP of what the user owns or recorded, read as that user under the same rules, limited to 10 an hour and audited. Written to a private temporary file that is deleted after sending. Text that looks like a formula gets an apostrophe.
- Shared records (categories, payees, items, products, locations, location types, recurring costs, shopping list): the owner, plus members of `shared_account_id` or `community_id` (contributors/members and up may edit). Helpers: `can_view_shared`, `can_edit_shared`.
- Stock batches and their movements: hidden when the batch came from an entry whose details the viewer may not see, so a private purchase never shows in shared stock. Deleting the entry deletes them (0026). Before, they stayed and became visible; 0026 takes store and price off those it can recognise by the scan they came from, the others can't be told from stock added by hand.
- Item cost links and receipts: part of an entry's details; hidden whenever the details are. That includes which entry was the purchase of an asset (`entry_item_links.is_purchase`, `app.purchase_entry`); columns that name an entry on a shared record (`purchase_entry_id`, `sold_entry_id`, `paid_entry_id`) are given only to who sees that entry's details, in answers and in copies. The asset's total for others is the typed price and the costs they can see: a hidden purchase changes nothing in it. Others still see the entry's amount, but not which item it belongs to.
- Stock movements are append-only for users (no update or delete grants).
- Receipt scans (photos and OCR results): only the uploader, until applied. The worker, or the user's chosen local agent, can read the image and write the result; the admin has no access. With server OCR the image goes to the OCR provider; with a local agent it goes to that agent's computer (the owner's, possibly shared within a community).
- Receipt agents: authenticated by a 256-bit token stored hashed; may only claim scans routed to them whose uploader they still serve (`app.agent_claim`), and submit results for scans they hold. Pairing codes are single-use, hashed, 15 minutes. Only the owner changes an agent's settings (RLS update policy). An agent's status and metrics are visible to the people it serves, so they carry counts and times only; error reasons are fixed phrases, never exception text that could quote a receipt. Photos and PDFs from other people are untrusted: size limits before decoding, and PDFs are opened in a separate process with limits for memory and time. See receipt-agent.md.
- Development sign-in (`/auth/dev`) exists only when `ASPNETCORE_ENVIRONMENT=Development` and `Auth:DevSignIn=true`; production runs neither.

Tests in `tests/Ctrack.Tests/` (PrivacyTests, InventoryTests, CommunityAgentTests, ApiHttpTests) prove these against a real PostgreSQL.

## Audit log

`app.audit_log` is insert-only for every role (no update/delete grants). API, worker and admin write to it for sharing changes, imports and admin actions.

## Threat model (short)

| Threat | Mitigation now | Phase 2 |
|---|---|---|
| Bug in an API endpoint | RLS still filters; tests cover the rules | same |
| Admin console compromised | admin role has no financial grants (nor communities, agents, scans); separate DB for admin accounts; VPN only | same |
| Agent token stolen | attacker can only read scans routed to that agent from then on; owner revokes it in one call | same |
| Database dump or backup leaked | backups encrypted with age; bank tokens AES-GCM encrypted by the worker | financial fields unreadable without users' keys |
| Disk or file backup copied | documents are AES-GCM encrypted, their keys are in the database, wrapped with a key from `.env` | same |
| Server root compromised | can read plaintext data | **cannot** read encrypted fields: keys never reach the server |
| Stolen session cookie | HttpOnly, Secure, SameSite=Lax, 8 h sliding; CSRF header required | passkey re-unlock for key access |

## Review fixes (CODE_REVIEW.md, 2026-12-21)

- F-01: emails are trusted only when the provider vouches for them (Google verified, Entra trusted tenants); accounts are never linked by email; only trusted emails count for sign-up, invitations and adding to accounts (auth.md).
- F-02: attaching an account to a community needs community role owner, admin or member, on insert and on update (`accounts_update` policy, 0009).
- F-03: disabled users are refused on every request within 30 seconds, and their agents at once (auth.md).
- F-04: uploaders can delete scans; photos are purged after retention; per-user storage quota and upload rate limit (inventory.md).

## Security testing

- Database privacy tests (xUnit) prove each RLS rule from the side of the person who must not see the data, and that `ctrack_admin` reads no financial table.
- The attack suite (testing.md) attacks a full copy of the stack in CI on every pull request: cross-user access by id, amount-only leaks found by unique markers, roles, CSRF, agent tokens, hostile input, uploads.
- The live check (`security-live` workflow) tests the real server from outside after each release and weekly: certificate (Let's Encrypt no longer emails before expiry), HTTPS and headers, public endpoints, open ports, OWASP ZAP baseline.
- None of this replaces a review by a person who knows security; plan one once the app is in real use.
- The server's own protection (SSH, firewalls, VPN, updates, secrets) is in server-hardening.md.

## Phase 2: end-to-end encryption (planned)

Decision: ADR 0005. Nothing below is built yet; the schema already has the columns.

- **User keys:** each person gets an X25519 key pair in the browser. The private key is wrapped with a key from a passkey (WebAuthn PRF) or an unlock passphrase and stored in `users.wrapped_private_key`. Signing in with Google/Entra proves identity only; it never unlocks data.
- **Account keys:** each account has a symmetric key, sealed to each member's public key in `account_members.wrapped_account_key`. Adding a member seals the key for them; removing one rotates the key (`key_version`).
- **What is encrypted:** amounts (`entries.enc_amount`), all details (`entry_details.enc_details`), account/category/payee/item/product/location names (`enc_meta`). Inventory reports (costs per item, prices, waste) then run in the client, like totals. Server keeps ids, dates, account links, visibility.
- **Private details:** each entry's details use their own key. For `account` visibility it is sealed with the account key; for `amount_only` only the author holds it; for `custom` it is sealed to each viewer (`entry_viewers.wrapped_entry_key`). RLS keeps working on top as a second layer.
- **Receipt scans:** server-side OCR cannot read an end-to-end encrypted photo; scanning then needs OCR in the client or explicit per-scan consent to send the photo unencrypted.
- **Imports:** the worker seals new entries with the account's *public* key, so it can write but never read them back.
- **Moves to the client:** totals, search, budgets and categorisation run in the browser on decrypted data. Server-side aggregates stop working for encrypted accounts.
- **Recovery:** a printed recovery key at setup. Lose every passkey and the recovery key and the data is gone; that is the price of the admin being unable to read it.
- **Migration path:** per account, opt in; the client downloads plaintext, encrypts, uploads, and the server nulls the plaintext columns in one transaction.

## Rules for contributors

- Never add a grant on a financial table to `ctrack_admin`.
- Every new table: RLS on, policies per role, explicit grants, and a privacy test if it holds user data.
- Never log request bodies, notes, payees or amounts.
- No secrets in the repo; configuration comes from the server's `.env`.
