# Installation guide
Summary: Step by step from an empty Vultr VM to a running ctrack with Google/Entra sign-in, a VPN-only admin console, automatic deploys from GitHub, and encrypted offsite backups. About an hour the first time.
Code: deploy/, .github/workflows/release.yml, Dockerfile
Related: deployment.md (how deploys and backups work), admin.md (day-to-day administration), receipt-agent.md
Last updated: 2026-12-21

You need: a domain name you control, a GitHub account with access to this repository, and (for sign-in) a Google account and/or a Microsoft Entra tenant. Commands marked **server** run on the VM over SSH; **your computer** means your own machine.

## 1. Create the server

1. In Vultr: **Deploy › Cloud Compute – Shared CPU**, region close to you (e.g. Frankfurt or Amsterdam), image **Ubuntu 24.04 LTS x64**, plan **1 GB RAM** (go to 2 GB if you also enable server-side receipt OCR or expect several households).
2. Add your SSH public key under **SSH Keys** and select it. Enable **IPv4** (the IPv6-only plan cannot be reached by all users).
3. Note the server's IPv4 address. In your DNS, create an **A record** for the ctrack name (e.g. `budget.example.com`) pointing to it.

## 2. Prepare the server

**server**, as root:

```bash
apt-get update && apt-get -y upgrade
apt-get -y install unattended-upgrades ufw age rclone jq
dpkg-reconfigure -f noninteractive unattended-upgrades

# A deploy user that can run Docker, and no password SSH logins
adduser --disabled-password --gecos "" deploy
mkdir -p /home/deploy/.ssh && cp ~/.ssh/authorized_keys /home/deploy/.ssh/ && chown -R deploy:deploy /home/deploy/.ssh
sed -i 's/^#\?PasswordAuthentication .*/PasswordAuthentication no/' /etc/ssh/sshd_config && systemctl restart ssh

# Swap, so the 1 GB plan has room for Postgres and the services
fallocate -l 2G /swapfile && chmod 600 /swapfile && mkswap /swapfile && swapon /swapfile
echo '/swapfile none swap sw 0 0' >> /etc/fstab

# Firewall: SSH, HTTP, HTTPS only
ufw allow OpenSSH && ufw allow 80/tcp && ufw allow 443 && ufw --force enable
```

Install Docker (official repository):

```bash
install -m 0755 -d /etc/apt/keyrings
curl -fsSL https://download.docker.com/linux/ubuntu/gpg -o /etc/apt/keyrings/docker.asc
echo "deb [arch=$(dpkg --print-architecture) signed-by=/etc/apt/keyrings/docker.asc] https://download.docker.com/linux/ubuntu $(. /etc/os-release && echo $VERSION_CODENAME) stable" > /etc/apt/sources.list.d/docker.list
apt-get update && apt-get -y install docker-ce docker-ce-cli containerd.io docker-compose-plugin
usermod -aG docker deploy
```

## 3. VPN for the admin console

The admin console is never exposed to the internet. The simplest VPN is Tailscale:

```bash
curl -fsSL https://tailscale.com/install.sh | sh
tailscale up            # open the printed link and approve the server in your tailnet
tailscale ip -4         # e.g. 100.101.102.103: this is ADMIN_BIND
```

