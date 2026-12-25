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
  "volume ls"*) [ -z "${NODOCKER:-}" ] || exit 1; if [ -n "${ONCE:-}" ]; then [ ! -e "$ONCE" ] || exit 1; touch "$ONCE"; fi; for v in ${VOLUMES:-}; do echo "ctrack_$v"; done ;;
  "volume inspect"*) echo "$VOLUME" ;;
  *psql*) [ -z "${STOPPED:-}" ] || { echo "service is not running" >&2; exit 1; }
    case "$*" in
      *to_regclass*local_accounts*|*to_regclass*sign_in_methods*) echo "${NEWER:-t}" ;;
      *to_regclass*) echo t ;;
      *document_versions*) echo "${ROWS:-none}" ;;
      *local_accounts*) echo "${PEOPLE:-none}" ;;
      *sign_in_methods*) echo "${SECRETS:-none}" ;;
      *) exit 1 ;;
    esac ;;
  *) exit 1 ;;
esac
X
printf '#!/usr/bin/env bash\nexec "$@"\n' > bin/sudo
cat > bin/crontab <<'X'
#!/usr/bin/env bash
if [ "$1" = -l ]; then [ -e "$TAB" ] || exit 1; cat "$TAB"; else cat > "$TAB.new"; mv "$TAB.new" "$TAB"; fi
X
chmod +x bin/*; export PATH="$t/bin:$PATH" TAB="$t/tab"
run() { env VOLUMES="pgdata files" VOLUME="$t/volume" "$@" bash ensure-settings.sh > said 2>&1; }
key() { sed -n 's/^CTRACK_FILES_KEY=//p' .env; }

printf 'A=1\nCTRACK_FILES_KEY=\nB=x$y&z' > .env; chmod 600 .env
run A=1 || { cat said; fail "a server without documents"; }
first=$(key); [ "$(base64 -d <<< "$first" | wc -c)" = 32 ] || fail "not a key of 32 bytes"
[ "$(grep -c CTRACK_FILES_KEY .env)" = 1 ] && grep -Fxq 'B=x$y&z' .env && grep -Fxq A=1 .env || fail "the other settings: $(cat .env)"
[ "$(stat -c %a .env)" = 600 ] || fail "others can read .env"
if grep -Fq "$first" said; then fail "the key was printed"; fi
[ ! -e tab ] || fail "a backup without settings"
run; [ "$(key)" = "$first" ] || fail "the key was changed"

# A plugin's key: a file of its own, never in .env, never printed, never changed.
[ "$(base64 -d < secrets/plugin-bank.key | wc -c)" = 32 ] || fail "not a plugin key of 32 bytes"
[ "$(stat -c %a secrets) $(stat -c %a secrets/plugin-bank.key)" = "700 644" ] || fail "rights of the plugin's key"
if grep -Fq "$(cat secrets/plugin-bank.key)" said .env; then fail "the plugin's key is somewhere else too"; fi
bank=$(cat secrets/plugin-bank.key); run; [ "$(cat secrets/plugin-bank.key)" = "$bank" ] || fail "the plugin's key was changed"
# Gone while what it protects is there: said, and not replaced by one that opens nothing.
mv secrets/plugin-bank.key old.key
if run VOLUMES="pgdata files plugin-bank"; then fail "a lost key was replaced without a word"; fi
if run VOLUMES="pgdata files plugin-bank" ONCE="$t/asked"; then fail "a lost key was replaced when Docker answered only once"; fi
grep -q "Restore it" said && [ ! -e secrets/plugin-bank.key ] || fail "nothing said about the lost key"
mv old.key secrets/plugin-bank.key

# The keys for signing in: a pair that fits together, and none of them is ever changed or printed.
value() { sed -n "s/^$1=//p" .env; }
[ "$(base64 -d <<< "$(value CTRACK_SIGNIN_KEY)" | openssl pkey -inform DER -pubout -outform DER | base64 -w0)" = "$(value CTRACK_SIGNIN_PUBLIC_KEY)" ] || fail "the two halves don't fit"
base64 -d <<< "$(value CTRACK_SIGNIN_PUBLIC_KEY)" | openssl pkey -pubin -inform DER -noout -text | grep -F "prime256v1" > /dev/null || fail "not a key on P-256"
[ "$(value CTRACK_PASSWORD_KEY | base64 -d | wc -c)" = 32 ] || fail "not a password key of 32 bytes"
for k in CTRACK_SIGNIN_KEY CTRACK_SIGNIN_PUBLIC_KEY CTRACK_PASSWORD_KEY; do
  [ "$(grep -c "^$k=" .env)" = 1 ] || fail "$k is there more than once"
  if grep -Fq "$(value $k)" said; then fail "$k was printed"; fi
done
before=$(cat .env); run PEOPLE=some SECRETS=some; [ "$(cat .env)" = "$before" ] || fail "something that was set has changed"
sed -i '/PUBLIC_KEY/d' .env; run PEOPLE=some; [ "$(sort .env)" = "$(sort <<< "$before")" ] || fail "the public half was not made again"
for k in CTRACK_SIGNIN_KEY CTRACK_PASSWORD_KEY; do
  sed "s/^$k=.*/$k=/" <<< "$before" > .env; without=$(cat .env)
  for there in PEOPLE SECRETS; do
    if run "$there=some"; then fail "$k was replaced although something depends on it"; fi
    grep -Fq "$k" said || fail "it didn't say which key is missing"
    [ "$(cat .env)" = "$without" ] || fail "changed although it stopped"
  done
  # The database is there but can't be asked, or Docker can't be: that isn't "nothing there".
  for cant in STOPPED=1 NODOCKER=1; do
    if run "$cant"; then fail "$k was made without asking ($cant)"; fi
    [ "$(cat .env)" = "$without" ] || fail "changed although it stopped ($cant)"
  done
  grep -Fq "Docker doesn't answer" said || fail "it didn't say what is wrong"
  run; [ -n "$(value $k)" ] || fail "$k was not made"
