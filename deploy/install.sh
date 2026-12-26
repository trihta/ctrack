#!/usr/bin/env bash
# Installs Talerino on a computer with Docker, or updates it: run it again in the same place and it fetches the newest version.
#   curl -fsSLO https://raw.githubusercontent.com/talerino/talerino-server/main/deploy/install.sh && bash install.sh
# Usage: bash install.sh [folder]     (without one: ~/talerino)
# It asks for the address and for the first person. Without questions: TALERINO_ADDRESS, TALERINO_EMAIL, TALERINO_NAME.
# TALERINO_VERSION is a build number, like 112; without it the newest. docs/easy-install.md
set -euo pipefail
umask 022

stop() { printf '\n%s\n' "$@" >&2; exit 1; }
say() { printf '\n== %s\n' "$*"; }
# The answer that was given beforehand, or the one typed now.
ask() { # <variable> <question> <default>
  local answer=${!1:-}
  if [ -z "$answer" ]; then
    { : < /dev/tty; } 2> /dev/null || stop "There is nobody to ask: set $1."
    printf '%s%s: ' "$2" "${3:+ [$3]}" > /dev/tty
    IFS= read -r answer < /dev/tty || true
  fi
  printf -v "$1" '%s' "${answer:-$3}"
}

# ---------- is everything here? ----------
[ "$(uname -s)" = Linux ] || stop "Talerino runs on Linux. On Windows, run this inside WSL with Docker Desktop."
case "$(uname -m)" in x86_64|amd64) ;; *) stop "Talerino is built for 64-bit Intel and AMD processors; this computer has $(uname -m).";; esac
for tool in docker openssl tar sed grep; do command -v "$tool" > /dev/null || stop "$tool is missing. Docker: https://docs.docker.com/engine/install/"; done
docker info > /dev/null 2>&1 || stop "Docker doesn't answer. Start it, or add yourself to the group \"docker\" and sign in again."
docker compose version > /dev/null 2>&1 || stop "Docker Compose is missing: https://docs.docker.com/compose/install/"

folder=${1:-$HOME/talerino}
mkdir -p "$folder"; folder=$(cd "$folder" && pwd); cd "$folder"
new=true; [ ! -f .env ] || new=false

if $new; then
  # The data is in Docker's volumes, not in the folder. Another folder would open the same data with other passwords.
  if docker volume ls -q | grep -qx ctrack_pgdata; then
    stop "Talerino's data is already on this computer, but $folder has no .env." "Run this with the folder of that installation: bash install.sh /its/folder"
  fi
  say "Where will people open Talerino?"
  echo "  budget.example.com   a name of your own that points to this computer; the certificate comes by itself"
  echo "  192.168.1.10         this computer's address at home; browsers warn about the certificate once"
  echo "  localhost            only on this computer, to have a look"
  ask TALERINO_ADDRESS "Address" localhost
  TALERINO_ADDRESS=${TALERINO_ADDRESS,,}
  [[ "$TALERINO_ADDRESS" =~ ^[a-z0-9]([a-z0-9.-]*[a-z0-9])?$ ]] || stop "Only the name or the number, without https:// and without a path."
  # What Caddy has to know when no public certificate is possible (Caddyfile).
  caddy=
  if [[ "$TALERINO_ADDRESS" =~ ^[0-9]+(\.[0-9]+){3}$ ]]; then caddy="default_sni $TALERINO_ADDRESS"
  elif [[ "$TALERINO_ADDRESS" != *.* || "$TALERINO_ADDRESS" =~ \.(local|lan|home|internal|localhost|localdomain|home\.arpa|fritz\.box)$ ]]; then caddy=local_certs; fi
  ask TALERINO_EMAIL "Your e-mail address, to sign in with" ""
  [[ "$TALERINO_EMAIL" =~ ^[^[:space:]@,]+@[^[:space:]@,]+$ ]] || stop "That is not an e-mail address."
  ask TALERINO_NAME "Your name" "${TALERINO_EMAIL%%@*}"
  if command -v ss > /dev/null; then
    for port in 80 443 8443; do
      busy=$(ss -Hltnp "sport = :$port")
      [ -z "$busy" ] || stop "Something on this computer already uses port $port. Talerino needs 80, 443 and 8443." "$busy" "Nothing was installed."
    done
  fi
fi

