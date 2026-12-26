# Security and privacy
Summary: Each service has its own database role; row-level security decides row access per user; entry details are a separate table so they can be hidden while amounts stay visible. Admins have no grants on financial data. End-to-end encryption is designed in and comes in phase 2.
Code: db/migrations/0002_security.sql, 0003_ops.sql, 0004_inventory.sql, 0006_communities.sql, 0007_receipt_agents.sql, 0008_agent_status.sql, 0009_review_fixes.sql, 0013_community_ownership.sql, 0025_admin_operations.sql, 0029_security_fixes.sql, src/Ctrack.Core/Db.cs, src/Ctrack.DockerGate/
Related: auth.md, admin.md, data-model.md
Last updated: 2026-12-23

## Database roles

| Role | Used by | Can |
|---|---|---|
| `ctrack_owner` | migrator | owns the schema; bypasses RLS as owner; never used by a running service. Member of `ctrack_app` and `ctrack_worker` (without the right to act as them), so that the functions below can see their connections |
| `ctrack_app` | API | read/write financial tables, always filtered by RLS |
| `ctrack_worker` | worker | job queue, integrations, staging; writes entries *as the connection's user* under RLS |
| `ctrack_admin` | admin console | user directory columns, user status, job and integration health, audit log, what the database is doing (without values); **nothing financial** |
| `ctrack_admin_identity` | admin console | owns the separate `ctrack_admin` database of admin accounts |

## How RLS knows the user

`Db.AsUserAsync` opens a transaction and runs `set_config('app.user_id', <uuid>, true)`. Policies call `app.current_user_id()`. The setting is transaction-local, so pooled connections cannot leak it. Helper functions (`member_role`, `can_see_details`, …) are `SECURITY DEFINER` with a fixed `search_path`, so policies can check membership without recursion.

## Who sees what

