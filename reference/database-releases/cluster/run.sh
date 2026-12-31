#!/usr/bin/env bash
# run.sh [python] [dotnet]: L8 on the image of each stack, one after the other, both without an argument; L9 once, on the last
# one: it is about the platform and the writer, not about a migrator. After a failure everything stays, to be looked at:
# cluster/down.sh removes it.
# Between two stacks the profile is deleted and the platform made again. An environment keeps the build that it has reached,
# also when its tenants are gone, and the writer rightly refuses the older first build of the next stack there.
set -euo pipefail
DRC="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
[ $# -gt 0 ] || set -- python dotnet
for s in "$@"; do case "$s" in python | dotnet) ;; *) echo "FAIL: no image for the stack '${s}': python or dotnet" >&2; exit 2 ;; esac; done
last="${!#}"; next=no; bash "${DRC}/down.sh"
for s in "$@"; do
  if [ "$next" = yes ]; then
    echo "== a new platform for the next stack"
    bash "${DRC}/../../testbed/down.sh"; bash "${DRC}/../../gitops/bootstrap/up.sh"
  fi
  next=yes; echo "== the ${s} image"
  export DR_STACK="$s"
  bash "${DRC}/up.sh"
  bash "${DRC}/check.sh" releases
  if [ "$s" = "$last" ]; then bash "${DRC}/check.sh" owner; fi
  bash "${DRC}/down.sh"
done
