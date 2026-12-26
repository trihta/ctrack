# Testing
Summary: xUnit tests against a real PostgreSQL (database privacy tests, HTTP tests that host the API and admin console in memory), Playwright end-to-end tests of the web app against the real API, and an attack suite that tries to reach other people's data. CI provides the database; locally set CTRACK_TEST_PG.
Code: tests/Ctrack.Tests/ (PrivacyTests, InventoryTests, ApiHttpTests, AdminHttpTests, CommunityAgentTests, AgentDesktopTests, ModelHostTests, DesktopAppTests, ReceiptReadingTests, PdfReceiptTests, HttpTestSupport), tests/Ctrack.ReceiptBench/
Related: security-privacy.md
Last updated: 2026-12-26

## Running

```
export CTRACK_TEST_PG="Host=localhost;Username=postgres;Password=postgres;Database=postgres"
dotnet test ctrack.slnx
```
Each test creates a fresh database with the production roles and all migrations. Without `CTRACK_TEST_PG` the database tests return early, and `DatabaseThereTests` fails so that nobody takes that for a pass. `CTRACK_TEST_PG=none` runs only the others, on purpose.

## HTTP tests

- `ApiHttpTests` host the real API with `WebApplicationFactory`. Google/Entra sign-in is replaced by `TestAuthHandler`, which trusts an `X-Test-User` header with a ctrack user id; CSRF, rate limiting and row-level security are the production code paths. `api.As(userId)` gives a signed-in client that sends the CSRF header.
- `deploy/migrations.test.sh`: no database update that was released has changed since. The tests start from an empty database, so they can't notice that a server has an older form of one; on 25 December a release stopped because of that (0027).
- `LedgerIntegrityTests`: the figures themselves. Hundreds of random entries, transfers, edits and deletions, then every balance, month end, total and report compared with a separate calculation; the same change sent several times or by two people at once; a connection that dies halfway; repeated bank imports; currencies; bills at the end of a month. A new figure in the app gets its check here.
- `deploy/restore-check.sh` is what people run to test a backup; `deploy/system-backup.test.sh` runs it with a good copy and with broken ones.
- Receipt scanning runs `ReceiptScanJob` in the test with a fake `IReceiptReader`; the Azure response parser has its own test with a sample payload.
- `CommunityAgentTests`: communities over HTTP (invitations, shared accounts and products, leaving), the receipt agent end to end (pairing, routing per user, sharing with a community, a fake local model, failures, revocation), model-answer parsing; agent settings pulled at heartbeat, status and metrics on `/api/agents`, pausing; agent status errors never quoting receipt content.
- `ReceiptReadingTests`: from a photo to a result, with drawn receipts and a fake model: fiscal codes (the tax office's own examples), finding and straightening the paper, lighting, size limits, the doubt check.
- `PdfReceiptTests`: PDFs made by the test (text, scan, several pages, password, damaged, giant, endless), opened by the real program in its own process: `dotnet ctrack-agent.dll read-pdf-pages` from the test's folder.
- `AgentDesktopTests`: what the agent's processes share (status, lock), the runner against a fake server (also results that have to wait for it), the service commands, the Windows job object. `ModelHostTests`: starting and restarting the model with a script in the place of `llama-server` (Linux). `DesktopAppTests`: the desktop app without a screen (Avalonia headless, really drawn): pairing, indicator, log, starting and stopping, the service buttons, closing to the tray. It draws every state; CI uploads the pictures as the `agent-screenshots` artifact, look at them when changing the app (locally: set `CTRACK_SCREENSHOTS` to a folder).
- **Windows:** the workflow `agent-windows` runs these agent tests on Windows and opens a PDF with the published programs, on pull requests that change the agent. Tests for one system return early on the other. The rest runs on Linux only.
- `ListAndAgentTests`: pages of scans and of an asset's costs (every row once, only what one sees is counted), deleting revoked agents and backup computers.
- `tests/Ctrack.ReceiptBench` measures the real model on made-up receipts (workflow `receipt-reading`: the default settings when the agent's code changes, every preparation step and size by hand with *full*; table in the job summary). Never put a real receipt in the repository.
- The real model is tested by the agent workflow: on Linux it reads `agent/samples/receipt-sl.png`, also as a PDF, and must find the total 16.62; then it starts and ends the desktop app of the same bundle. Both bundles are kept as artifacts of the pull request's run for 7 days.
- `SignInTests`: signing in from the attacker's side, with the real cookies and providers that live in the test (`FakeProviders` signs any token for any issuer): what the console's role can't do, added methods and other issuers, connecting, mix-up, codes and links in parallel, guessing, sessions, the server's command.
- `VersionTests`: which builds work together (versions.md). Plays what published agents send, recorded in `tests/contracts/`, against the API; programs and servers that are too old for each other; the manifest of backups; the table in versions.md against `compatibility.json`.
- `CommunityLinkTests`: links to a community, from the side of whoever shouldn't get in.
- `AdminHttpTests` host the admin console with its own admin database and drive the real login pages (antiforgery tokens, cookies), including the authenticator step with a computed TOTP code.
- `DockerGateTests`: the gate against `FakeDocker`, a made-up Docker on a real socket: other projects' containers, settings that must not get out, Docker's log format, limits, and what is taken out of log lines. The CI job `docker-gate` does the same with the real Docker. A new kind of log line that can quote contents gets its case here.

## Scripts of the server

`deploy/*.test.sh` run in the CI job `deploy-config` (and `system-backup`): the nightly backup and its crontab line with stand-ins for docker, age and rclone, unpacking the web app, taking build numbers from a made-up repository with several runs at once, and the console's backup with the real stack.

## Browser end-to-end tests

`web/e2e/` (Playwright, desktop and phone sizes). CI job `e2e` creates the roles with `deploy/postgres/init-roles.sh`, runs the migrator, starts the API in Development with `Auth__DevSignIn=true`, then `npm run e2e` against `vite preview`. Each test signs in as a new user by email, so tests never share data. Screenshots of every page are uploaded as the `e2e-screenshots` artifact; look at them when changing the UI.

Locally: start Postgres and the API as above, then `cd web && npx playwright install chromium && npm run e2e`.

## Attack suite

`web/attack/` (Playwright project `attack`, runs in the CI `e2e` job with the smoke tests; `npm run attack` locally against a running stack) plays people who must not get at someone else's data. A victim creates one of everything (account, amount-only entry, category, item, recurring cost, place, product, stock, shopping item, community, receipt agent, receipt scan), each named with a unique `SECRET-…` marker, so a leak anywhere in any response is caught, not only in the fields we thought of. Then:

- **Stranger:** every read endpoint and every id-based read must contain no marker; every write, share, join, revoke and delete against the victim's ids must leave the victim's data unchanged (compared with a snapshot) and must not make the stranger a member of anything.
- **Account member:** sees amount-only entries with the amount but without payee, note or category, on every endpoint.
- **Viewer** can't write; **community member** can't invite, promote themselves or remove the owner, but can leave.
- **CSRF:** writes without `X-Ctrack-Csrf` are refused and change nothing. **No session:** every endpoint answers 401.
- **Receipt agents:** another user's agent gets no foreign work and can't submit results; pairing codes are single-use; forged and revoked tokens are refused.
- **Hostile input:** SQL and script injection strings, control characters, huge text and bodies, bad ids and numbers: never a server error, text stored verbatim. **Uploads** are checked by content (HTML or SVG disguised as images refused), photos are served with an image content type.

A setup step that fails fails the test too: a broken suite must not look like a safe app. Add a block for every new endpoint and every new kind of shared record.

The live server is checked from outside by `security/live-check.sh` and the `security-live` workflow (deployment.md); it doesn't sign in and can't change data.

## What must be tested

- Every RLS rule that protects user data, from the side of the person who must *not* see it.
- That `ctrack_admin` cannot read any financial table (extend the list when adding tables).
- Ledger maths (balances, transfers, splits) as they are added.
- Inventory: private purchases out of shared stock, cost links hidden with entry details, shopping list and receipt matching, report functions (`InventoryTests.cs`).
- Import de-duplication when providers are added.
