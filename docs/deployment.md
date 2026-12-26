# Deployment pipeline
Summary: How code gets from GitHub to the server: CI on every push, the release workflow that builds images and deploys over SSH after your approval, the agent release workflow, and the security workflows. One Vultr VM runs Docker Compose from /opt/ctrack.
Code: .github/workflows/ (ci.yml, release.yml, agent.yml, security-live.yml), .github/dependabot.yml, Dockerfile, deploy/
Related: install.md (setting it up), operations.md (running it), tls-and-dns.md, server-hardening.md, testing.md
Last updated: 2026-12-26

## The stack on the server

`/opt/ctrack` holds `docker-compose.yml`, `Caddyfile`, `backup.sh`, `ensure-settings.sh`, `start-stack.sh`, `postgres/init-roles.sh`, `.env` (never in git) and `web/` (the built web app). Services:

| Service | Image | Networks | Published |
|---|---|---|---|
| postgres | `postgres:17` | backend, admindb (internal, no internet) | nothing |
| migrator | `ghcr.io/<owner>/ctrack-migrator:<sha>` | backend | runs once per start, then exits; also the server's commands `reset-password` and `invite` (operations.md) |
| backup | same image, argument `backup` | backend | makes encrypted copies on request (backups.md) |
| api | `ctrack-api` | backend, edge | through Caddy only |
| worker | `ctrack-worker` | backend, edge (internet for integrations) | nothing |
| admin | `ctrack-admin` | admindb, adminnet, gatenet | `ADMIN_BIND:8081` (VPN address) |
| docker-gate | `ctrack-docker-gate` | gatenet (internal) | nothing; holds Docker's socket for the console (security-privacy.md) |
| plugin-… | `ctrack-plugin-…` | `plug-<id>` (internal) | nothing; stopped until installed in the console (plugins.md). `plugin-bank` also has `plug-bank-out`, a volume and the key `secrets/plugin-bank.key`, made by `ensure-settings.sh` |
| caddy | `caddy:2` | edge, adminnet | 80, 443/tcp, 443/udp |

The API, worker and admin start only after the migrator has finished successfully (`depends_on: service_completed_successfully`), so a failing migration never leaves the new code running against an old schema. Volumes: `pgdata` (database), `apikeys` and `adminkeys` (cookie keys), `caddy_data` and `caddy_config` (certificates).

Run exactly **one API container**: the upload rate limiter and the disabled-user cache live in its memory. Scaling out needs a shared rate limiter and cache first.

All five .NET images come from one `Dockerfile` (build argument `PROJECT`), run as a non-root user (except `docker-gate`, see security-privacy.md), and listen on 8080 inside the container.

## Workflows

| Workflow | Runs on | Does |
|---|---|---|
| `ci.yml` | every push and pull request | **build-test**: .NET build and all tests against Postgres. **web**: type-check and build. **deploy-config**: `docker compose config` with the example `.env`, `caddy validate`, shell syntax, the tests of the scripts, build numbers included. **easy-install**: installs and updates with `deploy/install.sh` and this branch's images (easy-install.md). **bootstrap**: runs the Vultr first-boot script on fresh Ubuntu 26.04 runners (Tailscale, WireGuard, none), checks the result (user, SSH, firewall, swap, generated `.env` with the same keys as `.env.example`) and that a second run changes nothing. **e2e**: the whole stack (Postgres, migrations, API in Development with the dev sign-in) with Playwright: the smoke tests on desktop and phone sizes and the attack suite (testing.md). **docker-gate**: the Docker gate with the real stack file and Docker: what it gives out and refuses, who reaches it, and that PostgreSQL logs no contents (`deploy/docker-gate.test.sh`). **docker**: builds all five images. |
| `bank-agent.yml` | pull requests that change it; by hand | Builds `ctrack-bank` for Windows and Linux, tests it on both, and publishes a release when asked to |
| `backup-agent.yml` | pull requests that change it; by hand | Builds `ctrack-backup`, installs it as a real service on Windows and Linux, and publishes a release when asked to |
| `release.yml` | by hand, or a tag `v*` | Takes the next build number (versions.md), builds and pushes the images tagged with the commit SHA, the number and `latest` to GHCR, and builds the web app in a job without secrets; a job puts the web app and the stack files into the image `ctrack-setup` for other people's installations (easy-install.md); then, after approval in the `production` environment, a job that has the server's key and runs nothing it downloaded copies the stack files and the web app over SSH, sets `CTRACK_VERSION=<sha>` in `.env`, `docker compose pull && docker compose up -d --remove-orphans`, prunes old images. Finally validates the Caddyfile and reloads Caddy; an invalid file fails the release and the site keeps its old settings. With a `version` it goes back to that release instead of building one (operations.md, Rollback). |
| `security-live.yml` | after a successful release, Mondays 05:17 UTC, by hand | Outside check of the live server (certificate, HTTPS, headers, public endpoints, open ports) and an OWASP ZAP baseline scan; opens or closes an issue labelled `security`. The repository is public, so neither the log nor the issue names the server or says what failed (operations.md, When the outside check fails). Needs the repository secret `CTRACK_DOMAIN`. |
| `agent.yml` | pull requests touching the agent, by hand | Builds the receipt agent bundles for Linux and Windows and tests the Linux one with the real model; before a release also the Windows one. Pull requests keep both as artifacts for 7 days; *Publish it* makes a GitHub release with the next build number (receipt-agent.md). |
| `agent-windows.yml` | pull requests changing the agent | The agent's own tests on Windows, and a PDF opened by the published programs. |
| `receipt-reading.yml` | pushes changing how receipts are read or the pinned model programs, by hand | Measures how well the real model reads made-up receipts (testing.md). |

