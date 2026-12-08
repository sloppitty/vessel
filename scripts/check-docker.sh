#!/usr/bin/env bash
# Run scripts/check.sh in a container: the .NET SDK pinned in global.json, Node
# and Corepack from node:24-bookworm-slim (full ICU), python3 and the Docker
# client (no daemon or socket). Unless
# --no-db is given, it starts a throwaway PostgreSQL with scripts/test-db.sh and
# removes it on exit. Arguments are passed to check.sh.
set -euo pipefail
cd "$(dirname "$0")/.."
root=$PWD

case "${1:-}" in
  ''|--no-db) ;;
  --help|-h) echo "Usage: scripts/check-docker.sh [--no-db]"; exit 0 ;;
  *) echo "Usage: scripts/check-docker.sh [--no-db]" >&2; exit 2 ;;
esac
if (( $# > 1 )); then
  echo "Usage: scripts/check-docker.sh [--no-db]" >&2
  exit 2
fi

sdk=$(sed -n 's/.*"version": *"\([^"]*\)".*/\1/p' global.json | head -n 1)
if [[ -z "$sdk" ]]; then
  echo 'Cannot read the SDK version from global.json.' >&2
  exit 1
fi
image="vessel-check:sdk-$sdk"
docker build --quiet --tag "$image" - >/dev/null <<EOF
FROM node:24-bookworm-slim AS node
FROM docker:29-cli AS docker
FROM mcr.microsoft.com/dotnet/sdk:$sdk
COPY --from=node /usr/local /usr/local
# Only the client: script tests run docker compose config, which needs no daemon.
COPY --from=docker /usr/local/bin/docker /usr/local/bin/docker
COPY --from=docker /usr/local/libexec/docker/cli-plugins/docker-compose /usr/local/libexec/docker/cli-plugins/docker-compose
RUN apt-get update && apt-get install --yes --no-install-recommends python3 \\
 && rm -rf /var/lib/apt/lists/* && corepack enable pnpm
EOF

db=
cleanup() {
  if [[ -n "$db" ]]; then
    docker rm --force --volumes "$db" >/dev/null || true
    docker network rm "$db" >/dev/null || true
  fi
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

if [[ "${1:-}" != --no-db ]]; then
  log=$(mktemp)
  if ! export_line=$(bash scripts/test-db.sh 2>"$log"); then
    cat "$log" >&2
    rm -f "$log"
    exit 1
  fi
  db=$(sed -n 's/.*docker rm --force --volumes \([^ ]*\) .*/\1/p' "$log")
  rm -f "$log"
  eval "$export_line"
fi

cache="${XDG_CACHE_HOME:-$HOME/.cache}/vessel/check-docker"
mkdir -p "$cache"
args=(--rm --network host --security-opt label=disable
  -e "HOME=$cache" -e "DOTNET_CLI_HOME=$cache" -e COREPACK_ENABLE_DOWNLOAD_PROMPT=0
  -e Vessel_TEST_POSTGRES -v "$cache:$cache" -v "$root:$root" -w "$root")
info=$(docker info --format '{{json .SecurityOptions}}' 2>/dev/null || true)
if [[ "$info" != *rootless* ]]; then
  # Rootful Docker would leave root-owned files in the checkout.
  args+=(--user "$(id -u):$(id -g)")
fi
common=$(git rev-parse --path-format=absolute --git-common-dir 2>/dev/null || true)
if [[ -n "$common" && "$common" != "$root"/* ]]; then
  args+=(-v "$common:$common")
fi
docker run "${args[@]}" "$image" bash scripts/check.sh "$@"
