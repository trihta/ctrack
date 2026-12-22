#!/usr/bin/env bash
# Puts llama.cpp (llama/, with its licence) and the model files named in bundle.json into an agent folder.
# Usage: agent/fetch-runtime.sh <win-x64|linux-x64|osx-arm64> <agent folder>     Needs gh (with GH_TOKEN), jq and curl.
# Model files are kept in ~/model-cache and checked against their SHA-256.
set -euo pipefail
RID=$1
mkdir -p "$2"
DEST=$(cd "$2" && pwd)
BUNDLE_JSON=$(cd "$(dirname "$0")" && pwd)/bundle.json

REPO=$(jq -r .llamaCpp.repo "$BUNDLE_JSON")
REL=$(jq -r .llamaCpp.release "$BUNDLE_JSON")
PATTERN=$(jq -r --arg r "$RID" '.llamaCpp.assets[$r]' "$BUNDLE_JSON")
if [ "$REL" = latest ]; then
  # The newest release that actually carries a binary for this platform (some releases only point to builds).
  REL=$(gh api "repos/$REPO/releases?per_page=40" \
    | jq -r --arg p "$PATTERN" '[.[] | select(.draft | not) | select(any(.assets[]; .name | test($p)))][0].tag_name // empty')
  if [ -z "$REL" ]; then echo "No recent $REPO release has an asset matching '$PATTERN'"; exit 1; fi
fi
ASSETS=$(gh release view "$REL" --repo "$REPO" --json assets -q '.assets[].name')
ASSET=$(echo "$ASSETS" | grep -E "$PATTERN" | head -1 || true)
if [ -z "$ASSET" ]; then echo "No asset matching '$PATTERN' in $REPO $REL. Available:"; echo "$ASSETS"; exit 1; fi
echo "llama.cpp $REL: $ASSET"
if [ -n "${GITHUB_ENV:-}" ]; then echo "LLAMA_RELEASE=$REL" >> "$GITHUB_ENV"; fi
WORK=$(mktemp -d)
mkdir "$WORK/x"
gh release download "$REL" --repo "$REPO" --pattern "$ASSET" --dir "$WORK" --clobber
cd "$WORK/x"
case "$ASSET" in *.zip) unzip -q "../$ASSET" ;; *.tar.gz) tar xzf "../$ASSET" ;; esac
SERVER=$(find . -type f \( -name llama-server -o -name llama-server.exe \) | head -1)
if [ -z "$SERVER" ]; then echo "llama-server not found in $ASSET"; find . | head -50; exit 1; fi
mkdir -p "$DEST/llama" "$DEST/licenses"
cp -a "$(dirname "$SERVER")"/. "$DEST/llama/"
gh api "repos/$REPO/contents/LICENSE" -H "Accept: application/vnd.github.raw" > "$DEST/licenses/llama.cpp-LICENSE.txt"

mkdir -p ~/model-cache
sha() { if command -v sha256sum >/dev/null; then sha256sum "$1"; else shasum -a 256 "$1"; fi | cut -d' ' -f1; }
jq -c '.model.files[]' "$BUNDLE_JSON" | while read -r f; do
  URL=$(echo "$f" | jq -r .url); P=$(echo "$f" | jq -r .path); SHA=$(echo "$f" | jq -r .sha256); N=$(basename "$P")
  [ -f ~/model-cache/"$N" ] || curl -fL --retry 3 -o ~/model-cache/"$N" "$URL"
  GOT=$(sha ~/model-cache/"$N")
  if [ "$GOT" != "$SHA" ]; then echo "Checksum mismatch for $N: $GOT"; rm -f ~/model-cache/"$N"; exit 1; fi
  mkdir -p "$DEST/$(dirname "$P")"
  cp ~/model-cache/"$N" "$DEST/$P"
done
