#!/usr/bin/env bash
# Removes what reference/tenant-releases/up.sh and check.sh created: the ApplicationSet
# tenant-releases and its Applications (with their resources), the AppProject
# tenant-releases, the five tenant namespaces and the namespace tenant-releases (the Git
# server, the repository and the receiver's log go with it), the piece's entries tr-* in
# argocd-notifications-cm, and, if E6 left it changed, the progressive-syncs entry of
# argocd-cmd-params-cm (restored to the value saved before the change, the ApplicationSet
# controller restarted). Does not uninstall Argo CD. Reports anything it could not remove.
# Safe to run when nothing is there. Restores the kube context.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=lib.sh
. "${HERE}/lib.sh"

require_machine "$TR_ROOT"
trap cleanup EXIT
left=()

if ! mk status >/dev/null 2>&1; then
  echo "minikube profile ${PROFILE} is not running: nothing of the piece to remove"
  exit 0
fi

step "shared Argo CD settings: progressive syncs (if E6 changed it), notification entries tr-*"
restore_progressive
remove_notifications

step "ApplicationSet, Applications, AppProject"
kc -n argocd delete applicationset tenant-releases --ignore-not-found --wait=true --timeout=180s || true
for t in $TR_TENANTS; do
  kc -n argocd delete application "$t" --ignore-not-found --wait=true --timeout=180s || true
done
kc -n argocd delete appproject tenant-releases --ignore-not-found || true

step "namespaces"
# shellcheck disable=SC2086
kc delete namespace $TR_NAMESPACES "$TR_NS" --ignore-not-found --wait=true --timeout=300s || true

kc -n argocd get applicationset tenant-releases >/dev/null 2>&1 && left+=("applicationset argocd/tenant-releases")
for t in $TR_TENANTS; do kc -n argocd get application "$t" >/dev/null 2>&1 && left+=("application argocd/${t}"); done
kc -n argocd get appproject tenant-releases >/dev/null 2>&1 && left+=("appproject argocd/tenant-releases")
for ns in $TR_NAMESPACES $TR_NS; do kc get namespace "$ns" >/dev/null 2>&1 && left+=("namespace ${ns}"); done
for k in $TR_NOTIFICATION_KEYS; do
  kc -n argocd get configmap argocd-notifications-cm -o json | jq -e --arg k "$k" '(.data // {}) | has($k)' >/dev/null && left+=("argocd-notifications-cm ${k}")
done
[ -z "$(kc -n argocd get configmap argocd-cmd-params-cm -o jsonpath="{.data.applicationsetcontroller\.enable\.progressive\.syncs}" 2>/dev/null)" ] \
  || left+=("argocd-cmd-params-cm ${TR_PS_KEY} (was it set before the piece? check)")

if [ "${#left[@]}" -gt 0 ]; then
  echo "could not remove:" >&2
  printf '  %s\n' "${left[@]}" >&2
  exit 1
fi
echo "tenant-releases removed (Argo CD kept)"
