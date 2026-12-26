# Operations runbook
Summary: Running ctrack after installation: routine checks, logs, monitoring, updates and rollback, backups and restores, rotating secrets, and what to do when something goes wrong (server down, disk full, lost keys, suspected break-in).
Code: deploy/ (docker-compose.yml, backup.sh, Caddyfile), .github/workflows/release.yml, .github/workflows/security-live.yml
Related: install.md, deployment.md, server-hardening.md, tls-and-dns.md, admin.md
Last updated: 2026-12-26

All commands run on the server as `deploy` in `/opt/ctrack` unless noted.

## Routine

| When | What |
|---|---|
| After every deploy | GitHub › Actions: `release` green, then `security-live` green. Open the app, sign in. |
| Weekly (automatic) | `security-live` runs Monday morning; a failure opens an issue labelled `security`, without details (see When the outside check fails). |
| Weekly | `tail -n 7 backup.log`: seven `backup … done` lines. Merge Dependabot pull requests that pass CI. |
| Monthly | Release (picks up base image updates). `df -h`, `free -h`. Skim `docker compose logs --since 720h api \| grep -c ' fail'`. |
| Every 3 months | Restore test (below). Review admins in the console and devices in the VPN. |
| Yearly | Rotate the backup key and deploy key; check the Ubuntu LTS version. |

## Looking at the system

Most of this is also in the admin console: Services, Logs and Database (admin.md). On the server:

```bash
docker compose ps                               # every service running; migrator "exited (0)"
docker compose logs -f --tail=100 api           # also: worker, admin, backup, docker-gate, caddy, postgres, migrator
docker compose logs --since 1h api | grep -iE 'error|fail|exception'
docker stats --no-stream                        # memory per container
df -h / ; free -h ; uptime
curl -s https://$(grep ^CTRACK_DOMAIN .env | cut -d= -f2)/health
docker compose exec postgres psql -U postgres -d ctrack -c "select status, count(*) from app.jobs group by status"
# Audit log (append-only for the application roles)
docker compose exec postgres psql -U postgres -d ctrack -c "select at, actor_kind, action, target from app.audit_log order by at desc limit 50"
```

Logs never contain amounts, payees or notes (security-privacy.md); they do contain user ids, paths and errors. PostgreSQL is told to leave out the failed statement and its values. To see them while looking for a fault, for one connection only: `docker compose exec postgres psql -U postgres -d ctrack`, then `\errverbose` after the error.

**The console's Services and Logs pages say that the Docker gate is missing or doesn't answer:** `docker compose ps docker-gate`, `docker compose logs docker-gate`, then `docker compose up -d docker-gate admin`. "It can't reach Docker" means that `/var/run/docker.sock` isn't where Docker listens on this server.

**The Database page doesn't show what the connections are doing:** on servers set up before this page existed the backup service adds the missing right each time it starts: `docker compose restart backup`. Without it: `docker compose exec postgres psql -U postgres -c "grant ctrack_app, ctrack_worker to ctrack_owner with inherit true, set false"`.

## Monitoring

- **Uptime:** point a free external monitor (UptimeRobot, Better Stack, Healthchecks) at `https://<domain>/health` every 5 minutes. It answers 200 only when the API can reach the database.
- **Certificate and exposure:** the `security-live` workflow (after deploys and weekly): certificate days left, HTTPS redirect, headers, open ports, public endpoints, OWASP ZAP baseline. Set the repository secret `CTRACK_DOMAIN` to enable it.
- **Backups:** make the cron job ping a dead-man's switch so silence is noticed: create a check at healthchecks.io (free) and change the cron line to `0 3 * * * /opt/ctrack/backup.sh >> /opt/ctrack/backup.log 2>&1 && curl -fsS -m 10 --retry 3 https://hc-ping.com/<uuid>`. You get an email when a night is missed.
- **Disk:** the backup cron output and Docker logs are the usual growers (server-hardening.md sets log limits). Alert yourself if `/` passes 80%: Healthchecks can also receive `df` output, or Vultr's monitoring can alert on disk.

### When the outside check fails

The repository is public, so `security-live` publishes only that something failed. To see what, run the same check from a computer outside the server's network:

