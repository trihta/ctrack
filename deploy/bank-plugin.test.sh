#!/usr/bin/env bash
# The bank plugin from end to end, with the real stack file and image: it doesn't start without its key, what it writes holds no key in the clear,
# the right part is needed, and it shares no network with the database or the console. Needs docker and ghcr.io/trihta/ctrack-bank-plugin:ci.
set -euo pipefail
work=$(mktemp -d); cd "$(dirname "$0")"; cp -r . "$work/stack"; cd "$work/stack"
trap 'docker compose down -v > /dev/null 2>&1 || true; rm -rf "$work"' EXIT
fail() { echo "FAILED: $1"; docker compose logs bank-plugin | tail -n 30; exit 1; }
sed -e 's/^\([A-Z_]*PASSWORD\|CTRACK_WORKER_CREDENTIAL_KEY\)=$/\1=ci-only-secret/' -e 's/^CTRACK_VERSION=.*/CTRACK_VERSION=ci/' .env.example > .env
mkdir -p secrets; chmod 700 secrets; openssl rand -base64 32 > secrets/bank.key; chmod 644 secrets/bank.key
docker compose up -d --pull missing bank-plugin

from() { local network=$1; shift; docker run --rm --network "ctrack_$network" busybox wget -T 60 -qO- "$@"; }
for i in $(seq 1 30); do from banknet http://bank-plugin:8080/health > /dev/null 2>&1 && break; sleep 1; done
from banknet http://bank-plugin:8080/health || fail "doesn't answer"

part=$(openssl rand -base64 32); other=$(openssl rand -base64 32)
box=$(from banknet --header 'Content-Type: application/json' --post-data "{\"part\":\"$part\"}" http://bank-plugin:8080/v1/boxes | python3 -c 'import json,sys; print(json.load(sys.stdin)["box"])') || fail "no box"
status() { from banknet --header 'Content-Type: application/json' --post-data "{\"part\":\"$1\"}" "http://bank-plugin:8080/v1/boxes/$box/status"; }
answer=$(status "$part") || fail "the right part doesn't open it"
[[ "$answer" == *"BEGIN CERTIFICATE"* && "$answer" != *PRIVATE* ]] || fail "not the certificate alone"
status "$other" > /dev/null 2>&1 && fail "another part opens it"

# What lies on the disk, looked at from outside: one file for its user alone, without anything readable in it.
docker run --rm -v ctrack_bankkeys:/v:ro busybox sh -c 'ls -lan /v; [ "$(ls /v | wc -l)" = 1 ] && [ "$(stat -c "%a" /v/*)" = 600 ] && ! grep -aqE "PrivateKey|Certificate|BEGIN|enablebanking" /v/*' || fail "the file"
docker compose restart bank-plugin > /dev/null; for i in $(seq 1 30); do status "$part" > /dev/null 2>&1 && break; sleep 1; done
[ "$(status "$part")" = "$answer" ] || fail "not the same after a restart"

# With another server key everything it has is noise; with none it doesn't start.
cp secrets/bank.key old; openssl rand -base64 32 > secrets/bank.key; docker compose up -d --force-recreate bank-plugin > /dev/null 2>&1
for i in $(seq 1 30); do from banknet http://bank-plugin:8080/health > /dev/null 2>&1 && break; sleep 1; done
status "$part" > /dev/null 2>&1 && fail "opens without the server's key"
: > secrets/bank.key; docker compose up -d --force-recreate bank-plugin > /dev/null 2>&1 || true; sleep 8
from banknet http://bank-plugin:8080/health > /dev/null 2>&1 && fail "runs without a key"

docker compose config --format json | python3 -c '
import json, sys
c = json.load(sys.stdin); s = c["services"]; n = {name: set(x["networks"]) for name, x in s.items()}
assert n["bank-plugin"] == {"banknet", "bankout"}, "networks"
assert not n["bank-plugin"] & (n["postgres"] | n["admin"] | n["caddy"] | n["docker-gate"] | n["backup"]), "apart"
assert [k for k, x in n.items() if "bankout" in x] == ["bank-plugin"] and c["networks"]["banknet"]["internal"], "ways out"
assert [k for k, x in s.items() if x.get("secrets")] == ["bank-plugin"], "the key"
assert [k for k, x in s.items() if any(v.get("source") == "bankkeys" for v in x.get("volumes", []))] == ["bank-plugin"], "the volume"
b = s["bank-plugin"]; assert b["read_only"] and b["cap_drop"] == ["ALL"] and not b.get("ports"), "rights"
assert not any("PASSWORD" in k or "KEY" in k for k in b["environment"]), "no secrets in the environment"
' || fail "the stack file"
[[ "$(docker compose logs bank-plugin)" != *"$part"* ]] || fail "the part is in the log"
echo ok
