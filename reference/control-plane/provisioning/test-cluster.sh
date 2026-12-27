#!/usr/bin/env bash
# Runs the provisioning Job's tests that need the cluster (Category=Cluster) against the
# shared CloudNativePG cluster and the OpenBao that the bootstrap installed
# (reference/gitops/bootstrap/up.sh). Called by `task provisioning:test` after
# `task machine:status`; never part of verify or CI.
#
# The tests reach PostgreSQL and OpenBao through kubectl port-forward and log in to OpenBao
# with a short-lived token of the Job's own service account (provisioning/provisioner),
# held in this shell's environment only.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "${HERE}/../../.." && pwd)"
# shellcheck source=../../gitops/bootstrap/lib.sh
. "${ROOT}/reference/gitops/bootstrap/lib.sh"

require_machine "$ROOT"
trap cleanup EXIT
mk status >/dev/null 2>&1 || setup_fail "minikube profile ${PROFILE} is not running: run task controlplane:up"
cluster_ready data shared || setup_fail "CloudNativePG cluster data/shared is not healthy: run task controlplane:up"

pf_start data svc/shared-rw 5432
export PROVISIONER_TEST_PG_PORT="$PF_PORT"
bao_forward svc/openbao # the tests check the name of this address, and connect to the port-forward
export PROVISIONER_TEST_BAO_ADDR="$BAO" PROVISIONER_TEST_BAO_CA="$BAO_CA_FILE"
PROVISIONER_TEST_SA_JWT="$(kc -n provisioning create token provisioner --duration=30m)"
export PROVISIONER_TEST_SA_JWT

dotnet test "$HERE" --filter "Category=Cluster" --logger "console;verbosity=normal"
