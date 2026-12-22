#!/bin/bash
# Nightly backup: dump both databases, encrypt with age (public key only on the server),
# copy offsite with rclone, keep 30 days. Cron: 0 3 * * * /opt/ctrack/backup.sh
set -euo pipefail # a dump that breaks off must not count as a backup
cd "$(dirname "$0")"
. ./.env

stamp=$(date -u +%Y%m%dT%H%M%SZ)
out="/var/backups/ctrack"
mkdir -p "$out"

for db in ctrack ctrack_admin; do
  docker compose exec -T postgres pg_dump -U postgres -Fc "$db" \
    | age -r "$BACKUP_AGE_RECIPIENT" > "$out/$db-$stamp.dump.age.new"
  mv "$out/$db-$stamp.dump.age.new" "$out/$db-$stamp.dump.age"
done

# The documents, each encrypted already; their keys are in the dump above, CTRACK_FILES_KEY in your password manager.
docker compose exec -T api sh -c 'tar -C /data/files --exclude="*.part" -cf - . || [ $? = 1 ]' | age -r "$BACKUP_AGE_RECIPIENT" > "$out/files-$stamp.tar.age.new"
mv "$out/files-$stamp.tar.age.new" "$out/files-$stamp.tar.age"

rclone copy "$out" "$BACKUP_RCLONE_REMOTE" --include "*-$stamp.*.age"
find "$out" -name '*.age' -mtime +30 -delete
find "$out" -name '*.new' -mtime +1 -delete
rclone delete "$BACKUP_RCLONE_REMOTE" --min-age 30d
echo "backup $stamp done"
