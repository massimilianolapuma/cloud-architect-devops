#!/usr/bin/env bash
# Removes what reference/operator-access/up.sh and check.sh created: the database
# connections and roles and the Kubernetes role in OpenBao (through operator-access-admin),
# the namespaces tenant-oa-a, tenant-oa-b, oa-data, oa-runner-a, oa-runner-b, the
# cluster-scoped RBAC and the admission policy oa-openbao-issuer, and RustFS in operator-access. Kept, because they are the bootstrap's:
# the namespace operator-access and its service account, OpenBao's mounts, policies, users,
# entities and group, and the audit file (shared with the control-plane proof). Reports
# anything it could not remove. Restores the kube context.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=lib.sh
. "${HERE}/lib.sh"

require_machine "$OA_ROOT"
trap cleanup EXIT
left=()

step "OpenBao: roles and connections of the piece (leases end with their role or are already expired)"
if mk status >/dev/null 2>&1; then
  bao_open
  admin_login
  for p in oa-k8s/roles/oa-a-l1 oa-db/roles/oa-a-l1 oa-db/roles/oa-a-obs oa-db/roles/oa-b-l1 oa-db/config/oa-a oa-db/config/oa-b; do
    bao "$ADMIN_TOKEN" DELETE "$p" </dev/null
    case "$BAO_CODE" in 200|204|404) echo "deleted ${p}" ;; *) left+=("OpenBao ${p} (${BAO_CODE} $(bao_errors))") ;; esac
  done
  unset ADMIN_TOKEN
fi

step "Kubernetes objects of the piece"
kc delete namespace $OA_NAMESPACES --ignore-not-found --wait=true --timeout=300s || true
kc delete clusterrolebinding oa-baseline --ignore-not-found
kc delete clusterrole oa-baseline --ignore-not-found
kc delete validatingadmissionpolicybinding oa-openbao-issuer --ignore-not-found
kc delete validatingadmissionpolicy oa-openbao-issuer --ignore-not-found
kc -n operator-access delete deployment/oa-rustfs service/oa-rustfs secret/oa-rustfs --ignore-not-found --wait=true
for ns in $OA_NAMESPACES; do
  kc get namespace "$ns" >/dev/null 2>&1 && left+=("namespace ${ns}")
done
kc get clusterrole oa-baseline >/dev/null 2>&1 && left+=("clusterrole oa-baseline")
for k in validatingadmissionpolicybinding validatingadmissionpolicy; do
  kc get "$k" oa-openbao-issuer >/dev/null 2>&1 && left+=("${k} oa-openbao-issuer")
done
for o in deployment/oa-rustfs service/oa-rustfs secret/oa-rustfs; do
  kc -n operator-access get "$o" >/dev/null 2>&1 && left+=("operator-access/${o}")
done

if [ "${#left[@]}" -gt 0 ]; then
  echo "could not remove:" >&2
  printf '  %s\n' "${left[@]}" >&2
  exit 1
fi
echo "operator-access removed (the bootstrap's namespace operator-access and OpenBao objects are kept)"
