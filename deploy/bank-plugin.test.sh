#!/usr/bin/env bash
# The bank plugin from end to end, with the real stack file and image: it doesn't start without its key, what it writes holds nothing readable, and
# the right part is needed. Its networks and who shares them: plugins.test.sh. Needs docker and ghcr.io/talerino/ctrack-plugin-bank:ci.
set -euo pipefail
work=$(mktemp -d); cd "$(dirname "$0")"; cp -r . "$work/stack"; cd "$work/stack"
trap 'docker compose --profile plugins down -v > /dev/null 2>&1 || true; rm -rf "$work"' EXIT
fail() { echo "FAILED: $1"; docker compose --profile plugins logs plugin-bank | tail -n 30; exit 1; }
sed -e 's/^\([A-Z_]*PASSWORD\|CTRACK_WORKER_CREDENTIAL_KEY\)=$/\1=ci-only-secret/' -e 's/^CTRACK_VERSION=.*/CTRACK_VERSION=ci/' .env.example > .env
key=secrets/plugin-bank.key; mkdir -p secrets; chmod 700 secrets; openssl rand -base64 32 > "$key"; chmod 644 "$key"
start() { docker compose --profile plugins up -d --pull missing --force-recreate plugin-bank > /dev/null 2>&1; }

at=http://plugin-bank:8080; box=$(cat /proc/sys/kernel/random/uuid); part=$(openssl rand -base64 32); other=$(openssl rand -base64 32)
from() { docker run --rm --network ctrack_plug-bank busybox wget -T 60 -qO- "$@"; }
well() { for _ in $(seq 1 30); do from "$at/health" > /dev/null 2>&1 && return 0; sleep 1; done; return 1; }
ask() { from --header 'Content-Type: application/json' --post-data "{\"page\":\"main\",\"language\":\"en\",\"today\":\"2027-01-01\",\"mayEdit\":true,\"records\":[],\"address\":\"https://budget.example.com/p/bank/main\",\"storage\":{\"box\":\"$box\",\"part\":\"$1\"}${2:-}}" "$at/v1/ask"; }

start; well || fail "doesn't answer"
[[ "$(ask "$part")" == *'"do":"make"'* ]] || fail "not the first step"
[[ "$(ask "$part" ',"do":"make","values":{}')" == *"key has been created"* ]] || fail "no key"
answer=$(ask "$part") || fail "the right part doesn't open it"
[[ "$answer" == *"BEGIN CERTIFICATE"* && "$answer" != *PRIVATE* ]] || fail "not the certificate alone"
[[ "$(ask "$other")" == *"BEGIN CERTIFICATE"* ]] && fail "another part opens it"

# What lies on the disk, looked at from outside: one file for its user alone, without anything readable in it.
docker run --rm -v ctrack_plugin-bank:/v:ro busybox sh -c 'ls -lan /v; [ "$(ls /v | wc -l)" = 1 ] && [ "$(stat -c "%a" /v/*)" = 600 ] && ! grep -aqE "PrivateKey|Certificate|BEGIN|enablebanking" /v/*' || fail "the file"
start; well || fail "doesn't come back"
[ "$(ask "$part")" = "$answer" ] || fail "not the same after a restart"

# With another key of the server everything it has is noise; with none it doesn't start.
openssl rand -base64 32 > "$key"; start; well || fail "doesn't start with another key"
[[ "$(ask "$part")" == *"BEGIN CERTIFICATE"* ]] && fail "opens without the server's key"
: > "$key"; start || true; sleep 8
from "$at/health" > /dev/null 2>&1 && fail "runs without a key"
echo "ok"
