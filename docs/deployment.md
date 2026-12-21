# Deployment pipeline
Summary: How code gets from GitHub to the server: CI on every push, the release workflow that builds images and deploys over SSH after your approval, the agent release workflow, and the security workflows. One Vultr VM runs Docker Compose from /opt/ctrack.
Code: .github/workflows/ (ci.yml, release.yml, agent.yml, security-live.yml), .github/dependabot.yml, Dockerfile, deploy/
Related: install.md (setting it up), operations.md (running it), tls-and-dns.md, server-hardening.md, testing.md
Last updated: 2026-12-21

## The stack on the server

`/opt/ctrack` holds `docker-compose.yml`, `Caddyfile`, `backup.sh`, `postgres/init-roles.sh`, `.env` (never in git) and `web/` (the built web app). Services:

| Service | Image | Networks | Published |
|---|---|---|---|
| postgres | `postgres:17` | backend (internal, no internet) | nothing |
| migrator | `ghcr.io/<owner>/ctrack-migrator:<sha>` | backend | runs once per start, then exits |
| api | `ctrack-api` | backend, edge | through Caddy only |
| worker | `ctrack-worker` | backend, edge (internet for integrations) | nothing |
| admin | `ctrack-admin` | backend, adminnet | `ADMIN_BIND:8081` (VPN address) |
| caddy | `caddy:2` | edge | 80, 443/tcp, 443/udp |

The API, worker and admin start only after the migrator has finished successfully (`depends_on: service_completed_successfully`), so a failing migration never leaves the new code running against an old schema. Volumes: `pgdata` (database), `apikeys` and `adminkeys` (cookie keys), `caddy_data` and `caddy_config` (certificates).

Run exactly **one API container**: the upload rate limiter and the disabled-user cache live in its memory. Scaling out needs a shared rate limiter and cache first.

All four .NET images come from one `Dockerfile` (build argument `PROJECT`), run as a non-root user, and listen on 8080 inside the container.

## Workflows

| Workflow | Runs on | Does |
|---|---|---|
| `ci.yml` | every push and pull request | **build-test**: .NET build and all tests against Postgres. **web**: type-check and build. **deploy-config**: `docker compose config` with the example `.env`, `caddy validate`, shell syntax. **bootstrap**: runs the Vultr first-boot script on fresh Ubuntu 24.04 and 26.04 runners (Tailscale and WireGuard), checks the result (user, SSH, firewall, swap, generated `.env` with the same keys as `.env.example`) and that a second run changes nothing. **e2e**: the whole stack (Postgres, migrations, API in Development with the dev sign-in) with Playwright: the smoke tests on desktop and phone sizes and the attack suite (testing.md). **docker**: builds all four images. |
| `release.yml` | by hand, or a tag `v*` | Builds and pushes the images tagged with the commit SHA and `latest` to GHCR; then, after approval in the `production` environment: builds the web app, copies the stack files and the web app over SSH, sets `CTRACK_VERSION=<sha>` in `.env`, `docker compose pull && docker compose up -d --remove-orphans`, prunes old images. |
| `security-live.yml` | after a successful release, Mondays 05:17 UTC, by hand | Outside check of the live server (certificate, HTTPS, headers, public endpoints, open ports) and an OWASP ZAP baseline scan; opens, updates or closes an issue labelled `security`. Needs the repository variable `CTRACK_DOMAIN`. |
| `agent.yml` | pull requests touching the agent, tags `agent-v*`, by hand | Builds the receipt agent bundles per platform and publishes a GitHub release (receipt-agent.md). |

Dependabot opens weekly pull requests for NuGet packages, npm packages, GitHub Actions and Docker base images. Take patch and minor updates; hold major versions (.NET 11, Npgsql 11, ImageSharp 4) for a deliberate upgrade: ImageSharp 4 also changes its licence terms.

## Dependency security

- **NuGet audit on every restore** (`Directory.Build.props`): direct and transitive packages, advisories of moderate severity and above fail the build (NU1902–NU1904 as errors). A reviewed, time-limited exception is a `NuGetAuditSuppress` item there, under a comment with the reason, the issue and `expires YYYY-MM-DD`; CI fails after that date. Current exception: ImageSharp 3.1.11 in the receipt agent, until 2027-01-31 (#39), because patched versions need a Six Labors licence key.
- **Transitive pinning** (`Directory.Packages.props`): versions listed there also replace older ones pulled in indirectly; a patched transitive package is pinned with a comment.
- **CI** also prints `dotnet list package --vulnerable --include-transitive` and runs `npm audit --audit-level=high` for the web app.
- **Base images**: `Dockerfile` uses the floating `10.0` tags and every image build pulls them fresh (`pull: true`), so each release carries the newest .NET 10 runtime patch. Release at least monthly for that reason.
- **SBOM and provenance**: release images are pushed with SBOM and provenance attestations (`docker buildx imagetools inspect ghcr.io/<owner>/ctrack-api:<sha> --format '{{ json .SBOM }}'`).
- The SDK is pinned in `global.json` (10.0.405, rolling forward to newer feature bands).

## Release details

- The deploy job runs in the GitHub environment `production`: it waits for a required reviewer, and only it can read `DEPLOY_HOST`, `DEPLOY_USER`, `DEPLOY_SSH_KEY` and `DEPLOY_KNOWN_HOSTS`. The SSH host key is pinned through `DEPLOY_KNOWN_HOSTS`.
- The web app is copied as a tarball and unpacked over the old files; stale files are removed afterwards, so open browser tabs keep loading their assets during a deploy.
- `CTRACK_VERSION` pins every .NET image to the same commit. Rolling back means pointing it at an older SHA (operations.md).
- Migrations are forward-only and must keep the previous app version working (add columns and tables; drop only in a later release once nothing uses them). A new migration is a new file in `db/migrations/`; shipped files are never edited.
- Images in GHCR are private; the server pulls them with a read-only token (install.md step 7).

## Changing the stack

- A new service or port: add it to `deploy/docker-compose.yml`, keep it off `edge` unless it must reach the internet, never publish a port without a bind address (server-hardening.md), and add the port to `CTRACK_ALLOWED_PORTS` only if it really must be public.
- A new setting: add it to `.env.example` with a comment, map it in `docker-compose.yml` with a safe default, and document it in install.md.
- Changes under `deploy/` reach the server only through the release workflow (it copies the files); after editing `.env` by hand, run `docker compose up -d`.