- Account rows, members, cards: members of the account.
- Entry rows (amount, date, author, visibility, whether income is a refund): every member of the account (or of the transfer's target account). This keeps shared balances correct.
- Entry details: the author always; everyone on the account when `visibility = 'account'`; listed people when `custom`, as long as they can see the entry itself; nobody else when `amount_only`. Only the author splits an entry (`entry_splits`). The app can't set `created_at` or `community_owned_since`.
- Writes: only as yourself (`created_by = current user`); contributors and up may add entries; owners/managers manage members but can never change the owner row.
- Categories and payees: yours, or shared with an account you are on.
- Users: yourself and people you share an account or a community with.
- Communities: members see the community and its members; owners/admins manage members and invitations; invitations are visible to the invitee's email; invitations by link (0035) to whoever is signed in and has the secret, as long as their maker may invite. Community membership extends `member_role` (accounts shared with the community) and `can_view_shared`/`can_edit_shared` (shared records). See sharing.md.
- Community-owned records (`owner_id` empty, 0013): the community's roles alone decide; see sharing.md. Owner and home change only through `app.hand_over` (the record's owner, once), enforced by the `keep_home` trigger, not just the API; only a personal record's owner changes who it is shared with, both the community and the account (`shared_account_id`), and only to where they may share; for an account that also covers the role of the community's members. What a community owns is never shared on an account (`*_one_home`), and a new record is never somebody else's (`check_new_home`). When someone leaves a community or an account, `drop_foreign_shares` takes records off accounts their owners can't share on any more. On an account the community owns, its owner and admins see entry details from the hand-over on (`accounts.community_owned_since`), not earlier hidden ones.
- Camera: allowed for this site only (`Permissions-Policy: camera=(self)`), used on the Scan page and off when it closes or the app goes to the background. Pictures are looked at on the device; only a photo the user sends leaves it. Files shared from other apps wait in the browser's cache until the app takes them (at most a day, gone on sign-out), and are uploaded only after the user confirms, because another website could post to the same address; nothing else is cached there.
- Projects: an entry assigned to a project shows its date, amount and author to everyone who sees the project, even without access to the account; nothing else of it (`app.project_payments`, 0052). Only its author can assign it, and the form says who will see it.
- Imports: `imports`, `import_rows`, `bank_refs` and `import_memory` are the person's own (0034). Others on an account learn from `app.bank_refs_known` only that a line has been imported, never the reference, and see details as for any entry. Imported files are not stored, not logged, and their names stay in the browser. Files are untrusted: size, rows, unpacked size and XML entities are limited (import-export.md).
- Forecasts (forecasts.md): the planned amounts are visible to everyone who sees the forecast. Real amounts are added up as the person who looks: only accounts they see, and entries marked amount only as one sum without a category.
- Loans (loans.md): terms, rates and plan follow the account. The interest entry stays with the account it was paid from, and an amount-only one is not said to be a loan's interest; the API and copies name neither it nor the paying account, asset or category to who can't see them.
- Documents (documents.md): the owner, and the community it is shared with or belongs to; in the bin only who may delete it. A link to an entry or another record shows only to who may see that record too. Files are encrypted with a key each, wrapped by the server's key; they are sent through the API only, after row-level security has said yes. The console sees sums, never names. File names stay out of addresses and logs. Words found inside a file are stored encrypted with that file's key, and a search opens only the texts the person may read; the words searched for travel in the request's body. PDFs are taken apart in the browser of the person, not on the server.
- The server's backup (backups.md): made and encrypted by a service of its own for the key in `.env`; neither the API nor the admin console can make, open or re-key it. The console sees only the server's backup program, not users' own.
- A user's own backup (backups.md): the token of a paired computer fetches everything its owner could export, with ids, and nothing else. Both hold what the owner's communities own, seen as that member. It is stored as a hash, ends when the computer is disconnected or the account disabled, and every download is in the audit log. The copy is not encrypted; the page says so.
- Export (`GET /api/export`, `ExportEndpoints.cs`): a ZIP of what the user owns or recorded, read as that user under the same rules, limited to 10 an hour and audited. Written to a private temporary file that is deleted after sending. Text that looks like a formula gets an apostrophe.
- Shared records (categories, payees, items, products, locations, location types, recurring costs, shopping list): the owner, plus members of `shared_account_id` or `community_id` (contributors/members and up may edit). Helpers: `can_view_shared`, `can_edit_shared`.
- Stock batches and their movements: hidden when the batch came from an entry whose details the viewer may not see, so a private purchase never shows in shared stock. Deleting the entry deletes them (0026). Before, they stayed and became visible; 0026 takes store and price off those it can recognise by the scan they came from, the others can't be told from stock added by hand.
- What a receipt teaches: `product_aliases.learned_by` keeps the shop's name for a product private to its author unless everybody who sees the product sees the entry (`app.entry_open_to`). A line on a shared purchase list is ticked off also by a private purchase, so that nothing is bought twice: the others see that it was bought, never the shop, the price or the account.
- Item cost links and receipts: part of an entry's details; hidden whenever the details are. That includes which entry was the purchase of an asset (`entry_item_links.is_purchase`, `app.purchase_entry`); columns that name an entry on a shared record (`purchase_entry_id`, `sold_entry_id`, `paid_entry_id`) are given only to who sees that entry's details, in answers and in copies. The asset's total for others is the typed price and the costs they can see: a hidden purchase changes nothing in it. Others still see the entry's amount, but not which item it belongs to.
- Stock movements are append-only for users (no update or delete grants).
- Receipt scans (photos and OCR results): only the uploader, until applied. The worker, or the user's chosen local agent, can read the image and write the result; the admin has no access. With server OCR the image goes to the OCR provider; with a local agent it goes to that agent's computer (the owner's, possibly shared within a community).
- Receipt agents: authenticated by a 256-bit token stored hashed; may only claim scans routed to them whose uploader they still serve (`app.agent_claim`), and submit results for scans they hold. Pairing codes are single-use, hashed, 15 minutes. Only the owner changes an agent's settings (RLS update policy). An agent's status and metrics are visible to the people it serves, so they carry counts and times only; error reasons are fixed phrases, never exception text that could quote a receipt. Photos and PDFs from other people are untrusted: size limits before decoding, and PDFs are opened in a separate process with limits for memory and time. See receipt-agent.md.
- Builds (versions.md): each owner sees the build of their own programs. The console sees how many computers run which build, as sums over everyone (`app.agent_builds()`, 0032), never whose, and not a program's text that doesn't look like a version. The server says its own build only to people who are signed in and to paired programs, not on `/health`: which holes are open would be easier to guess.
- Plugins with storage of their own, such as the bank (plugins.md, bank-plugin.md): on the person's own computer, where the server never gets the key (`plugin_computers`, `plugin_questions`: own rows, nothing for the console), or in the plugin's container; opening it takes a file only that container has and a part only the database has (`plugin_boxes`, own row; the worker reads it, the console has nothing). The console sees that a source exists and how it is doing, not the bank.
- Development sign-in (`/auth/dev`) exists only when `ASPNETCORE_ENVIRONMENT=Development` and `Auth:DevSignIn=true`; production runs neither.

Tests in `tests/Ctrack.Tests/` (PrivacyTests, InventoryTests, CommunityAgentTests, ApiHttpTests) prove these against a real PostgreSQL.

## The console's Services, Logs and Database pages

**Database.** `ctrack_admin` got no new grant on any table of the users', only on the list of applied migrations. Sizes, estimated row counts and dead rows come from PostgreSQL's own catalog, which every role can read. The page shows the contents of six technical tables, with a fixed list of columns in the code; there is no box for SQL. What other connections are doing comes from two functions (0025): `app.database_activity()` and `app.cancel_query()`, which stops only a query of the app or the worker, only the one that was seen, and only after 5 seconds. `pg_monitor` and `pg_read_all_stats` are not granted, because they would show the full text of every query. The text of a query leaves the database without its values (`app.query_shape`): everything written as a value becomes "?", then every word that is neither SQL nor a name in the schema does too, and the text ends where quoting gets complicated.

**Logs.** Talerino's own services never log contents, but PostgreSQL by default logs a failed statement and the row it was about, .NET the value it couldn't read, and Caddy the address with a search in it. Two nets:
1. PostgreSQL runs with `log_error_verbosity=terse`, `log_min_error_statement=panic` and without logging statements or parameters (`deploy/docker-compose.yml`), so it doesn't write them down at all.
2. The Docker gate takes out what is left, before the console gets it and before searching: every line of PostgreSQL that isn't a plain message, quoted values, everything after "?" in an address, passwords, tokens and sign-ins in addresses, e-mail addresses, IBANs, barcodes in an address, visitors' addresses and headers. The addresses of the server's own networks stay, because they say which service didn't answer. In doubt a line is hidden (`LogText.cs`).

## Signing in

- `ctrack_admin` writes `sign_in_methods` and `sign_in_settings`, may do three things with invitations (`invite_local`, `sign_in_invitations`, `withdraw_invitation`), and has nothing on `local_accounts`, `recovery_codes`, `sign_in_links`, `sessions` and `sign_in_tries`, nor on the sealed column of a method.
- `ctrack_app` reads only the signed-in person's own rows of those tables and never a hash; everything else goes through functions of 0033. A function that takes a person's id trusts the API, as `app.user_id` does.
- Never log addresses, codes, tokens or a method's settings. Tries are counted under keyed hashes; neither addresses nor networks can be read from them.

## The Docker gate

Whoever can talk to Docker is root on the server. So the console can't: `docker-gate` (`src/Ctrack.DockerGate`, four small files without any package) is the only container with Docker's socket, on a network of its own (`gatenet`, no way out) that only the console shares, with no published port. It offers four things: the state of this compose project's containers, their logs, restarting `api`, `worker`, `backup`, `postgres` and `admin`, and starting and stopping the containers called `plugin-…` that the stack file has made (plugins.md); it can't make one. Callers name a service; the container's id comes from Docker's own list, checked for the project's label, so nothing sent by a caller becomes part of an address. Environment variables, mounts and the rest of a container's settings are never given out, because they hold every password. One-off containers (`docker compose run`) are left out: creating an admin prints the authenticator's secret in one.

- **It runs as root inside its container**, because the socket belongs to root and to a group whose number differs between servers; guessing it would break installs. It has no capabilities, can't gain any, and its file system is read-only. That limits accidents, not an attacker who takes over the gate itself: the socket is the power, whatever user holds it.
- **There is no shared secret** between console and gate. It would have to sit in the console, so whoever took over the console would have it, and nobody else is on that network. It would only add a setting to every existing server.

**What a stolen admin session can do now that it couldn't before:** see which services run and in which version, read the cleaned logs (user ids, paths, error messages), see table sizes and the shape of running queries, and make Talerino unusable for as long as it lasts by restarting services or stopping queries, each time with a line in the audit log. It could already disable every user. It can't read anyone's finances, change or delete data, see a password, or start, change or reach any other container.

**What a compromised admin container can do in addition:** the same without the line in the audit log, because the console writes that line, not the gate (the gate's own log still notes every restart), and send anything to the gate. The gate reads one address and a few parameters, so a flaw there would have to be in its few hundred lines or in .NET's web server; **if there is one, the attacker has the whole server**, which was not one step away before. That is the price of this feature. To do without it, remove the service `docker-gate` from `docker-compose.yml`: Services and Logs then say that it is missing and everything else works.

**Not solved:** a value without quotes in an unusual error message of .NET could get through the cleaning. `app.audit_log` can be read by the console's role, as before, but no page shows it yet.

## Limits

- **Requests**: 1 MB (`BodyLimit`), except receipt photos (11 MB), the text of a PDF (4 MB) and documents (the setting in the console). Kestrel enforces it while reading.
- **Texts**: every text column people fill has a `*_length` check, `not valid` so that older rows stay. A new text column needs one; the API answers "The text is too long".
- **Document search**: one at a time per person, 5 seconds or 50 million characters (`Files:SearchSeconds`, `Files:SearchMegabytes`), then the answer has the header `X-Search-Incomplete`. No database connection is held while texts are opened.
- **Pages**: too long (100,000 characters) or too deeply nested ones are shown as plain text (`web/src/plainText.ts`).
- **Barcodes**: the first question of a person about one is always answered with "pending" for 5 seconds, whether or not it is known already (`Barcodes:FirstAnswerSeconds`). Who asked is only in the API's memory.
- **After signing in** the browser goes only to a path on this site (`SignIn.LocalAddress`).
- **The console** checks every minute whether a session is still good (changed password, removed admin).

## Networks

The API and the worker face the internet, so they share no network with the admin console (`admindb`: the console and Postgres; `adminnet`: the console and Caddy; `gatenet`: the console and the Docker gate). Keep it so: a new service that faces the internet goes on `edge` and `backend` only.

Each plugin has a network of its own with the API and the worker (`plug-<id>`, no way out), and another one out only when its description names whom it talks to. `deploy/plugins.test.sh` proves it.

## The server's own tables

`audit_log`, `jobs`, `import_staging` and `barcode_cache` have row-level security too (0029): the app writes audit lines only for the person signed in, or as the system when nobody is, and only the two kinds of jobs it makes; the worker works on jobs, staging and the cache; the console reads jobs and the audit log. A new kind of job that the app makes must be added to the policy `jobs_app`.

## Audit log

`app.audit_log` is insert-only for every role (no update/delete grants). API, worker and admin write to it for sharing changes, imports and admin actions.

## Threat model (short)

| Threat | Mitigation now | Phase 2 |
|---|---|---|
| Bug in an API endpoint | RLS still filters; tests cover the rules | same |
| Admin console compromised | admin role has no financial grants (nor communities, agents, scans); separate DB for admin accounts; VPN only. Reaches Docker only through the gate: state, cleaned logs, restarts | same |
| Docker gate compromised | the attacker is root on the server. Only the admin container can reach it; no packages, three fixed functions, no port, no way out | same: then see "Server root compromised" |
| Agent token stolen | attacker can only read scans routed to that agent from then on; owner revokes it in one call | same |
| Database dump or backup leaked | backups encrypted with age; bank tokens AES-GCM encrypted by the worker | financial fields unreadable without users' keys |
| Disk or file backup copied | documents are AES-GCM encrypted, their keys are in the database, wrapped with a key from `.env` | same |
| Server root compromised | can read plaintext data | **cannot** read encrypted fields: keys never reach the server |
| Stolen session cookie | HttpOnly, Secure, SameSite=Lax, 8 h without use, 30 days at most, CSRF header required. The person sees it under "Active sessions" and ends it. It can't change how they sign in without a proof from the last 5 minutes | passkey re-unlock for key access |
| Stolen database, without `.env` | passwords and codes are keyed hashes: without the key nobody can even try them. Second factors and methods' secrets are sealed. Session and link hashes are of 256 random bits | same |
| Stolen `.env`, without the database | the keys open nothing by themselves; the database has no way in from outside. Rotate all of it (operations.md) | same |
| Both stolen | passwords can be tried slowly (Argon2id, 32 MB each); second factors and secrets are open. New secrets, everybody a new password | amounts still encrypted |
| Admin console taken over: signing in | it can add a method of its own, invite, let more people join or switch methods off. All that gives new, empty accounts. It can't sign in as anybody (also not with a client of its own at Google or Microsoft: that needs the server's approval), read a secret, or make an address count as confirmed (auth.md). What is left is deceit: a method of its own that people take for another one. So the host stands beside the name of every typed provider, and connecting one says that whoever runs it can then sign in as the person | same |
| Phishing | codes can be passed on by a fake page: a second factor lowers this risk, it doesn't end it. Google and Microsoft with passkeys do | passkeys |
| Guessing passwords | pauses per account and network, common passwords refused; no lock that others can cause | same |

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
- Never log request bodies, notes, payees or amounts, and put nothing that tells something about a person into an address.
- A new table with `shared_account_id` needs the triggers `keep_home` and `check_new_home`, the `_one_home` check, and a place in `drop_foreign_shares`, `release_shared` and `delete_community`.
- Never give another service Docker's socket, and don't add a function to the gate that takes more than a service's name.
- No secrets in the repo; configuration comes from the server's `.env`.
