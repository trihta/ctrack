# Installation guide
Summary: Step by step from an empty Vultr VM to a running ctrack with HTTPS from Let's Encrypt, Google/Entra sign-in, a VPN-only admin console, automatic deploys from GitHub, encrypted offsite backups and the security checks. About 1–2 hours the first time. Each step ends with a check.
Code: deploy/ (incl. deploy/bootstrap/vultr-user-data.sh), .github/workflows/release.yml, .github/workflows/security-live.yml, Dockerfile
Related: tls-and-dns.md (certificates, DNS), server-hardening.md (why each lock-down step), operations.md (after installation), deployment.md (how deploys work), admin.md, receipt-agent.md
Last updated: 2026-12-26

At home, or just to try Talerino, one script is enough: easy-install.md. This guide is for a server on the internet that this repository deploys to.

**You need:** a domain you control (with access to its DNS), a GitHub account with access to this repository, a Vultr account, a password manager, and for sign-in a Google account and/or a Microsoft Entra tenant. Commands marked **server** run on the VM over SSH; **your computer** means your own machine (Linux, macOS or Windows with WSL).

Replace throughout: `budget.example.com` with your domain, `203.0.113.10` with the server's IPv4 address.

## Overview

```
Internet ──80/443──▶ Caddy (TLS, Let's Encrypt) ──▶ API ──▶ PostgreSQL (internal network only)
                                    └─ web app (static files)      ▲
                                                     Worker ───────┘ (jobs, integrations)
VPN (Tailscale) ──8081──▶ Admin console ──▶ PostgreSQL (admin roles only)
GitHub Actions ──SSH──▶ deploy user: copy files, docker compose pull/up
```

## Fast path: the first-boot script

`deploy/bootstrap/vultr-user-data.sh` does steps 4 and 5 (without connecting the VPN) and most of 7 by itself on the server's first boot, and leaves an interactive script for the rest. With it:

