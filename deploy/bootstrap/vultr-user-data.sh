#!/bin/bash
# ctrack first-boot setup for a fresh Ubuntu 26.04 VM (Vultr "Cloud-Init User-Data", or run by hand as root).
#
# Before pasting into Vultr, set the two values below. This file holds no secrets: database passwords are
# generated on the server, and provider secrets are typed later into finish-setup (never pasted here).
#
# What it does (docs/install.md steps 4-5, docs/server-hardening.md):
#   updates + nightly security updates with automatic reboot at 04:30, a "deploy" user, SSH keys only,
#   2 GB swap, UFW firewall, Docker with log limits, the VPN tools (connected later), /opt/ctrack with a
#   generated .env, and /opt/ctrack/finish-setup.sh for the interactive rest.
# Log: /var/log/ctrack-bootstrap.log. Done when /opt/ctrack/.bootstrap-done exists.

CTRACK_DOMAIN="budget.example.com"          # your domain; its A record must point to this server
CTRACK_ALLOWED_EMAILS="you@example.com"     # who may sign up (comma-separated)
GITHUB_OWNER="talerino"
CTRACK_VPN="tailscale"                      # tailscale, wireguard (to a router you run, e.g. MikroTik), or none (admin by IP allowlist)

set -euo pipefail
exec > >(tee -a /var/log/ctrack-bootstrap.log) 2>&1
if [ "$(. /etc/os-release && echo "$ID $VERSION_ID")" != "ubuntu 26.04" ]; then
  echo "Talerino supports Ubuntu 26.04 LTS only; nothing was changed."; exit 1
fi
if [[ "$CTRACK_DOMAIN" == *example.com ]]; then
  echo "WARNING: CTRACK_DOMAIN is still the example; set it in /opt/ctrack/.env before the first deploy."
fi
echo "== ctrack bootstrap $(date -u +%FT%TZ)"
export DEBIAN_FRONTEND=noninteractive
APT=(apt-get -y -q -o DPkg::Lock::Timeout=600 -o Acquire::Retries=3)

# ---------- packages and automatic security updates ----------
"${APT[@]}" update
"${APT[@]}" full-upgrade
"${APT[@]}" install unattended-upgrades ufw age rclone jq curl ca-certificates openssh-server dnsutils openssl
cat > /etc/apt/apt.conf.d/20auto-upgrades <<'EOF'
APT::Periodic::Update-Package-Lists "1";
APT::Periodic::Unattended-Upgrade "1";
EOF
cat > /etc/apt/apt.conf.d/52ctrack-reboot <<'EOF'
Unattended-Upgrade::Automatic-Reboot "true";
Unattended-Upgrade::Automatic-Reboot-Time "04:30";
EOF

# ---------- deploy user ----------
if ! id deploy > /dev/null 2>&1; then
  adduser --disabled-password --gecos "" deploy
fi
usermod -aG sudo deploy
echo 'deploy ALL=(ALL) NOPASSWD:ALL' > /etc/sudoers.d/deploy && chmod 440 /etc/sudoers.d/deploy
install -d -m 700 -o deploy -g deploy /home/deploy/.ssh
if [ -s /root/.ssh/authorized_keys ]; then
  # The SSH keys selected in the Vultr panel; keep any deploy keys added later.
  cat /root/.ssh/authorized_keys >> /home/deploy/.ssh/authorized_keys
  sort -u -o /home/deploy/.ssh/authorized_keys /home/deploy/.ssh/authorized_keys
  chown deploy:deploy /home/deploy/.ssh/authorized_keys && chmod 600 /home/deploy/.ssh/authorized_keys
  # ---------- SSH: keys only (only when a key exists, so nobody is locked out) ----------
  cat > /etc/ssh/sshd_config.d/10-ctrack.conf <<'EOF'
