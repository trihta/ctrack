#!/usr/bin/env bash
# Test for unpack-web.sh: every file of the build stays, every other file goes, whatever the sort order is.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd)
t=$(mktemp -d); trap 'rm -rf "$t"' EXIT; cd "$t"
mkdir -p new/assets web/assets
# Names whose order depends on the language settings.
for f in index.html favicon.svg assets/index-CYQbz571.js assets/index-CJT0ycjl.css assets/Index-a.js assets/zxing_reader-x.wasm assets/inter-400-DQukG94-.woff assets/_a.js; do echo new > "new/$f"; done
for f in index.html assets/index-OLD.js assets/a.js assets/Z.js "assets/with space.js"; do echo old > "web/$f"; done
tar -C new -czf web.tgz .
for lang in C C.UTF-8; do LC_ALL=$lang bash "$here/unpack-web.sh" web.tgz web; diff -r new web; done
tar -C new/assets -czf bad.tgz .
if bash "$here/unpack-web.sh" bad.tgz web 2>/dev/null; then echo "an archive without index.html was accepted" >&2; exit 1; fi
[ -s web/assets/index-CYQbz571.js ]
echo ok
