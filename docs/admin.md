# Administration
Summary: The admin console is a separate app with its own database of admin accounts (password + required authenticator), reachable only over the VPN. Admins manage people and watch the service; they cannot read anyone's finances. This page covers access, everyday tasks, and server-side operations.
Code: src/Ctrack.Admin/, src/Ctrack.DockerGate/, deploy/
Related: install.md, operations.md, security-privacy.md, server-hardening.md
Last updated: 2026-12-23

## What an admin can and cannot do

| Can | Cannot |
|---|---|
| Set up the ways to sign in, who may join, and invite people | See a stored secret, set or reset a password, switch off somebody's second factor, or connect a way to sign in to a person |
| See the user directory (name, email, sign-in providers, last seen, status) | See accounts, entries, categories, inventory, receipts, communities or agents |
| Disable and re-enable users | Sign in as a user |
| See job queue and integration health (never credentials) | Read bank tokens or receipt photos |
| Set the system defaults (currency, visibility of details, ledger view, regional format) that users start with | See or change a user's own settings |
| See how Talerino's own services are doing, read their logs and restart most of them | Reach Docker itself, other programs on the server, or anyone's data in a log |
| See how big the database is and what it is doing, stop a stuck query, and look into six technical tables | Look into any other table, or write SQL |
| See which build the server is and how many computers run which build of the agents | See whose computers those are |
| Run server operations over SSH (backups, updates) | Decrypt backups on the server (the private key is offline) |

This is enforced by the database: the `ctrack_admin` role has no grants on financial tables (tests prove it).

## Access

- With a VPN: connect to it, then open `http://<ADMIN_BIND>:8081`. Without a VPN: from an allowlisted IP, open `https://<domain>:8443` (server-hardening.md).
- Sign in with user name and password, then the 6-digit authenticator code. A password alone never gets in; five wrong attempts lock the account for 15 minutes; sessions end after 30 minutes idle. Each session is compared with the account once a minute; the renewed one keeps the mark of the second factor (`OnRefreshingPrincipal` in `Program.cs`).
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

**System defaults.** Admin console › System defaults. They apply to every user who has not chosen otherwise under Settings › Defaults, at once. The values are visible to all users, so never put anything confidential there.

**Ways to sign in.** Admin console › Sign-in. A card for each: Google, Microsoft, any other OpenID Connect provider, and a password. *Turn on* shows the fields, a short guide and the callback address to register at the provider. A secret can be entered, never read. *Test* checks what can be checked without a person. What stands in `.env` shows as "from the server's settings" until it is saved here. The last way that works stays on, and you are asked when people would be shut out.

**Let a new person in.** Two ways, both under Sign-in:
- *Who may join*: their address on the list, when they come with Google or a Microsoft directory named in `.env` (`ENTRA_TENANT_ID`, `ENTRA_ALLOWED_TENANT_IDS`).
- *Invitations*: for a password, or when their provider's address doesn't count. You get a link once and send it yourself; it works for 7 days. The person can connect their provider afterwards. It makes a new account: somebody who has one already adds a password in their profile.

Sharing with other people is done by the users themselves (communities, see sharing.md).

**Somebody can't get in any more.** They have a recovery code or another connected way: they can help themselves, the sign-in page says how. Otherwise only the server's command helps (operations.md, "Lost access"). The console can't, on purpose.

**Disable a user.** Overview › Users › *Disable*. Sign-in is refused from then on; an open session is refused within 30 seconds, and their receipt agents stop at once. Their data is kept and nobody else gains access to it. *Enable* restores access. Every change is in the audit log.

**See whether everything runs, restart a service.** Admin console › Services: state, since when, how often it had to be started again, version. *Restart* asks first and is written to the audit log with your name. The web server can't be restarted from here (it is the way in), nor the Docker gate itself. When you restart the console, the page opens again by itself and you stay signed in. If the database doesn't answer, nothing can be restarted from the console, because the audit log can't be written; use SSH (operations.md).

**Look at the logs.** Admin console › Logs: what the services have written down, newest first. Choose a service, only warnings or errors, a time (UTC) or a word. *Refresh every 10 seconds* stops after 10 minutes, so that an open page doesn't keep you signed in for good. Anything that could be somebody's data shows as "(hidden)"; it is taken out before it reaches the console. At most the newest 5,000 lines of each service are looked through; for the past choose *From and to*.

**Look at the database.** Admin console › Database: size, connections and what they are doing, the size of every table, and the contents of a few technical ones (migrations, jobs, server backups, system defaults, currencies, exchange rates). A connection that "waits for" another one can be stuck; *Stop* ends a query of the app or the background work that has run for more than 5 seconds. What it was changing is undone, and it is written to the audit log.

**See which versions are in use.** Admin console › Versions: the server's build, the state of the database, how many computers run which build of the agents, and which builds work together (versions.md).

**Back up the whole server** to a computer of yours: Backups (backups.md).

**Delete a user's data** (on request, GDPR): there is no button yet. Coordinate with the people they share accounts with, then remove the user in the database; shared accounts stay with their other members. Ask before doing this and keep a backup.

**Integrations and jobs.** Overview shows job counts by status and integration connections by provider and status. A `failed` job has used all retries; `expired` bank connections need the user to renew consent in the app.

**Receipt scanning.** Server-side OCR (Azure) is on when `RECEIPTS_AZURE_ENDPOINT` and `RECEIPTS_AZURE_KEY` are set. Users can instead pair their own local agent (receipt-agent.md); admins do not manage or see those.

## Server operations

Logs, updates, rollback, backups and restores, rotating secrets and incident handling are in operations.md. Securing the server itself is server-hardening.md.

## Planned

Passkeys for admin sign-in, an audit-log viewer in the console, retry/cancel for failed jobs.