```bash
security/live-check.sh budget.example.com
mkdir -p zap && chmod 777 zap && cp security/zap-rules.tsv zap/
docker run --rm -v "$PWD/zap:/zap/wrk:rw" ghcr.io/zaproxy/zaproxy:stable zap-baseline.py -t https://budget.example.com -c zap-rules.tsv -r zap.html -m 3 -I
```

The first needs curl and openssl, and nmap for the open ports. The second writes `zap/zap.html`. Don't put either report into an issue.

## Deploying and updating

- Merge to `main`, then GitHub › Actions › **release** › Run workflow, and approve `production`. The workflow builds images tagged with the commit SHA, builds the web app, copies stack files and the web app to `/opt/ctrack`, sets `CTRACK_VERSION=<sha>` in `.env`, pulls and restarts. The migrator runs first; the API, worker and admin start only if it succeeds. See deployment.md for the details.
- Downtime: a few seconds while containers restart. Open browser tabs keep working (the web app is unpacked in place).
- Plugins are in the profile `plugins`: `bash start-stack.sh` starts the version in `.env` with them; `docker compose up -d` alone leaves them as they are.
- Configuration-only change (`.env`): `docker compose up -d` recreates only the services whose settings changed.
- Base images (`postgres:17`, `caddy:2`): `docker compose pull postgres caddy && docker compose up -d postgres caddy`. Minor Postgres updates are safe this way; **a major version (17 → 18) needs a dump and restore**, see below.

### Rollback

1. Find the previous good build number: the tags `server-…` in GitHub, or the summary of the last runs of `release`. For a release from before the numbers, its full commit SHA.
2. GitHub › Actions › **release** › Run workflow, put it under *version* (`101`), and approve `production`. It builds no images, but takes that version's stack files along, so also a version with other services than today's (before the Docker gate, for example) starts as it did then.
   It warns when agents or backups would then be too new (versions.md); the console shows it under Versions.
   Without GitHub, on the server: `sed -i 's/^CTRACK_VERSION=.*/CTRACK_VERSION=101/' .env && docker compose up -d` (a build number, or a commit SHA)
   Back to a version from before the Docker gate (2026-12-23): there is no gate image for it, and the server still has today's stack file, so name the services: `docker compose up -d api worker backup admin caddy`.
3. Migrations are forward-only and written so the previous version still runs on the new schema; a rollback never needs a database restore unless a migration itself destroyed data (none do).
4. Fix forward on `main`, release again.

### Moving to another owner

The images are at `ghcr.io/<owner>/`. The release sets `GITHUB_OWNER` in `.env` to the owner of the repository, after it has checked from the server that every image can be fetched; if not, it stops before it changes anything. The packages of a new owner start private: make each public (GitHub › the organisation › Packages › the package › Package settings › Change visibility), or give the server a token that may read them (`docker login ghcr.io`), and run the release again.

The repository moved from `trihta/ctrack` to `talerino/talerino-server` on 2026-12-26. The images of the releases before that stay at `ghcr.io/trihta/`; going back finds them there. Do not delete them while such a version could be needed, and do not make a new repository `trihta/ctrack`: GitHub's redirects from the old address would end.

### Postgres major upgrade

**Not tried yet with 18: go through it on a test server first.** The data moves as a dump into a **new** volume; the old volume stays untouched as the way back.

In one pull request, so that no release has only half of it:
- `deploy/docker-compose.yml`: `postgres:18`, and a new volume `pgdata18` in place of `pgdata`, mounted at `/var/lib/postgresql`. From 18 on the image keeps its data in a folder per version below that and refuses to start with a volume at the old place, `/var/lib/postgresql/data`.
- `Dockerfile`: `postgresql-client-18`. A dump made with the client of an older version is refused by the server, so the console's backup would fail.
- `postgres:17` in CI and in the tests of `deploy/`.

