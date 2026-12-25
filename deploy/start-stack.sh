#!/usr/bin/env bash
# Starts the version that is in .env. Called by the release in /opt/ctrack. Plugins that run get the new version too; the others are put there
# stopped, so that the admin console can install them (docs/plugins.md). "up" alone would leave running plugins on the old version.
set -euo pipefail
cd "$(dirname "$0")"
docker compose --profile plugins pull
running=$(docker compose --profile plugins ps --services --status running | grep '^plugin-' || true)
docker compose up -d --remove-orphans
mapfile -t all < <(docker compose --profile plugins config --services | grep '^plugin-' || true)
if [ "${#all[@]}" -gt 0 ]; then
  docker compose --profile plugins up -d --no-start --no-deps "${all[@]}"
  # A plugin that this version doesn't have any more is gone with the orphans.
  for one in $running; do
    if printf '%s\n' "${all[@]}" | grep -qx "$one"; then docker compose --profile plugins start "$one"; fi
  done
fi
docker image prune -f
