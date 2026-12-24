#!/usr/bin/env bash
# Sets the stage on a fresh bootstrap (task testbed:down, then task controlplane:up): the store outside the
# profile, the backup plugin, an archive for each of the three servers with a first base backup, and the envelopes.
# What it proves with them: check.sh. Remove: down.sh.
set -euo pipefail
# shellcheck source=lib.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
require_machine "$ROOT"
trap finish EXIT
started=$SECONDS
step "preflight"
kc get nodes >/dev/null 2>&1 || setup_fail "profile cad is not running: run task controlplane:up"
[ ! -e "$STATE" ] || setup_fail "${STATE} exists: run down.sh"
[ -z "$(kc get namespaces -l tenant.cad/id -o name)" ] || setup_fail "there are tenants on this profile: task testbed:down, then task controlplane:up"
keys="$(bao_keys)"; note "OpenBao is opened by: $(cat "${keys}/seal")"
disk "the images (about 1 GB)"
(umask 077; mkdir "$STATE")
step "the store, a container outside the profile"
store_up
store_in_cluster
install_plugin
for s in $SERVERS; do step "archive of ${s}"; beat "$s"; archive_on "$s" g1; note "$(s3n root newest "${s#*/}")"; done
step "envelopes and the keys of people"
archive_people
disk "the proof"
FINISHED=yes
echo; echo "up in $((SECONDS - started)) s"
