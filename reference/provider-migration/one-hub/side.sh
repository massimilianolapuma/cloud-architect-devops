#!/usr/bin/env bash
# The containers of the other hub for the target half of one-hub.sh: one side of K2 to K4.
#   side.sh up <folder>     PostgreSQL, OpenBao and the stand-in of a cluster, as side b; the image of the provisioner
#   side.sh down            removes them, by label and name, and leaves the images
# It takes no lock: the task that runs one-hub.sh has the machine.
set -euo pipefail
# shellcheck source-path=SCRIPTDIR source=../lib.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/../lib.sh"
case "${1:-}" in
  up)
    # shellcheck disable=SC2034 # side.sh of jobs/ writes the certificates there
    WORK="${2:?folder}"
    # shellcheck source-path=SCRIPTDIR source=../jobs/side.sh
    . "${PM}/jobs/side.sh"
    require_machine >/dev/null
    room 1500 "one side in containers"
    nothing_there
    pm build --quiet --label "$LABEL" -t "$JOB_IMAGE" "${ROOT}/reference/control-plane/provisioning" >/dev/null
    for image in "$PG_IMAGE" "$OPENBAO_IMAGE" "$NODE_IMAGE"; do pm image exists "$image" || pm pull --quiet "$image" >/dev/null; done
    side_up b ;;
  down) remove_ours ;;
  *) echo "usage: side.sh up <folder> | down" >&2; exit 2 ;;
esac