Install Tailscale on your own computer too, signed in to the same tailnet. (WireGuard works the same way: use the server's WireGuard address as `ADMIN_BIND`.)

## 4. Sign-in providers

Configure at least one. Replace `budget.example.com` with your domain.

**Google**
1. [Google Cloud console](https://console.cloud.google.com/) › create a project › **APIs & Services › OAuth consent screen**: type *External*, app name *ctrack*, your email; scopes `openid`, `email`, `profile`. While the app is in *Testing*, add the people who will sign in as test users (or publish the app).
2. **Credentials › Create credentials › OAuth client ID** › *Web application*. Authorised redirect URI: `https://budget.example.com/auth/callback/google`.
3. Copy the **Client ID** and **Client secret**.

**Microsoft Entra**
1. [Azure portal](https://portal.azure.com/) › **Microsoft Entra ID › App registrations › New registration**. Name *ctrack*. Supported account types: *this directory only* (one company), *any organisational directory*, or *… and personal Microsoft accounts*. Redirect URI: platform *Web*, `https://budget.example.com/auth/callback/entra`.
2. **Certificates & secrets › New client secret**: copy the secret **value** (shown once).
3. **Token configuration › Add optional claim › ID › email**.
4. Note the **Application (client) ID** and the tenant: your **Directory (tenant) ID** for a single directory, `organizations` for any work account, or `common` to include personal accounts. With `common`/`organizations` you can restrict sign-in to listed tenants with `ENTRA_ALLOWED_TENANT_IDS`.

## 5. Configuration

**server**, as `deploy`:

```bash
sudo mkdir -p /opt/ctrack/postgres /opt/ctrack/web && sudo chown -R deploy:deploy /opt/ctrack
cd /opt/ctrack
curl -fsSL -H "Authorization: token <a GitHub token with read access>" \
  https://raw.githubusercontent.com/trihta/ctrack/main/deploy/.env.example -o .env
chmod 600 .env
for v in POSTGRES_PASSWORD CTRACK_OWNER_PASSWORD CTRACK_APP_PASSWORD CTRACK_WORKER_PASSWORD \
         CTRACK_ADMIN_DB_PASSWORD CTRACK_ADMIN_IDENTITY_PASSWORD CTRACK_WORKER_CREDENTIAL_KEY; do
  sed -i "s|^$v=.*|$v=$(openssl rand -base64 32 | tr -d '\n')|" .env
done
nano .env
```

In `.env`, set:
- `CTRACK_DOMAIN` (e.g. `budget.example.com`), `GITHUB_OWNER=trihta`
- `CTRACK_ALLOWED_EMAILS`: the email addresses allowed to sign up (comma-separated), or `CTRACK_OPEN_REGISTRATION=true`
- `GOOGLE_CLIENT_ID`, `GOOGLE_CLIENT_SECRET` and/or `ENTRA_CLIENT_ID`, `ENTRA_CLIENT_SECRET`, `ENTRA_TENANT_ID`
- `ADMIN_BIND` = the Tailscale/WireGuard address from step 3
- Optional server-side receipt OCR: `RECEIPTS_AZURE_ENDPOINT`, `RECEIPTS_AZURE_KEY` (otherwise users use a local receipt agent, see receipt-agent.md)

Keep a copy of `.env` in your password manager: the database passwords and `CTRACK_WORKER_CREDENTIAL_KEY` are needed to restore a backup.

Container images in GitHub's registry are private: log the server in once with a GitHub **fine-grained token** that has *read-only Packages* permission:

```bash
echo <token> | docker login ghcr.io -u <your GitHub user> --password-stdin
```

## 6. Automatic deploys from GitHub

**your computer**: create an SSH key used only by GitHub Actions, and allow it on the server:

```bash
ssh-keygen -t ed25519 -N "" -f ctrack-deploy -C github-actions
ssh-copy-id -i ctrack-deploy.pub deploy@budget.example.com   # or append it to /home/deploy/.ssh/authorized_keys
ssh-keyscan budget.example.com > known_hosts
```

In GitHub: **Settings › Environments › New environment** `production` (add yourself as *required reviewer*), then add environment secrets:

| Secret | Value |
|---|---|
| `DEPLOY_HOST` | `budget.example.com` |
| `DEPLOY_USER` | `deploy` |
| `DEPLOY_SSH_KEY` | contents of `ctrack-deploy` (the private key) |
| `DEPLOY_KNOWN_HOSTS` | contents of `known_hosts` |

Delete the key files from your computer afterwards.

## 7. First deploy

GitHub › **Actions › release › Run workflow** (branch `main`), approve the `production` deployment when asked. The workflow builds the images, builds the web app, copies it and the stack files to `/opt/ctrack`, and starts everything. The first start creates the databases and roles; the migrator then creates the schema.

Check on the **server**:

```bash
cd /opt/ctrack
docker compose ps                     # all services "running"; migrator "exited (0)"
docker compose logs --tail=50 api     # no errors
curl -s https://budget.example.com/health
```

Open `https://budget.example.com` and sign in. Caddy gets the TLS certificate automatically on first visit (DNS must already point to the server).

## 8. First admin

**server**:

```bash
cd /opt/ctrack && docker compose run --rm admin create-admin yourname
```

Choose a password of at least 14 characters (with a digit), add the shown secret to your authenticator app, and type the code it shows. Then, connected to the VPN, open `http://<ADMIN_BIND>:8081` and sign in. See admin.md.

## 9. Backups

1. **your computer**: `age-keygen -o ctrack-backup-key.txt`. Keep this file offline (password manager, USB stick). Copy the printed public key (`age1…`) into `BACKUP_AGE_RECIPIENT` in the server's `.env`. The server can encrypt backups but never decrypt them.
2. **server**: `rclone config` to add a remote for offsite storage (e.g. Vultr Object Storage or Backblaze B2, S3-compatible), and set `BACKUP_RCLONE_REMOTE=<remote>:<bucket>/ctrack` in `.env`.
3. **server**: `crontab -e` and add `0 3 * * * /opt/ctrack/backup.sh >> /opt/ctrack/backup.log 2>&1`
4. Run `/opt/ctrack/backup.sh` once now and check that files appear in the bucket.

**Restore test** (do it once now, then every few months), on any machine with Docker:

```bash
age -d -i ctrack-backup-key.txt ctrack-<stamp>.dump.age > ctrack.dump
docker run -d --name restore-test -e POSTGRES_PASSWORD=x postgres:17
docker exec -i restore-test createdb -U postgres ctrack_restore
docker exec -i restore-test pg_restore -U postgres -d ctrack_restore --no-owner < ctrack.dump
docker exec -it restore-test psql -U postgres -d ctrack_restore -c "select count(*) from app.entries"
docker rm -f restore-test
```

For a real restore onto a new server: install as above (steps 1 to 7, same `.env`), stop the services (`docker compose stop api worker admin`), drop and recreate the two databases, `pg_restore` both dumps, then `docker compose up -d`.

## 10. Updates

- Merge changes to `main`, then run **Actions › release** (or push a tag `v…`). Database migrations run automatically before the new version starts.
- Rollback: set `CTRACK_VERSION` in `/opt/ctrack/.env` to the previous commit SHA and run `docker compose up -d`. Migrations are forward-only and written to stay compatible with the previous version.
- The server's OS updates itself (unattended-upgrades). Reboot occasionally: `sudo reboot` (all services restart on their own).

## Troubleshooting

| Symptom | Check |
|---|---|
| Browser shows a certificate error | DNS A record points to the server; ports 80/443 open in UFW and the Vultr firewall; `docker compose logs caddy` |
| "Registration is closed" on sign-in | The email is not in `CTRACK_ALLOWED_EMAILS`; edit `.env`, then `docker compose up -d api` |
| Google error `redirect_uri_mismatch` | The redirect URI in Google must be exactly `https://<domain>/auth/callback/google` |
| Entra error `AADSTS50011` | Same for `https://<domain>/auth/callback/entra` |
| Admin console not reachable | You are on the VPN; `ADMIN_BIND` is the server's VPN address; `docker compose ps admin` |
| Migrator exited with an error | `docker compose logs migrator`; fix, then `docker compose up -d` |
| Out of memory, services restarting | `free -h`; confirm swap is on; move to the 2 GB plan |
