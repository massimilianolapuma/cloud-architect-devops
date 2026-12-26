# shellcheck shell=bash
# shellcheck disable=SC2034 # variables used by the scripts that source this file
# Helpers of up.sh, check.sh and down.sh. Sourced, never run. Every podman call names connection cad.
DR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "${DR}/../.." && pwd)"
pc() { podman --connection cad "$@"; }
PREFIX=cad-dbrel
PG_IMAGE=docker.io/library/postgres:17
MSSQL_IMAGE=mcr.microsoft.com/mssql/server:2022-CU27-GDR2-ubuntu-22.04
MONGO_IMAGE=docker.io/library/mongo:8
DOTNET_IMAGE=mcr.microsoft.com/dotnet/runtime:11.0 # the .NET client on Linux, for its CA file
# Built programs and the password of one run, outside the repository.
STATE="${TMPDIR:-/tmp}/cad-database-releases"
fail() { echo "FAIL $*" >&2; exit 1; }
wait_for() { # wait_for <seconds> <command>
  local end=$((SECONDS + $1)); shift
  until "$@" >/dev/null 2>&1; do [ "$SECONDS" -lt "$end" ] || return 1; sleep 2; done
}
# In the trial of 2026-12-23 the machine's disk was filled once and PostgreSQL stopped.
room() {
  local free; free="$(podman machine ssh cad 'df -m /var | tail -1' 2>/dev/null | awk '{print $4}')"
  echo "free disk in machine cad: ${free:-unknown} MB"
  [ "${free:-0}" -ge 3000 ] || fail "less than 3000 MB of free disk in machine cad: stopped before starting anything"
}