# ---------- the files of one version ----------
image=ghcr.io/talerino/ctrack-setup:${TALERINO_VERSION:-latest}
say "Fetching Talerino"
docker pull -q "$image" > /dev/null || stop "The files can't be fetched from ghcr.io. Is there an internet connection?"
files=$(mktemp -d); box=
trap 'rm -rf "${files:?}"; [ -z "$box" ] || docker rm "$box" > /dev/null' EXIT
box=$(docker create "$image" none)
docker cp -q "$box:/setup/." "$files"
version=$(cat "$files/version"); [[ "$version" =~ ^[0-9a-z]+$ ]]
mkdir -p postgres
# Written into the files that are there: a container that has one open would go on seeing the old one otherwise.
for f in docker-compose.yml Caddyfile .env.example backup.sh ensure-settings.sh start-stack.sh unpack-web.sh install.sh postgres/init-roles.sh; do
  # Bash reads this very script while it runs, so that one is replaced, not written over.
  if [ "$f" = install.sh ]; then cp "$files/$f" "$f.new" && mv "$f.new" "$f"; else cat "$files/$f" > "$f"; fi
done
# A new installation has nothing to show without it; an update gets it after the server (release.yml says why).
if $new; then bash unpack-web.sh "$files/web.tgz" web; fi

# ---------- settings ----------
if $new; then
  umask 077
  sed -e "s|^CTRACK_DOMAIN=.*|CTRACK_DOMAIN=$TALERINO_ADDRESS|" -e "s|^#CTRACK_CADDY_OPTION=.*|CTRACK_CADDY_OPTION=$caddy|" -e "s|^CTRACK_ALLOWED_EMAILS=.*|CTRACK_ALLOWED_EMAILS=|" \
    -e "s|^BACKUP_RCLONE_REMOTE=.*|BACKUP_RCLONE_REMOTE=|" "$files/.env.example" > .env.new
  for key in POSTGRES_PASSWORD CTRACK_OWNER_PASSWORD CTRACK_APP_PASSWORD CTRACK_WORKER_PASSWORD CTRACK_ADMIN_DB_PASSWORD CTRACK_ADMIN_IDENTITY_PASSWORD CTRACK_WORKER_CREDENTIAL_KEY; do
    made=$(openssl rand -base64 32); sed -i "s|^$key=.*|$key=$made|" .env.new
  done
  printf '%s\n' "$TALERINO_EMAIL" "$TALERINO_NAME" > .first-person   # until the invitation is made, should something below fail
  mv .env.new .env
  umask 022
fi
sed -i "s/^CTRACK_VERSION=.*/CTRACK_VERSION=$version/" .env
bash ensure-settings.sh

# ---------- start ----------
say "Starting"
CTRACK_KEEP_IMAGES=1 bash start-stack.sh
if ! $new; then
  docker compose exec -T caddy caddy validate --config /etc/caddy/Caddyfile --adapter caddyfile > /dev/null 2>&1 || stop "The web server doesn't accept its new settings: docker compose logs caddy"
  docker compose exec -T caddy caddy reload --config /etc/caddy/Caddyfile --adapter caddyfile > /dev/null 2>&1 || docker compose restart caddy
fi
address=$(sed -n 's/^CTRACK_DOMAIN=//p' .env | tail -n 1)
ready=false
for _ in $(seq 1 60); do
  # Asked inside: from here the name may not be known yet, and the certificate may not be ready.
  if docker compose exec -T caddy wget -q -O /dev/null http://api:8080/health 2> /dev/null; then ready=true; break; fi
  sleep 2
done
$ready || stop "Talerino was started but doesn't answer. What it says: cd $folder && docker compose logs api migrator"
$new || bash unpack-web.sh "$files/web.tgz" web

if [ -s .first-person ]; then
  say "Talerino is running"
  { read -r email; read -r name; } < .first-person
  docker compose run --rm -T migrator invite "$email" "$name" < /dev/null
  rm .first-person
  cat <<END
Open that link to choose your password.$(! grep -q '^CTRACK_CADDY_OPTION=.' .env && [ "$address" != localhost ] || printf '\n%s' "The browser will warn about the certificate, because no public one exists for this address. That is expected here.")

Keep a copy of $folder/.env in your password manager. Without it, stored documents and passwords can't be opened, not even from a backup.

Later:
  Update            bash $folder/install.sh $folder
  Invite someone    cd $folder && docker compose run --rm migrator invite name@example.com
  Admin console     cd $folder && docker compose run --rm admin create-admin yourname    then http://localhost:8081 on this computer
  Backups and more  https://github.com/talerino/talerino-server/blob/main/docs/easy-install.md
END
else
  say "Talerino is up to date: https://$address"
fi
