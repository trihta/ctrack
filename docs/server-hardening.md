# Server hardening
Summary: How the ctrack VM is locked down: SSH keys only, firewall in two layers, the admin console and SSH behind a VPN, automatic security updates with reboots, and secrets kept out of reach. Each step says what it protects against, so you can judge changes later.
Code: deploy/docker-compose.yml (ports, networks), deploy/.env.example (ADMIN_BIND), security/live-check.sh
Related: install.md (the commands in order), security-privacy.md (what the app itself protects), tls-and-dns.md, operations.md
Last updated: 2026-12-23

## What is exposed, by design

| Port | Open to | Served by |
|---|---|---|
| TCP 80 | everyone | Caddy: redirect to HTTPS, Let's Encrypt HTTP-01 challenge |
| TCP 443, UDP 443 | everyone | Caddy: the web app, `/api`, `/auth`, `/agent`, `/health` (UDP is HTTP/3) |
| TCP 22 | you, ideally only over the VPN | SSH |
| UDP 41641 (Tailscale only) | everyone | the VPN; with WireGuard to your own router nothing opens here (the server connects out) |
| TCP 8081 | **only the VPN address** (`ADMIN_BIND`) | admin console, when you use a VPN |
| TCP 8443 | everyone can connect, but Caddy drops every IP not in `CTRACK_ADMIN_ALLOW` | admin console over HTTPS, when you don't use a VPN |
| everything else | nobody | Postgres (5432) has no published port at all and sits on an internal Docker network without internet access |

The `security-live` workflow scans the server after each deploy and weekly and fails if anything else is open (`CTRACK_ALLOWED_PORTS`).

## SSH

- Keys only: `PasswordAuthentication no` and `KbdInteractiveAuthentication no` in `/etc/ssh/sshd_config.d/10-ctrack.conf`, plus `PermitRootLogin prohibit-password` (root only with a key; better, `no` once the `deploy` user works with `sudo`).
- One key per person and per machine, an ed25519 key with a passphrase. GitHub Actions has its own key (install.md step 6) that only the `deploy` user accepts.
- Once the VPN works, allow SSH only from the VPN (`ufw allow in on tailscale0 to any port 22`, then `ufw delete allow OpenSSH`), and set `CTRACK_ALLOWED_PORTS=80,443` in GitHub so the outside check enforces it. **Keep a way back in**: the Vultr web console (View Console in the Vultr panel) works even when SSH is closed.
- GitHub Actions deploys over SSH from GitHub's runners, which have changing addresses. If SSH is VPN-only, the release workflow can't reach the server: either keep SSH open to the internet with keys only (fine for most), or join the runner to your tailnet with the Tailscale GitHub Action and use the server's VPN name as `DEPLOY_HOST`.
- Optional: `apt-get install fail2ban` (the default jail protects sshd). It cuts log noise; with keys only it doesn't add much.

## Firewall: two layers

1. **UFW on the VM**: default deny incoming; allow 80/tcp, 443 (tcp and udp), the VPN port, and SSH as above.
2. **Vultr firewall group** (Products › Firewall): the same rules, applied before traffic reaches the VM. It also protects you if UFW is ever switched off by mistake.

**Docker and UFW:** ports published by Docker (`ports:` in compose) bypass UFW, because Docker writes its own iptables rules. ctrack handles this by publishing only Caddy's 80/443 to everyone and the admin console only on `ADMIN_BIND` (a VPN address that isn't reachable from the internet). Never publish another port with a bare `"8081:8080"`: that would open it to the world regardless of UFW. The Vultr firewall group is the safety net for exactly this mistake.

## VPN

- Tailscale, or WireGuard to a router you run (install.md step 5). The admin console listens only on the server's VPN address; SSH can too. With WireGuard, UFW allows 8081 and 22 only on `wg0`, and Docker starts after the tunnel.
- With Tailscale, use the admin panel's access controls (ACLs) to let only your own devices reach the server's port 8081 and 22, and disable key expiry for the server node (so it never drops off the VPN) while keeping it on for laptops and phones.
- Remove lost or old devices from the tailnet right away.

## Admin console without a VPN

Instead of a VPN, the admin console can be served by Caddy at `https://<domain>:8443` to an allowlist of public IPs (`CTRACK_ADMIN_ALLOW`, space-separated addresses or CIDR ranges; `finish-setup.sh` asks for them when you choose `none`). Caddy drops the connection for every other address, the container itself publishes no port, and the console still needs the admin password and authenticator code. Trade-offs:

