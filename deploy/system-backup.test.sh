#!/usr/bin/env bash
# The server's backup from end to end, with the real stack file: make a copy, open it with the recovery key, restore it into
# an empty database, and compare. Made-up data. Needs docker, age and the migrator's image as ghcr.io/talerino/ctrack-migrator:ci.
set -euo pipefail
work=$(mktemp -d); cd "$(dirname "$0")"; cp -r . "$work/stack"; cd "$work/stack"
trap 'docker compose down -v > /dev/null 2>&1 || true; rm -rf "$work"' EXIT
age-keygen -o "$work/key.txt" 2> /dev/null
sed -e 's/^\([A-Z_]*PASSWORD\|CTRACK_WORKER_CREDENTIAL_KEY\)=$/\1=ci-only/' -e 's/^CTRACK_VERSION=.*/CTRACK_VERSION=ci/' -e 's/^CTRACK_FILES_KEY=.*/CTRACK_FILES_KEY=ci-files-key/' \
    -e 's/^CTRACK_SIGNIN_KEY=.*/CTRACK_SIGNIN_KEY=ci+signin=/' -e 's/^CTRACK_PASSWORD_KEY=.*/CTRACK_PASSWORD_KEY=1:ci+password=/' \
    -e "s/^BACKUP_AGE_RECIPIENT=.*/BACKUP_AGE_RECIPIENT=$(age-keygen -y "$work/key.txt")/" .env.example > .env
docker compose up -d --quiet-pull --pull missing backup
db() { docker compose exec -T postgres psql -v ON_ERROR_STOP=1 -U postgres -At "$@"; }
db -d ctrack -c "insert into app.users (email, display_name) values ('ana@example.com', 'Ana Marked')" > /dev/null
db -d ctrack_admin -c "create table marked (name text); insert into marked values ('admin')" > /dev/null
docker run --rm -v ctrack_files:/f busybox sh -c 'mkdir -p /f/ab && echo sealed-document > /f/ab/ab01 && echo x > /f/ab/ab02.part'
db -d ctrack -c "insert into app.system_backups default values" > /dev/null
for i in $(seq 1 60); do
  state=$(db -d ctrack -c "select case when error is not null then 'failed: ' || error when created_at is not null then 'ready' else 'waiting' end from app.system_backups")
  [ "$state" = waiting ] || break
  sleep 2
done
[ "$state" = ready ] || { echo "The backup is $state"; docker compose logs backup; exit 1; }

id=$(db -d ctrack -c "select id from app.system_backups")
docker compose cp "backup:/data/backups/$id.tar" "$work/copy.tar"
[ "$(docker compose exec -T backup ls /data/backups)" = "$id.tar" ] || { echo "Something besides the finished file is left"; exit 1; }
[ "$(sha256sum "$work/copy.tar" | cut -d' ' -f1)" = "$(db -d ctrack -c "select sha256 from app.system_backups")" ]
if grep -aq "Marked\|ana@example.com" "$work/copy.tar"; then echo "The copy is readable without the key"; exit 1; fi