PasswordAuthentication no
KbdInteractiveAuthentication no
PermitRootLogin prohibit-password
EOF
  # Ubuntu starts sshd on the first connection (socket activation), so at first boot its runtime
  # folder may not exist yet and every sshd -t / -T check would fail.
  install -d -m 755 /run/sshd
  # sshd uses the first value it reads. If the main config sets these before including the drop-in
  # folder (some images do), put ours at the very top of sshd_config as well.
  if ! sshd -T | grep -i '^passwordauthentication no' > /dev/null; then
    grep -q '^# ctrack: keys only' /etc/ssh/sshd_config || sed -i '1i # ctrack: keys only\nPasswordAuthentication no\nKbdInteractiveAuthentication no\nPermitRootLogin prohibit-password\n' /etc/ssh/sshd_config
  fi
  sshd -t
  systemctl restart ssh
  sshd -T | grep -i '^passwordauthentication no' > /dev/null || echo "WARNING: password login is still enabled; check /etc/ssh/sshd_config"
else
  echo "WARNING: no SSH key in /root/.ssh/authorized_keys; password login left as it is. Add a key, then rerun this script."
fi

# ---------- swap ----------
if ! swapon --show | grep -q .; then
  fallocate -l 2G /swapfile && chmod 600 /swapfile && mkswap /swapfile && swapon /swapfile
  grep -q '^/swapfile' /etc/fstab || echo '/swapfile none swap sw 0 0' >> /etc/fstab
fi
echo 'vm.swappiness=10' > /etc/sysctl.d/99-ctrack.conf && sysctl --system > /dev/null

# ---------- firewall ----------
ufw default deny incoming
ufw default allow outgoing
ufw allow OpenSSH
ufw allow 80/tcp
ufw allow 443
# WireGuard needs no inbound port here: the server dials out to your router and keeps the tunnel open.
if [ "$CTRACK_VPN" = "tailscale" ]; then ufw allow 41641/udp; fi
# Without a VPN the admin console is served by Caddy on 8443 to an IP allowlist (Docker publishes the port;
# this rule only documents it, because published ports bypass UFW).
if [ "$CTRACK_VPN" = "none" ]; then ufw allow 8443/tcp; fi
ufw --force enable

# ---------- Docker ----------
if ! command -v docker > /dev/null; then
  install -m 0755 -d /etc/apt/keyrings
  curl -fsSL https://download.docker.com/linux/ubuntu/gpg -o /etc/apt/keyrings/docker.asc
  echo "deb [arch=$(dpkg --print-architecture) signed-by=/etc/apt/keyrings/docker.asc] https://download.docker.com/linux/ubuntu $(. /etc/os-release && echo "$VERSION_CODENAME") stable" \
    > /etc/apt/sources.list.d/docker.list
  "${APT[@]}" update
  "${APT[@]}" install docker-ce docker-ce-cli containerd.io docker-compose-plugin
fi
mkdir -p /etc/docker
if [ ! -s /etc/docker/daemon.json ]; then
  echo '{"log-driver": "local", "log-opts": {"max-size": "20m", "max-file": "5"}}' > /etc/docker/daemon.json
  systemctl restart docker
fi
usermod -aG docker deploy

# ---------- VPN tools (connected later by finish-setup) ----------
if [ "$CTRACK_VPN" = "wireguard" ]; then
  "${APT[@]}" install wireguard-tools iputils-ping
elif [ "$CTRACK_VPN" = "none" ]; then
  : # nothing to install
elif ! command -v tailscale > /dev/null; then
  curl -fsSL https://tailscale.com/install.sh | sh
fi

# ---------- /opt/ctrack and a generated .env ----------
install -d -o deploy -g deploy /opt/ctrack /opt/ctrack/postgres /opt/ctrack/web
if [ ! -f /opt/ctrack/.env ]; then
  pw() { openssl rand -base64 32 | tr -d '\n'; }
  # Signing in: a key pair, whose private half only the app gets, and a key for passwords (deploy/ensure-settings.sh does the same).
  signin_key=$(openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 -outform DER | openssl pkcs8 -topk8 -nocrypt -inform DER -outform DER | base64 -w0)
  signin_public=$(base64 -d <<< "$signin_key" | openssl pkey -inform DER -pubout -outform DER | base64 -w0)
  umask 077
  cat > /opt/ctrack/.env <<EOF
