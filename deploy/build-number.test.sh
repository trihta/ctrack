#!/usr/bin/env bash
# Test for build-number.sh with a bare repository in place of GitHub: numbers are never given twice, also when several runs ask at once.
set -euo pipefail
# git tidies up in the background by itself; the copies made here must not meet it.
export GIT_CONFIG_COUNT=2 GIT_CONFIG_KEY_0=maintenance.auto GIT_CONFIG_VALUE_0=false GIT_CONFIG_KEY_1=gc.auto GIT_CONFIG_VALUE_1=0
script="$(cd "$(dirname "$0")" && pwd)/build-number.sh"
t=$(mktemp -d); trap 'rm -rf "${t:?}"' EXIT; cd "$t"
fail() { echo "FAILED: $1" >&2; exit 1; }
is() { [ "$2" = "$3" ] || fail "$1: expected '$2', got '$3'"; }
export GIT_AUTHOR_NAME=t GIT_AUTHOR_EMAIL=t@example.com GIT_COMMITTER_NAME=t GIT_COMMITTER_EMAIL=t@example.com
number() { (cd "$1" && bash "$script" take "$2" 2> /dev/null); }

git init -q --bare hub.git; git clone -q hub.git a 2> /dev/null; cd a
mkdir -p db/migrations; touch db/migrations/0001_core.sql
compat() { printf '{"agents":{"ocr-agent":{"oldestThatWorks":"%s","needsServer":%s},"backup-agent":{"oldestThatWorks":"0.1.0","needsServer":0}}}\n' "$1" "$2" > compatibility.json; }
commit() { git add -A; git commit -q --allow-empty -m "$1"; git push -q origin HEAD; }
compat 0.1.0 0; commit one; one=$(git rev-parse HEAD)
# What was published before the numbers stays out of it.
git tag agent-v0.3.0-rc1; git tag backup-v0.1.0-rc1; git tag server-side-notes; git push -q origin --tags
cd ..

is "the first number" 101 "$(number a server)"
is "the same commit again" 101 "$(number a server)"
is "another program from the same commit" 102 "$(number a ocr-agent)"
is "the server's stays" 101 "$(number a server)"
(cd a && touch db/migrations/0002_more.sql && compat 0.1.0 103 && commit two)
is "the next release" 103 "$(number a server)"
git -C hub.git update-ref refs/builds/104 "$(git -C a rev-parse HEAD)"   # taken by a run that broke off before its tag
is "a number that is taken is left out" 105 "$(number a backup-agent)"
is "tags" "agent-v0.3.0-rc1 backup-agent-105 backup-v0.1.0-rc1 ocr-agent-102 server-101 server-103 server-side-notes" "$(git -C hub.git tag -l | sort | paste -sd ' ')"
is "a clone without history" 105 "$(git clone -q --depth=1 "file://$t/hub.git" shallow; number shallow backup-agent)"

# Twelve runs at once, four of them for the very same commit and program (which may share one number).
for i in $(seq 1 12); do
  git clone -q hub.git "r$i"
  [ "$i" -le 4 ] || git -C "r$i" commit -q --allow-empty -m "run $i"
  what=server; [ $((i % 3)) != 1 ] || what=ocr-agent
  [ "$i" -gt 4 ] || what=backup-agent
  [ "$i" -gt 4 ] || git -C "r$i" checkout -q --detach "$one"
  (number "r$i" "$what" > "got$i" || echo failed > "got$i") &
done
wait
is "every run has a number" 12 "$(cat got* | grep -c '^1[0-9][0-9]$')"
is "refs and tags" "$(git -C hub.git for-each-ref --format='%(refname:lstrip=2)' refs/builds | grep -vx 104 | sort -n | paste -sd ' ')" \
  "$(git -C hub.git tag -l 'server-1*' 'ocr-agent-*' 'backup-agent-*' | grep -o '[0-9]*$' | sort -n | paste -sd ' ')"
[ -z "$(git -C hub.git tag -l | grep -E -- '-[0-9]+$' | grep -o '[0-9]*$' | sort | uniq -d)" ] || fail "a number was given twice"

# A repository that can't be written to: an error, not a wrong number.
printf '#!/bin/sh\nexit 1\n' > hub.git/hooks/pre-receive; chmod +x hub.git/hooks/pre-receive
git -C a commit -q --allow-empty -m three
if number a server > /dev/null; then fail "a number without having written it"; fi
rm hub.git/hooks/pre-receive

# The newest agents: published ones, not those to try out, not the old names.
echo '[{"tag_name":"ocr-agent-102","prerelease":false,"draft":false},{"tag_name":"ocr-agent-110","prerelease":true,"draft":false},{"tag_name":"ocr-agent-99999x","prerelease":false,"draft":false},
  {"tag_name":"agent-v0.2.0","prerelease":false,"draft":false},{"tag_name":"backup-v0.1.0-rc1","prerelease":true,"draft":false}]' > releases.json
is "newest" "ocr-agent=102 backup-agent=0 bank-agent=0" "$(bash "$script" newest releases.json | paste -sd ' ')"
touch empty.json; if bash "$script" newest empty.json > /dev/null 2>&1; then fail "an empty answer"; fi
echo '[]' > none.json; is "nothing published" "ocr-agent=0 backup-agent=0 bank-agent=0" "$(bash "$script" newest none.json | paste -sd ' ')"
cd a
bash "$script" check 0 0 || fail "texts from before the numbers"
compat 105 103; bash "$script" check 105 0 || fail "the agent is there"
if bash "$script" check 104 0 2> /dev/null; then fail "it would lock everybody out"; fi
git checkout -q compatibility.json

# Going back: by number or commit; not to an agent's number, and with what to expect.
is "by number" "$one" "$(bash "$script" find 101)"; is "by tag" "$one" "$(bash "$script" find server-101)"; is "by commit" "$one" "$(bash "$script" find "$one")"
for bad in 102 999 main 'server-101;x' "${one:0:7}" ''; do if bash "$script" find "$bad" > /dev/null 2>&1; then fail "find '$bad'"; fi; done
said=$(bash "$script" back "$one" 0 105)
grep -q "0002_more.sql" <<< "$said" || fail "the database: $said"
if grep -q "0001_core" <<< "$said"; then fail "a migration that server has"; fi
if grep -q "agent build" <<< "$said"; then fail "an agent that fits: $said"; fi
compat 0.1.0 103; git add -A; git commit -q --allow-empty -m four; git push -q origin HEAD 2> /dev/null; n=$(cd ..; number a ocr-agent)
grep -q "ocr-agent build $n needs server build 103" <<< "$(bash "$script" back "$one" "$n" 0)" || fail "an agent that is too new"
is "back to what is there" "" "$(bash "$script" back "$(git rev-parse HEAD)" 0 0)"
echo ok
