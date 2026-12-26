# Architecture
Summary: Five .NET services and PostgreSQL in Docker Compose on one VM. Caddy is the only public entry point; the admin console is published only on a VPN address.
Code: src/Ctrack.Api, src/Ctrack.Admin, src/Ctrack.DockerGate, src/Ctrack.Worker, src/Ctrack.Migrator, src/Ctrack.Core, deploy/docker-compose.yml
Related: deployment.md, security-privacy.md, integrations.md
Last updated: 2026-12-26

## Services

| Service | Role | DB role | Network |
|---|---|---|---|
| caddy | TLS, static frontend, reverse proxy to `/api`, `/auth`, `/health` | none | public 80/443 |
| api (`Ctrack.Api`) | User-facing JSON API; sign-in with Google, Microsoft, any OpenID Connect provider or a password (auth.md) | `ctrack_app` | backend + edge |
| worker (`Ctrack.Worker`) | Job queue, integrations, imports | `ctrack_worker` | backend + edge (needs outbound internet) |
| admin (`Ctrack.Admin`) | Admin console, local accounts | `ctrack_admin` + own DB | admindb + adminnet + gatenet, port bound to `ADMIN_BIND` |
| docker-gate (`Ctrack.DockerGate`) | The console's only way to Docker: state, logs and restarts of Talerino's own containers (security-privacy.md) | none | gatenet (internal, shared only with admin) |
| migrator (`Ctrack.Migrator`) | Applies `db/migrations` then exits | `ctrack_owner` | backend |
| backup (the migrator's image) | Makes encrypted copies of both databases and the documents on request. The only service with the superuser's password: no way in, no internet, and it holds only the public half of the recovery key (backups.md) | superuser | backend |
| plugin-example, plugin-bank | Plugins: only asked by the API and the worker, no database, no password (plugins.md). The bank plugin holds people's bank keys, sealed, on a volume of its own (bank-plugin.md) | none | one internal network each; the bank also has a way out |
| postgres | Two databases: `ctrack` and `ctrack_admin` | — | backend + admindb (internal, no internet) |

`Ctrack.Core` holds shared code: `Db` (runs work as a user, see security-privacy.md), domain constants and the audit helper.

## Request flow (user)

Browser → Caddy → API. The API reads the user id from its cookie, opens a transaction, sets `app.user_id`, and runs SQL as `ctrack_app`. Row-level security filters every row. Errors from RLS (`42501`) become HTTP 403.

## Background work

Anything that should not block a request (bank sync, OCR, recalculations, emails) is a row in `app.jobs`. The worker claims jobs with `FOR UPDATE SKIP LOCKED`. See integrations.md.

## Why one VM

Personal/household scale. The 1 GB Vultr plan fits Postgres plus three small .NET processes; move to 2 GB when OCR or ML models are added. Managed Postgres is an option later (only the connection strings change).
