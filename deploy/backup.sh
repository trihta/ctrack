#!/bin/bash
# Nightly backup: dump both databases, encrypt with age (public key only on the server),
# copy offsite with rclone, keep 30 days. Cron: 0 3 * * * /opt/ctrack/backup.sh
set -euo pipefail # a dump that breaks off must not count as a backup
cd "$(dirname "$0")"

# Only the values needed here. .env is written for docker compose, not for a shell: a value may hold spaces, $ or &.
setting() {
  local v
  v=$(sed -n "s/^$1=//p" .env | tail -n 1 | sed -e 's/[[:space:]]#.*$//' -e 's/[[:space:]]*$//' -e "s/^\([\"']\)\(.*\)\1\$/\2/")
  [ -n "$v" ] || { echo "$1 is not set in $PWD/.env; no backup was made" >&2; return 1; }
  printf '%s' "$v"
}
BACKUP_AGE_RECIPIENT=$(setting BACKUP_AGE_RECIPIENT)
BACKUP_RCLONE_REMOTE=$(setting BACKUP_RCLONE_REMOTE)

stamp=$(date -u +%Y%m%dT%H%M%SZ)
out="${BACKUP_DIR:-/var/backups/ctrack}"
mkdir -p "$out"

# From here on no stored file is deleted, so that the documents packed below are those the dump knows. It ends by itself if this script doesn't.
keep() { docker compose exec -T postgres psql -q -v ON_ERROR_STOP=1 -U postgres -d ctrack -c "update app.file_settings set kept_until = $1" < /dev/null > /dev/null; }
keep "now() + interval '6 hours'"

for db in ctrack ctrack_admin; do
  # Without what is on its way between the server and a plugin, as in SystemBackup.cs. The table itself is in it.
  docker compose exec -T postgres pg_dump -U postgres -Fc --exclude-table-data=app.plugin_questions "$db" \
    | age -r "$BACKUP_AGE_RECIPIENT" > "$out/$db-$stamp.dump.age.new"
  mv "$out/$db-$stamp.dump.age.new" "$out/$db-$stamp.dump.age"
done

# The documents, each encrypted already; their keys are in the dump above, and the key to those is in files.key.age.
docker compose exec -T api sh -c 'tar -C /data/files --exclude="*.part" -cf - . || [ $? = 1 ]' | age -r "$BACKUP_AGE_RECIPIENT" > "$out/files-$stamp.tar.age.new"
mv "$out/files-$stamp.tar.age.new" "$out/files-$stamp.tar.age"
keep null
if key=$(setting CTRACK_FILES_KEY 2>/dev/null); then
  printf '%s\n' "$key" | age -r "$BACKUP_AGE_RECIPIENT" > "$out/files-$stamp.key.age.new"
  mv "$out/files-$stamp.key.age.new" "$out/files-$stamp.key.age"
fi
# The keys for signing in, as they stand in .env: without them nobody's password or second factor works after a restore.
if key=$(setting CTRACK_SIGNIN_KEY 2>/dev/null) && passwords=$(setting CTRACK_PASSWORD_KEY 2>/dev/null); then
  printf 'CTRACK_SIGNIN_KEY=%s\nCTRACK_PASSWORD_KEY=%s\n' "$key" "$passwords" | age -r "$BACKUP_AGE_RECIPIENT" > "$out/signin-$stamp.keys.age.new"
  mv "$out/signin-$stamp.keys.age.new" "$out/signin-$stamp.keys.age"
fi

# What is needed to put it back: which server and database it is from.
docker compose run --rm --no-deps -T migrator manifest < /dev/null | age -r "$BACKUP_AGE_RECIPIENT" > "$out/manifest-$stamp.json.age.new"
mv "$out/manifest-$stamp.json.age.new" "$out/manifest-$stamp.json.age"

rclone copy "$out" "$BACKUP_RCLONE_REMOTE" --include "*-$stamp.*.age"
find "$out" -name '*.age' -mtime +30 -delete
find "$out" -name '*.new' -mtime +1 -delete
rclone delete "$BACKUP_RCLONE_REMOTE" --min-age 30d
echo "backup $stamp done"
