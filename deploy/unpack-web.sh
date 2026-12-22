#!/usr/bin/env bash
# Puts a new build of the web app into web/ (called by the release workflow in /opt/ctrack).
# Unpacks over the old files, checks that what index.html loads is there, then deletes files that are not in the build.
# Usage: unpack-web.sh web.tgz web
set -euo pipefail
archive=$1 dir=$2

mkdir -p "$dir"
tar -xzf "$archive" -C "$dir"

# Compared by content of the list, not by its order: tools on different systems sort differently.
list=$(mktemp)
trap 'rm -f "$list"' EXIT
tar -tzf "$archive" | sed 's#^\./##' | { grep -v '/$' || true; } | sed '/^$/d' > "$list"
grep -Fxq index.html "$list" || { echo "No index.html in $archive; nothing deleted" >&2; exit 1; }
(cd "$dir" && find . -type f) | sed 's#^\./##' | while IFS= read -r file; do
  grep -Fxq -- "$file" "$list" || rm -f -- "$dir/$file"
done

missing=0
while IFS= read -r file; do
  [ -s "$dir/$file" ] || { echo "Missing after unpacking: $file" >&2; missing=1; }
done < "$list"
exit "$missing"
