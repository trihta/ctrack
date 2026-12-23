#!/usr/bin/env bash
# Test for unpack-web.sh: every file of the build stays, the assets of the build before it too, every other file goes,
# whatever the sort order is.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
t=$(mktemp -d); trap 'rm -r "${t:?}"' EXIT; cd "$t"
fail() { echo "FAILED: $1" >&2; exit 1; }
mkdir -p new/assets web/assets
# Names whose order depends on the language settings.
for f in index.html favicon.svg assets/index-CYQbz571.js assets/index-CJT0ycjl.css assets/Index-a.js assets/zxing_reader-x.wasm assets/inter-400-DQukG94-.woff assets/_a.js; do echo new > "new/$f"; done
for f in index.html old.svg assets/index-OLD.js assets/a.js assets/Z.js "assets/with space.js"; do echo old > "web/$f"; done
tar -C new -czf web.tgz .
# Tabs from the old build are still open: its assets stay, its other files go. The same when the release is run again.
for lang in C C.UTF-8; do
  LC_ALL=$lang bash "$here/unpack-web.sh" web.tgz web
  (cd new && find . -type f) | while IFS= read -r f; do [ "$(cat "web/$f")" = new ]; done
  for f in index-OLD.js a.js Z.js "with space.js"; do [ -s "web/assets/$f" ] || fail "$f of the build before is gone"; done
  [ ! -e web/old.svg ] || fail "a file that is no asset was kept"
done
# With the next release they go, and those of the build before it stay.
mkdir -p next/assets; echo next > next/index.html; echo next > next/assets/index-NEXT.js; tar -C next -czf next.tgz .
bash "$here/unpack-web.sh" next.tgz web
[ ! -e web/assets/index-OLD.js ] && [ ! -e "web/assets/with space.js" ] || fail "assets of two builds ago are still there"
[ -s web/assets/index-CYQbz571.js ] && [ ! -e web/favicon.svg ] && [ "$(cat web/index.html)" = next ] || fail "the wrong files were kept"
tar -C new/assets -czf bad.tgz .
if bash "$here/unpack-web.sh" bad.tgz web 2>/dev/null; then fail "an archive without index.html was accepted"; fi
[ -s web/assets/index-NEXT.js ]
echo ok
