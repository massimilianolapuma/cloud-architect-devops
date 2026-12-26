#!/usr/bin/env bash
# Explicit purge of a premium tenant's retained volumes on the test bed (design D9, PC16,
# CP-D17). The volumes of dedicated tenants use the StorageClass tenant-data-retain
# (reclaimPolicy Retain), so deleting the namespace or the CloudNativePG cluster leaves
# them Released with their data. This step deletes, in order and verifying each absence:
#   1. the claims still in namespace tenant-<id>;
#   2. the released PersistentVolumes of tenant-data-retain whose claim was there;
#   3. the data behind each of them: the hostPath directory on the node of profile cad.
# On cloud this last step belongs to the provisioning adapter of D8 (not exercised).
# tenant-manager does not run it: it only waits, read-only, until no volume of the tenant
# is left before it records the tenant as deleted.
#   purge-volumes.sh <tenant id>
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "${HERE}/../.." && pwd)"
# shellcheck source=../gitops/bootstrap/lib.sh
. "${ROOT}/reference/gitops/bootstrap/lib.sh"

ID="${1:-}"
[[ "$ID" =~ ^[a-z][a-z0-9-]{1,28}[a-z0-9]$ ]] && [[ "$ID" != *--* ]] || { echo "usage: purge-volumes.sh <tenant id>" >&2; exit 2; }
NS="tenant-${ID}"
CLASS="tenant-data-retain"
BASE="/tmp/hostpath-provisioner"

require_machine "$ROOT"
trap cleanup EXIT
mk status >/dev/null 2>&1 || setup_fail "minikube profile ${PROFILE} is not running"

# The provisioner of tenant-data-retain must be minikube's hostpath provisioner: only for it
# is the data a directory under ${BASE} on the node.
provisioner="$(kc get storageclass "$CLASS" -o jsonpath='{.provisioner}')"
[ "$provisioner" = "k8s.io/minikube-hostpath" ] || setup_fail "StorageClass ${CLASS} uses ${provisioner}; this step knows only k8s.io/minikube-hostpath"

echo "==> 1. claims in ${NS}"
claims="$(kc -n "$NS" get pvc -o name 2>/dev/null || true)"
if [ -n "$claims" ]; then
  echo "$claims" | sed 's/^/  delete /'
  kc -n "$NS" delete pvc --all --wait=true --timeout=120s >/dev/null
fi
left="$(kc -n "$NS" get pvc -o name 2>/dev/null || true)"
[ -z "$left" ] || fail "claims left in ${NS}: ${left}"
echo "  verified: no claim in ${NS}"

pvs() { kc get pv -o json | jq -r --arg ns "$NS" --arg c "$CLASS" \
  '.items[] | select(.spec.claimRef.namespace == $ns and .spec.storageClassName == $c) | "\(.metadata.name) \(.status.phase) \(.spec.hostPath.path // "")"'; }

echo "==> 2. released PersistentVolumes of ${CLASS} claimed in ${NS}"
end=$((SECONDS + 120))
while pvs | awk '$2 != "Released" { found = 1 } END { exit !found }'; do
  [ "$SECONDS" -lt "$end" ] || fail "volumes of ${NS} not Released: $(pvs | tr '\n' ';')"
  sleep 2
done
list="$(pvs)"
paths=()
while read -r name phase path; do
  [ -n "$name" ] || continue
  case "$path" in
    "${BASE}/${NS}/"?*) ;;
    *) fail "volume ${name} has hostPath '${path}', outside ${BASE}/${NS}/: not deleting it" ;;
  esac
  case "$path" in *..*|*" "*) fail "volume ${name} has an unexpected path '${path}'" ;; esac
  echo "  ${name} ${phase} ${path}: delete"
  kc delete pv "$name" --wait=true --timeout=60s >/dev/null
  kc get pv "$name" >/dev/null 2>&1 && fail "PersistentVolume ${name} still exists"
  paths+=("$path")
done <<<"$list"
[ -z "$(pvs)" ] || fail "PersistentVolumes left for ${NS}: $(pvs | tr '\n' ';')"
echo "  verified: no PersistentVolume of ${CLASS} claimed in ${NS} (${#paths[@]} deleted)"

echo "==> 3. data on the node"
for path in "${paths[@]+"${paths[@]}"}"; do
  mk ssh -- sudo rm -rf --one-file-system "'${path}'"
  state="$(mk ssh -- "test -e '${path}' && echo present || echo absent" | tr -d '\r')"
  [ "$state" = absent ] || fail "data directory ${path} still on the node"
  echo "  ${path}: removed, verified absent"
done
# The tenant's directory itself, once empty.
mk ssh -- "sudo rmdir '${BASE}/${NS}' 2>/dev/null || true" >/dev/null
state="$(mk ssh -- "test -e '${BASE}/${NS}' && echo present || echo absent" | tr -d '\r')"
[ "$state" = absent ] || fail "${BASE}/${NS} still on the node (not empty?)"
echo "  ${BASE}/${NS}: verified absent"
echo "volumes of ${NS} purged"
