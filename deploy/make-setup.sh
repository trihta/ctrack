#!/usr/bin/env bash
# Puts together what install.sh fetches: the stack files and the built web app of one version, for setup.Dockerfile.
# Usage: make-setup.sh web.tgz <tag of the images> <new folder>
set -euo pipefail
web=$(realpath "$1") version=$2 out=$3
[[ "$version" =~ ^[0-9a-z]+$ ]] || { echo "Not a tag: $version" >&2; exit 1; }
mkdir "$out"; out=$(realpath "$out"); cd "$(dirname "$0")"
mkdir "$out/postgres"
cp docker-compose.yml Caddyfile .env.example backup.sh ensure-settings.sh start-stack.sh unpack-web.sh install.sh "$out/"
cp postgres/init-roles.sh "$out/postgres/"
cp "$web" "$out/web.tgz"
echo "$version" > "$out/version"