mkdir "$work/open"; tar -xf "$work/copy.tar" -C "$work/open"
# Everything in it is made with age: the backup program refuses anything else.
for part in "$work"/open/*; do [ "$(head -c 21 "$part")" = age-encryption.org/v1 ] || { echo "$part is not encrypted with age"; exit 1; }; done
[ "$(age -d -i "$work/key.txt" "$work/open/files.key.age")" = "$(sed -n 's/^CTRACK_FILES_KEY=//p' .env)" ] || { echo "The documents' key is not in the copy"; exit 1; }
[ "$(age -d -i "$work/key.txt" "$work/open/signin.keys.age")" = "$(grep -E '^CTRACK_(SIGNIN|PASSWORD)_KEY=' .env)" ] || { echo "The keys for signing in are not in the copy"; exit 1; }
# The manifest: what a server needs to take this copy. The test's image is a build without a number.
age -d -i "$work/key.txt" "$work/open/manifest.json.age" > "$work/manifest.json"; cat "$work/manifest.json"
newest=$(db -d ctrack -c "select max(name collate \"C\") from public.schema_migrations")
[ "$(jq -r '[.format, .kind, .serverBuild, .newestMigration] | join(" ")' "$work/manifest.json")" = "1 server dev $newest" ] || { echo "The manifest is wrong"; exit 1; }
check() { docker compose run --rm --no-deps -T migrator check-copy; }
check < "$work/manifest.json" | tee "$work/said"; grep -q "This server can take it" "$work/said"
if jq '.newestMigration = "9999_later.sql" | .serverBuild = "107"' "$work/manifest.json" | check > "$work/said"; then echo "A copy from a newer server was accepted"; exit 1; fi
cat "$work/said"; grep -q "It needs server build 107 or newer" "$work/said"
# The same as deploy/backup.sh puts beside the nightly one.
[ "$(docker compose run --rm --no-deps -T migrator manifest < /dev/null | jq -r .newestMigration)" = "$newest" ] || { echo "The nightly backup's manifest"; exit 1; }
mkdir "$work/files"; age -d -i "$work/key.txt" "$work/open/files.tar.age" | tar -x -C "$work/files"
[ "$(cat "$work/files/ab/ab01")" = sealed-document ] && [ ! -e "$work/files/ab/ab02.part" ] || { echo "The documents are not in the copy"; exit 1; }
[ "$(db -d ctrack -c "select app.files_open()")" = t ] || { echo "Files stay closed after a good backup"; exit 1; }
# The check that people run themselves, with this copy, then with copies that are not whole.
bash restore-check.sh "$work/open" "$work/key.txt" | tee "$work/said"
grep -q "^GOOD" "$work/said" && grep -q "People: 1, accounts: 0" "$work/said"
bad() { if bash restore-check.sh "$1" "$work/key.txt" > "$work/said" 2>&1; then cat "$work/said"; echo "A broken copy passed: $2"; exit 1; fi; grep -q "$3" "$work/said" || { cat "$work/said"; echo "Not for the right reason: $2"; exit 1; }; }
recipient=$(age-keygen -y "$work/key.txt")
cp -r "$work/open" "$work/cut"; age -d -i "$work/key.txt" "$work/open/ctrack.dump.age" > "$work/whole"; head -c $(($(stat -c %s "$work/whole") / 2)) "$work/whole" | age -r "$recipient" > "$work/cut/ctrack.dump.age"
bad "$work/cut" "half a dump" "cannot be restored completely"
cp -r "$work/open" "$work/less"; rm "$work/less/files.tar.age"
bad "$work/less" "no documents" "is missing"
# A document that the database knows, but whose file is not there.
db -d ctrack -c "insert into app.documents (id, owner_id, title) select 'd0000000-0000-0000-0000-000000000001', id, 'Lost' from app.users" > /dev/null
db -d ctrack -c "insert into app.document_versions (document_id, no, file_name, content_type, bytes, sha256, storage_key, wrapped_key, created_by) select 'd0000000-0000-0000-0000-000000000001', 1, 'a.pdf', 'application/pdf', 1, repeat('0', 64), 'ee000000-0000-0000-0000-000000000001', '\x00', id from app.users" > /dev/null
cp -r "$work/open" "$work/lost"; docker compose exec -T postgres pg_dump -U postgres -Fc ctrack | age -r "$recipient" > "$work/lost/ctrack.dump.age"
bad "$work/lost" "a document without its file" "1 documents that the database knows"
db -d ctrack -c "delete from app.documents" > /dev/null

# Without a valid key there is no copy, readable or not.
sed -i 's/^BACKUP_AGE_RECIPIENT=.*/BACKUP_AGE_RECIPIENT=/' .env
docker compose up -d backup > /dev/null 2>&1
db -d ctrack -c "insert into app.system_backups default values" > /dev/null
for i in $(seq 1 30); do
  error=$(db -d ctrack -c "select error from app.system_backups order by requested_at desc limit 1"); [ -z "$error" ] || break; sleep 2
done
[ "$error" = key ] || { echo "Expected the error 'key', got '$error'"; exit 1; }
echo "The server's backup was made, opened and restored."
