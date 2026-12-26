#!/usr/bin/env bash
# The Docker gate from end to end, with the real stack file, image and Docker: it lists and shows only this project, never a
# password, refuses what isn't on its list, and only the admin console's network reaches it. Also: what PostgreSQL logs holds no contents.
# Needs docker and the gate's image as ghcr.io/talerino/ctrack-docker-gate:ci.
set -euo pipefail
work=$(mktemp -d); cd "$(dirname "$0")"; cp -r . "$work/stack"; cd "$work/stack"
trap 'docker compose down -v > /dev/null 2>&1 || true; docker rm -f stranger > /dev/null 2>&1 || true; rm -rf "$work"' EXIT
fail() { echo "FAILED: $1"; docker compose logs docker-gate | tail -n 30; exit 1; }
sed -e 's/^\([A-Z_]*PASSWORD\|CTRACK_WORKER_CREDENTIAL_KEY\)=$/\1=ci-only-secret/' -e 's/^CTRACK_VERSION=.*/CTRACK_VERSION=ci/' .env.example > .env
docker run -d --name stranger busybox sleep 600 > /dev/null
docker compose up -d --quiet-pull --pull missing --wait postgres
docker compose up -d --pull missing docker-gate

# Asks the gate from a container on the given network, like the console does.
from() { local network=$1; shift; docker run --rm --network "ctrack_$network" busybox wget -T 40 -qO- "$@"; }
for i in $(seq 1 30); do from gatenet http://docker-gate:8080/health > /dev/null 2>&1 && break; sleep 1; done

list=$(from gatenet http://docker-gate:8080/services) || fail "no list of services"
echo "$list"
[[ "$list" == *'"service":"postgres"'*  && "$list" == *'"service":"docker-gate"'* && "$list" == *'"health":"healthy"'* ]] || fail "a service is missing"
[[ "$list" != *stranger* && "$list" != *busybox* ]] || fail "a container of somebody else is listed"
[[ "$list" != *ci-only-secret* && "$list" != *PASSWORD* && "$list" != */var/* ]] || fail "settings of a container are given out"

# A failed statement with contents in it, on purpose.
docker compose exec -T postgres psql -U postgres -c "create table t (name text unique, n int check (n > 0)); insert into t values ('Lekarna Marked', 1)" > /dev/null
docker compose exec -T postgres psql -U postgres -c "insert into t values ('Lekarna Marked', 424242)" > /dev/null 2>&1 && fail "the statement should have failed"
docker compose exec -T postgres psql -U postgres -c "insert into t values ('Other Marked', -424242)" > /dev/null 2>&1 && fail "the statement should have failed"
docker compose exec -T postgres psql -U postgres -c "select 'Lekarna Marked'::int" > /dev/null 2>&1 && fail "the statement should have failed"
sleep 1
raw=$(docker compose logs postgres 2>&1)
[[ "$raw" == *'violates unique constraint "t_name_key"'* ]] || fail "PostgreSQL logs no errors at all"
[[ "$raw" != *STATEMENT* && "$raw" != *"Key (name)"* && "$raw" != *424242* ]] || fail "PostgreSQL's own log holds contents"
logs=$(from gatenet "http://docker-gate:8080/logs?service=postgres&limit=500") || fail "no logs"
[[ "$logs" == *t_name_key* && "$logs" == *'"level":"error"'* ]] || fail "the error is not in the log"
[[ "$logs" != *Marked* && "$logs" != *424242* ]] || fail "contents are in the log"

for path in "logs?service=stranger" "containers/json" "services/postgres" "../containers/json"; do
  from gatenet "http://docker-gate:8080/$path" > /dev/null 2>&1 && fail "$path is answered"
done
for service in caddy docker-gate stranger; do
  from gatenet --post-data '' "http://docker-gate:8080/services/$service/restart" > /dev/null 2>&1 && fail "$service can be restarted"
done
before=$(docker inspect -f '{{.State.StartedAt}}' ctrack-postgres-1)
from gatenet --post-data '' http://docker-gate:8080/services/postgres/restart || fail "postgres can't be restarted"
[ "$before" != "$(docker inspect -f '{{.State.StartedAt}}' ctrack-postgres-1)" ] || fail "postgres was not restarted"

# Nobody else: not the network of the database, not the internet's side; and it can't get out itself.
for network in backend admindb; do
  from "$network" "http://docker-gate:8080/health" > /dev/null 2>&1 && fail "reachable from the network $network"
done
# The services that face the internet share no network with the console or the gate; the console still has one with the database.
docker compose config --format json | python3 -c '
import json, sys
n = {name: set(s["networks"]) for name, s in json.load(sys.stdin)["services"].items()}
assert not n["api"] & (n["admin"] | n["docker-gate"]), "api"
assert not n["worker"] & (n["admin"] | n["docker-gate"]), "worker"
assert not n["caddy"] & n["docker-gate"] and n["admin"] & n["docker-gate"] == {"gatenet"}, "gate"
assert n["admin"] & n["postgres"] == {"admindb"}, "admin"
' || fail "the networks are not apart"
[ -z "$(docker port ctrack-docker-gate-1)" ] || fail "it has a published port"
[ "$(docker inspect -f '{{.HostConfig.ReadonlyRootfs}} {{.HostConfig.CapDrop}} {{.HostConfig.Privileged}}' ctrack-docker-gate-1)" = "true [ALL] false" ] || fail "it has more rights than it should"
docker compose config | grep -c docker.sock | grep -qx 2 || fail "the socket belongs in one service only"   # source and target
echo "The Docker gate shows what it should and nothing else."