done

# A first installation has no volumes, and an older version no such tables.
echo A=1 > .env; run VOLUMES= STOPPED=1 || { cat said; fail "a first installation"; }; [ -n "$(value CTRACK_PASSWORD_KEY)" ] || fail "no keys at the first installation"
echo A=1 > .env; run NEWER=f || { cat said; fail "the version before"; }; [ -n "$(value CTRACK_SIGNIN_KEY)" ] || fail "no keys after the version before"

# Documents, but no key: stop, change nothing.
touch volume/ab01; echo A=1 > .env
if run VOLUME="$t/volume"; then fail "files on the disk"; fi
rm volume/ab01; if run VOLUME="$t/volume" ROWS=some; then fail "documents in the database"; fi
if run STOPPED=1; then fail "documents can't be ruled out"; fi
[ "$(cat .env)" = A=1 ] || fail "changed although it stopped"

# The nightly backup: once, beside other jobs, and not against a line that was switched off.
printf 'CTRACK_FILES_KEY=k\nCTRACK_SIGNIN_KEY=k\nCTRACK_SIGNIN_PUBLIC_KEY=k\nCTRACK_PASSWORD_KEY=k\nBACKUP_AGE_RECIPIENT=age1x\nBACKUP_RCLONE_REMOTE=offsite:x\n' > .env
printf '5 5 * * * other job\n' > tab; run A=1; run A=1
[ "$(head -n 1 tab)" = "5 5 * * * other job" ] && [ "$(grep -c 'backup.sh >>' tab)" = 1 ] || fail "crontab: $(cat tab)"
echo '# 0 3 * * * /opt/ctrack/backup.sh' > tab; run A=1; [ "$(wc -l < tab)" = 1 ] || fail "switched on against the owner's will"
[ -z "$(find . -name '.env.*')" ] || fail "something was left behind"
echo ok
