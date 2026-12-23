#!/usr/bin/env bash
# Adds to .env what this version needs and can be made here, and the nightly backup to the crontab once its settings are there.
# Called by the release in /opt/ctrack before the new version starts. Nothing that is set is ever changed, no value is ever printed.
set -euo pipefail
cd "$(dirname "$0")"
has() { grep -Eq "^$1=[[:space:]]*[^[:space:]#]" .env; }

# The key the documents are encrypted with. A new one for a server that has documents already would hide that the old one is gone.
if ! has CTRACK_FILES_KEY; then
  stored=""
  folder=$(docker volume inspect -f '{{.Mountpoint}}' ctrack_files 2>/dev/null || true)
  if [ -n "$folder" ]; then stored=$(sudo find "$folder" -type f -print -quit); fi
  if [ -z "$stored" ] && [ -n "$(docker compose ps -q postgres 2>/dev/null || true)" ]; then
    ask() { docker compose exec -T postgres psql -U postgres -d ctrack -Atc "$1" < /dev/null; }
    if [ "$(ask "select to_regclass('app.document_versions') is not null")" = t ]; then stored=$(ask "select 'some' from app.document_versions limit 1"); fi
  fi
  if [ -n "$stored" ]; then
    echo "Documents are stored here, but CTRACK_FILES_KEY is not in $PWD/.env. Put the old key back (password manager, or files.key.age of a backup); a new one can't open them. Nothing was changed." >&2
    exit 1
  fi
  new=$(mktemp .env.XXXXXX); trap 'rm -f "${new:?}"' EXIT
  cat .env > "$new"
  sed -i '/^CTRACK_FILES_KEY=/d' "$new"
  [ -z "$(tail -c 1 "$new")" ] || echo >> "$new"
  echo "CTRACK_FILES_KEY=$(openssl rand -base64 32)" >> "$new"
  chmod 600 "$new"; mv "$new" .env
  echo "A key for documents was made and put into .env."
fi

# A line that mentions backup.sh stays as it is, also one that was switched off with #.
if has BACKUP_AGE_RECIPIENT && has BACKUP_RCLONE_REMOTE; then
  jobs=$(crontab -l 2>/dev/null || true)
  if ! grep -Fq backup.sh <<< "$jobs"; then
    printf '%s\n' ${jobs:+"$jobs"} "0 3 * * * $PWD/backup.sh >> $PWD/backup.log 2>&1" | crontab -
    echo "The nightly backup was added to the crontab."
  fi
fi