# Generated by vultr-user-data.sh on $(date -u +%F). Keep a copy in your password manager.
# Keys and meaning: deploy/.env.example. finish-setup.sh fills the sign-in and backup settings.
CTRACK_DOMAIN=${CTRACK_DOMAIN}
CTRACK_VERSION=latest
GITHUB_OWNER=${GITHUB_OWNER}
#CTRACK_CADDY_OPTION=
#CTRACK_ACME_CA=https://acme-staging-v02.api.letsencrypt.org/directory

POSTGRES_PASSWORD=$(pw)
CTRACK_OWNER_PASSWORD=$(pw)
CTRACK_APP_PASSWORD=$(pw)
CTRACK_WORKER_PASSWORD=$(pw)
CTRACK_ADMIN_DB_PASSWORD=$(pw)
CTRACK_ADMIN_IDENTITY_PASSWORD=$(pw)
CTRACK_WORKER_CREDENTIAL_KEY=$(pw)
CTRACK_FILES_KEY=$(pw)
CTRACK_SIGNIN_KEY=$signin_key
CTRACK_SIGNIN_PUBLIC_KEY=$signin_public
CTRACK_PASSWORD_KEY=$(pw)
CTRACK_SIGNIN_PRIVATE_HOSTS=

#CTRACK_DEMO_MINUTES=
CTRACK_OPEN_REGISTRATION=false
CTRACK_ALLOWED_EMAILS=${CTRACK_ALLOWED_EMAILS}

GOOGLE_CLIENT_ID=
GOOGLE_CLIENT_SECRET=
ENTRA_CLIENT_ID=
ENTRA_CLIENT_SECRET=
ENTRA_TENANT_ID=common
ENTRA_ALLOWED_TENANT_IDS=

RECEIPTS_AZURE_ENDPOINT=
RECEIPTS_AZURE_KEY=
#RECEIPTS_KEEP_APPLIED_PHOTOS_DAYS=30
#RECEIPTS_KEEP_UNAPPLIED_SCANS_DAYS=90
#RECEIPTS_MAX_STORED_MB=200
#RECEIPTS_UPLOADS_PER_HOUR=100

ADMIN_BIND=127.0.0.1
CTRACK_ADMIN_ALLOW=

BACKUP_AGE_RECIPIENT=
BACKUP_RCLONE_REMOTE=offsite:ctrack-backups/ctrack

# Exchange rates of currencies that the European Central Bank does not publish: the address of your own copy
# of https://frankfurter.dev, or "off"
#RATES_ADDRESS=
EOF
  umask 022
  chown deploy:deploy /opt/ctrack/.env && chmod 600 /opt/ctrack/.env
fi

echo "$CTRACK_VPN" > /opt/ctrack/.vpn

# ---------- the interactive rest ----------
cat > /opt/ctrack/finish-setup.sh <<'FINISH'
#!/bin/bash
# Interactive second half of the ctrack setup. Run on the server as deploy:  sudo bash /opt/ctrack/finish-setup.sh
# Secrets are typed here, on the server: never paste them into a chat or a ticket.
# Safe to run again; every step asks before changing anything.
set -euo pipefail
cd /opt/ctrack
ENV=/opt/ctrack/.env
setenv() { # key value: replace or add a line in .env
  local k="$1" v="$2" tmp
  tmp=$(mktemp)
  grep -v "^#\?$k=" "$ENV" > "$tmp" || true
  printf '%s=%s\n' "$k" "$v" >> "$tmp"
  cat "$tmp" > "$ENV" && rm -f "$tmp"
}
getenv() { sed -n "s/^$1=//p" "$ENV" | tail -n1; }
unsetenv() { sed -i "/^$1=/d" "$ENV"; }
ask() { local a; read -r -p "$1 [y/N] " a; [[ "$a" =~ ^[Yy] ]]; }
secret() { local v; read -r -s -p "$1: " v; echo >&2; printf '%s' "$v"; }
title() { printf '\n\033[1m== %s\033[0m\n' "$1"; }

