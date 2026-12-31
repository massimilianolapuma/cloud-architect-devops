#!/usr/bin/env bash
# task testbed:down: deletes one minikube profile and everything in it. The default is cad, with the
# cad-smoke-* containers. CAD_PROFILE=cad-b CAD_MIGRATION_PROOF=yes deletes cad-b, and only that.
set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=which-profile.sh
. "${HERE}/which-profile.sh"
bash "${HERE}/podman/machine.sh" status

pc() { podman --connection "$MACHINE" "$@"; }
orig="$(kubectl config current-context 2>/dev/null || true)"
if [ "$PROFILE" = cad ]; then
  for c in $(pc ps -aq --filter 'name=^cad-smoke-'); do pc rm -f -v "$c"; done
fi
CONTAINER_CONNECTION="$MACHINE" minikube -p "$PROFILE" delete || true
if [ -n "$orig" ]; then kubectl config use-context "$orig" >/dev/null 2>&1 || true; fi
# minikube's answer says little about a profile that is half there: the node's container says it.
if pc container exists "$PROFILE"; then echo "FAIL: the node ${PROFILE} is still there" >&2; exit 1; fi
if [ "$PROFILE" = cad ] && pc container exists cad-b; then
  echo "the profile cad-b is still there: CAD_PROFILE=cad-b CAD_MIGRATION_PROOF=yes task testbed:down"
fi