Then on the server:
1. Backup now: `./backup.sh`, and check that it says *done*.
2. `docker compose stop caddy api worker admin backup`. From here on nobody can change anything.
3. `for d in ctrack ctrack_admin; do docker compose exec -T postgres pg_dump -U postgres -Fc $d > $d.dump; done; ls -l *.dump`
4. Run the release. It starts with the empty new volume: roles from `.env`, empty databases. Stop everything but Postgres again (step 2).
5. Put both dumps in, as under Real restore below, from "alter database" on (they are empty; drop the `_before` ones afterwards). The documents stay where they are.
6. `docker compose up -d`, check `/health`, sign in, compare a balance you know. Then delete the dumps.
7. Going back: undo the pull request and release; the old volume `ctrack_pgdata` still has everything up to step 2. Delete it (`docker volume rm ctrack_pgdata`) only after some good days and a restore test of a new backup.

## Backups and restores

Is the nightly backup installed? `crontab -l` as `deploy` must show a line with `backup.sh`; `tail backup.log` tells how it went. (`finish-setup.sh` from before 2026-12-23 could leave the crontab empty.)

What `backup.sh` does (nightly at 03:00): `pg_dump` of `ctrack` and `ctrack_admin`, the documents and a manifest (versions.md), encrypted with `age` to `BACKUP_AGE_RECIPIENT`, copied to `BACKUP_RCLONE_REMOTE`, 30 days kept locally and offsite. The server holds only the public half of the key: it can write backups but never read them.

Not in the backups, on purpose: Docker volumes with cookie keys (users just sign in again) and certificates (Caddy gets new ones). Keep `.env` in your password manager: the passwords in it must match a restored database.

### Restore test (every 3 months, on your computer)

```bash
rclone copy <remote>:<bucket>/ctrack ./restore --include "*-<stamp>.*.age"
bash deploy/restore-check.sh ./restore ctrack-backup-key.txt
```

From a copy of the repository, with Docker and `age`. For a copy of the backup program unpack its `.tar` into a folder and name that one. The script restores both databases into a throw-away PostgreSQL with the real roles, ends at the first error, looks at the data as the app does, and checks that every document the database knows is in the backup. Only **GOOD** at the end counts. The newest entry should be from the day before the backup. Write the date of the test in issue #13 or your notes.

It doesn't open a document or sign anybody in. Once a year put a backup on a second machine with your `.env` (Real restore below, or easy-install.md), sign in, compare a balance you know and open a document.

### Real restore

Run `deploy/restore-check.sh` with this backup first (above). Only go on when it says GOOD.

Then ask the server whether it is new enough for the copy. The manifest is `manifest.json.age` in the backup program's copy, `manifest-<stamp>.json.age` from `deploy/backup.sh`; decrypt it on your computer like the dump. Copies from before the build numbers have none; skip this for them.

```bash
docker compose run --rm --no-deps -T migrator check-copy < manifest.json
```

If it says that the copy needs a newer server, release that one first.

On the same server (data loss, bad manual change):

```bash
docker compose stop api worker admin backup   # backup too: it must not replace the last copy while half is restored
age -d -i key.txt ctrack-<stamp>.dump.age > ctrack.dump        # decrypt on your computer, then scp the .dump over
# the database of before stays, under another name, until you are sure
docker compose exec -T postgres psql -v ON_ERROR_STOP=1 -U postgres -c "alter database ctrack rename to ctrack_before" -c "create database ctrack owner ctrack_owner"
docker compose exec -T postgres pg_restore --exit-on-error -U postgres -d ctrack < ctrack.dump   # an error here: stop, see below
# who may connect isn't in a dump
docker compose exec -T postgres psql -U postgres -c "revoke all on database ctrack from public" -c "grant connect on database ctrack to ctrack_app, ctrack_worker, ctrack_admin"
# the copy was made while it was being asked for; nobody waits for that any more
docker compose exec -T postgres psql -U postgres -d ctrack -c "update app.system_backups set error = 'other', finished_at = now() where finished_at is null"
```

The console's admin accounts are in a database of their own. Restore it too on a new server, or when they are what was lost:

```bash
docker compose exec -T postgres psql -v ON_ERROR_STOP=1 -U postgres -c "alter database ctrack_admin rename to ctrack_admin_before" -c "create database ctrack_admin owner ctrack_admin_identity"
docker compose exec -T postgres pg_restore --exit-on-error -U postgres -d ctrack_admin < ctrack_admin.dump
docker compose exec -T postgres psql -U postgres -c "revoke all on database ctrack_admin from public"
```