1. Steps 1–3 as below. In step 2, open `vultr-user-data.sh`, set `CTRACK_DOMAIN` and `CTRACK_ALLOWED_EMAILS` at the top, and paste the whole file into **Cloud-Init User-Data** (under *Additional Features*) before deploying. The file holds no secrets.
2. Wait 5–10 minutes after the server starts, then `ssh deploy@budget.example.com` and check `cat /opt/ctrack/.bootstrap-done` exists (log: `/var/log/ctrack-bootstrap.log`).
3. Run `sudo bash /opt/ctrack/finish-setup.sh`. It checks DNS (and uses Let's Encrypt staging until DNS points to the server), connects Tailscale and sets `ADMIN_BIND`, asks for the Google/Entra IDs and secrets (typed on the server, hidden), logs in to GitHub's registry, sets up backups (age public key, S3 bucket, nightly cron, optional healthchecks.io ping), and creates the deploy SSH key and prints the exact GitHub secrets and variables to add.
4. Continue with step 9 (first deploy), 10 (first admin) and 12 (security checks). Save `/opt/ctrack/.env` in your password manager.

The script is tested in CI on fresh Ubuntu 26.04 machines, with each VPN choice (job `bootstrap`). The manual steps below do the same thing by hand and explain each part.

## 1. Accounts first

Turn on two-factor sign-in for your **Vultr**, **GitHub** and **DNS provider** accounts before anything else. Whoever controls one of them controls your server, your code or your certificates.

## 2. Create the server

1. Vultr › **Deploy** › **Cloud Compute – Shared CPU**. Region near you (Frankfurt, Amsterdam, Warsaw…). Image **Ubuntu 26.04 LTS x64** (the only supported version). Plan **1 GB RAM / 25 GB** to start; choose **2 GB** if you'll enable server-side receipt OCR or have several households.
2. **SSH Keys**: add your public key (create one with `ssh-keygen -t ed25519` on your computer if you have none) and select it.
3. Keep **IPv4** on. IPv6 isn't needed; don't add an AAAA record (tls-and-dns.md says why).
4. Optional but recommended: **Products › Firewall** › add a firewall group with: SSH 22 (your IP or anywhere for now), HTTP 80 anywhere, HTTPS 443 TCP and UDP anywhere, UDP 41641 anywhere (Tailscale). Attach it to the server. This layer sits in front of the VM (server-hardening.md).
5. Deploy. Note the IPv4 address.

**Check:** `ssh root@203.0.113.10` logs you in without a password.

## 3. DNS

At your DNS provider, create (details and reasons in tls-and-dns.md):

| Type | Name | Value |
|---|---|---|
| A | `budget` | `203.0.113.10` |
| CAA | `budget` | `0 issue "letsencrypt.org"` |

TTL 300 seconds while setting up. If the provider proxies traffic (Cloudflare), set the record to **DNS only**.

**Check (your computer):** `dig +short budget.example.com` prints `203.0.113.10`.

## 4. Prepare the server

**server**, as root:

```bash
apt-get update && apt-get -y full-upgrade
apt-get -y install unattended-upgrades ufw age rclone jq curl ca-certificates

# Security updates every day, reboot at 04:30 if a kernel update needs it (after the 03:00 backup)
dpkg-reconfigure -f noninteractive unattended-upgrades
cat > /etc/apt/apt.conf.d/52ctrack-reboot <<'EOF'
Unattended-Upgrade::Automatic-Reboot "true";
Unattended-Upgrade::Automatic-Reboot-Time "04:30";
EOF

# A deploy user that runs Docker; same SSH keys as root
adduser --disabled-password --gecos "" deploy
usermod -aG sudo deploy && echo 'deploy ALL=(ALL) NOPASSWD:ALL' > /etc/sudoers.d/deploy && chmod 440 /etc/sudoers.d/deploy
install -d -m 700 -o deploy -g deploy /home/deploy/.ssh
install -m 600 -o deploy -g deploy ~/.ssh/authorized_keys /home/deploy/.ssh/authorized_keys

# SSH: keys only
cat > /etc/ssh/sshd_config.d/10-ctrack.conf <<'EOF'
PasswordAuthentication no
KbdInteractiveAuthentication no
PermitRootLogin prohibit-password
EOF
sshd -t && systemctl restart ssh

# 2 GB swap so the 1 GB plan has room for Postgres and the services
fallocate -l 2G /swapfile && chmod 600 /swapfile && mkswap /swapfile && swapon /swapfile
echo '/swapfile none swap sw 0 0' >> /etc/fstab
echo 'vm.swappiness=10' > /etc/sysctl.d/99-ctrack.conf && sysctl --system > /dev/null

# Firewall: SSH, HTTP, HTTPS (TCP and UDP for HTTP/3)
ufw default deny incoming && ufw default allow outgoing
ufw allow OpenSSH && ufw allow 80/tcp && ufw allow 443 && ufw --force enable
```

Install Docker from Docker's repository, with log size limits:

```bash
install -m 0755 -d /etc/apt/keyrings
curl -fsSL https://download.docker.com/linux/ubuntu/gpg -o /etc/apt/keyrings/docker.asc
echo "deb [arch=$(dpkg --print-architecture) signed-by=/etc/apt/keyrings/docker.asc] https://download.docker.com/linux/ubuntu $(. /etc/os-release && echo $VERSION_CODENAME) stable" \
  > /etc/apt/sources.list.d/docker.list
apt-get update && apt-get -y install docker-ce docker-ce-cli containerd.io docker-compose-plugin
mkdir -p /etc/docker && echo '{"log-driver": "local", "log-opts": {"max-size": "20m", "max-file": "5"}}' > /etc/docker/daemon.json
systemctl restart docker
usermod -aG docker deploy
```

**Check:** from a second terminal, `ssh deploy@budget.example.com` works, then `docker run --rm hello-world` prints "Hello from Docker!". `ssh -o PubkeyAuthentication=no root@budget.example.com` is refused. Keep the root session open until the deploy login works.

## 5. VPN for the admin console

**No VPN:** set `CTRACK_VPN="none"` (or answer `none` in `finish-setup.sh`) and list your public IPs; the console is then at `https://<domain>:8443` for those IPs only (server-hardening.md, "Admin console without a VPN").

**WireGuard on a router you already run (e.g. MikroTik)** instead of Tailscale: set `CTRACK_VPN="wireguard"` in the first-boot script, or install `wireguard-tools` by hand. `finish-setup.sh` then asks for the server's address in your WireGuard subnet, the router's address, public key and public endpoint, and which networks may reach the admin console. It writes `/etc/wireguard/wg0.conf` (the server dials out with a 25-second keepalive, so no port opens on the server), starts the tunnel before Docker (the admin console binds to the tunnel address), allows TCP 8081 and 22 only on `wg0`, and prints the one MikroTik command to add the server as a peer:

```
/interface wireguard peers add interface=<your-wg-interface> public-key="<server public key>" allowed-address=<server VPN address>/32 comment="ctrack server"
```

The router's WireGuard interface needs an address in that subnet, and its firewall must forward from your LAN and WireGuard clients to the server's VPN address on TCP 8081 and 22. The rest of this step describes Tailscale.

The admin console is never exposed to the internet. Tailscale is the simplest:

```bash
curl -fsSL https://tailscale.com/install.sh | sh
tailscale up            # open the printed link and approve the server in your tailnet
tailscale ip -4         # e.g. 100.101.102.103: this is ADMIN_BIND
ufw allow 41641/udp     # direct VPN connections (Tailscale also works without it, slower)
```

In the Tailscale admin panel: **disable key expiry** for the server; install Tailscale on your computer and phone, signed in to the same tailnet. (WireGuard works the same way: use the server's WireGuard address as `ADMIN_BIND`.)

Optional, once the VPN works: SSH only over the VPN (server-hardening.md explains the trade-off with GitHub deploys):

```bash
ufw allow in on tailscale0 to any port 22 && ufw delete allow OpenSSH
```

**Check:** from your computer, with Tailscale on, `ping 100.101.102.103` answers.

## 6. Sign-in providers

You can do this step later: Google, Microsoft and other providers can also be set up in the admin console under **Sign-in**, which shows the callback address and tests the settings. Without any provider the first person comes in with a password: after step 10, `docker compose run --rm migrator invite you@example.com "Your name"` prints a link.

**Google**
1. [Google Cloud console](https://console.cloud.google.com/) › create a project *ctrack* › **APIs & Services › OAuth consent screen** (Google Auth Platform): user type *External*, app name *ctrack*, support email; scopes `openid`, `email`, `profile`. While the app is in *Testing*, add the people who will sign in as test users; *Publish* the app when more people use it (these scopes need no Google review).
2. **Clients** (or **Credentials**) › **Create client** › *Web application*. Authorised redirect URI: `https://budget.example.com/auth/callback/google`. No JavaScript origins are needed.
3. Copy the **Client ID** and **Client secret** into your password manager.

**Microsoft Entra**
1. [Azure portal](https://portal.azure.com/) › **Microsoft Entra ID › App registrations › New registration**. Name *ctrack*. Supported account types: *this directory only* (one organisation), *any organisational directory*, or *… and personal Microsoft accounts*. Redirect URI: platform *Web*, `https://budget.example.com/auth/callback/entra`.
2. **Certificates & secrets › New client secret** (24 months): copy the **Value** (shown once). Put a reminder in your calendar to rotate it before it expires (operations.md).
3. **Token configuration › Add optional claim › ID › email**.
4. Note the **Application (client) ID** and your **Directory (tenant) ID**. Use the tenant ID as `ENTRA_TENANT_ID` (recommended). With `organizations` or `common` instead, list the tenants you trust in `ENTRA_ALLOWED_TENANT_IDS`: only people from trusted tenants can sign up with an allowlisted email or be invited by email (auth.md explains why). For personal Microsoft accounts, add the consumer tenant `9188040d-6c67-4c5b-b112-36a304b66dad`.

More about sign-in: auth.md.

## 7. Configuration

**server**, as `deploy`:

```bash
sudo mkdir -p /opt/ctrack/postgres /opt/ctrack/web && sudo chown -R deploy:deploy /opt/ctrack
cd /opt/ctrack
# .env.example from the repository (private repo: a token with read access to contents)
curl -fsSL -H "Authorization: token <github token>" \
  https://raw.githubusercontent.com/talerino/talerino-server/main/deploy/.env.example -o .env
chmod 600 .env
for v in POSTGRES_PASSWORD CTRACK_OWNER_PASSWORD CTRACK_APP_PASSWORD CTRACK_WORKER_PASSWORD \
         CTRACK_ADMIN_DB_PASSWORD CTRACK_ADMIN_IDENTITY_PASSWORD CTRACK_WORKER_CREDENTIAL_KEY CTRACK_FILES_KEY; do
  sed -i "s|^$v=.*|$v=$(openssl rand -base64 32 | tr -d '\n')|" .env
done
nano .env
```

The keys for signing in (`CTRACK_SIGNIN_KEY`, `CTRACK_SIGNIN_PUBLIC_KEY`, `CTRACK_PASSWORD_KEY`) are made by the release; leave them empty. Afterwards copy them into your password manager.

Set in `.env`:

| Setting | Value |
|---|---|
| `CTRACK_DOMAIN` | `budget.example.com` |
| `CTRACK_ACME_CA` | uncomment the staging line for the first start (step 9), then comment it out again |
| `GITHUB_OWNER` | `talerino` |
| `CTRACK_ALLOWED_EMAILS` | the emails allowed to sign up, comma-separated (or `CTRACK_OPEN_REGISTRATION=true`) |
| `GOOGLE_CLIENT_ID`, `GOOGLE_CLIENT_SECRET` | from step 6 |
| `ENTRA_CLIENT_ID`, `ENTRA_CLIENT_SECRET`, `ENTRA_TENANT_ID`, `ENTRA_ALLOWED_TENANT_IDS` | from step 6; the tenant must be trusted (a tenant ID, not just `common`) or Microsoft users can't sign up |
| `RECEIPTS_KEEP_APPLIED_PHOTOS_DAYS`, `RECEIPTS_KEEP_UNAPPLIED_SCANS_DAYS`, `RECEIPTS_MAX_STORED_MB`, `RECEIPTS_UPLOADS_PER_HOUR` | optional; receipt photo retention and limits (inventory.md), defaults 30, 90, 200, 100 |
| `CTRACK_SIGNIN_PRIVATE_HOSTS` | only for a sign-in provider in your own network, like Keycloak: its host names (auth.md) |
| `ADMIN_BIND` | the Tailscale address from step 5 |
| `RECEIPTS_AZURE_ENDPOINT`, `RECEIPTS_AZURE_KEY` | optional server-side receipt OCR (photos then go to Azure); otherwise users run a local receipt agent (receipt-agent.md) |

Save a copy of the whole `.env` in your password manager: the passwords must match a restored database.

The container images in GitHub's registry are private. Create a GitHub **fine-grained personal access token** with *read-only* access to *Packages* (or a classic token with `read:packages` only), then:

```bash
echo <token> | docker login ghcr.io -u <your GitHub user> --password-stdin
```

**Check:** `ls -l .env` shows `-rw-------`; `grep -c '=$' .env` counts only the settings you deliberately left empty.

## 8. Automatic deploys from GitHub

**your computer**: an SSH key used only by GitHub Actions:

```bash
ssh-keygen -t ed25519 -N "" -f ctrack-deploy -C github-actions
ssh-copy-id -i ctrack-deploy.pub deploy@budget.example.com
ssh-keyscan -t ed25519 budget.example.com > known_hosts
```

GitHub › repository › **Settings › Environments › New environment** `production`: add yourself as **required reviewer**, limit deployment branches to `main`. Add environment secrets:

| Secret | Value |
|---|---|
| `DEPLOY_HOST` | `budget.example.com` (or the server's Tailscale name if SSH is VPN-only and the workflow joins the tailnet) |
| `DEPLOY_USER` | `deploy` |
| `DEPLOY_SSH_KEY` | contents of `ctrack-deploy` (the private key) |
| `DEPLOY_KNOWN_HOSTS` | contents of `known_hosts` |

Then **Settings › Secrets and variables › Actions** (for the security checks, step 12). The address is a secret, because anybody can read the logs of a public repository:

| Kind | Name | Value |
|---|---|---|
| Secret | `CTRACK_DOMAIN` | `budget.example.com` |
| Variable | `CTRACK_ALLOWED_PORTS` | `22,80,443`, or `80,443` if SSH is VPN-only |

Delete `ctrack-deploy` and `ctrack-deploy.pub` from your computer.

## 9. First deploy and the certificate

1. GitHub › **Actions › release › Run workflow** (branch `main`), approve the `production` deployment.
2. The workflow builds images, builds the web app, copies the stack files to `/opt/ctrack` and starts everything. On the very first start Postgres runs `init-roles.sh` (roles and the two databases); the migrator then creates the schema.
3. **server:** watch the certificate being issued:
   ```bash
   cd /opt/ctrack && docker compose logs -f caddy     # wait for "certificate obtained successfully", then Ctrl+C
   ```
4. With the staging CA (recommended for the first start, tls-and-dns.md): the browser warns about the certificate; that proves issuance works. Now comment out `CTRACK_ACME_CA` in `.env` and run `docker compose up -d caddy` to get the real certificate.

**Check:**
```bash
docker compose ps                     # all running; migrator "exited (0)"
docker compose logs --tail=50 api     # no errors
curl -s https://budget.example.com/health
echo | openssl s_client -servername budget.example.com -connect budget.example.com:443 2>/dev/null | openssl x509 -noout -issuer -dates
```
The issuer is Let's Encrypt (not STAGING). Open `https://budget.example.com` and sign in with an allowed email.

## 10. First admin

**server:**

```bash
cd /opt/ctrack && docker compose run --rm admin create-admin yourname
```

Choose a password of at least 14 characters (with a digit), add the shown secret to your authenticator app, and type the code it shows. Then, on the VPN, open `http://100.101.102.103:8081` and sign in. See admin.md.

**Check:** the console shows your user in the directory; `http://budget.example.com:8081` from outside the VPN does **not** answer.

## 11. Backups

1. **your computer:** `age-keygen -o ctrack-backup-key.txt`. Store this file offline (password manager attachment, USB stick); it is the only way to read backups. Copy the printed public key (`age1…`) into `BACKUP_AGE_RECIPIENT` in the server's `.env`.
2. Offsite storage: Vultr **Object Storage** (or Backblaze B2), a bucket `ctrack-backups`, and an access key limited to that bucket. **server:** `rclone config` › new remote `offsite`, type *s3*, provider *Other* (Vultr) with its endpoint, e.g. `fra1.vultrobjects.com`. Set `BACKUP_RCLONE_REMOTE=offsite:ctrack-backups/ctrack` in `.env`.
3. The next release adds the nightly run to the crontab by itself once both settings are there. To have it at once, **server:** `crontab -e` and add (optionally with a healthchecks.io ping, operations.md):
   ```
   0 3 * * * /opt/ctrack/backup.sh >> /opt/ctrack/backup.log 2>&1
   ```
4. Run `/opt/ctrack/backup.sh` once now.

**Check:** `rclone ls offsite:ctrack-backups/ctrack` lists two `.dump.age` files. Then do the restore test from operations.md once, now, on your computer: a backup you haven't restored is not a backup.

## 12. Security checks and monitoring

1. GitHub › **Actions › security-live › Run workflow**. It checks the certificate, HTTPS redirect, security headers, public endpoints (development sign-in off, API refusing anonymous requests), open ports, and runs an OWASP ZAP baseline scan. It runs again after every release and every Monday; failures open an issue labelled `security`.
2. An uptime monitor on `https://budget.example.com/health` (operations.md, Monitoring).
3. Go through the checklist at the end of server-hardening.md.

**Check:** the `security-live` run is green. If not, operations.md (When the outside check fails) says how to see why.

## 13. Raise the DNS TTL

Once everything works, raise the A record's TTL to 3600 seconds.

## Next

Day-to-day running, updates, rollback, restores and incidents: operations.md. Administration in the console: admin.md. Receipt agents for users: receipt-agent.md.

## Troubleshooting the installation

| Symptom | Check |
|---|---|
| Certificate error in the browser, or Caddy log `timeout during connect` | tls-and-dns.md troubleshooting (DNS, ports 80/443 in UFW **and** the Vultr firewall group) |
| `docker compose pull` says `denied` or `unauthorized` | `docker login ghcr.io` (step 7) with a token that can read packages; the token may have expired |
| Release workflow fails at SSH | `DEPLOY_KNOWN_HOSTS` doesn't match (re-run `ssh-keyscan`); SSH is VPN-only but the runner isn't on the VPN |
| "You can't join by yourself" on sign-in | Admin console › Sign-in › Who may join: the address isn't on the list (or in `CTRACK_ALLOWED_EMAILS`), or make an invitation. With Microsoft: the person's tenant isn't trusted (`ENTRA_TENANT_ID` / `ENTRA_ALLOWED_TENANT_IDS`) |
| Google error `redirect_uri_mismatch` | The redirect URI must be exactly `https://<domain>/auth/callback/google` |
| Google `Access blocked: app has not completed verification` | The person isn't a test user while the app is in *Testing*: add them or publish the app |
| Entra error `AADSTS50011` | Redirect URI must be exactly `https://<domain>/auth/callback/entra` |
| Entra error `AADSTS700016` | Wrong client ID or tenant; check `ENTRA_TENANT_ID` |
| Admin console not reachable | On the VPN? `ADMIN_BIND` is the server's VPN address? `docker compose ps admin`; `ss -ltnp \| grep 8081` shows the VPN address |
| Migrator exited with an error | `docker compose logs migrator`; fix and run the release again (or roll back, operations.md) |
| Postgres didn't create roles | `init-roles.sh` runs only on an empty data volume. After a failed first start: `docker compose down && docker volume rm ctrack_pgdata`, then deploy again (only on a fresh install!) |
| Services restart, out of memory | `free -h`, swap on? Move to the 2 GB plan |
