#!/usr/bin/env bash
# Puts llama.cpp (llama/, with its licence) and the model files named in bundle.json into an agent folder.
# Usage: agent/fetch-runtime.sh <win-x64|linux-x64> <agent folder>     Needs gh (with GH_TOKEN), jq and curl.
# Everything is checked against the SHA-256 in bundle.json. Model files are kept in ~/model-cache.
set -euo pipefail
RID=$1
mkdir -p "$2"
DEST=$(cd "$2" && pwd)
BUNDLE_JSON=$(cd "$(dirname "$0")" && pwd)/bundle.json

REPO=$(jq -r .llamaCpp.repo "$BUNDLE_JSON")
REL=$(jq -r .llamaCpp.release "$BUNDLE_JSON")
ASSET=$(jq -r --arg r "$RID" '.llamaCpp.assets[$r].name' "$BUNDLE_JSON")
echo "llama.cpp $REL: $ASSET"
if [ -n "${GITHUB_ENV:-}" ]; then echo "LLAMA_RELEASE=$REL" >> "$GITHUB_ENV"; fi
WORK=$(mktemp -d)
mkdir "$WORK/x"
"$(dirname "$BUNDLE_JSON")/download.sh" "https://github.com/$REPO/releases/download/$REL/$ASSET" \
  "$(jq -r --arg r "$RID" '.llamaCpp.assets[$r].sha256' "$BUNDLE_JSON")" "$WORK/$ASSET"
cd "$WORK/x"
case "$ASSET" in *.zip) unzip -q "../$ASSET" ;; *.tar.gz) tar xzf "../$ASSET" ;; esac
SERVER=$(find . -type f \( -name llama-server -o -name llama-server.exe \) | head -1)
if [ -z "$SERVER" ]; then echo "llama-server not found in $ASSET"; find . | head -50; exit 1; fi
mkdir -p "$DEST/llama" "$DEST/licenses"
cp -a "$(dirname "$SERVER")"/. "$DEST/llama/"
gh api "repos/$REPO/contents/LICENSE?ref=$REL" -H "Accept: application/vnd.github.raw" > "$DEST/licenses/llama.cpp-LICENSE.txt"

mkdir -p ~/model-cache
jq -c '.model.files[]' "$BUNDLE_JSON" | while read -r f; do
  URL=$(echo "$f" | jq -r .url); P=$(echo "$f" | jq -r .path); SHA=$(echo "$f" | jq -r .sha256); N=$(basename "$P")
  [ -f ~/model-cache/"$N" ] || curl -fL --retry 3 -o ~/model-cache/"$N" "$URL"
  GOT=$(sha256sum ~/model-cache/"$N" | cut -d' ' -f1)
  if [ "$GOT" != "$SHA" ]; then echo "Checksum mismatch for $N: $GOT"; rm -f ~/model-cache/"$N"; exit 1; fi
  mkdir -p "$DEST/$(dirname "$P")"
  cp ~/model-cache/"$N" "$DEST/$P"
done