DOMAIN=$(getenv CTRACK_DOMAIN)
title "1. DNS"
MYIP=$(ip -4 route get 1.1.1.1 | sed -n 's/.* src \([0-9.]*\).*/\1/p')
DNSIP=$(dig +short "$DOMAIN" A | tail -n1)
echo "This server: $MYIP   $DOMAIN resolves to: ${DNSIP:-nothing}"
if [ "$MYIP" = "$DNSIP" ]; then
  echo "DNS is correct: the certificate will come straight from Let's Encrypt."
  if [ -n "$(getenv CTRACK_ACME_CA)" ]; then
    unsetenv CTRACK_ACME_CA
    echo "Switched from staging to the real CA; if ctrack is already running: docker compose up -d caddy"
  fi
else
  echo "DNS doesn't point here yet. Create the A record (docs/tls-and-dns.md). Using Let's Encrypt staging until it does,"
  echo "so failed attempts don't use up rate limits; run this script again once DNS is right."
  setenv CTRACK_ACME_CA "https://acme-staging-v02.api.letsencrypt.org/directory"
fi

VPN=$(cat /opt/ctrack/.vpn 2>/dev/null || echo tailscale)
read -r -p "How do you reach the admin console: wireguard, tailscale, or none (HTTPS for listed public IPs only)? [$VPN] " v
if [ -n "$v" ]; then VPN="$v"; echo "$VPN" > /opt/ctrack/.vpn; fi
if [ "$VPN" = "none" ]; then
  title "2. Admin console without a VPN (IP allowlist)"
  echo "The admin console will be at https://$DOMAIN:8443, answering only these public IPs; everyone else is dropped."
  echo "Find your current public IP at https://ifconfig.me. A home IP can change: then update CTRACK_ADMIN_ALLOW in $ENV"
  echo "and run: cd /opt/ctrack && docker compose up -d caddy admin"
  read -r -p "Allowed public IPs or CIDR ranges, space-separated (Enter keeps '$(getenv CTRACK_ADMIN_ALLOW)'): " v
  [ -n "$v" ] && setenv CTRACK_ADMIN_ALLOW "$v"
  setenv ADMIN_BIND 127.0.0.1
  ufw allow 8443/tcp > /dev/null
  echo "Second layer (recommended): in Vultr, a firewall group allowing TCP 8443 only from these IPs."
