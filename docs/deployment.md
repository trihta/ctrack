# Deployment and operations
Summary: One Vultr VM (1 GB to start) running Docker Compose from /opt/ctrack. GitHub Actions builds images to GHCR and deploys over SSH. Nightly encrypted backups go offsite.
Code: deploy/, Dockerfile, .github/workflows/
Related: architecture.md, admin.md
Last updated: 2026-12-21

## First-time server setup

The full step-by-step guide is install.md. In short:

1. Create a Vultr Cloud Compute VM (Ubuntu LTS, 1 GB). Add your SSH key; disable password login.
2. Install Docker Engine + compose plugin, `age`, `rclone`; enable unattended upgrades; firewall: allow 22 (ideally only from VPN), 80, 443, and the VPN port.
3. Set up WireGuard or Tailscale; note the server's VPN address for `ADMIN_BIND`.
4. `mkdir -p /opt/ctrack/postgres /opt/ctrack/web`, copy `deploy/.env.example` to `/opt/ctrack/.env`, fill it in, `chmod 600`.
5. Point DNS for `CTRACK_DOMAIN` at the VM.
6. In GitHub: environment `production` with secrets `DEPLOY_HOST`, `DEPLOY_USER`, `DEPLOY_SSH_KEY`, `DEPLOY_KNOWN_HOSTS`; add yourself as required reviewer.
7. Run the `release` workflow. Then create an admin: `cd /opt/ctrack && docker compose run --rm admin create-admin <name>`.

Optional: for receipt scanning, create an Azure AI Document Intelligence resource in an EU region and set `RECEIPTS_AZURE_ENDPOINT` and `RECEIPTS_AZURE_KEY`.

GHCR images are private by default: log the server in once with a read-only token (`docker login ghcr.io`).

## CI/CD

- `ci.yml` (every push/PR): restore, build, run tests against a Postgres service, build all four images.
- `release.yml` (manual or tag `v*`): push images tagged with the commit SHA and `latest`, build the web app (`web/dist`) and copy it with the stack files, set `CTRACK_VERSION`, `docker compose pull && up -d`. The migrator runs first; services start only if it succeeds.
- Dependabot: weekly NuGet, Actions and Docker updates.

## Backups

`/opt/ctrack/backup.sh` from cron (03:00): `pg_dump` of both databases, encrypted with `age` to `BACKUP_AGE_RECIPIENT` (keep the private key off the server), copied with rclone, 30-day retention. Test a restore monthly:
`age -d -i key.txt ctrack-<stamp>.dump.age | pg_restore -d <scratch db>`.

## Rollback

Set `CTRACK_VERSION` in `.env` to the previous SHA and `docker compose up -d`. Migrations are forward-only, so write them to be compatible with the previous app version.
