#!/usr/bin/env bash
# Downloads a file and checks it against its SHA-256; on a mismatch it leaves no file and fails.
# Usage: agent/download.sh <url> <sha256> <file>
set -euo pipefail
curl -fsSL --retry 3 -o "$3" "$1"
GOT=$(sha256sum "$3" | cut -d' ' -f1)
if [ "$GOT" != "$2" ]; then
  rm -f "$3"
  echo "Checksum mismatch for $1: expected $2, got $GOT. Pinned in agent/bundle.json; how to update: docs/receipt-agent.md." >&2
  exit 1
fi
