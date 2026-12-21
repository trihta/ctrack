# Testing
Summary: xUnit tests against a real PostgreSQL (database privacy tests, HTTP tests that host the API and admin console in memory) and Playwright end-to-end tests of the web app against the real API. CI provides the database; locally set CTRACK_TEST_PG.
Code: tests/Ctrack.Tests/ (PrivacyTests, InventoryTests, ApiHttpTests, AdminHttpTests, CommunityAgentTests, HttpTestSupport)
Related: security-privacy.md
Last updated: 2026-12-21

## Running

```
export CTRACK_TEST_PG="Host=localhost;Username=postgres;Password=postgres;Database=postgres"
dotnet test ctrack.slnx
```
Each test creates a fresh database with the production roles and all migrations. Without `CTRACK_TEST_PG` the database tests return early (they always run in CI).

## HTTP tests

- `ApiHttpTests` host the real API with `WebApplicationFactory`. Google/Entra sign-in is replaced by `TestAuthHandler`, which trusts an `X-Test-User` header with a ctrack user id; CSRF, rate limiting and row-level security are the production code paths. `api.As(userId)` gives a signed-in client that sends the CSRF header.
- Receipt scanning runs `ReceiptScanJob` in the test with a fake `IReceiptReader`; the Azure response parser has its own test with a sample payload.
- `CommunityAgentTests`: communities over HTTP (invitations, shared accounts and products, leaving), the receipt agent end to end (pairing, routing per user, sharing with a community, a fake local model, failures, revocation), model-answer parsing and image preparation; agent settings pulled at heartbeat, status and metrics on `/api/agents`, pausing; agent status errors never quoting receipt content.
- The real model is tested by the agent workflow: on Linux it reads `agent/samples/receipt-sl.png` and must find the total 16.62.
- `AdminHttpTests` host the admin console with its own admin database and drive the real login pages (antiforgery tokens, cookies), including the authenticator step with a computed TOTP code.

## Browser end-to-end tests

`web/e2e/` (Playwright, desktop and phone sizes). CI job `e2e` creates the roles with `deploy/postgres/init-roles.sh`, runs the migrator, starts the API in Development with `Auth__DevSignIn=true`, then `npm run e2e` against `vite preview`. Each test signs in as a new user by email, so tests never share data. Screenshots of every page are uploaded as the `e2e-screenshots` artifact; look at them when changing the UI.

Locally: start Postgres and the API as above, then `cd web && npx playwright install chromium && npm run e2e`.

## What must be tested

- Every RLS rule that protects user data, from the side of the person who must *not* see it.
- That `ctrack_admin` cannot read any financial table (extend the list when adding tables).
- Ledger maths (balances, transfers, splits) as they are added.
- Inventory: private purchases out of shared stock, cost links hidden with entry details, shopping list and receipt matching, report functions (`InventoryTests.cs`).
- Import de-duplication when providers are added.
