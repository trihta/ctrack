#!/usr/bin/env bash
# Installs the published ctrack-backup as a real service of this machine, and checks what a person would: it runs, saves a copy,
# can't write where it wasn't allowed to, and goes away. Linux and Windows (Git Bash, administrator). For CI machines only.
# Usage: service-test.sh <folder with the published program>
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd); port=8765
win=false; exe=""; sudo="sudo"; python=python3
if [[ "$OSTYPE" == msys* || "$OSTYPE" == cygwin* ]]; then win=true; exe=.exe; sudo=""; python=python; fi
native() { if $win; then cygpath -w "$1"; else echo "$1"; fi; }
work="$HOME/backup test č ž"; mkdir -p "$work/program" "$work/first" "$work/second"; cp -r "$1"/. "$work/program/"
cd "$work/program"; program="./ctrack-backup$exe"
$python "$here/server.py" $port & server=$!
trap 'kill $server 2>/dev/null || true; $sudo "$program" service uninstall > /dev/null 2>&1 || true; echo "--- log"; cat logs/*.log 2>/dev/null || true' EXIT
for i in $(seq 1 20); do curl -fsS localhost:$port/state > /dev/null 2>&1 && break; sleep 0.5; done
state() { curl -fsS localhost:$port/state | $python -c "import json,sys; s=json.load(sys.stdin); print($1)" | tr -d '\r'; }
set_() { $python -c 'import json,sys; print(json.dumps({"folder": sys.argv[1], "requestedAt": sys.argv[2]}))' "$(native "$1")" "$2" | curl -fsS -d @- localhost:$port/set > /dev/null; }
becomes() { local what="$1"; shift; for i in $(seq 1 90); do if "$@"; then echo "ok: $what"; return; fi; sleep 1; done; echo "::error::Not within 90 seconds: $what"; curl -fsS localhost:$port/state || true; echo; exit 1; }
copies() { [ "$(find "$1/cTrack backups" -name 'ctrack-data-*.zip' 2>/dev/null | wc -l)" -ge "$2" ]; }
is() { "$program" service status | grep -q "Service: $1"; }

"$program" pair http://localhost:$port ABCD-2345 --name CI
if $program service install; then echo "::error::Installed without a folder"; exit 1; fi
set_ "$work/first" 2026-12-22T10:00:00Z
$sudo "$program" service install
becomes "the service runs" is Running
becomes "it saved a copy" copies "$work/first" 1
if ! $win; then # from inside the service: only its own folder and the allowed one can be written, not the rest of the home folder
  pid=$(systemctl show ctrack-backup -p MainPID --value)
  try() { sudo nsenter -t "$pid" -m -- sudo -u "$USER" touch "$1/probe" 2> /dev/null; }
  for d in "$HOME" "$work" "$work/first" "$work/second"; do if try "$d"; then echo "::error::The service can write to $d"; exit 1; fi; done
  try "$work/first/cTrack backups" || { echo "::error::The service can't write to its folder"; exit 1; }
  rm "$work/first/cTrack backups/probe"; echo "ok: the rest of the home folder is closed to it"
fi
f=$(find "$work/first/cTrack backups" -name 'ctrack-data-*.zip' | head -1)
[ "$($sudo cat "$f" | wc -c)" -eq 130000 ]
$win || [ "$(stat -c '%U %a' "$f")" = "$USER 600" ]

echo "Another folder, set on the server only: the operating system refuses the service."
set_ "$work/second" 2026-12-22T11:00:00Z
refused() { [ "$(state '(s["runs"] or [{}])[-1].get("error")')" = folder ]; }
becomes "it reported the refusal" refused
copies "$work/second" 1 && { echo "::error::It wrote where it may not"; exit 1; }
$sudo "$program" service allow "$(native "$work/second")"
set_ "$work/second" 2026-12-22T12:00:00Z
becomes "allowed, it saved a copy there" copies "$work/second" 1

$sudo "$program" service stop;      becomes "stopped" is Stopped
$sudo "$program" service start;     becomes "started again" is Running
$sudo "$program" service uninstall; becomes "removed" is NotInstalled
$sudo "$program" service install;   becomes "installed again right away" is Running
$sudo "$program" service uninstall; becomes "removed again" is NotInstalled
copies "$work/first" 1; copies "$work/second" 1
if grep -rq "made-up copy\|Bearer\|\"made-up\"" logs; then echo "::error::The log says too much"; exit 1; fi
echo "The service works on this system."
