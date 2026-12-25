#!/usr/bin/env bash
# Removes everything up.sh and check.sh created, on the cluster and in the state folder. Argo CD, the
# bootstrap and other pieces are left as they are. Safe to run when nothing is there.
set -euo pipefail
# shellcheck source=lib.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
require_machine "$ROOT"
# On every way out, also halfway: the fence looks at this piece's Applications again.
CLUSTER=no
closed() { local rc=$?; if [ "$CLUSTER" = yes ]; then fence_close "$FENCE" || [ "$rc" != 0 ] || rc=1; fi; finish "$rc"; }
trap closed EXIT
L=cad.piece=gitops-promotion
if ! kc get nodes >/dev/null 2>&1; then echo "profile cad is not running: nothing to remove on it"; else
  CLUSTER=yes
  step "Applications"
  kc -n argocd delete applicationset -l "$L" --cascade=orphan --ignore-not-found
  # The tenants' data is protected against deletion with the Application, so it is removed below; the
  # finalizer goes first, because a sync that waits for a Job would hold the Application.
  for a in $(kc -n argocd get application -l "$L" -o name); do
    kc -n argocd patch "$a" --type merge -p '{"metadata":{"finalizers":null}}' >/dev/null
    kc -n argocd delete "$a" --wait=true --timeout=60s
  done
  step "tenant namespaces, databases, roles"
  # A hook Job that has not ended keeps a finalizer that only its sync would remove (seen with build 1.7.0).
  for j in $(kc get jobs -A -l app.kubernetes.io/part-of=product -o json | jq -r '.items[] | select(.metadata.namespace | startswith("tenant-gp-")) | select(.metadata.finalizers != null) | "\(.metadata.namespace)/\(.metadata.name)"'); do
    kc -n "${j%/*}" patch job "${j#*/}" --type merge -p '{"metadata":{"finalizers":null}}' >/dev/null
  done
  kc delete namespace -l "$L" --wait=true --timeout=300s
  for r in $(kc -n data get databaserole -l "$L" -o name); do kc -n data patch "$r" --type merge -p '{"spec":{"databaseRoleReclaimPolicy":"delete"}}' >/dev/null; done
  for d in $(kc -n data get databases.postgresql.cnpg.io -l "$L" -o name); do kc -n data patch "$d" --type merge -p '{"spec":{"databaseReclaimPolicy":"delete"}}' >/dev/null; done
  # A statement can outlive its Pod, and a database in use is not dropped (RESULTS.md, G4).
  sql postgres "select pg_terminate_backend(pid) from pg_stat_activity where usename like 'tenant\_gp\_%'" >/dev/null
  kc -n data delete databases.postgresql.cnpg.io -l "$L" --wait=true --timeout=600s
  kc -n data delete databaserole -l "$L" --wait=true --timeout=120s
  kc -n data delete externalsecret,password,role,rolebinding -l "$L"
  step "Argo CD entries and the piece's namespace"
  kc -n argocd delete appproject -l "$L"
  kc -n argocd delete secret -l "$L"
  for k in trigger.gp-on-deployed template.gp-deployed service.webhook.gp-receiver; do
    if kc -n argocd get configmap argocd-notifications-cm -o json | jq -e --arg k "$k" '.data | has($k)' >/dev/null; then
      kc -n argocd patch configmap argocd-notifications-cm --type json -p "[{\"op\":\"remove\",\"path\":\"/data/${k}\"}]" >/dev/null
    fi
  done
  # Only the keys whose user id is one of the piece's.
  for id in $(kc -n argocd get configmap argocd-gpg-keys-cm -o json | jq -r '.data // {} | keys[]'); do
    case "$(kc -n argocd get configmap argocd-gpg-keys-cm -o json | jq -r --arg k "$id" '.data[$k]' | gpg --homedir "$WORK" --batch --no-default-keyring --show-keys --with-colons 2>/dev/null | awk -F: '/^uid:/ {print $10; exit}')" in
      gp-*@example.invalid\>) kc -n argocd patch configmap argocd-gpg-keys-cm --type json -p "[{\"op\":\"remove\",\"path\":\"/data/${id}\"}]" >/dev/null; note "key ${id} removed" ;;
    esac
  done
  kc delete namespace "$NS" --ignore-not-found --wait=true --timeout=180s
  left="$(kc get namespace -o name | grep -E 'tenant-gp-|gitops-promotion' || true)$(kc -n argocd get application,applicationset -l "$L" -o name)$(sql postgres "select datname from pg_database where datname like 'tenant_gp_%' union select rolname from pg_roles where rolname like 'tenant_gp_%'")"
  [ -z "$left" ] || fail "left behind: ${left}"
fi
[ ! -d "$GNUPGHOME" ] || gpgconf --homedir "$GNUPGHOME" --kill all || true
rm -rf "$STATE"
FINISHED=yes
echo "gitops-promotion removed"
