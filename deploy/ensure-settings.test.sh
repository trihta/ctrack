#!/usr/bin/env bash
# Test for ensure-settings.sh, with stand-ins for docker, sudo and crontab.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
t=$(mktemp -d); trap 'rm -r "${t:?}"' EXIT; cd "$t"
fail() { echo "FAILED: $1" >&2; exit 1; }
mkdir bin volume; cp "$here/ensure-settings.sh" .
cat > bin/docker <<'X'
#!/usr/bin/env bash
case "$*" in
  "volume inspect"*) [ -n "${VOLUME:-}" ] && echo "$VOLUME" ;;
  "compose ps"*) echo "${RUNNING:-}" ;;
  *to_regclass*) echo t ;;
  *document_versions*) echo "${ROWS:-}" ;;
esac
X
printf '#!/usr/bin/env bash\nexec "$@"\n' > bin/sudo
cat > bin/crontab <<'X'
#!/usr/bin/env bash
if [ "$1" = -l ]; then [ -e "$TAB" ] || exit 1; cat "$TAB"; else cat > "$TAB.new"; mv "$TAB.new" "$TAB"; fi
X
chmod +x bin/*; export PATH="$t/bin:$PATH" TAB="$t/tab"
run() { env "$@" bash ensure-settings.sh > said 2>&1; }
key() { sed -n 's/^CTRACK_FILES_KEY=//p' .env; }

printf 'A=1\nCTRACK_FILES_KEY=\nB=x$y&z' > .env; chmod 600 .env
run VOLUME="$t/volume" RUNNING=id || { cat said; fail "a server without documents"; }
first=$(key); [ "$(base64 -d <<< "$first" | wc -c)" = 32 ] || fail "not a key of 32 bytes"
[ "$(grep -c CTRACK_FILES_KEY .env)" = 1 ] && grep -Fxq 'B=x$y&z' .env && grep -Fxq A=1 .env || fail "the other settings: $(cat .env)"
[ "$(stat -c %a .env)" = 600 ] || fail "others can read .env"
if grep -Fq "$first" said; then fail "the key was printed"; fi
[ ! -e tab ] || fail "a backup without settings"
run RUNNING=id; [ "$(key)" = "$first" ] || fail "the key was changed"

# Documents, but no key: stop, change nothing.
touch volume/ab01; echo A=1 > .env
if run VOLUME="$t/volume"; then fail "files on the disk"; fi
rm volume/ab01; if run VOLUME="$t/volume" RUNNING=id ROWS=some; then fail "documents in the database"; fi
[ "$(cat .env)" = A=1 ] || fail "changed although it stopped"

# The nightly backup: once, beside other jobs, and not against a line that was switched off.
printf 'CTRACK_FILES_KEY=k\nBACKUP_AGE_RECIPIENT=age1x\nBACKUP_RCLONE_REMOTE=offsite:x\n' > .env
printf '5 5 * * * other job\n' > tab; run A=1; run A=1
[ "$(head -n 1 tab)" = "5 5 * * * other job" ] && [ "$(grep -c 'backup.sh >>' tab)" = 1 ] || fail "crontab: $(cat tab)"
echo '# 0 3 * * * /opt/ctrack/backup.sh' > tab; run A=1; [ "$(wc -l < tab)" = 1 ] || fail "switched on against the owner's will"
[ -z "$(find . -name '.env.*')" ] || fail "something was left behind"
echo ok
