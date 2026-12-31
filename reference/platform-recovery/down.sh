#!/usr/bin/env bash
# Removes what is outside the profile: the store's container, volume, network and Podman secrets, the state folder
# with the envelopes, and the mark that keeps OpenBao's keys. The profile goes with task testbed:down: a rebuilt one
# archives into a store that is gone, so it is not left for other pieces. Safe to run when nothing is there.
set -euo pipefail
# shellcheck source=lib.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
require_machine "$ROOT"
trap finish EXIT
if kc get namespace platform-store >/dev/null 2>&1; then
  step "the profile cad, which archives into the store"
  task -d "$ROOT" testbed:down >/dev/null 2>&1
  restore_context
fi
store_down
store_leaves_profile
gpg_down
# Only the mark that up.sh of this stage set: another profile may need its own.
if [ -s "${STATE}/keys-kept" ]; then rm -f "${KEYS_ROOT}/$(cat "${STATE}/keys-kept")/keep"; fi
rm -rf "${STATE:?}"
left="$(pm ps -a --filter "label=${STORE_LABEL}" --format '{{.Names}}')$(pm volume ls --filter "label=${STORE_LABEL}" --format '{{.Name}}')$(pm secret ls --format '{{.Name}}' | grep "^${STORE}" || true)"
[ -z "$left" ] || fail "left behind: ${left}"
note "free disk on the machine: $(free_mb) MB"
FINISHED=yes
echo "platform-recovery removed"