elif [ "$VPN" = "wireguard" ]; then
  title "2. VPN for the admin console (WireGuard to your router)"
  WG=/etc/wireguard/wg0.conf
  if [ -f "$WG" ] && ! ask "A WireGuard tunnel is already set up ($(sed -n 's/^Address = //p' "$WG")). Set it up again?"; then
    WGIP=$(sed -n 's/^Address = \([0-9.]*\).*/\1/p' "$WG")
  else
    echo "The server becomes one more peer of your router's WireGuard interface. It connects out; no port opens here."
    read -r -p "Address for this server in the VPN (a free one in the router's WireGuard subnet, e.g. 10.66.66.2): " WGIP
    read -r -p "Router's WireGuard address, to test the tunnel (e.g. 10.66.66.1): " ROUTERIP
    read -r -p "Router's WireGuard public key: " ROUTERKEY
    read -r -p "Router's public endpoint, host:port (e.g. vpn.labnet.si:13231): " ENDPOINT
    read -r -p "Networks that may reach the admin console, comma-separated (WireGuard subnet, home LAN, e.g. 10.66.66.0/24,192.168.88.0/24): " NETS
    echo "$ROUTERIP" > /opt/ctrack/.vpn-router
    umask 077
    PRIV=$(wg genkey)
    PUB=$(printf '%s' "$PRIV" | wg pubkey)
    {
      echo "[Interface]"
      echo "Address = $WGIP/32"
      echo "PrivateKey = $PRIV"
      echo
      echo "[Peer]"
      echo "# your router"
      echo "PublicKey = $ROUTERKEY"
      echo "Endpoint = $ENDPOINT"
      echo "AllowedIPs = $NETS"
      echo "PersistentKeepalive = 25"
    } > "$WG"
    umask 022
    unset PRIV
    # Docker binds the admin console to the tunnel address, so the tunnel must be up before Docker starts.
    mkdir -p /etc/systemd/system/docker.service.d
    printf '[Unit]\nWants=wg-quick@wg0.service\nAfter=wg-quick@wg0.service\n' > /etc/systemd/system/docker.service.d/10-after-wireguard.conf
    systemctl daemon-reload
    systemctl enable wg-quick@wg0 > /dev/null 2>&1
    systemctl restart wg-quick@wg0
    ufw allow in on wg0 to any port 8081 proto tcp > /dev/null
    ufw allow in on wg0 to any port 22 proto tcp > /dev/null
    echo
    echo "On the MikroTik (Terminal), add this server as a peer, with your WireGuard interface's name:"
    echo
    echo "  /interface wireguard peers add interface=<your-wg-interface> public-key=\"$PUB\" allowed-address=$WGIP/32 comment=\"ctrack server\""
    echo
    echo "The router's WireGuard interface needs an address in that subnet (e.g. 10.66.66.1/24), and its firewall"
    echo "must let your LAN and WireGuard clients reach $WGIP on TCP 8081 (admin console) and 22 (SSH)."
    read -r -p "Press Enter once the peer is added on the router... "
  fi
  ROUTERIP=$(cat /opt/ctrack/.vpn-router 2>/dev/null || true)
  if [ -n "$ROUTERIP" ] && ping -c 3 -W 2 "$ROUTERIP" > /dev/null 2>&1; then
    echo "Tunnel works: the router answers at $ROUTERIP."
  else
    echo "WARNING: no answer from the router through the tunnel yet. Check: sudo wg show (recent handshake?), the peer on the router, its firewall."
  fi
  setenv ADMIN_BIND "$WGIP"
  echo "ADMIN_BIND=$WGIP. The admin console will be at http://$WGIP:8081 from your LAN or WireGuard clients."
else
  title "2. VPN for the admin console (Tailscale)"
  if tailscale ip -4 > /dev/null 2>&1; then
    echo "Tailscale is connected: $(tailscale ip -4 | head -n1)"
  else
    echo "Open the link that appears and approve this server in your tailnet."
    tailscale up
  fi
  TSIP=$(tailscale ip -4 | head -n1)
  setenv ADMIN_BIND "$TSIP"
  echo "ADMIN_BIND=$TSIP. In the Tailscale admin panel, disable key expiry for this machine."
fi

title "3. Sign-in providers"
if ask "Set up Google sign-in now?"; then
  read -r -p "Google client ID: " v; setenv GOOGLE_CLIENT_ID "$v"
  setenv GOOGLE_CLIENT_SECRET "$(secret 'Google client secret (hidden)')"
fi
if ask "Set up Microsoft (Entra) sign-in now?"; then
  read -r -p "Entra application (client) ID: " v; setenv ENTRA_CLIENT_ID "$v"
  setenv ENTRA_CLIENT_SECRET "$(secret 'Entra client secret value (hidden)')"
  read -r -p "Entra directory (tenant) ID (recommended; Enter keeps '$(getenv ENTRA_TENANT_ID)'): " v
  [ -n "$v" ] && setenv ENTRA_TENANT_ID "$v"
  read -r -p "Extra trusted tenant IDs, comma-separated (Enter for none): " v
  [ -n "$v" ] && setenv ENTRA_ALLOWED_TENANT_IDS "$v"
fi
echo "Redirect URIs to register: https://$DOMAIN/auth/callback/google  and  https://$DOMAIN/auth/callback/entra"
read -r -p "Emails allowed to sign up (Enter keeps '$(getenv CTRACK_ALLOWED_EMAILS)'): " v
[ -n "$v" ] && setenv CTRACK_ALLOWED_EMAILS "$v"

title "4. Container images (GitHub registry)"
if sudo -u deploy docker manifest inspect "ghcr.io/$(getenv GITHUB_OWNER)/ctrack-api:latest" > /dev/null 2>&1; then
  echo "Already logged in to ghcr.io."
