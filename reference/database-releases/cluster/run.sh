#!/usr/bin/env bash
# run.sh [python] [dotnet]: K1 to K3 on the image of each stack, one after the other, both without an argument.
# Each stack gets a stage of its own. After a failure the stage stays, to be looked at: cluster/down.sh removes it.
set -euo pipefail
DRC="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
[ $# -gt 0 ] || set -- python dotnet
for s in "$@"; do case "$s" in python | dotnet) ;; *) echo "FAIL: no image for the stack '${s}': python or dotnet" >&2; exit 2 ;; esac; done
for s in "$@"; do
  echo "== the ${s} image"
  export DR_STACK="$s"
  bash "${DRC}/down.sh"
  bash "${DRC}/up.sh"
  bash "${DRC}/check.sh"
  bash "${DRC}/down.sh"
done
