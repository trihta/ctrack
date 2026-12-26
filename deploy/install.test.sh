#!/usr/bin/env bash
# install.sh as a stranger runs it, with images tagged "ci" on this computer: a new installation, signing in for the first time, an update.
set -euo pipefail
cd "$(dirname "$0")"; script=$PWD/install.sh
work=$(mktemp -d); at="$work/talerino"
end() { [ ! -f "$at/docker-compose.yml" ] || (cd "$at" && docker compose --profile plugins down -v > /dev/null 2>&1) || true; rm -rf "$work"; }
trap 'code=$?; [ $code = 0 ] || (cd "$at" 2> /dev/null && docker compose ps -a && docker compose logs --tail 40 api migrator caddy) || true; end; exit $code' EXIT
fail() { echo "FAILED: $*"; exit 1; }
# The images are here and nowhere else, so nothing is pulled.
mkdir "$work/bin"; real=$(command -v docker)
printf '#!/bin/sh\nfor a in "$@"; do [ "$a" != pull ] || exit 0; done\nexec %s "$@"\n' "$real" > "$work/bin/docker"; chmod +x "$work/bin/docker"
export PATH="$work/bin:$PATH" TALERINO_VERSION=ci
run() { bash "$script" "$at" < /dev/null; }

echo "== what listens here before"; sudo ss -Hltnp || true
echo "== refuses what can't work, and leaves nothing"
if TALERINO_ADDRESS=https://x.example TALERINO_EMAIL=a@example.com run > "$work/out" 2>&1; then fail "an address with https://"; fi
grep -q "without https" "$work/out"; [ ! -e "$at/.env" ]
if TALERINO_ADDRESS=localhost TALERINO_EMAIL=nobody TALERINO_NAME=x run > "$work/out" 2>&1; then fail "no e-mail address"; fi
[ ! -e "$at/.env" ]

echo "== a new installation"
TALERINO_ADDRESS=localhost TALERINO_EMAIL=ana@example.com TALERINO_NAME="Ana Demo" run | tee "$work/out"
[ "$(stat -c %a "$at/.env")" = 600 ] || fail ".env can be read by others"
! grep -Eq '^(POSTGRES|CTRACK)_[A-Z_]*(PASSWORD|KEY)=$' "$at/.env" || fail "a secret is empty"
[ ! -e "$at/.first-person" ]
# Nothing secret on the screen.
while IFS= read -r secret; do ! grep -Fq -- "$secret" "$work/out" || fail "a secret was printed"; done < <(sed -nE 's/^[A-Z_]*(PASSWORD|_KEY)=(.+)$/\2/p' "$at/.env")

echo "== the page, and the first person"
get() { curl -kfsS --retry 10 --retry-all-errors --retry-delay 2 "$@"; }
get https://localhost/ | grep -q '/assets/'
token=$(grep -oE 'https://localhost/welcome#[A-Za-z0-9_-]+' "$work/out" | head -n 1); token=${token#*#}; [ -n "$token" ] || fail "no link"
jar="$work/jar"
send() { curl -kfsS -b "$jar" -c "$jar" -H 'X-Ctrack-Csrf: 1' -H 'Content-Type: application/json' -d "$2" "https://localhost$1"; }
# The invitation has just turned on signing in with a password; the app looks for that every five seconds.
for _ in $(seq 1 15); do get https://localhost/auth/methods | grep -q '"password":null' || break; sleep 1; done
send /auth/local/link "{\"token\":\"$token\"}" | grep -q ana@example.com
send /auth/local/link/accept "{\"token\":\"$token\",\"name\":\"Ana Demo\",\"password\":\"green-Kettle-41-window\"}" > /dev/null
curl -kfsS -b "$jar" https://localhost/api/accounts > /dev/null || fail "not signed in"

echo "== the same script again is an update"
cp "$at/.env" "$work/before"
run | tee "$work/out"
cmp "$work/before" "$at/.env" || fail "the settings changed"
grep -q "up to date" "$work/out"
curl -kfsS -b "$jar" https://localhost/api/accounts > /dev/null || fail "signed out by the update"

echo "== another folder doesn't take over the data"
if TALERINO_ADDRESS=localhost TALERINO_EMAIL=b@example.com TALERINO_NAME=B bash "$script" "$work/second" < /dev/null > "$work/out" 2>&1; then fail "a second installation"; fi
grep -q "already on this computer" "$work/out"; [ ! -e "$work/second/.env" ]
echo "All good."