elif ask "Log in to ghcr.io now (needs a GitHub token with read-only Packages access)?"; then
  read -r -p "GitHub user name: " ghuser
  secret "GitHub token (hidden)" | sudo -u deploy docker login ghcr.io -u "$ghuser" --password-stdin
fi

title "5. Backups"
if ask "Set up encrypted offsite backups now?"; then
  read -r -p "age public key (age1..., from age-keygen on YOUR computer, never the private key): " v
  setenv BACKUP_AGE_RECIPIENT "$v"
  read -r -p "S3 endpoint (e.g. fra1.vultrobjects.com): " ep
  read -r -p "Bucket name (e.g. ctrack-backups): " bucket
  read -r -p "Access key: " ak
  sk=$(secret "Secret key (hidden)")
  sudo -u deploy rclone config create offsite s3 provider Other endpoint "$ep" access_key_id "$ak" secret_access_key "$sk" acl private > /dev/null
  setenv BACKUP_RCLONE_REMOTE "offsite:$bucket/ctrack"
  read -r -p "healthchecks.io ping URL to alert on missed backups (Enter to skip): " hc
  line="0 3 * * * /opt/ctrack/backup.sh >> /opt/ctrack/backup.log 2>&1"
  [ -n "$hc" ] && line="$line && curl -fsS -m 10 --retry 3 $hc > /dev/null"
  # What else is in the crontab stays. "|| true": there may be none yet, or nothing but the old backup line.
  other=$(sudo -u deploy crontab -l 2>/dev/null | grep -v 'backup.sh' || true)
  printf '%s\n' ${other:+"$other"} "$line" | sudo -u deploy crontab -
  sudo -u deploy crontab -l | grep -F '/opt/ctrack/backup.sh' > /dev/null || { echo "ERROR: the nightly backup could not be added to the crontab of deploy."; exit 1; }
  echo "Nightly backup at 03:00 installed. Run /opt/ctrack/backup.sh once after the first deploy."
fi

title "6. GitHub deploy access"
if ask "Create the SSH key GitHub Actions uses to deploy?"; then
  tmp=$(mktemp -d)
  ssh-keygen -q -t ed25519 -N "" -C github-actions -f "$tmp/key"
  cat "$tmp/key.pub" >> /home/deploy/.ssh/authorized_keys
  echo
  echo "In GitHub: Settings > Environments > production (required reviewer: you; branch: main) > add secrets:"
  echo "  DEPLOY_HOST        $DOMAIN"
  echo "  DEPLOY_USER        deploy"
  echo "  DEPLOY_KNOWN_HOSTS (one line):"
  echo "$DOMAIN $(cut -d' ' -f1,2 /etc/ssh/ssh_host_ed25519_key.pub)"
  echo "  DEPLOY_SSH_KEY     (the whole block, including the BEGIN and END lines):"
  cat "$tmp/key"
  echo
  echo "Repository variables (Settings > Secrets and variables > Actions > Variables):"
  echo "  CTRACK_DOMAIN = $DOMAIN      CTRACK_ALLOWED_PORTS = 22,80,443"
  read -r -p "Press Enter once the secrets are saved in GitHub (the private key is then deleted here)... "
  rm -rf "$tmp"
fi

chown deploy:deploy "$ENV" && chmod 600 "$ENV"
title "Next"
cat <<EOF
1. Keep a copy of $ENV in your password manager.
2. GitHub > Actions > release > Run workflow, approve "production".
3. Then: docker compose -f /opt/ctrack/docker-compose.yml logs -f caddy   (wait for "certificate obtained")
4. First admin: cd /opt/ctrack && docker compose run --rm admin create-admin <name>
5. GitHub > Actions > security-live > Run workflow.
EOF
FINISH
chmod 750 /opt/ctrack/finish-setup.sh && chown deploy:deploy /opt/ctrack/finish-setup.sh

touch /opt/ctrack/.bootstrap-done
echo "== ctrack bootstrap done $(date -u +%FT%TZ). Next: ssh deploy@<server>, then: sudo bash /opt/ctrack/finish-setup.sh"
