#!/bin/sh
# Nightly backup: dump both databases, encrypt with age (public key only on the server),
# copy offsite with rclone, keep 30 days. Cron: 0 3 * * * /opt/ctrack/backup.sh
set -eu
cd "$(dirname "$0")"
. ./.env

stamp=$(date -u +%Y%m%dT%H%M%SZ)
out="/var/backups/ctrack"
mkdir -p "$out"

for db in ctrack ctrack_admin; do
  docker compose exec -T postgres pg_dump -U postgres -Fc "$db" \
    | age -r "$BACKUP_AGE_RECIPIENT" > "$out/$db-$stamp.dump.age"
done

rclone copy "$out" "$BACKUP_RCLONE_REMOTE" --include "*-$stamp.dump.age"
find "$out" -name '*.dump.age' -mtime +30 -delete
rclone delete "$BACKUP_RCLONE_REMOTE" --min-age 30d
echo "backup $stamp done"
