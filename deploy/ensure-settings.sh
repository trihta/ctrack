#!/usr/bin/env bash
# Adds to .env what this version needs and can be made here, and the nightly backup to the crontab once its settings are there.
# Called by the release in /opt/ctrack before the new version starts. Nothing that is set is ever changed, no value is ever printed.
set -euo pipefail
cd "$(dirname "$0")"
has() { grep -Eq "^$1=[[:space:]]*[^[:space:]#]" .env; }
running() { [ -n "$(docker compose ps -q postgres 2>/dev/null || true)" ]; }
ask() { docker compose exec -T postgres psql -U postgres -d ctrack -Atc "$1" < /dev/null; }
# Puts "name=value" lines in the place of empty ones of the same names, with nothing in between where .env is half written.
put() {
  local line
  new=$(mktemp .env.XXXXXX); trap 'rm -f "${new:?}"' EXIT
  cat .env > "$new"
  for line in "$@"; do sed -i "/^${line%%=*}=/d" "$new"; done
  [ -z "$(tail -c 1 "$new")" ] || echo >> "$new"
  printf '%s\n' "$@" >> "$new"
  chmod 600 "$new"; mv "$new" .env; trap - EXIT
}

# The key the documents are encrypted with. A new one for a server that has documents already would hide that the old one is gone.
if ! has CTRACK_FILES_KEY; then
  stored=""
  folder=$(docker volume inspect -f '{{.Mountpoint}}' ctrack_files 2>/dev/null || true)
  if [ -n "$folder" ]; then stored=$(sudo find "$folder" -type f -print -quit); fi
  if [ -z "$stored" ] && running; then
    if [ "$(ask "select to_regclass('app.document_versions') is not null")" = t ]; then stored=$(ask "select 'some' from app.document_versions limit 1"); fi
  fi
  if [ -n "$stored" ]; then
    echo "Documents are stored here, but CTRACK_FILES_KEY is not in $PWD/.env. Put the old key back (password manager, or files.key.age of a backup); a new one can't open them. Nothing was changed." >&2
    exit 1
  fi
  made=$(openssl rand -base64 32); put "CTRACK_FILES_KEY=$made" # in two steps: a command that fails must stop this, not leave an empty key
  echo "A key for documents was made and put into .env."
fi

# The keys for signing in (docs/auth.md). As above: a new one is no use to passwords, second factors and secrets that are there already.
for key in CTRACK_SIGNIN_KEY CTRACK_PASSWORD_KEY; do
  has "$key" && continue
  if running && [ "$(ask "select to_regclass('app.local_accounts') is not null")" = t ]; then
    if [ -n "$(ask "select 'some' from app.local_accounts limit 1")$(ask "select 'some' from app.sign_in_methods where has_secret limit 1")" ]; then
      echo "People or methods for signing in depend on $key, but it is not in $PWD/.env. Put the old one back (password manager, or signin.keys.age of a backup). Nothing was changed." >&2
      exit 1
    fi
  fi
done
if ! has CTRACK_SIGNIN_KEY; then
  # P-256, PKCS#8, in one line. The public half goes to the admin console, which can seal a secret with it but not open one.
  made=$(openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 -outform DER | openssl pkcs8 -topk8 -nocrypt -inform DER -outform DER | base64 -w0)
  put "CTRACK_SIGNIN_KEY=$made" "CTRACK_SIGNIN_PUBLIC_KEY="
  echo "A key for the secrets of sign-in methods was made and put into .env."
fi
if ! has CTRACK_SIGNIN_PUBLIC_KEY; then
  made=$(sed -n 's/^CTRACK_SIGNIN_KEY=//p' .env | tail -n 1 | tr -d "\"' \r" | base64 -d | openssl pkey -inform DER -pubout -outform DER | base64 -w0)
  put "CTRACK_SIGNIN_PUBLIC_KEY=$made"
fi
if ! has CTRACK_PASSWORD_KEY; then
  made=$(openssl rand -base64 32); put "CTRACK_PASSWORD_KEY=1:$made"
  echo "A key for passwords was made and put into .env."
fi

# A line that mentions backup.sh stays as it is, also one that was switched off with #.
if has BACKUP_AGE_RECIPIENT && has BACKUP_RCLONE_REMOTE; then
  jobs=$(crontab -l 2>/dev/null || true)
  if ! grep -Fq backup.sh <<< "$jobs"; then
    printf '%s\n' ${jobs:+"$jobs"} "0 3 * * * $PWD/backup.sh >> $PWD/backup.log 2>&1" | crontab -
    echo "The nightly backup was added to the crontab."
  fi
fi
