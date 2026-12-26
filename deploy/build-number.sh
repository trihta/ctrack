#!/usr/bin/env bash
# The line of build numbers (docs/versions.md): 101, 102, 103 ... for everything that is published. Used by the publishing workflows.
#   build-number.sh take <server|ocr-agent|backup-agent|bank-agent>   the number for the commit that is checked out; the next free one, or the one it has
#   build-number.sh newest <releases.json>                 the newest published agents, as lines name=number (0: none); the file is GitHub's list
#   build-number.sh check <ocr-agent's> <backup-agent's> <bank-agent's>   stops a server release that would refuse programs nobody can replace yet
#   build-number.sh find <101|server-101|commit>           the commit of an earlier release
#   build-number.sh back <commit>                          what to know before going back to it
# A number is taken by creating refs/builds/<number> on the server, which only one can do; then the tag <what>-<number> is made.
set -euo pipefail
remote="${REMOTE:-origin}"
note() { echo "$*" >&2; }
warn() { if [ -n "${GITHUB_ACTIONS:-}" ]; then echo "::warning::$*"; else echo "Warning: $*"; fi; }

take() {
  case "$1" in server|ocr-agent|backup-agent|bank-agent) ;; *) note "Unknown: $1"; exit 2 ;; esac
  local commit refs own highest n lock try
  commit=$(git rev-parse HEAD)
  for try in $(seq 1 20); do
    refs=$(git ls-remote "$remote")
    # A run that is repeated keeps its number. "^{}" is the commit a tag stands on.
    own=$(sed -n "s#^$commit[[:space:]]refs/tags/$1-\([1-9][0-9]*\)\(\^{}\)\?\$#\1#p" <<< "$refs" | sort -n | tail -n 1)
    if [ -n "$own" ]; then note "This commit is $1-$own already"; echo "$own"; return; fi
    highest=$(sed -nE 's#^.*[[:space:]]refs/(builds/|tags/(server|ocr-agent|backup-agent|bank-agent)-)([1-9][0-9]*)$#\3#p' <<< "$refs" | sort -n | tail -n 1)
    n=$(( ${highest:-100} < 100 ? 101 : ${highest:-100} + 1 ))
    # An object of its own for every try: two runs for the same commit must not both believe that they made the ref.
    lock=$(printf 'object %s\ntype commit\ntag %s-%s\ntagger Talerino <noreply@github.com> %s +0000\n\nBuild %s: %s\n\n%s-%s-%s\n' \
      "$commit" "$1" "$n" "$(date +%s)" "$n" "$1" "${GITHUB_RUN_ID:-local}" "$$" "$RANDOM$RANDOM$RANDOM" | git mktag)
    # The empty value after the colon: only if it doesn't exist.
    if git push --quiet --force-with-lease="refs/builds/$n:" "$remote" "$lock:refs/builds/$n" >&2; then
      git push --quiet "$remote" "$lock:refs/tags/$1-$n" >&2
      echo "$n"; return
    fi
    # Refused because someone was faster: take the next. Refused for another reason: say so instead of trying for ever.
    git ls-remote --exit-code "$remote" "refs/builds/$n" > /dev/null || { note "The number $n can't be written"; exit 1; }
  done
  note "No free number after 20 tries"; exit 1
}

# Pre-releases are to try out, so nobody is told to get one. A tag without a release is a run that failed.
newest() {
  local what n
  for what in ocr-agent backup-agent bank-agent; do
    n=$(jq -r --arg w "$what" '[.[] | select((.prerelease or .draft) | not) | .tag_name | capture("^" + $w + "-(?<n>[1-9][0-9]*)$").n | tonumber] | max // 0' "$1")
    [ -n "$n" ] || { note "The list of releases can't be read"; exit 1; }
    echo "$what=$n"
  done
}

check() {
  local what oldest have
  for what in ocr-agent backup-agent bank-agent; do
    oldest=$(jq -r --arg w "$what" '.agents[$w].oldestThatWorks // ""' compatibility.json)
    have=${1:-0}; [ $# = 0 ] || shift
    if [[ "$oldest" =~ ^[0-9]+$ ]] && [ "$have" -lt "$oldest" ]; then
      note "This server would refuse every $what before build $oldest, but the newest published one is $have. Publish the agent first."; exit 1
    fi
  done
}

find_commit() {
  local commit
  if [[ "$1" =~ ^[0-9a-f]{40}$ ]]; then echo "$1"; return; fi
  [[ "$1" =~ ^(server-)?([1-9][0-9]{2,5})$ ]] || { note "Give a build number like 101, or a full commit SHA (40 characters)"; exit 1; }
  commit=$(git ls-remote "$remote" "refs/tags/server-${BASH_REMATCH[2]}^{}" | cut -f1)
  [ -n "$commit" ] || { note "There is no server build ${BASH_REMATCH[2]}. Is it an agent's number?"; exit 1; }
  echo "$commit"
}

# Compares with the commit that is checked out, which is normally the newest.
back() {
  local target=$1 newer number what version tag needs
  git cat-file -e "$target^{commit}" 2>/dev/null || git fetch --quiet --depth=1 "$remote" "$target"
  newer=$(comm -13 <(git ls-tree --name-only "$target" db/migrations/ | sort) <(git ls-tree --name-only HEAD db/migrations/ | sort) | xargs -rn1 basename | paste -sd ' ')
  [ -z "$newer" ] || warn "The database may be newer than that server ($newer). It keeps working, but backups made since then need the newer server to be put back."
  number=$(git ls-remote "$remote" 'refs/tags/server-*' | sed -n "s#^$target[[:space:]]refs/tags/server-\([0-9]*\)\^{}\$#\1#p" | sort -n | tail -n 1)
  for what in ocr-agent backup-agent bank-agent; do
    [ $# = 0 ] || shift; version=${1:-0}; tag="$what-$version"
    [ "$version" -gt 0 ] || continue
    git fetch --quiet --depth=1 "$remote" "refs/tags/$tag:refs/tags/$tag"
    needs=$(git show "$tag:compatibility.json" | jq -r --arg w "$what" '.agents[$w].needsServer')
    [ "${number:-0}" -ge "$needs" ] || warn "$what build $version needs server build $needs or newer. Computers that have it stop working with this server, and go on by themselves once it is updated again."
  done
}

case "${1:-}" in
  take) take "${2:?what}" ;;
  newest) newest "${2:?file}" ;;
  check) check "${2:?number}" "${3:?number}" "${4:-0}" ;;
  find) find_commit "${2:?number or commit}" ;;
  back) back "${2:?commit}" "${3:-0}" "${4:-0}" "${5:-0}" ;;
  *) sed -n '2,8p' "$0"; exit 2 ;;
esac
