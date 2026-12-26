#!/usr/bin/env bash
# Starts the version that is in .env. Called by the release in /opt/ctrack. Plugins that run get the new version too; the others are put there
# stopped, so that the admin console can install them (docs/plugins.md). "up" alone would leave running plugins on the old version.
# Whatever Docker can't answer ends this with an error: a plugin that silently stayed stopped would look like a good release.
set -euo pipefail
cd "$(dirname "$0")"
plugins() { local names; names=$("$@") || { echo "Docker didn't answer: $*" >&2; return 1; }; sed -n '/^plugin-/p' <<< "$names"; }
docker compose --profile plugins pull
running=$(plugins docker compose --profile plugins ps --services --status running)
docker compose up -d --remove-orphans
known=$(plugins docker compose --profile plugins config --services)
if [ -n "$known" ]; then
  mapfile -t all <<< "$known"
  docker compose --profile plugins up -d --no-start --no-deps "${all[@]}"
  # A plugin that this version doesn't have any more is gone with the orphans.
  for one in $running; do
    if grep -qx "$one" <<< "$known"; then docker compose --profile plugins start "$one"; fi
  done
fi
# On a computer that runs other things too, what is unused is not ours to delete (install.sh).
[ -n "${CTRACK_KEEP_IMAGES:-}" ] || docker image prune -f
