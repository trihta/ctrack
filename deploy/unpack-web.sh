#!/usr/bin/env bash
# Puts a new build of the web app into web/ (called by the release workflow in /opt/ctrack).
# Unpacks over the old files, checks that what index.html loads is there, then deletes files that are neither in this build
# nor assets of the one before it. Tabs that are still open load parts of the build they started with, so those stay for one release.
# Usage: unpack-web.sh web.tgz web
set -euo pipefail
archive=$1 dir=$2

mkdir -p "$dir"
# What the build before this one consisted of. Beside the folder, not in it, so that it is never served.
last="$dir.build"
before=$(mktemp); list=$(mktemp)
trap 'rm -f "${before:?}" "${list:?}"' EXIT
if [ -f "$last" ]; then cat "$last"; else (cd "$dir" && find . -type f) | sed 's#^\./##'; fi > "$before"
tar -xzf "$archive" -C "$dir"

# Compared by content of the list, not by its order: tools on different systems sort differently.
tar -tzf "$archive" | sed 's#^\./##' | { grep -v '/$' || true; } | sed '/^$/d' > "$list"
grep -Fxq index.html "$list" || { echo "No index.html in $archive; nothing deleted" >&2; exit 1; }
# The same build once more (a release that is run again): nothing has changed, so what is kept stays.
if ! cmp -s "$before" "$list"; then
  (cd "$dir" && find . -type f) | sed 's#^\./##' | while IFS= read -r file; do
    if grep -Fxq -- "$file" "$list"; then continue; fi
    case "$file" in assets/*) if grep -Fxq -- "$file" "$before"; then continue; fi ;; esac
    rm -f -- "${dir:?}/${file:?}"
  done
fi

missing=0
while IFS= read -r file; do
  [ -s "$dir/$file" ] || { echo "Missing after unpacking: $file" >&2; missing=1; }
done < "$list"
[ "$missing" = 1 ] || cat "$list" > "$last"
exit "$missing"
