#!/usr/bin/env bash
# Brings up the control plane of the proof on minikube profile cad (plan Task 10,
# ADR 0006): CloudNativePG with the registry and the shared tenant cluster, OpenBao (not
# in dev mode, on a PostgreSQL of its own) and External Secrets, the in-cluster Git server and chart registry, Argo CD with the
# AppProjects `tenants` and `products` (sourceIntegrity strict), the fence and the five ApplicationSets, and tenant-manager.
# Idempotent: what exists is kept; per-run secrets are generated only when absent.
# CAD_PODS_WAIT_SECONDS: how long a stop for a move waits for the last Pod (0 to 2700; without it, as the chart says).
# CAD_BAO_SEAL=static|shares: how a new OpenBao is opened (parts.sh). CAD_KEYS_DIR: where its key material goes.
# Versions: versions.sh. Assertions: check.sh. Remove everything: task testbed:down.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "${HERE}/../../.." && pwd)"
# shellcheck source=versions.sh
. "${HERE}/versions.sh"
# shellcheck source=lib.sh
. "${HERE}/lib.sh"
# shellcheck source=parts.sh
. "${HERE}/parts.sh"

require_machine "$ROOT"
trap cleanup EXIT

started=$SECONDS

# One helper creates the profile for the three scripts that can (OA-D27): same size as
# before (6 GiB, 4 CPUs; CP-D21), with the API-server audit flags and policy.
step "cluster: minikube profile ${PROFILE} (reference/testbed/profile.sh)"
bash "${ROOT}/reference/testbed/profile.sh"
restore_context
kc get nodes -o wide

# The ApplicationSet `tenants` is the layout before ADR 0012. Its Applications are not taken over: that
# was never tried, and a mistake would delete tenants.
if kc -n argocd get applicationset tenants >/dev/null 2>&1; then
  setup_fail "this profile has the ApplicationSet of an earlier bootstrap: run task testbed:down, then this again"
fi

part_layout
part_images
part_operators
part_platform
part_database registry openbao-db shared

step "per-run secrets (generated only when absent; values never printed)"
part_git_users
part_release_keys
part_api_key

part_openbao
part_service_key
part_key_ids
part_git_and_registry
part_argocd
part_shared_ca
part_platform_repository
part_releases
part_placeholder
part_registry_secret
part_project
part_applicationsets

step "registry cluster, shared cluster"
wait_for 600 "CloudNativePG cluster control-plane/registry" cluster_ready control-plane registry
wait_for 600 "CloudNativePG cluster data/shared" cluster_ready data shared
part_tenant_manager

echo
echo "bootstrap done in $((SECONDS - started)) s"
