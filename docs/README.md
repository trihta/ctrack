# ctrack documentation (overview)

ctrack is a self-hosted personal and household budget tracker: a general ledger with real and virtual accounts, debit and credit cards, categories, budgets and cost splitting between people, plus an inventory of assets, consumables and food with costs attached. Several people can share accounts, and each entry can hide its details from others while its amount still counts.

It runs as four .NET 10 services and PostgreSQL on one small VM: a public **API**, a separate **admin console** reachable only over a VPN, a **worker** for integrations and background jobs, and a **migrator**. Caddy serves the frontend and terminates TLS.

Non-negotiable rules:
- **PostgreSQL row-level security is the final guard** on who sees what. API checks are a convenience, never the only check.
- **Admins can never read anyone's finances.** The admin role has no grants on financial tables; phase 2 adds end-to-end encryption so not even the server can.
- Every schema change is a new migration file; shipped migrations are never edited.

Read the topic files a task touches. When in doubt, read more; correctness beats saving context.

| File | Summary | Read it when… | Main code |
|---|---|---|---|
| [architecture.md](architecture.md) | Services, how they talk, request flow | Adding a service, changing how parts connect | `src/*/Program.cs`, `deploy/docker-compose.yml` |
| [data-model.md](data-model.md) | Tables, entry model, money handling | Any schema, query or ledger change | `db/migrations/`, `src/Ctrack.Api/Endpoints.cs` |
| [security-privacy.md](security-privacy.md) | Roles, RLS, visibility, encryption plan, threat model | Anything touching permissions, sharing, admin, user data or encryption | `db/migrations/0002_security.sql` |
| [auth.md](auth.md) | Google/Entra sign-in, sessions, CSRF, registration | Sign-in, cookies, identity linking | `src/Ctrack.Api/SignIn.cs` |
| [admin.md](admin.md) | The separate admin console and local admin accounts | Admin features, admin login | `src/Ctrack.Admin/` |
| [inventory.md](inventory.md) | Assets and attached costs, products, food stock, receipts and receipt scanning, shopping list, price reports | Anything about items, stock, receipts, scanning, shopping or price/waste reports | `db/migrations/0004_inventory.sql`, `0005_receipt_scanning.sql`, `src/Ctrack.Api/InventoryEndpoints.cs`, `ReceiptScanEndpoints.cs` |
| [integrations.md](integrations.md) | Worker, job queue, provider plugins, import pipeline | Bank sync, OCR, classification, any background job | `src/Ctrack.Worker/` |
| [frontend.md](frontend.md) | UI plan, mockups, API usage rules | Building UI | `web/` |
| [deployment.md](deployment.md) | VM setup, compose, release pipeline, backups | Deploying, ops, CI | `deploy/`, `.github/workflows/` |
| [testing.md](testing.md) | Database privacy tests and in-memory HTTP tests for API and admin | Writing or running tests | `tests/` |

Decisions (ADRs, in `decisions/`):
- 0001 Backend in .NET 10
- 0002 PostgreSQL with row-level security as the authorization layer
- 0003 Admin console as a separate app with local accounts
- 0004 Integrations in a separate worker with a Postgres job queue
- 0005 Encryption: plan for end-to-end now, add it later
- 0006 Inventory: assets and products as separate models, stock as purchase batches

History: [CHANGELOG.md](CHANGELOG.md)
