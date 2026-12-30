#!/usr/bin/env bash
# Removes what up.sh, check.sh and failures.sh made. The tenants leave by a purge, so that the provisioning Job
# takes their entries out of OpenBao; if that does not end, their objects are removed and the script says so.
# The bootstrap and other pieces are left as they are. Safe to run when nothing is there.
set -euo pipefail
# shellcheck source=lib.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
require_machine "$ROOT"
# On every way out, also halfway: the fence looks at this piece's Applications again.
CLUSTER=no
closed() { local rc=$?; if [ "$CLUSTER" = yes ]; then fence_close "$FENCE" || [ "$rc" != 0 ] || rc=1; archive_forgotten || [ "$rc" != 0 ] || rc=1; fi; finish "$rc"; }
trap closed EXIT
if ! kc get nodes >/dev/null 2>&1; then echo "profile cad is not running: nothing to remove on it"; else
  CLUSTER=yes
  mark() { kc get namespace rec-store -o json 2>/dev/null | jq -r --arg k "cad.recovery/$1" '.metadata.annotations[$k] // empty' || true; }
  INSTALLED="$(mark installed)" KEY="$(mark gpg-key)"
  TENANTS="$(kc -n argocd get application -l "$L" -o json | jq -r '.items[].metadata.labels["tenant.cad/id"]')"
  # The purge is a sync, which the fence would refuse if an earlier down.sh had closed it already.
  if [ -n "$TENANTS" ] && fence_proofs >/dev/null 2>&1; then fence_open "$FENCE"; fi

  step "purge of the tenants"
  purged() { [ -n "$(kc -n provisioning get jobs -l "tenant.cad/id=$1,tenant.cad/lifecycle=purge,app.kubernetes.io/component=provision" -o json | jq -r '.items[] | select(.status.succeeded == 1) | .metadata.name')" ]; }
  if [ -n "$TENANTS" ] && [ -s "${STATE}/key" ] && kc -n rec-platform get deployment git >/dev/null 2>&1; then
    if healthy rec-data shared; then
      # Kept databases and a release's logins first, or the tenant's role cannot be dropped.
      sql rec-data shared postgres <<<"SELECT format('DROP DATABASE %I WITH (FORCE)', datname) FROM pg_database WHERE datname ~ '^tenant_rec_.*__(damaged|restored)_inc[0-9]+\$' \\gexec"
      for id in $TENANTS; do
        [ "$(kc -n argocd get application "tenant-${id}" -o json | jq -r '[.status.resources[]? | select(.kind == "DatabaseRole")] | length')" != 0 ] || continue
        if [ -n "$(sql rec-data shared postgres <<<"SELECT 1 FROM pg_roles WHERE rolname ~ '^$(db_of "$id")__r_[0-9_]+\$' LIMIT 1")" ]; then
          for r in $(sql rec-data shared postgres <<<"SELECT rolname FROM pg_roles WHERE rolname ~ '^$(db_of "$id")__r_[0-9_]+\$'"); do
            for d in $(tenant_dbs rec-data shared); do sql rec-data shared "$d" <<<"DROP OWNED BY \"${r}\""; done
            sql rec-data shared postgres <<<"DROP ROLE \"${r}\""
          done
        fi
      done
    fi
    sync_clone tenants
    for id in $TENANTS; do rules setField "$(text_json "$(file_of "$id")")" '"lifecycle"' '"purge"' > "${WORK}/p"; cp "${WORK}/p" "$(file_of "$id")"; done
    push tenants "purge the tenants of the proof"
    for id in $TENANTS; do
      if until_ok 300 purged "$id"; then note "${id}: purged, OpenBao too"; else echo "NOT PURGED: ${id}: its entries in OpenBao may stay (tenants/tenant-${id}, key tenant-${id}); $(app_line "$id")" >&2; fi
    done
  fi

  step "Applications"
  kc -n argocd delete applicationset -l "$L" --cascade=orphan --ignore-not-found
  for a in $(kc -n argocd get application -l "$L" -o name); do
    kc -n argocd patch "$a" --type merge -p '{"metadata":{"finalizers":null}}' >/dev/null
    kc -n argocd delete "$a" --wait=true --timeout=60s
  done
  kc -n argocd delete appproject -l "$L" --ignore-not-found
  if [ -n "$KEY" ] && kc -n argocd get configmap argocd-gpg-keys-cm -o json | jq -e --arg k "$KEY" '.data // {} | has($k)' >/dev/null; then
    kc -n argocd patch configmap argocd-gpg-keys-cm --type json -p "[{\"op\":\"remove\",\"path\":\"/data/${KEY}\"}]" >/dev/null; note "key ${KEY} removed"
  fi

  step "servers, namespaces, volumes"
  NAMESPACES="$(kc get namespace -o name | sed -n -E 's#^namespace/((tenant-)?rec-(acme|umbrella|globex|data|copy|store|platform))$#\1#p')"
  for n in $NAMESPACES; do
    case "$n" in rec-store | rec-platform) continue ;; esac
    if kc -n "$n" get databases.postgresql.cnpg.io,databaseroles.postgresql.cnpg.io -o name 2>/dev/null | grep . >/dev/null; then
      kc -n "$n" patch databaseroles.postgresql.cnpg.io --all --type merge -p '{"spec":{"databaseRoleReclaimPolicy":"retain"}}' >/dev/null 2>&1 || true
      # The server goes with them: nothing has to be dropped in it.
      for o in $(kc -n "$n" get databases.postgresql.cnpg.io,databaseroles.postgresql.cnpg.io -o name); do
        kc -n "$n" patch "$o" --type merge -p '{"metadata":{"finalizers":null}}' >/dev/null 2>&1 || true
        kc -n "$n" delete "$o" --ignore-not-found --wait=true --timeout=60s >/dev/null
      done
    fi
    kc -n "$n" delete clusters.postgresql.cnpg.io --all --wait=true --timeout=180s
  done
  for id in rec-acme rec-umbrella rec-globex; do kc -n provisioning delete job -l "tenant.cad/id=${id}" --ignore-not-found; done
  kc -n provisioning delete secret "$REC_CA" --ignore-not-found
  for n in $NAMESPACES; do [ "$n" = rec-store ] || kc delete namespace "$n" --wait=true --timeout=300s; done
  for pv in $(kc get pv -o json | jq -r '.items[] | select((.spec.claimRef.namespace // "") | test("^(tenant-)?rec-(acme|umbrella|globex|data|copy)$")) | .metadata.name'); do
    kc patch pv "$pv" --type merge -p '{"spec":{"persistentVolumeReclaimPolicy":"Delete"}}' >/dev/null
  done

  step "plugin and cert-manager, if up.sh installed them"
  # The same files that up.sh applied, by the digests in versions.sh.
  remove() { # remove <url> <sha256>
    curl -fsSL --retry 3 -o "${WORK}/m.yaml" "$1"
    [ "$(shasum -a 256 "${WORK}/m.yaml" | cut -d' ' -f1)" = "$2" ] || fail "$1 is not the file with SHA-256 $2"
    kc delete -f "${WORK}/m.yaml" --ignore-not-found --wait=true --timeout=180s >/dev/null
  }
  case "$INSTALLED" in *plugin*) remove "$BARMAN_PLUGIN_URL" "$BARMAN_PLUGIN_SHA256"
    kc -n cnpg-system delete secret barman-cloud-client-tls barman-cloud-server-tls --ignore-not-found; note "plugin removed" ;; esac
  case "$INSTALLED" in *cert-manager*) remove "$CERT_MANAGER_URL" "$CERT_MANAGER_SHA256"
    kc -n kube-system delete lease cert-manager-cainjector-leader-election cert-manager-controller --ignore-not-found; note "cert-manager removed" ;; esac

  step "images that this piece brought"
  kc -n rec-store get configmap images-before -o json 2>/dev/null | jq -r '.data.list' > "${WORK}/before" || true
  if kc get namespace rec-store >/dev/null 2>&1; then kc delete namespace rec-store --wait=true --timeout=300s; fi
  if [ -s "${WORK}/before" ]; then
    for i in "$RUSTFS_IMAGE" "$BARMAN_SIDECAR_IMAGE" "ghcr.io/cloudnative-pg/plugin-barman-cloud:${BARMAN_PLUGIN_VERSION}" quay.io/jetstack/cert-manager-{controller,cainjector,webhook}:"${CERT_MANAGER_VERSION}"; do
      if grep -F -- "$i" "${WORK}/before" >/dev/null; then note "${i} was there before: kept"
      elif mk ssh -- sudo crictl rmi "$i" </dev/null >/dev/null 2>&1; then note "${i} removed"
      else note "${i}: not there, or in use"; fi
    done
  fi
  left="$(kc get namespace -o name | grep -E '/(tenant-)?rec-(acme|umbrella|globex|data|copy|store|platform)$' || true)$(kc -n argocd get application,applicationset,appproject -l "$L" -o name)"
  [ -z "$left" ] || fail "left behind: ${left}"
  note "free disk in the node: $(free_mb) MB"
fi
[ ! -d "$GNUPGHOME" ] || gpgconf --homedir "$GNUPGHOME" --kill all || true
rm -rf "${STATE:?}"
FINISHED=yes
echo "tenant-recovery removed"