- The console's login page is one firewall rule away from the internet instead of behind a VPN key. Add a **Vultr firewall group** rule allowing TCP 8443 only from the same IPs, so unlisted traffic never reaches the server.
- A home connection's public IP can change. Then you are locked out of the console (not out of SSH): update `CTRACK_ADMIN_ALLOW` in `/opt/ctrack/.env` and run `docker compose up -d caddy admin`.
- `security-live` checks from GitHub's machines that port 8443 drops them.
- **A name of its own for the console** (optional, better): browsers keep cookies per name, not per port, so under the app's name the console's cookie is also sent to the app. Make a DNS record such as `console.example.com` for the same server, put `CTRACK_ADMIN_HOST=console.example.com` into `/opt/ctrack/.env`, run `docker compose up -d caddy`, and open `https://console.example.com:8443` from then on. Caddy gets the certificate by itself. The name appears in public certificate lists, so it is no secret; the allowlist protects it.

## Updates

- `unattended-upgrades` installs security updates daily. Let it reboot when a kernel update needs it: in `/etc/apt/apt.conf.d/50unattended-upgrades` set `Unattended-Upgrade::Automatic-Reboot "true";` and `Unattended-Upgrade::Automatic-Reboot-Time "04:30";` (after the 03:00 backup). All containers restart by themselves (`restart: unless-stopped`).
- Docker Engine updates come through apt as well (Docker's repository).
- Container images (Postgres, Caddy, .NET runtime) are updated by redeploying; Dependabot opens pull requests for them weekly. Merge and release at least monthly.
- Upgrade Ubuntu to the next LTS within a year of its release (`do-release-upgrade`), after a backup and a restore test.

## Secrets

| Secret | Where it lives | Who can read it |
|---|---|---|
| Database passwords, worker credential key, key for documents, sign-in client secrets | `/opt/ctrack/.env` (mode 600, owner `deploy`) and your password manager | `deploy` and root on the server |
| `CTRACK_SIGNIN_KEY`, `CTRACK_PASSWORD_KEY` | `.env`, your password manager, encrypted in the backups | API and backup containers; the console gets only the public half of the first (auth.md) |
| Sign-in cookie keys | Docker volume `apikeys` | API container |
| Admin console cookie keys | Docker volume `adminkeys` | admin container |
| TLS certificate keys, ACME account | Docker volume `caddy_data` | Caddy container |
| Backup decryption key | **offline only** (your password manager or a USB stick) | you |
| Deploy SSH key | GitHub environment `production` | the release workflow, after your approval |

- Never commit `.env`; never paste secrets into issues or chat. If one leaks, rotate it (operations.md, "Rotate secrets").
- Docker's socket is mounted into one container only, `docker-gate`, which nothing but the admin console can reach (security-privacy.md, "The Docker gate").
- The `deploy` user is in the `docker` group, which is effectively root on the VM. Protect its SSH keys like root's.
- Docker volumes are readable by root. That is why end-to-end encryption (security-privacy.md, phase 2) is the only protection against someone with root; until then, guarding the server is guarding the data.

## Time, disk and memory

- Time sync must work (TLS, authenticator codes and agent leases depend on it): `timedatectl` should show `System clock synchronized: yes` (Ubuntu's systemd-timesyncd does this by default).
- Swap: 2 GB swap file on the 1 GB plan (install.md step 2). Keep swappiness low: `sysctl vm.swappiness=10` (persist in `/etc/sysctl.d/99-ctrack.conf`).
- Docker logs: limit their size so a noisy container can't fill the disk. In `/etc/docker/daemon.json`: `{"log-driver": "local", "log-opts": {"max-size": "20m", "max-file": "5"}}`, then `systemctl restart docker`.

## Checklist

- [ ] SSH: keys only, root login off or key-only, ideally VPN-only
- [ ] UFW and a Vultr firewall group with the same rules
- [ ] Nothing but 80/443 (and VPN, SSH) open: `security-live` passes
- [ ] Admin console only at `ADMIN_BIND`, with an authenticator
- [ ] Unattended upgrades with automatic reboot at night
- [ ] Docker log limits set
- [ ] `.env` mode 600, a copy in the password manager
- [ ] Backup key offline; a restore tested (operations.md)
- [ ] Vultr account: strong password and two-factor sign-in (whoever controls the Vultr account controls the server)
- [ ] GitHub account: two-factor sign-in; `production` environment requires your approval
- [ ] DNS provider account: two-factor sign-in (whoever controls DNS can get certificates for your domain)
