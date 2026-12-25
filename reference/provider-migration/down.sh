#!/usr/bin/env bash
# Removes what this piece made on the machine cad, and nothing else: containers with their anonymous volumes, volumes
# and networks that have its label AND a name that begins with cad-pm-, and its secrets. With --images also the two
# images that it built. Never a `prune`, never a volume or an image of others.
set -euo pipefail
# shellcheck source-path=SCRIPTDIR source=lib.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
case "${1:-}" in "" | --images) ;; *) sed -n '2,4p' "$0" >&2; exit 2 ;; esac
trap give_lock EXIT
take_lock "down.sh"
require_machine
remove_ours "${1:-}"
for kind in containers volumes networks secrets; do
  [ -z "$(ours "$kind")" ] || { echo "FAIL: ${kind} are left: $(ours "$kind" | tr '\n' ' ')" >&2; exit 1; }
done
echo "OK nothing of the provider migration is left on the machine"
