#!/usr/bin/env bash
# Removes what up.sh and check.sh created: the namespaces labelled cad.local/piece=identity
# (and no other), the Traefik release and the Keycloak Operator's cluster roles. Keeps the
# CRDs of Gateway API, Traefik and Keycloak: deleting a CRD deletes every object of its kind in
# the cluster, whoever owns it. Safe to run when nothing is there. Restores the kube context.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=lib.sh
. "${HERE}/lib.sh"

STAGE=down
require_machine
if ! kc get --raw /readyz >/dev/null 2>&1; then
  echo "profile ${PROFILE} is not running: nothing removed"
  exit 0
fi
namespaces="$(kc get namespace -l "${GUARD_KEY}=${GUARD_VALUE}" -o json | jq -r '.items[].metadata.name')"
if [ -z "$namespaces" ]; then echo "no namespace labelled ${GUARD_KEY}=${GUARD_VALUE}: nothing to remove"; exit 0; fi
labelled() { printf '%s\n' "$namespaces" | grep -x "$1" >/dev/null; }

if labelled keycloak && kc get crd keycloaks.k8s.keycloak.org >/dev/null 2>&1; then
  step "Keycloak, while its Operator still runs"
  kc -n keycloak delete keycloakrealmimport,keycloak --all --wait=true --timeout=180s
fi
if labelled edge; then
  step "Traefik"
  hc -n edge uninstall traefik --ignore-not-found --wait --timeout 3m
fi
step "namespaces"
# shellcheck disable=SC2086
kc delete namespace $namespaces --wait=true --timeout=300s
if labelled keycloak; then
  step "cluster roles of the Keycloak Operator"
  kc delete clusterrolebinding -l app.kubernetes.io/name=keycloak-operator --ignore-not-found
  kc delete clusterrole -l app.kubernetes.io/name=keycloak-operator --ignore-not-found
fi
left="$(kc get namespace -l "${GUARD_KEY}=${GUARD_VALUE}" -o name)"
[ -z "$left" ] || setup_fail "could not remove: ${left}"
echo "identity piece removed (the CRDs of Gateway API, Traefik and Keycloak are kept)"
