# shellcheck shell=bash
# shellcheck disable=SC2034 # variables used by the scripts that source this file
# Helpers of up.sh, check.sh and down.sh. Sourced, never run. Every podman call names connection cad.
SC="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
pc() { podman --connection cad "$@"; }
PREFIX=cad-svccon
PG_IMAGE=docker.io/library/postgres:17
NATS_IMAGE=docker.io/library/nats:2.15.4-alpine@sha256:fa092d225d8f01cf6a2e8dd0cb51f2dc9457a4cabc47996c18eb1c0bd79aa523
# tufin/oasdiff is the image that the project publishes; this is v1.46.0.
OASDIFF_IMAGE=docker.io/tufin/oasdiff@sha256:67581554d27e2ea46d16723da327be473d4d5480541f57dabb91fee8a7ae06cf
# The program with its packages, certificates and passwords of one run, outside the repository.
STATE="${TMPDIR:-/tmp}/cad-service-contracts"
fail() { echo "FAIL $*" >&2; exit 1; }
wait_for() { # wait_for <seconds> <command>
  local end=$((SECONDS + $1)); shift
  until "$@" >/dev/null 2>&1; do [ "$SECONDS" -lt "$end" ] || return 1; sleep 1; done
}
room() {
  local free; free="$(podman machine ssh cad 'df -m /var | tail -1' 2>/dev/null | awk '{print $4}')"
  echo "free disk in machine cad: ${free:-unknown} MB"
  [ "${free:-0}" -ge 3000 ] || fail "less than 3000 MB of free disk in machine cad: stopped before starting anything"
}
