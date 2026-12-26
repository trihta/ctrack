#!/usr/bin/env bash
# Test for the nightly backup, with stand-ins for docker, age, rclone, sudo and crontab: backup.sh works with every .env that
# docker compose accepts and fails when a part fails, and finish-setup.sh really puts it into the crontab.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
t=$(mktemp -d); trap 'rm -r "${t:?}"' EXIT; cd "$t"
fail() { echo "FAILED: $1" >&2; exit 1; }
mkdir bin stack; cp "$here/backup.sh" stack/
cat > bin/docker <<'X'
#!/usr/bin/env bash
case "$*" in *kept_until*) echo "$*" >> "$LOG.dumps" ;; *pg_dump*) echo "$*" >> "$LOG.dumps"; echo dump; [ -z "${DUMP_DIES:-}" ] ;; *) echo files ;; esac
X
printf '#!/usr/bin/env bash\necho "for $2"; cat\n' > bin/age
printf '#!/usr/bin/env bash\necho "$*" >> "$LOG"; [ -z "${OFFSITE_FAILS:-}" ]\n' > bin/rclone
chmod +x bin/*
export PATH="$t/bin:$PATH" LOG BACKUP_DIR
run=0
backup() { run=$((run + 1)); LOG="$t/log$run"; BACKUP_DIR="$t/out$run"; touch "$LOG"; env "$@" bash stack/backup.sh > said 2>&1; }

# Two admin addresses, and secrets with characters that mean something to a shell. None of it may be run.
cat > stack/.env <<'X'
CTRACK_ADMIN_ALLOW=203.0.113.4/32 198.51.100.0/24
ENTRA_CLIENT_SECRET=Q~a$bc&touch ran$(touch ran)`touch ran`
BACKUP_AGE_RECIPIENT=age1old
BACKUP_AGE_RECIPIENT=age1test
BACKUP_RCLONE_REMOTE="offsite:bucket/ctrack"
CTRACK_FILES_KEY=abc+/=
CTRACK_SIGNIN_KEY=si+/gn=
CTRACK_PASSWORD_KEY=1:pw+/=,2:pw2
X
backup A=1 || { cat said; fail "backup.sh with an ordinary .env"; }
[ -z "$(find . -name ran)" ] || fail "something from .env was run"
[ "$(ls "$BACKUP_DIR" | wc -l)" = 6 ] || fail "expected both databases, the files, their key, those for signing in and the manifest"
[ "$(tail -n 1 "$BACKUP_DIR"/files-*.key.age)" = abc+/= ] || fail "the documents' key"
[ "$(tail -n 2 "$BACKUP_DIR"/signin-*.keys.age)" = "$(grep -E '^CTRACK_(SIGNIN|PASSWORD)_KEY=' stack/.env)" ] || fail "the keys for signing in"
[ "$(head -qn 1 "$BACKUP_DIR"/* | sort -u)" = "for age1test" ] || fail "the wrong key"
[ "$(grep -c -- "--exclude-table-data=app.plugin_questions ctrack" "$LOG.dumps")" = 2 ] || fail "questions to plugins are in the backup"
[ "$(sed -n '1p;$p' "$LOG.dumps" | grep -c kept_until)" = 2 ] && grep -q "kept_until = null" "$LOG.dumps" || fail "stored files could be deleted between the dump and packing them"
grep -F ' offsite:bucket/ctrack --include' "$LOG" > /dev/null || fail "the wrong place"
if backup DUMP_DIES=1; then fail "a dump that broke off counted"; fi
[ -z "$(find "$BACKUP_DIR" -name '*.age')" ] || fail "a broken dump has a backup's name"
if backup OFFSITE_FAILS=1; then fail "a copy that didn't arrive counted"; fi
if grep -F delete "$LOG" > /dev/null; then fail "older copies were deleted without a new one"; fi
sed -i '/BACKUP_AGE_RECIPIENT/d' stack/.env
if backup A=1; then fail "it ran without a key"; fi
grep -F "BACKUP_AGE_RECIPIENT is not set" said > /dev/null || fail "it didn't say what is missing"

# The lines of finish-setup.sh that write the crontab, as they are there.
{ echo 'set -euo pipefail; line="0 3 * * * /opt/ctrack/backup.sh >> /opt/ctrack/backup.log 2>&1"'
  sed -n '/^  other=/,/^  echo "Nightly backup/p' "$here/bootstrap/vultr-user-data.sh"; } > cron.sh
[ "$(wc -l < cron.sh)" -ge 5 ] || fail "the lines were not found in vultr-user-data.sh"
printf '#!/usr/bin/env bash\nshift 2; exec "$@"\n' > bin/sudo
cat > bin/crontab <<'X'
#!/usr/bin/env bash
if [ "$1" = -l ]; then [ -e "$TAB" ] || { echo "no crontab for deploy" >&2; exit 1; }; cat "$TAB"; else cat > "$TAB.new"; mv "$TAB.new" "$TAB"; fi
X
chmod +x bin/*; export TAB="$t/tab"
bash cron.sh > /dev/null || fail "no crontab yet"
[ "$(grep -c 'backup.sh' tab)" = 1 ] || fail "the backup is not in a new crontab"
bash cron.sh > /dev/null || fail "run again"
[ "$(cat tab)" = "0 3 * * * /opt/ctrack/backup.sh >> /opt/ctrack/backup.log 2>&1" ] || fail "run again: $(cat tab)"
printf '5 5 * * * other job\n0 1 * * * /opt/ctrack/backup.sh\n' > tab; bash cron.sh > /dev/null
[ "$(head -n 1 tab)" = "5 5 * * * other job" ] && [ "$(wc -l < tab)" = 2 ] || fail "with other jobs: $(cat tab)"
echo ok
