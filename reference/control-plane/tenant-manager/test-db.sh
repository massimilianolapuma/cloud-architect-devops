#!/usr/bin/env bash
# Runs the tests of tenant-manager and of the provisioning Job that need a real PostgreSQL (Category=Database):
# the 409 and re-onboarding of a deleted id come from the uniqueness constraint,
# which a fake registry cannot prove. Called by `task services:test:db` after
# `task machine:status`; never part of `task verify` or CI.
#
# PostgreSQL 17 runs in a container of the dedicated Podman machine "cad",
# published on 127.0.0.1 only, and is removed at the end. The password is
# generated for this run, kept in this shell's environment and passed to the
# container by variable name, so it never appears on a command line or on disk.
set -euo pipefail

MACHINE="cad"
NAME="cad-control-plane-registry-test"
IMAGE="docker.io/library/postgres:17"
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

pc() { podman --connection "$MACHINE" "$@"; }

cleanup() {
  if [ "${CAD_KEEP:-0}" != "1" ]; then
    pc rm -f -v "$NAME" >/dev/null 2>&1 || true
  fi
}
trap cleanup EXIT

pc rm -f -v "$NAME" >/dev/null 2>&1 || true

POSTGRES_PASSWORD="$(openssl rand -hex 24)"
export POSTGRES_PASSWORD

echo "==> starting ${NAME} (${IMAGE})"
pc run -d --name "$NAME" -e POSTGRES_PASSWORD -p 127.0.0.1::5432 "$IMAGE" >/dev/null

echo "==> waiting for PostgreSQL"
end=$((SECONDS + 60))
until pc exec "$NAME" pg_isready -U postgres -h 127.0.0.1 >/dev/null 2>&1; do
  if [ "$SECONDS" -ge "$end" ]; then
    echo "SETUP FAILURE: PostgreSQL not ready after 60 s" >&2
    pc logs --tail 20 "$NAME" >&2 || true
    exit 1
  fi
  sleep 1
done

PORT="$(pc port "$NAME" 5432/tcp | head -n1 | sed 's/.*://')"
case "$PORT" in
  ''|*[!0-9]*) echo "SETUP FAILURE: no published port for ${NAME}" >&2; exit 1 ;;
esac
VERSION="$(pc exec "$NAME" psql -U postgres -tAc 'SHOW server_version')"
echo "==> PostgreSQL ${VERSION} on 127.0.0.1:${PORT}"

export TENANT_MANAGER_TEST_DB="Host=127.0.0.1;Port=${PORT};Username=postgres;Password=${POSTGRES_PASSWORD};Database=postgres;Timeout=10"

dotnet test "${HERE}" --filter "Category=Database" --logger "console;verbosity=normal"
# The provisioning Job's step before a drop, whose behaviour is PostgreSQL's own.
dotnet test "${HERE}/../provisioning" --filter "Category=Database" --logger "console;verbosity=normal"
