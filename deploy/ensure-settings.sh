#!/usr/bin/env bash
# Adds to .env what this version needs and can be made here, and the nightly backup to the crontab once its settings are there.
# Called by the release in /opt/ctrack before the new version starts. Nothing that is set is ever changed, no value is ever printed.
set -euo pipefail
cd "$(dirname "$0")"
has() { grep -Eq "^$1=[[:space:]]*[^[:space:]#]" .env; }
# What the database says, or nothing done: a new key in the place of one that is in use would make everything unreadable, so "I couldn't ask"
# is never taken for "there is nothing". A server that never had a database has nothing.
volumes=$(docker volume ls -q) || { echo "Docker doesn't answer, so it can't be seen which keys are in use. Nothing was changed." >&2; exit 1; }
ask() { docker compose exec -T postgres psql -v ON_ERROR_STOP=1 -U postgres -d ctrack -Atc "$1" < /dev/null; }
# in_use <key> <table> [condition]: is there a row? An older version may not have the table yet.
in_use() {
  local there answer
  grep -qx ctrack_pgdata <<< "$volumes" || return 1
  there=$(ask "select to_regclass('app.$2') is not null") || there=""
  [ "$there" != f ] || return 1
  if [ "$there" = t ]; then
    answer=$(ask "select case when exists (select 1 from app.$2 where ${3:-true}) then 'some' else 'none' end") || answer=""
    [ "$answer" != none ] || return 1
    [ "$answer" != some ] || return 0
  fi
  echo "$1 is not in $PWD/.env, and the database doesn't say whether something was stored with it. Start it (docker compose up -d postgres) and run this again. If the key was there before, put the old one back. Nothing was changed." >&2
  exit 1
}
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
  if grep -qx ctrack_files <<< "$volumes"; then
    folder=$(docker volume inspect -f '{{.Mountpoint}}' ctrack_files)
    stored=$(sudo find "$folder" -type f -print -quit) # when it can't look, this stops too
  fi
  if [ -z "$stored" ] && in_use CTRACK_FILES_KEY document_versions; then stored=some; fi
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
  if in_use "$key" local_accounts || in_use "$key" sign_in_methods has_secret; then
    echo "People or methods for signing in depend on $key, but it is not in $PWD/.env. Put the old one back (password manager, or signin.keys.age of a backup). Nothing was changed." >&2
    exit 1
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
  made=$(openssl rand -base64 32); put "CTRACK_PASSWORD_KEY=$made"
  echo "A key for passwords was made and put into .env."
fi

# Keys of plugins with storage of their own (docs/plugins.md): files and not lines in .env, so that only that plugin's container gets one and no
# "docker inspect" shows it. The folder is closed; the files have to be readable for the container's user. Without the old one people set that
# plugin up again, nothing else is lost.
mkdir -p secrets; chmod 700 secrets
for plugin in bank; do
  file=secrets/plugin-$plugin.key
  if [ ! -s "$file" ]; then
    # What the plugin stores opens only with the old key. A new one would make it useless without a word, so that is a decision.
    if docker volume ls --format '{{.Name}}' 2> /dev/null | grep -qx "ctrack_plugin-$plugin"; then
      echo "The key of the plugin $plugin is missing: $PWD/$file. Restore it. If it is lost, delete what it protected, and people set the plugin up again:" >&2
      echo "  docker compose --profile plugins rm -sf plugin-$plugin && docker volume rm ctrack_plugin-$plugin" >&2
      exit 1
    fi
    made=$(openssl rand -base64 32); printf '%s\n' "$made" > "$file.new"
    chmod 644 "$file.new"; mv "$file.new" "$file"
    echo "A key for the plugin $plugin was made: $PWD/$file"
  fi
done

# A line that mentions backup.sh stays as it is, also one that was switched off with #.
if has BACKUP_AGE_RECIPIENT && has BACKUP_RCLONE_REMOTE; then
  jobs=$(crontab -l 2>/dev/null || true)
  if ! grep -Fq backup.sh <<< "$jobs"; then
    printf '%s\n' ${jobs:+"$jobs"} "0 3 * * * $PWD/backup.sh >> $PWD/backup.log 2>&1" | crontab -
    echo "The nightly backup was added to the crontab."
  fi
fi