Every action is pinned to a commit, with its version in a comment; Dependabot raises both. Secrets belong only into steps of a job that runs no package of others.

Dependabot opens weekly pull requests for NuGet packages, npm packages, GitHub Actions and Docker base images. Take patch and minor updates; hold major versions (.NET 11, Npgsql 11, OpenCvSharp 5) for a deliberate upgrade. The three OpenCvSharp packages must have the same version.

## Dependency security

- **NuGet audit on every restore** (`Directory.Build.props`): direct and transitive packages, advisories of moderate severity and above fail the build (NU1902–NU1904 as errors). A reviewed, time-limited exception is a `NuGetAuditSuppress` item there, under a comment with the reason, the issue and `expires YYYY-MM-DD`; CI fails after that date. There are no exceptions at present.
- **Transitive pinning** (`Directory.Packages.props`): versions listed there also replace older ones pulled in indirectly; a patched transitive package is pinned with a comment.
- **CI** also prints `dotnet list package --vulnerable --include-transitive` and runs `npm audit --audit-level=high` for the web app.
- **Base images**: `Dockerfile` uses the floating `10.0` tags and every image build pulls them fresh (`pull: true`), so each release carries the newest .NET 10 runtime patch. Release at least monthly for that reason.
- **SBOM and provenance**: release images are pushed with SBOM and provenance attestations (`docker buildx imagetools inspect ghcr.io/<owner>/ctrack-api:<sha> --format '{{ json .SBOM }}'`).
- The SDK is pinned in `global.json` (10.0.405, rolling forward to newer feature bands).

## Keeping Actions cheap

The repository is public, so GitHub's standard runners are free for it. Runs still cost time and are limited in number at once (and while the repository was private a day of heavy work used up the account's minutes). Therefore:

- `ci` runs once per pull request and on `main`, not again for every push to the branch; a newer push cancels the running one.
- The fresh-machine bootstrap tests (three VMs doing a full system upgrade) run only when `deploy/bootstrap/` or `ci.yml` change; Docker image builds only on pull requests.
- The agent workflows run only when the agent changes; no macOS bundle at all.
- **No self-hosted runner.** The repository is public, so anyone's pull request runs its code in `ci`. All workflows name GitHub's machines directly; there is no setting that could send them elsewhere.

## Release details

- The job `number` is the only one that may write to the repository, and does so for one tag. It has no secrets of the server, and runs no package of others.
- The deploy job runs in the GitHub environment `production`: it waits for a required reviewer, and only it can read `DEPLOY_HOST`, `DEPLOY_USER`, `DEPLOY_SSH_KEY` and `DEPLOY_KNOWN_HOSTS`. The SSH host key is pinned through `DEPLOY_KNOWN_HOSTS`.
- The web app is put there after the server has started: a server understands the pages from before it, because tabs stay open, but the server from before would drop what a new page sends. For the same reason a field that a page may leave out must keep what is stored. It is copied as a tarball and unpacked over the old files (`deploy/unpack-web.sh`); files not in the build are removed afterwards, except the assets of the build before it: tabs that are still open load parts of the build they started with. The page itself is never cached (`Caddyfile`). The release fails if a file of the build is missing or the live page's scripts don't load.
- `CTRACK_VERSION` pins every .NET image to the same commit. Rolling back means pointing it at an older one (operations.md).
- One that was part of a release that worked is never edited (`deploy/migrations.test.sh` compares with the last one). The only edits in the history are to files whose release had failed and been rolled back.
- Migrations are forward-only and must keep the previous app version working (add columns and tables; drop only in a later release once nothing uses them). A new migration is a new file in `db/migrations/`; shipped files are never edited.
- Images in GHCR are private; the server pulls them with a read-only token (install.md step 7).

## Changing the stack

- A new service or port: add it to `deploy/docker-compose.yml`, keep it off `edge` unless it must reach the internet, never publish a port without a bind address (server-hardening.md), and add the port to `CTRACK_ALLOWED_PORTS` only if it really must be public.
- A new setting: add it to `.env.example` with a comment, map it in `docker-compose.yml` with a safe default, and document it in install.md.
- Changes under `deploy/` reach the server only through the release workflow (it copies the files); after editing `.env` by hand, run `docker compose up -d`.