Then the documents, before anything is started. `CTRACK_FILES_KEY` in `.env` must be the one from before; if you don't have it, it is in the backup as `files.key.age` (`files-<stamp>.key.age` from `deploy/backup.sh`). The part is `files.tar.age` in the backup program's copy, `files-<stamp>.tar.age` from `deploy/backup.sh`; decrypt it on your computer like the dump and copy `files.tar` over.

```bash
docker run --rm -v ctrack_files:/data/files -v "$PWD:/from:ro" ubuntu:26.04 sh -c "tar -xf /from/files.tar -C /data/files && chown -R 1654:1654 /data/files"
docker compose up -d && rm -f ctrack.dump ctrack_admin.dump files.tar
```

The keys for signing in are in the backup too, as `signin.keys.age` (`signin-<stamp>.keys.age` from `deploy/backup.sh`): two lines as they stand in `.env`. With other keys nobody's password or second factor works. `CTRACK_SIGNIN_PUBLIC_KEY` is made again from the private half by `ensure-settings.sh`.

If files are missing afterwards, the console says so under Backups after the next copy.

### New server (the old one is lost)

You need: the saved `.env`, the recovery key, and a copy (from the backup program's computer or the offsite storage).

1. A new VM: install.md, steps 1 to 5. Point the domain's A record to it.
2. Put the saved `.env` in the place of the generated one: `/opt/ctrack/.env`, owner `deploy`, `chmod 600`. Set `ADMIN_BIND` to the new server's VPN address. Everything else stays: the passwords, `CTRACK_FILES_KEY`, `CTRACK_SIGNIN_KEY` and `CTRACK_PASSWORD_KEY` must be the old ones. Sign-in providers need nothing while the domain is the same.
3. Log in to the registry (install.md, end of step 7) and give GitHub access to the new server (step 8): a new deploy key, and the new `DEPLOY_KNOWN_HOSTS`; the old values don't fit this machine.
4. Run the release once. It creates the roles and an empty schema.
5. At once: `docker compose stop caddy api worker admin backup`, so that nobody signs in to the empty one.
6. Restore as above, from "alter database" on (they are empty; drop the `_before` ones afterwards): `ctrack`, `ctrack_admin`, and the documents. Then `docker compose up -d`.
7. Check: sign in, open a document, sign in to the console. People sign in again once; receipt agents and backup programs go on by themselves.
8. The nightly backup is not in `.env`: set it up again (install.md, step 11) and run it once.

## Rotate secrets

| Secret | How |
|---|---|
| A database role's password | New value in `.env`; `docker compose exec postgres psql -U postgres -c "alter role ctrack_app password '<new>'"` (matching role); `docker compose up -d` |
| Google / Entra / other client secret | Create a new secret at the provider, enter it in the console under Sign-in (or in `.env` and `docker compose up -d api` while it stands there), then delete the old one at the provider |
| `CTRACK_PASSWORD_KEY` | Put a second one behind it: `<old>,<new>` with `openssl rand -base64 32`, then `docker compose up -d`. Keep the old one (auth.md) |
| `CTRACK_SIGNIN_KEY` | Only after a break-in; it makes all second factors and stored client secrets unusable. See below |
| Sign everybody out | `docker compose exec postgres psql -U postgres -d ctrack -c "delete from app.sessions"` (within 30 seconds). The keys that protect the cookies: `docker compose stop api && docker volume rm ctrack_apikeys && docker compose up -d api` |
| Worker credential key | Not rotatable in place yet: bank tokens would become unreadable. Users reconnect their banks after a change. |
| Deploy SSH key | New key pair (install.md step 6), replace `DEPLOY_SSH_KEY` in GitHub, remove the old public key from `/home/deploy/.ssh/authorized_keys` |
| Backup key | New `age-keygen`, new `BACKUP_AGE_RECIPIENT`; keep the old private key as long as old backups exist (30 days) |
| GHCR pull token | New fine-grained token, `docker login ghcr.io` again, revoke the old token |

A new `CTRACK_SIGNIN_KEY`: `ensure-settings.sh` doesn't replace it while people depend on it, so by hand. Afterwards enter the client secrets again in the console; people set up their second factor again.

```bash
docker compose exec postgres psql -U postgres -d ctrack -c "update app.local_accounts set totp_sealed = null, totp_pending = null, totp_since = null" -c "update app.sign_in_methods set secret_sealed = null"
key=$(openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 -outform DER | openssl pkcs8 -topk8 -nocrypt -inform DER -outform DER | base64 -w0)
sed -i -e "s|^CTRACK_SIGNIN_KEY=.*|CTRACK_SIGNIN_KEY=$key|" -e '/^CTRACK_SIGNIN_PUBLIC_KEY=/d' .env
bash ensure-settings.sh && docker compose up -d     # makes the public half
```

## Incidents

### The site is down
1. `curl -sI https://<domain>/health` from your computer. Certificate error → tls-and-dns.md troubleshooting.
2. SSH in (or the Vultr console). `docker compose ps`: a stopped or restarting service? `docker compose logs --tail=200 <service>`.
3. `df -h` (disk full → `docker system prune -f`, shorten logs, delete old `/var/backups/ctrack` files) and `free -h` (out of memory → see below).
4. `docker compose up -d` to start what is missing. If the migrator failed after a release, roll back (above) and read its log.

### Out of memory
Symptoms: services restart, `dmesg | grep -i oom`. Check swap is on (`swapon --show`). Move to the 2 GB plan in Vultr (resize keeps the disk; a reboot is enough), or turn off server-side receipt OCR.

### Lost access
- **SSH key lost:** Vultr panel › server › View Console, log in as root with the root password from the Vultr panel (reset it there if needed), add a new key to `/home/deploy/.ssh/authorized_keys`.
- **All admins locked out of the console:** `docker compose run --rm admin create-admin <name>` on the server.
- **Somebody has lost their password and recovery codes, or their phone:** on the server
  ```bash
  docker compose run --rm migrator reset-password ana@example.com                       # a new password; the second factor stays
  docker compose run --rm migrator reset-password ana@example.com --also-second-factor  # the phone and the codes are gone too
  ```
  It prints a link that works once, for a day. Make sure that it is really the person who asks, and send it so that only they can read it. All their sessions end, and their profile tells them. It also works for somebody who only used Google or Microsoft: they get a password for the same account. When several accounts have the address, or nobody confirmed it, the command lists them and asks for the number: an unconfirmed address can be claimed by anybody, so find out whose account it is. All numbers: `docker compose exec postgres psql -U postgres -d ctrack -c "select id, display_name, email, email_verified from app.users"`.
- **"This way to sign in was changed on the server":** the client ID of a provider is another one than people came with. If you changed it yourself: `docker compose run --rm migrator approve-client google <client id>` (or `entra`, or the issuer). If not, somebody else was in the console: see "Suspected break-in".
- **Nobody can sign in, or a new server has no provider:** `docker compose run --rm migrator invite you@example.com "Your name"` makes a link for a new account, and switches on signing in with a password if it was never set up.
- **Backup key lost:** existing backups are unreadable. Create a new key (rotate above) and run a backup now.

### Suspected break-in
1. Don't wipe anything yet. Take a Vultr snapshot of the server (evidence and a fallback).
2. Close the doors: in GitHub remove the `production` environment secrets; in Vultr restrict the firewall group to your own IP; revoke all agent tokens (`docker compose exec postgres psql -U postgres -d ctrack -c "update app.ocr_agents set revoked_at = now() where revoked_at is null"`).
3. Look: `last`, `/var/log/auth.log`, `docker compose logs`, `app.audit_log`, unknown keys in `authorized_keys`, unknown containers (`docker ps -a`).
4. Rebuild on a **new** server from the last backup made before the break-in, with **all** secrets rotated (table above) and a new deploy key. Point DNS at the new server.
5. Tell the people who use the instance what happened and what data could have been read. Under GDPR a breach of personal data must be assessed and, if it is a risk to people, reported to the supervisory authority (in Slovenia, the Information Commissioner) within 72 hours.
