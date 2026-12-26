# Talerino documentation (overview)

Talerino (technical name: `ctrack`) is a self-hosted personal and household budget tracker: a general ledger with real and virtual accounts, debit and credit cards, categories, budgets and cost splitting between people, plus an inventory of assets, consumables and food with costs attached. People share through communities (households) with per-entry privacy. Several people can share accounts, and each entry can hide its details from others while its amount still counts. The name is written Talerino wherever people read it; technical names stay `ctrack`.

It runs as five .NET 10 services and PostgreSQL on one small VM: a public **API**, a separate **admin console** reachable only over a VPN, a **worker** for integrations and background jobs, a **migrator**, and a small **Docker gate** through which the console sees and restarts the others. Caddy serves the frontend and terminates TLS. Optionally, users run a **local receipt agent** on their own computer.

Non-negotiable rules:
- **PostgreSQL row-level security is the final guard** on who sees what. API checks are a convenience, never the only check.
- **Admins can never read anyone's finances.** The admin role has no grants on financial tables; phase 2 adds end-to-end encryption so not even the server can.
- Every schema change is a new migration file; shipped migrations are never edited.

Read the topic files a task touches. When in doubt, read more; correctness beats saving context.

| File | Summary | Read it when… | Main code |
|---|---|---|---|
| [easy-install.md](easy-install.md) | One script for any Linux computer with Docker: addresses, updating, removing | Installing at home; changing the installer | `deploy/install.sh` |
| [demo.md](demo.md) | A server for visitors: an account with sample data for each, deleted after two hours | The demo, the sample data | `src/Ctrack.Api/DemoEndpoints.cs`, `Data/sample.sql` |
| [install.md](install.md) | Step-by-step installation on a Vultr VM: accounts, server, DNS, hardening, VPN, sign-in, deploys, certificate, first admin, backups, security checks | Setting up or rebuilding a server | `deploy/`, `.github/workflows/release.yml` |
| [tls-and-dns.md](tls-and-dns.md) | Let's Encrypt certificates through Caddy, DNS and CAA records, staging CA, rate limits, certificate troubleshooting | Anything about HTTPS, certificates, DNS or the domain | `deploy/Caddyfile` |
| [server-hardening.md](server-hardening.md) | What is exposed and why; SSH, firewalls (and Docker bypassing UFW), VPN, updates, secrets; checklist | Changing ports, firewall, SSH or where secrets live | `deploy/docker-compose.yml` |
| [operations.md](operations.md) | Runbook: routine checks, logs, monitoring, deploy and rollback, Postgres upgrades, backups and restores, rotating secrets, incidents | Running the server after installation; something is wrong | `deploy/`, `.github/workflows/` |
| [admin.md](admin.md) | What admins can do, admin accounts, everyday tasks in the console | Managing people and admins | `src/Ctrack.Admin/`, `deploy/` |
| [architecture.md](architecture.md) | Services, how they talk, request flow | Adding a service, changing how parts connect | `src/*/Program.cs`, `deploy/docker-compose.yml` |
| [data-model.md](data-model.md) | Tables, entry model, money handling | Any schema, query or ledger change | `db/migrations/`, `src/Ctrack.Api/Endpoints.cs` |
| [security-privacy.md](security-privacy.md) | Roles, RLS, visibility, encryption plan, threat model | Anything touching permissions, sharing, admin, user data or encryption | `db/migrations/0002_security.sql` |
| [auth.md](auth.md) | Ways to sign in and who sets them up, local accounts, second factor, sessions, CSRF | Sign-in, cookies, connecting accounts, a new sign-in method | `src/Ctrack.Core/SignInKinds.cs`, `src/Ctrack.Api/SignInEndpoints.cs`, `db/migrations/0033_sign_in.sql` |
| [backups.md](backups.md) | Backups to someone's computer: a user's own data, or the whole server encrypted | Backups, export, a new table with users' data | `db/migrations/0019_backups.sql`, `src/Ctrack.Api/BackupEndpoints.cs` |
| [documents.md](documents.md) | Files kept with what they are about; how they are encrypted and stored | Documents, uploads, file storage | `db/migrations/0020_documents.sql`, `src/Ctrack.Core/FileVault.cs`, `src/Ctrack.Api/DocumentEndpoints.cs` |
| [projects.md](projects.md) | Estimates for bigger purchases: sections, offers, reserve, budget | Projects and their totals | `db/migrations/0016_projects.sql`, `src/Ctrack.Api/ProjectEndpoints.cs` |
| [import-export.md](import-export.md) | Excel, CSV and bank statements in and out, matching, undo | Import, export, or a new list | `src/Ctrack.Core/Import/`, `src/Ctrack.Api/ImportExportEndpoints.cs` |
| [sharing.md](sharing.md) | Communities, roles, what can be shared with whom | Anything about sharing, invitations, households | `0006_communities.sql`, `0013_community_ownership.sql`, `CommunityEndpoints.cs` |
| [inventory.md](inventory.md) | Assets and attached costs, products, food stock, receipts and receipt scanning, shopping list, price reports | Anything about items, stock, receipts, scanning, shopping or price/waste reports | `db/migrations/0004_inventory.sql`, `0005_receipt_scanning.sql`, `src/Ctrack.Api/InventoryEndpoints.cs`, `ReceiptScanEndpoints.cs` |
| [exchange-rates.md](exchange-rates.md) | ECB rates, converting totals, transfers between currencies | Anything that adds up amounts of several accounts | `db/migrations/0021_exchange_rates.sql`, `src/Ctrack.Worker/ExchangeRates.cs` |
| [cost-centres.md](cost-centres.md) | What something costs, whoever paid; parts of a payment | Cost centres, splitting a payment | `db/migrations/0044_cost_centres.sql`, `src/Ctrack.Api/CostCentreEndpoints.cs` |
| [analytics.md](analytics.md) | Income and spending by period and by what one asks for; the query line | Analytics, a new field to filter by | `src/Ctrack.Api/AnalyticsEndpoints.cs`, `web/src/analytics.ts` |
| [forecasts.md](forecasts.md) | Income, spending and savings planned for a period by category, compared with the ledger | Forecasts, budgets | `db/migrations/0022_forecasts.sql`, `src/Ctrack.Api/ForecastEndpoints.cs`, `web/src/forecast.ts` |
| [planned.md](planned.md) | Planned and repeating costs, bills from payment slips (UPN QR), loan instalments, paying them | Anything about due dates, bills, payment slips or loans | `db/migrations/0010_planned_costs.sql`, `src/Ctrack.Api/PlannedEndpoints.cs`, `web/src/pages/Planned.tsx`, `web/src/bill.ts` |
| [calendar.md](calendar.md) | The dates the app knows, by month, and the secret address other calendars read | A new kind of date; the feed | `db/migrations/0040_calendar.sql`, `src/Ctrack.Api/CalendarEndpoints.cs` |
| [loans.md](loans.md) | Interest, instalments, the plan, paying and repaying a loan | Anything about loans | `db/migrations/0028_assets_and_loans.sql`, `src/Ctrack.Api/LoanEndpoints.cs`, `web/src/loans.tsx` |
| [receipt-agent.md](receipt-agent.md) | Local OCR agent: bundle, desktop app, pairing, sharing, status and metrics, settings pulled from the server, protocol, building | The agent, local OCR, its releases | `src/Ctrack.ReceiptAgent.Core/`, `src/Ctrack.ReceiptAgent/`, `src/Ctrack.ReceiptAgent.Desktop/`, `agent/`, `AgentEndpoints.cs` |
| [integrations.md](integrations.md) | Worker, job queue, provider plugins, import pipeline | Bank sync, OCR, classification, any background job | `src/Ctrack.Worker/` |
| [plugins.md](plugins.md) | What a plugin is, its description, installing, rules | Anything about plugins; a new one | `plugins/`, `src/Ctrack.Plugins/` |
| [bank-plugin.md](bank-plugin.md) | The bank through Enable Banking: where the keys are, the approval, reading | The bank plugin, `ctrack-bank` | `src/Ctrack.Banking/`, `src/Ctrack.Plugin.Bank/`, `src/Ctrack.BankAgent/` |
| [frontend.md](frontend.md) | React web app: structure, running locally, deploy, UI rules | Building UI | `web/` |
| [design.md](design.md) | How it looks and what a page is made of: layout, colours, sizes, components, phone | Changing or adding any screen | web/src/styles.css, ui.tsx, panel.tsx, Choose.tsx |
| [deployment.md](deployment.md) | The stack on the server and the workflows: CI, release, security-live, agent | Changing the pipeline or stack | `deploy/`, `.github/workflows/` |
| [versions.md](versions.md) | Build numbers, which builds work together, publishing, what to do when an interface changes | Publishing anything; changing what the server and an agent say to each other, or how backups are made | `compatibility.json`, `src/Ctrack.Versions/`, `deploy/build-number.sh` |
| [testing.md](testing.md) | Database privacy tests, in-memory HTTP tests, browser end-to-end tests, the attack suite | Writing or running tests | `tests/`, `web/e2e/`, `web/attack/` |

Decisions (ADRs, in `decisions/`):
- 0001 Backend in .NET 10
- 0002 PostgreSQL with row-level security as the authorization layer
- 0003 Admin console as a separate app with local accounts
- 0004 Integrations in a separate worker with a Postgres job queue
- 0005 Encryption: plan for end-to-end now, add it later
- 0006 Inventory: assets and products as separate models, stock as purchase batches
- 0007 Communities as the unit of sharing
- 0008 Local receipt agent with a bundled vision model
- 0009 Frontend in React with Vite
- 0010 Plugins: described, only asked, drawn by Talerino

History: [CHANGELOG.md](CHANGELOG.md)
