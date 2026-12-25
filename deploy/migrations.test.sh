#!/usr/bin/env bash
# A database update that a server has run must never change: that server keeps the old one, and new ones are built differently from it.
# Compares with the files of the last release (its tag, server-<number>). Needs the tags: git fetch --tags.
set -euo pipefail
cd "$(dirname "$0")/.."
last=$(git tag -l 'server-*' --sort=-version:refname | head -n 1)
[ -n "$last" ] || { echo "FAILED: no release tag here (git fetch --tags)" >&2; exit 1; }
# server-109 never got through: 0046 stopped there and was undone, so no server has it as it was.
if [ "$last" = server-109 ]; then not=(':!db/migrations/0046_wording.sql'); else not=(); fi
changed=$(git diff --name-only --diff-filter=a "$last" -- db/migrations "${not[@]}")
[ -z "$changed" ] || { echo "FAILED: changed after $last was released. Put it back and add a new file: $changed" >&2; exit 1; }
echo ok
