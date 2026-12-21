# Administration
Summary: The admin console is a separate app with its own database of admin accounts (password + required authenticator), reachable only over the VPN. Admins manage people and watch the service; they cannot read anyone's finances. This page covers access, everyday tasks, and server-side operations.
Code: src/Ctrack.Admin/, deploy/
Related: install.md, security-privacy.md, deployment.md
Last updated: 2026-12-21

## What an admin can and cannot do

| Can | Cannot |
|---|---|
| See the user directory (name, email, sign-in providers, last seen, status) | See accounts, entries, categories, inventory, receipts, communities or agents |
| Disable and re-enable users | Sign in as a user or reset their Google/Entra login |
| See job queue and integration health (never credentials) | Read bank tokens or receipt photos |
| Run server operations (backups, updates, logs) | Decrypt backups on the server (the private key is offline) |

This is enforced by the database: the `ctrack_admin` role has no grants on financial tables (tests prove it).

## Access

- Connect to the VPN, then open `http://<ADMIN_BIND>:8081`.
- Sign in with user name and password, then the 6-digit authenticator code. A password alone never gets in; five wrong attempts lock the account for 15 minutes; sessions end after 30 minutes idle.
- There is no sign-up page and no password reset by email.

## Admin accounts (on the server)

```bash
cd /opt/ctrack
docker compose run --rm admin create-admin <name>        # new admin: password + authenticator enrolment
```

Lost authenticator or password, or someone leaves: remove the account and create a new one.

```bash
docker compose exec postgres psql -U postgres -d ctrack_admin \
  -c "delete from \"AspNetUsers\" where \"UserName\" = '<name>';"
```

## Everyday tasks

**Let a new person in.** Add their email to `CTRACK_ALLOWED_EMAILS` in `/opt/ctrack/.env` and run `docker compose up -d api` (or set `CTRACK_OPEN_REGISTRATION=true`). They sign in with Google or Microsoft; their ctrack account is created on first sign-in. Sharing with other people is done by the users themselves (communities, see sharing.md).

**Disable a user.** Overview › Users › *Disable*. Sign-in is refused from then on; their current session can last until it expires (at most 8 hours). Their data is kept and nobody else gains access to it. *Enable* restores access. Every change is in the audit log.

**Delete a user's data** (on request, GDPR): there is no button yet. Coordinate with the people they share accounts with, then remove the user in the database; shared accounts stay with their other members. Ask before doing this and keep a backup.

**Integrations and jobs.** Overview shows job counts by status and integration connections by provider and status. A `failed` job has used all retries; `expired` bank connections need the user to renew consent in the app.

**Receipt scanning.** Server-side OCR (Azure) is on when `RECEIPTS_AZURE_ENDPOINT` and `RECEIPTS_AZURE_KEY` are set. Users can instead pair their own local agent (receipt-agent.md); admins do not manage or see those.

## Server operations

```bash
cd /opt/ctrack
docker compose ps                         # status
docker compose logs -f --tail=100 api     # logs (also worker, admin, caddy, postgres, migrator)
docker compose restart api                # restart one service
docker compose up -d                      # apply .env changes
df -h; free -h                            # disk and memory
tail -n 20 backup.log                     # last backups
```

- **Updates and rollback:** see install.md, section 10.
- **Rotate a database password:** change it in `.env`, then `docker compose exec postgres psql -U postgres -c "alter role ctrack_app password '<new>'"` for the matching role, then `docker compose up -d`.
- **Rotate the sign-in secrets:** create a new Google/Entra client secret, update `.env`, `docker compose up -d api`.
- **Audit log:** `docker compose exec postgres psql -U postgres -d ctrack -c "select at, actor_kind, action, target from app.audit_log order by at desc limit 50"`. The log is append-only for the application roles.

## Planned

Passkeys for admin sign-in, an audit-log viewer and backup status in the console, retry/cancel for failed jobs.
