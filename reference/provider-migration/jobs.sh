#!/usr/bin/env bash
# K2, K3 and K4 of ADR 0018: the Jobs of a move with the provisioner's real image, two PostgreSQL with TLS, two OpenBao
# with the policies of the bootstrap, and a stand-in for each cluster. Containers of the machine cad only.
#   jobs.sh [--only base,oaep,...]      the first case after `base` is OAEP with SHA-256
# Takes the lock of the machine, removes what it made at the end. CAD_KEEP=1 keeps it after a failure.
set -euo pipefail
# shellcheck source-path=SCRIPTDIR source=lib.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
# shellcheck source-path=SCRIPTDIR source=jobs/side.sh
. "${PM}/jobs/side.sh"
begin "K2 to K4 of the provider migration" 2500 # measured on 2026-12-25: 1,775 for the images of a first run
before="$(free_mib)"

step "the image of the provisioner, from its own Dockerfile"
pm build --quiet --label "$LABEL" -t "$JOB_IMAGE" "${ROOT}/reference/control-plane/provisioning" >/dev/null
for image in "$PG_IMAGE" "$OPENBAO_IMAGE" "$NODE_IMAGE"; do pm pull --quiet "$image" >/dev/null; done
note "free disk: ${before} MiB before the images, $(free_mib) after them"

step "two sides, on two networks without a way out"
for hub in a b; do side_up "$hub"; done

step "the cases"
LABEL="$LABEL" PODMAN_CONNECTION="$MACHINE" JOB_IMAGE="$JOB_IMAGE" limited 3600 node "${PM}/jobs/proof.mjs" "$WORK" "$@"
step "end"
# shellcheck disable=SC2034 # lib.sh reads it at the end
FINISHED=yes
echo "OK K2 to K4: the lists, the load, the password with its kills, and the right of a move"
