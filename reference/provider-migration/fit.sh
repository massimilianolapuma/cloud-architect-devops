#!/usr/bin/env bash
# Does a second hub fit on the machine? Measures, changes nothing, and refuses if not (annex J of the design).
#   fit.sh [--volume <MiB>] [--more <MiB>]
#     --volume  V, the volume of the loaded source. Left out: measured in the running node `cad`
#     --more    R, one more copy of what both hubs have apart from the node: Git server image, two record stores (22)
# The second cluster starts only if free disk is at least 1.25 x V + R + 2048 MiB. The last line begins with OK or REFUSED.
set -euo pipefail
# shellcheck source-path=SCRIPTDIR source=lib.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
V="" R=22
while [ $# -gt 0 ]; do
  case "$1" in
    --volume) V="${2:-}"; shift 2 ;;
    --more) R="${2:-}"; shift 2 ;;
    *) sed -n '2,7p' "$0" >&2; exit 2 ;;
  esac
done
trap give_lock EXIT
take_lock "fit.sh"
require_machine
if [ -z "$V" ]; then
  V="$(pm exec cad du -xsm /var 2>/dev/null | awk '{print $1}')" || true
  [ -n "$V" ] || refuse "the volume of the node cad cannot be measured (is the profile there?): give it with --volume"
fi
case "${V}${R}" in *[!0-9]* | "") echo "--volume and --more are numbers of MiB" >&2; exit 2 ;; esac
FREE="$(free_mib)" MEMORY="$(free_memory_mib)"
[ -n "$FREE" ] && [ -n "$MEMORY" ] || setup_fail "disk or memory of the machine cannot be read"
NEED=$(((V * 125 + 99) / 100 + R + FLOOR))
note "volume of the source V: ${V} MiB; R: ${R}; floor: ${FLOOR}"
note "needed 1.25 x V + R + ${FLOOR} = ${NEED} MiB; free disk: ${FREE}; memory available: ${MEMORY} MiB (a node may take 6144)"
if [ "$FREE" -lt "$NEED" ]; then
  echo "REFUSED: $((NEED - FREE)) MiB of disk are missing for a second hub. Nothing was deleted: the owner decides (Q1 of the design)"
  exit 3
fi
[ "$MEMORY" -ge 6144 ] || { echo "REFUSED: ${MEMORY} MiB of memory are available, and a node may take 6144"; exit 3; }
echo "OK a second hub fits: $((FREE - NEED)) MiB of disk beyond what is needed"
