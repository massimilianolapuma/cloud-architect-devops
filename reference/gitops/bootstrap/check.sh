#!/usr/bin/env bash
# Assertions on the bootstrap that up.sh brought up (plan Task 10, Step 4), and the
# memory of node and machine after it (PC18). Exits 1 on the first failed assertion.
# Read-only, apart from short-lived port-forwards and the probes of B9 (a branch of tenants.git and an
# Application) and B12 (two Applications that Argo CD does not reconcile), removed before each ends.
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
mk status >/dev/null 2>&1 || setup_fail "minikube profile ${PROFILE} is not running: run task controlplane:up"

N=0
pass() { N=$((N + 1)); echo "PASS B${N}: $*"; }
expect_eq() { [ "$1" = "$2" ] || fail "$3: expected '$2', got '$1'"; }

NAMESPACES="argocd cnpg-system external-secrets openbao gitops control-plane data provisioning"

step "B1 every component is up with one replica"
for ns in argocd cnpg-system external-secrets gitops control-plane; do
  while read -r kind name replicas ready; do
    [ -n "$kind" ] || continue
    expect_eq "$replicas" "1" "${ns}/${kind}/${name} replicas"
    expect_eq "${ready:-0}" "1" "${ns}/${kind}/${name} ready replicas"
    echo "  ${ns}/${kind}/${name}: 1/1"
  done < <(kc -n "$ns" get deployments,statefulsets -o json \
    | jq -r '.items[] | "\(.kind) \(.metadata.name) \(.spec.replicas) \(.status.readyReplicas // 0)"')
done
expect_eq "$(kc -n openbao get pod openbao-0 -o jsonpath='{.status.containerStatuses[0].ready}')" "true" "openbao-0 ready"
for c in "control-plane registry" "openbao openbao-db" "data shared"; do
  read -r ns name <<<"$c"
  expect_eq "$(kc -n "$ns" get clusters.postgresql.cnpg.io "$name" -o jsonpath='{.status.phase}')" "Cluster in healthy state" "cluster ${ns}/${name}"
  expect_eq "$(kc -n "$ns" get clusters.postgresql.cnpg.io "$name" -o jsonpath='{.status.readyInstances}')" "1" "cluster ${ns}/${name} ready instances"
  echo "  CloudNativePG cluster ${ns}/${name}: healthy, 1 instance"
done
pass "Argo CD, CloudNativePG (operator, registry, openbao-db, shared), OpenBao, External Secrets, git server, chart registry and tenant-manager ready, one replica each"

step "B2 every running container declares CPU and memory requests and limits"
missing="$(for ns in $NAMESPACES; do kc -n "$ns" get pods -o json; done | jq -r '
  .items[] | select(.status.phase == "Running") | .metadata.namespace as $ns | .metadata.name as $p
  | (.spec.initContainers // []) + .spec.containers | .[]
  | select((.resources.requests.cpu // "") == "" or (.resources.requests.memory // "") == ""
           or (.resources.limits.cpu // "") == "" or (.resources.limits.memory // "") == "")
  | "\($ns)/\($p)/\(.name)"')"
[ -z "$missing" ] || fail "containers without requests or limits: ${missing}"
pass "requests and limits on every container of the running pods in: ${NAMESPACES}"

step "B3 pinned versions are the ones running"
img() { kc -n "$1" get "$2" -o jsonpath="{.spec.template.spec.containers[0].image}"; }
argocd_img="$(img argocd deployment/argocd-server)"
case "$argocd_img" in *":${ARGOCD_VERSION}") ;; *) fail "Argo CD image ${argocd_img}, expected tag ${ARGOCD_VERSION}" ;; esac
cnpg_img="$(img cnpg-system deployment/cnpg-cloudnative-pg)"
case "$cnpg_img" in *":${CNPG_VERSION#v}") ;; *) fail "CloudNativePG image ${cnpg_img}, expected ${CNPG_VERSION#v}" ;; esac
eso_img="$(img external-secrets deployment/external-secrets)"
case "$eso_img" in *":${ESO_VERSION}") ;; *) fail "External Secrets image ${eso_img}, expected ${ESO_VERSION}" ;; esac
bao_img="$(img openbao statefulset/openbao)"
case "$bao_img" in *":${OPENBAO_VERSION#v}") ;; *) fail "OpenBao image ${bao_img}, expected ${OPENBAO_VERSION#v}" ;; esac
for c in "control-plane registry" "openbao openbao-db" "data shared"; do
  read -r ns name <<<"$c"
  expect_eq "$(kc -n "$ns" get clusters.postgresql.cnpg.io "$name" -o jsonpath='{.spec.imageName}')" "$PG_IMAGE" "PostgreSQL image of ${ns}/${name}"
done
expect_eq "$(img gitops deployment/registry)" "$REGISTRY_IMAGE" "chart registry image"
pg_version="$(kc -n data exec shared-1 -c postgres -- psql -tAc 'SHOW server_version')"
echo "  Argo CD ${argocd_img}"
echo "  CloudNativePG ${cnpg_img}"
echo "  External Secrets ${eso_img}"
echo "  OpenBao ${bao_img}"
echo "  PostgreSQL ${PG_IMAGE} (server_version ${pg_version})"
pass "images match versions.sh"

step "B4 OpenBao is initialised, unsealed, not in dev mode, on PostgreSQL; its key material is in no Secret"
bao_forward svc/openbao
B_BAO="$BAO" # B14 uses it again after other port-forwards
status="$(bao_curl -fsS "${B_BAO}/v1/sys/seal-status")"
expect_eq "$(printf '%s' "$status" | jq -r .initialized)" "true" "OpenBao initialized"
expect_eq "$(printf '%s' "$status" | jq -r .sealed)" "false" "OpenBao sealed"
expect_eq "$(printf '%s' "$status" | jq -r .storage_type)" "postgresql" "OpenBao storage"
args="$(kc -n openbao get pod openbao-0 -o json | jq -r '[.spec.containers[0].command, .spec.containers[0].args] | flatten | map(select(. != null)) | join(" ")')"
case "$args" in *-dev*) fail "OpenBao runs with a -dev flag: ${args}" ;; esac
KEYS="$(bao_keys)"
SEAL="$(cat "${KEYS}/seal")"
expect_eq "$(printf '%s' "$status" | jq -r .type)" "$([ "$SEAL" = static ] && echo static || echo shamir)" "how OpenBao is opened"
expect_eq "$(kc -n openbao get configmap openbao-config -o json | jq '[.data[] | contains("127.0.0.1:8210")] | any')" "false" "the listener for a new root token"
# The key and the shares against every value of every Secret, inside jq: nothing is printed. The control is a
# value that is in a Secret.
in_secrets() { kc get secrets -A -o json | jq --rawfile v /dev/fd/3 '($v | rtrimstr("\n")) as $v | [.items[].data // {} | .[] | (. == $v) or (@base64d | contains($v))] | any'; }
expect_eq "$(in_secrets 3< <(secret_field control-plane tenant-manager-gpg fingerprint))" "true" "control: a value that is in a Secret is found"
if [ "$SEAL" = static ]; then expect_eq "$(in_secrets 3< <(base64 < "${KEYS}/seal.key" | tr -d '\n'))" "false" "the static key in a Secret"; fi
for n in 0 1 2; do expect_eq "$(in_secrets 3< <(jq -r ".[$n]" "${KEYS}/shares.json"))" "false" "share $((n + 1)) in a Secret"; done
expect_eq "$(stat -f '%Lp' "$KEYS" 2>/dev/null || stat -c '%a' "$KEYS")" "700" "rights of the folder of keys"
echo "  version $(printf '%s' "$status" | jq -r .version), storage $(printf '%s' "$status" | jq -r .storage_type), opened by: ${SEAL}"
pass "OpenBao initialised and unsealed (${SEAL}), not dev mode, on PostgreSQL; its key and its shares are in no Secret"

step "B5 OpenBao: the provisioner logs in with its service account and touches credentials and keys of tenants only"
jwt="$(kc -n provisioning create token provisioner --duration=10m)"
token="$(printf '{"role":"provisioner","jwt":"%s"}' "$jwt" | bao_curl -fsS -X POST --data-binary @- \
  "${B_BAO}/v1/auth/kubernetes/login" | jq -r .auth.client_token)"
unset jwt
cap() { # cap <path>: the provisioner's capabilities on a path
  printf '{"paths":["%s"]}' "$1" | bao_curl -fsS -X POST -H @<(printf 'X-Vault-Token: %s\n' "$token") --data-binary @- \
    "${B_BAO}/v1/sys/capabilities-self" | jq -r --arg p "$1" '.[$p] | sort | join(",")'
}
expect_eq "$(cap sys/policies/acl/tenant-acme)" "deny" "provisioner on a policy named after a tenant"
expect_eq "$(cap auth/kubernetes/role/tenant-acme)" "deny" "provisioner on a role named after a tenant"
for entry in db logins; do
  expect_eq "$(cap "secret/data/tenants/tenant-acme/${entry}")" "create,read,update" "provisioner on the entry ${entry} of a tenant"
  expect_eq "$(cap "secret/metadata/tenants/tenant-acme/${entry}")" "delete,read" "provisioner on the end of the entry ${entry}"
done
expect_eq "$(cap secret/data/tenants/tenant-acme/logins/x) $(cap secret/data/tenants/logins) $(cap secret/delete/tenants/tenant-acme/logins)" "deny deny deny" "provisioner beside the entry logins"
expect_eq "$(cap secret/data/tenants/tenant-acme/x)" "deny" "provisioner on another entry of a tenant"
expect_eq "$(cap secret/data/moves/tenant-acme)" "create,read" "provisioner on the entry of a stop"
expect_eq "$(cap secret/metadata/moves/tenant-acme)" "delete,read" "provisioner on the end of that entry"
expect_eq "$(cap auth/kubernetes/role/tenant-move)" "deny" "provisioner on the role of the moves"
expect_eq "$(cap sys/policies/acl/provisioner)" "deny" "provisioner on its own policy"
expect_eq "$(cap sys/mounts/secret)" "deny" "provisioner on mounts"
expect_eq "$(cap secret/data/platform/x)" "deny" "provisioner outside tenants/"
unset token
pass "kubernetes auth works; the provisioner writes credentials and keys of tenants, no policy and no role"

step "B6 Argo CD: both AppProjects verify each repository of files in mode strict, with its own keys, and name the account that writes"
fpr_of() { secret_field "$1" "$2" fingerprint; }
SERVICE_FPR="$(fpr_of control-plane tenant-manager-gpg)"; WRITER_FPR="$(fpr_of gitops release-writer-gpg)"
WRITER_PROD_FPR="$(fpr_of gitops release-writer-prod-gpg)"; EMERGENCY_FPR="$(fpr_of gitops release-emergency-gpg)"
policy() { # policy <repository>: mode and keys
  printf '%s' "$proj" | jq -r --arg u "http://git.gitops.svc.cluster.local.:8080/git/$1.git" \
    '[.spec.sourceIntegrity.git.policies[] | select(.repos | map(.url) | index($u))] | map("\(.gpg.mode) \(.gpg.keys | join(","))") | join(";")'
}
for p in "tenants * argocd:argocd-application-controller tenant-*,data,provisioning" "products tenant-* product-deployer tenant-*"; do
  read -r name where account destinations <<<"$p"
  proj="$(kc -n argocd get appproject "$name" -o json)"
  expect_eq "$(policy tenants)" "strict ${SERVICE_FPR: -16}" "${name}: policy of tenants.git"
  if [ "$name" = products ]; then
    expect_eq "$(policy releases)" "strict ${WRITER_FPR: -16},${EMERGENCY_FPR: -16}" "${name}: policy of releases.git"
    expect_eq "$(policy releases-prod)" "strict ${WRITER_PROD_FPR: -16},${EMERGENCY_FPR: -16}" "${name}: policy of releases-prod.git"
  else
    expect_eq "$(printf '%s' "$proj" | jq -r '[.spec.sourceRepos[] | sub(".*/"; "")] | sort | join(",")')" "platform.git,tenants.git" "${name}: repositories, none of a product"
    expect_eq "$(printf '%s' "$proj" | jq -r '[.spec.namespaceResourceWhitelist[].kind | select(. == "ConfigMap" or . == "Deployment" or . == "Service" or . == "CronJob")] | length')" "0" "${name}: kinds that only a product has"
  fi
  expect_eq "$(printf '%s' "$proj" | jq -r '[.spec.destinations[].namespace] | join(",")')" "$destinations" "${name}: destinations"
  expect_eq "$(printf '%s' "$proj" | jq -r '[.spec.destinationServiceAccounts[] | "\(.server) \(.namespace) \(.defaultServiceAccount)"] | join(",")')" "https://kubernetes.default.svc ${where} ${account}" "${name}: whom Argo CD writes as"
done
# A project without an entry does not sync, and its deletions run with the controller's rights: none may be without.
expect_eq "$(kc -n argocd get configmap argocd-cm -o json | jq -r '.data | "\(.["application.sync.impersonation.enabled"]) \(.["application.sync.impersonation.enforced"])"')" "true true" "impersonation: enabled, enforced"
expect_eq "$(kc -n argocd get appprojects -o json | jq -r '[.items[] | select((.spec.destinations // []) != [] and (.spec.destinationServiceAccounts // []) == []) | .metadata.name | select(. != "default")] | join(" ")')" "" "projects that name no account"
keyring="$(kc -n argocd exec deploy/argocd-repo-server -c repo-server -- sh -c 'GNUPGHOME=/app/config/gpg/keys gpg --batch --with-colons --list-keys' 2>/dev/null | awk -F: '/^fpr:/ { print $10 }')"
for fpr in "$SERVICE_FPR" "$WRITER_FPR" "$WRITER_PROD_FPR" "$EMERGENCY_FPR"; do
  kc -n argocd get configmap argocd-gpg-keys-cm -o json | jq -e --arg k "${fpr: -16}" '.data | has($k)' >/dev/null || fail "argocd-gpg-keys-cm has no key ${fpr: -16}"
  expect_eq "$(grep -ci "$fpr" <<<"$keyring" || true)" "1" "key ${fpr: -16} in the repo-server keyring"
done
pass "AppProjects tenants and products: strict on tenants.git with the service's key, on each release repository with its writer's key and the emergency key; the four keys in argocd-gpg-keys-cm and in the repo-server keyring; argocd not a destination; impersonation enforced, products written as product-deployer of the tenant's namespace"

step "B7 ApplicationSets: two for the platform's part, two for the products: fixed projects, the Merge, the placeholder, retries with the newest commit"
service_env() { kc -n control-plane get deployment tenant-manager -o json | jq -r --arg n "$1" '.spec.template.spec.containers[0].env[] | select(.name == $n) | .value'; }
PLACEHOLDER="$(service_env Observer__PlaceholderChart)"
[ -n "$PLACEHOLDER" ] || fail "tenant-manager does not know the placeholder: it would refuse every tier change"
expect_eq "$(service_env Observer__ProductsProject)" "products" "tenant-manager: the project of the products"
expect_eq "$(service_env Logins__Enabled)" "true" "tenant-manager: lists of logins are taken, because this hub has the final layout" # added on 2026-12-27, NOT RUN YET
expect_eq "$(service_env Observer__CloseSettleSeconds)" "60" "tenant-manager: how late a comparison has to be"
for set in "nonprod releases dev,test,preprod" "prod releases-prod prod"; do
  read -r part repo envs <<<"$set"
  for name in "tenants-${part}" "products-${part}"; do
    appset="$(kc -n argocd get applicationset "$name" -o json)"
    q() { printf '%s' "$appset" | jq -r "$1"; }
    expect_eq "$(q '.spec.template.spec.project')" "${name%%-*}" "${name}: project"
    expect_eq "$(q '.spec.generators[0].selector.matchExpressions[0].values | join(",")')" "$envs" "${name}: environments"
    expect_eq "$(q '.spec.template.spec.syncPolicy.retry.refresh')" "true" "${name}: retry.refresh"
    expect_eq "$(q '.spec.template.metadata.finalizers | join(",")')" "resources-finalizer.argocd.argoproj.io" "${name}: finalizer"
    echo "  ${name}: condition ErrorOccurred: $(q '[.status.conditions[]? | select(.type == "ErrorOccurred") | "\(.status): \(.message)"] | join("; ")' | cut -c1-300)"
    case "$name" in
      tenants-*)
        expect_eq "$(q '[.spec.generators[] | "\(.git.repoURL | sub(".*/"; "")) \(.git.requeueAfterSeconds)"] | join(",")')" "tenants.git 30" "${name}: generator"
        expect_eq "$(q '[.spec.template.spec.sources[].repoURL | sub(".*/"; "")] | join(",")')" "platform.git,tenants.git" "${name}: sources" ;;
      *)
        expect_eq "$(q '.spec.generators[0].merge.mergeKeys | join(",")')" "env,id,generation" "${name}: merge keys"
        expect_eq "$(q '[.spec.generators[0].merge.generators[].git | "\(.repoURL | sub(".*/"; "")) \(.requeueAfterSeconds)"] | join(",")')" "tenants.git 30,${repo}.git 30" "${name}: generators"
        expect_eq "$(q '.spec.template.spec.syncPolicy.automated.allowEmpty')" "true" "${name}: allowEmpty"
        expect_eq "$(q '.spec.template.spec.sources[0].targetRevision')" "{{ dig \"release\" \"chart\" \"${PLACEHOLDER}\" . }}" "${name}: product chart" ;;
    esac
  done
done
pf_start gitops svc/registry 5000
expect_eq "$(curl -s -o /dev/null -w '%{http_code}' -H 'Accept: application/vnd.oci.image.manifest.v1+json' "http://127.0.0.1:${PF_PORT}/v2/charts/product/manifests/${PLACEHOLDER}")" "200" "placeholder chart in the registry"
echo "  Applications: $(kc -n argocd get applications -o name | wc -l | tr -d ' ')"
pass "two ApplicationSets in project tenants, two in project products, the placeholder that tenant-manager knows and the registry holds (their condition is recorded, not asserted: the tenants repository starts empty)"

step "B8 git server: anonymous read, one writer per repository"
pf_start gitops svc/git 8080
git_url="http://127.0.0.1:${PF_PORT}/git"
platform_head="$(git ls-remote "${git_url}/platform.git" refs/heads/main | cut -c1-12)"
[ -n "$platform_head" ] || fail "platform.git has no main branch"
tenants_refs="$(git ls-remote "${git_url}/tenants.git" | wc -l | tr -d ' ')"
USERS="$(secret_field gitops git-server-users users)"
basic() { printf '%s:%s' "$1" "$(sed -n "s/^$1://p" <<<"$USERS")" | base64 | tr -d '\n'; } # basic <user>: its credential, for a header
push_code() { # push_code <repository> [user]: the answer to the start of a push
  if [ -z "${2:-}" ]; then curl -s -o /dev/null -w '%{http_code}' "${git_url}/$1.git/info/refs?service=git-receive-pack"
  else curl -s -o /dev/null -w '%{http_code}' -H @<(printf 'Authorization: Basic %s\n' "$(basic "$2")") "${git_url}/$1.git/info/refs?service=git-receive-pack"; fi
}
for w in "platform platform" "tenants tenant-manager" "releases release-writer" "releases-prod release-writer-prod"; do
  read -r repo writer <<<"$w"
  expect_eq "$(push_code "$repo")" "401" "anonymous push to ${repo}.git"
  for user in platform tenant-manager release-writer release-writer-prod; do
    if [ "$user" = "$writer" ]; then want=200; else want=401; fi
    expect_eq "$(push_code "$repo" "$user")" "$want" "push to ${repo}.git as ${user}"
  done
done
echo "  platform.git main ${platform_head}; tenants.git refs: ${tenants_refs}"
pass "reads anonymous; each of the four repositories takes pushes from its own writer and from nobody else"

step "B9 source integrity is enforced on tenants.git: an unsigned commit is refused"
# An unsigned commit on a throwaway branch that neither tenant-manager (main only) nor the
# ApplicationSet (main only) reads, and an Application of project tenants pointing at it,
# never synced. Without a matching policy Argo CD would compare it silently; with mode
# strict it must refuse it. Both are removed afterwards.
probe="${WORK}/probe"
mkdir -p "${probe}/probe"
printf 'apiVersion: v1\nkind: ResourceQuota\nmetadata:\n  name: probe\nspec:\n  hard:\n    pods: "1"\n' > "${probe}/probe/quota.yaml"
git -C "$probe" init --quiet -b integrity-probe
git -C "$probe" -c user.name=probe -c user.email=probe@cad.local add .
git -C "$probe" -c user.name=probe -c user.email=probe@cad.local -c commit.gpgsign=false commit --quiet -m "integrity probe (unsigned)"
tm_auth="$(printf 'tenant-manager:%s' "$(secret_field gitops git-server-users users | sed -n 's/^tenant-manager://p')" | base64 | tr -d '\n')"
push_probe() { GIT_CONFIG_COUNT=1 GIT_CONFIG_KEY_0=http.extraHeader GIT_CONFIG_VALUE_0="Authorization: Basic ${tm_auth}" git -C "$probe" push --quiet "${git_url}/tenants.git" "$@"; }
remove_probe() {
  kc -n argocd delete application integrity-probe --ignore-not-found >/dev/null 2>&1 || true
  push_probe --delete integrity-probe >/dev/null 2>&1 || true
}
push_probe integrity-probe
printf 'apiVersion: argoproj.io/v1alpha1\nkind: Application\nmetadata: {name: integrity-probe, namespace: argocd}\nspec:\n  project: tenants\n  source: {repoURL: "http://git.gitops.svc.cluster.local.:8080/git/tenants.git", targetRevision: integrity-probe, path: probe}\n  destination: {server: "https://kubernetes.default.svc", namespace: tenant-integrity-probe}\n' \
  | kc apply -f - >/dev/null
probe_msg=""
for _ in $(seq 1 40); do
  probe_msg="$(kc -n argocd get application integrity-probe -o json | jq -r '[.status.conditions[]? | select(.type == "ComparisonError") | .message] | join(" ")')"
  [ -n "$probe_msg" ] && break
  sleep 3
done
probe_sync="$(kc -n argocd get application integrity-probe -o jsonpath='{.status.sync.status}')"
remove_probe
unset tm_auth
echo "  ComparisonError: ${probe_msg:-none}"
echo "  sync status: ${probe_sync}"
[ -n "$probe_msg" ] || fail "an unsigned commit of tenants.git was compared without a source integrity error"
case "$probe_msg" in *[Ss]ignature*|*[Ii]ntegrity*|*GPG*|*gpg*|*signed*) ;; *) fail "unexpected ComparisonError: ${probe_msg}" ;; esac
[ -z "$(git ls-remote "${git_url}/tenants.git" refs/heads/integrity-probe)" ] || fail "probe branch not removed"
pass "an unsigned commit of tenants.git is refused by source integrity; probe branch and Application removed"

step "B10 every platform cluster: CONNECT revoked from PUBLIC on every non-tenant database"
for c in "data shared-1" "control-plane registry-1" "openbao openbao-db-1"; do
  read -r ns pod <<<"$c"
  open="$(kc -n "$ns" exec "$pod" -c postgres -- psql -tAc "SELECT string_agg(datname, ',') FROM pg_database d
    WHERE datallowconn AND EXISTS (SELECT 1 FROM aclexplode(COALESCE(d.datacl, acldefault('d', d.datdba))) a
    WHERE a.grantee = 0 AND a.privilege_type = 'CONNECT')")"
  expect_eq "$open" "" "databases open to PUBLIC on ${ns}/${pod}"
  echo "  ${ns}/${pod}: no database grants CONNECT to PUBLIC ($(kc -n "$ns" exec "$pod" -c postgres -- psql -tAc "SELECT string_agg(datname, ',' ORDER BY datname) FROM pg_database WHERE datallowconn"))"
done
pass "REVOKE CONNECT ... FROM PUBLIC holds on postgres, template1 and the initdb database of the three clusters"

step "B11 StorageClasses tenant-data-retain and move-files"
sc="$(kc get storageclass tenant-data-retain -o json)"
default_provisioner="$(kc get storageclass -o json | jq -r '.items[] | select(.metadata.annotations["storageclass.kubernetes.io/is-default-class"] == "true") | "\(.provisioner) \(.volumeBindingMode)"' | head -n1)"
expect_eq "$(printf '%s' "$sc" | jq -r .reclaimPolicy)" "Retain" "reclaimPolicy"
expect_eq "$(printf '%s' "$sc" | jq -r '"\(.provisioner) \(.volumeBindingMode)"')" "$default_provisioner" "provisioner and binding"
expect_eq "$(kc get storageclass move-files -o json | jq -r '"\(.reclaimPolicy) \(.provisioner) \(.volumeBindingMode)"')" "Delete ${default_provisioner}" "move-files"
pass "tenant-data-retain keeps a volume, move-files deletes it; both as the default StorageClass: ${default_provisioner}"

step "B12 tenant-manager answers, refuses a request without a token, and on Argo CD may read and start a sync, nothing else"
pf_start control-plane svc/tenant-manager 80
expect_eq "$(curl -s -o /dev/null -w '%{http_code}' "http://127.0.0.1:${PF_PORT}/tenants")" "401" "GET /tenants without a token"
sa="system:serviceaccount:control-plane:tenant-manager"
may() { kc auth can-i "$@" -n argocd --as "$sa" 2>/dev/null || true; }
for verb in get list watch patch; do expect_eq "$(may "$verb" applications.argoproj.io)" "yes" "${verb} applications"; done
for verb in create update delete; do expect_eq "$(may "$verb" applications.argoproj.io)" "no" "${verb} applications"; done
for p in tenants products; do expect_eq "$(may get "appprojects.argoproj.io/${p}")" "yes" "get AppProject ${p}"; done
expect_eq "$(may get appprojects.argoproj.io/default)" "no" "get another AppProject"
for verb in list update patch; do expect_eq "$(may "$verb" appprojects.argoproj.io)" "no" "${verb} appprojects"; done
expect_eq "$(may get secrets)" "no" "get secrets in argocd"
# RBAC cannot narrow `patch`; the admission policy does. Tried on an Application that Argo CD leaves alone
# (skip-reconcile), as the service, without writing anything (--dry-run=server runs admission).
remove_policy_probe() { kc -n argocd delete application policy-probe policy-probe-product --ignore-not-found >/dev/null 2>&1 || true; }
trap 'remove_policy_probe; cleanup' EXIT
kc apply -f - >/dev/null <<'EOF_PROBE'
apiVersion: argoproj.io/v1alpha1
kind: Application
metadata: {name: policy-probe, namespace: argocd, annotations: {argocd.argoproj.io/skip-reconcile: "true"}}
spec:
  project: tenants
  sources:
    - {repoURL: "http://git.gitops.svc.cluster.local.:8080/git/platform.git", targetRevision: main, path: charts/tenant}
    - {repoURL: "http://git.gitops.svc.cluster.local.:8080/git/tenants.git", targetRevision: main, ref: tenants}
  destination: {name: in-cluster, namespace: tenant-policy-probe}
  syncPolicy: {syncOptions: [RespectIgnoreDifferences=true]}
status: {sync: {status: OutOfSync, revisions: [aaaa, bbbb]}}
EOF_PROBE
# The same in the project of the products, and as a control in one that is not the service's.
kc -n argocd get application policy-probe -o json | jq '{apiVersion, kind, metadata: {name: "policy-probe-product", namespace: "argocd", annotations: {"argocd.argoproj.io/skip-reconcile": "true"}}, spec: (.spec | .project = "products"), status: {sync: {status: "OutOfSync", revisions: ["aaaa", "bbbb"]}}}' | kc apply -f - >/dev/null
PROBE=policy-probe
as_service() { kc -n argocd patch application "$PROBE" --type merge --as "$sa" --dry-run=server -p "$1" 2>&1; }
good='{"operation":{"initiatedBy":{"username":"tenant-manager"},"info":[{"name":"Reason","value":"probe"}],"sync":{"prune":true,"revisions":["aaaa","bbbb"],"syncOptions":["RespectIgnoreDifferences=true"]}}}'
# A policy takes a moment to be in force after its installation.
label_refused() { ! as_service '{"metadata":{"labels":{"probe":"x"}}}'; }
wait_for 60 "the admission policy" label_refused || fail "the admission policy does not refuse a label"
out="$(as_service "$good")" || fail "the service may not start a sync: ${out}"
PROBE=policy-probe-product; out="$(as_service "$good")" || fail "the service may not start a sync of a product: ${out}"
kc -n argocd patch application policy-probe-product --type merge -p '{"spec":{"project":"default"}}' >/dev/null
if out="$(as_service "$good")"; then fail "the service may start a sync in another project"; fi
case "$out" in *"in projects tenants and products only"*) echo "  refused: a sync in another project" ;; *) fail "a sync in another project was refused for another reason: ${out}" ;; esac
PROBE=policy-probe
refused_patch() { # refused_patch <what> <jq change of the good patch>
  if out="$(as_service "$(jq -c "$2" <<<"$good")")"; then fail "the service may ${1}"; fi
  case "$out" in *tenant-manager*) echo "  refused: ${1}" ;; *) fail "${1} was refused for another reason: ${out}" ;; esac
}
refused_patch "change the project" '.spec.project = "default"'
refused_patch "change the sources" '.spec.sources = [{"repoURL": "http://elsewhere.example/x.git", "path": "."}]'
refused_patch "change the sources without a sync" 'del(.operation) | .spec.sources = [{"repoURL": "http://elsewhere.example/x.git", "path": "."}]'
refused_patch "change the status" '.status.sync.status = "Synced"'
refused_patch "add an annotation" '.metadata.annotations.probe = "x"'
refused_patch "sync other revisions" '.operation.sync.revisions = ["aaaa", "cccc"]'
refused_patch "sync manifests of its own" '.operation.sync.manifests = ["kind: ConfigMap"]'
refused_patch "sync sources of its own" '.operation.sync.sources = [{"repoURL": "http://elsewhere.example/x.git", "path": "."}]'
refused_patch "start a sync as if Argo CD had" '.operation.initiatedBy.automated = true'
expect_eq "$(kc -n argocd get application policy-probe -o json | jq -r '.operation // "none"')" "none" "operation on the probe Application"
remove_policy_probe
trap cleanup EXIT
pass "tenant-manager: 401 without a token; on Applications read and the start of a sync of the compared revisions, in the projects tenants and products only; nine other patches refused by the admission policy; two AppProjects to read; nothing else in argocd"

step "B13 memory after the bootstrap (recorded, not asserted)"
kc get node "$PROFILE" -o json | jq -r '"  node capacity memory: \(.status.capacity.memory), allocatable: \(.status.allocatable.memory)"'
kc describe node "$PROFILE" | sed -n '/Allocated resources:/,/Events:/p' | sed '/Events:/d;s/^/  /'
requests="$(kc get pods -A -o json | jq '[.items[] | select(.status.phase == "Running" or .status.phase == "Pending")
  | .spec.containers[] | .resources.requests.memory // "0"] | map(
    if test("Gi$") then (.[:-2] | tonumber * 1024) elif test("Mi$") then (.[:-2] | tonumber)
    elif test("Ki$") then (.[:-2] | tonumber / 1024) else (tonumber / 1048576) end) | add | floor')"
echo "  sum of memory requests of running pods (all namespaces): ${requests} MiB"
echo "  minikube node container (podman stats):"
podman --connection "$MACHINE" stats --no-stream --format '  {{.Name}} {{.MemUsage}}' "$PROFILE" || true
echo "  machine ${MACHINE} (free -m):"
podman machine ssh "$MACHINE" free -m | sed 's/^/  /' || true
pass "memory recorded"

step "B14 OpenBao: operator-access-admin holds only run-time paths of oa- objects; the provisioner none"
# B5's style, plus real write attempts: each refusal is the HTTP status of a request that would
# widen the role's reach, and each has a positive control of the same kind.
login() { # login <namespace> <service account> <role>: an OpenBao token for that identity
  local jwt t
  jwt="$(kc -n "$1" create token "$2" --duration=10m)"
  t="$(printf '{"role":"%s","jwt":"%s"}' "$3" "$jwt" | bao_curl -fsS -X POST --data-binary @- \
    "${B_BAO}/v1/auth/kubernetes/login" | jq -r .auth.client_token)"
  printf '%s' "$t"
}
cap_of() { # cap_of <token> <path>
  printf '{"paths":["%s"]}' "$2" | bao_curl -fsS -X POST -H @<(printf 'X-Vault-Token: %s\n' "$1") --data-binary @- \
    "${B_BAO}/v1/sys/capabilities-self" | jq -r --arg p "$2" '.[$p] | sort | join(",")'
}
write_code() { # write_code <token> <method> <path>, JSON body on stdin: the HTTP status
  bao_curl -s -o /dev/null -w '%{http_code}' -X "$2" -H @<(printf 'X-Vault-Token: %s\n' "$1") --data-binary @- \
    "${B_BAO}/v1/$3"
}
kc -n operator-access get serviceaccount operator-access-admin >/dev/null \
  || fail "service account operator-access/operator-access-admin is missing"
oa_token="$(login operator-access operator-access-admin operator-access-admin)"
[ -n "$oa_token" ] && [ "$oa_token" != "null" ] || fail "operator-access-admin cannot log in"
# Positive controls: what the role is for.
expect_eq "$(cap_of "$oa_token" oa-db/roles/oa-a-l1)" "create,delete,list,read,update" "operator-access-admin on a database role"
expect_eq "$(cap_of "$oa_token" oa-db/config/oa-a)" "create,delete,list,read,update" "operator-access-admin on a database connection"
expect_eq "$(cap_of "$oa_token" oa-k8s/roles/oa-a-l1)" "create,delete,list,read,update" "operator-access-admin on a Kubernetes role"
expect_eq "$(cap_of "$oa_token" sys/policies/acl/oa-req-oa-a)" "read" "operator-access-admin on an oa- policy"
expect_eq "$(printf '{"password":"%s"}' "$(gen_secret)" | write_code "$oa_token" POST auth/oa-userpass/users/oa-outsider/password)" "204" \
  "operator-access-admin sets a user's password"
# Refused writes, each one an attempt to widen the reach.
expect_eq "$(printf '{"policy":"path \\"*\\" { capabilities = [\\"read\\"] }"}' | write_code "$oa_token" PUT sys/policies/acl/oa-x)" "403" \
  "operator-access-admin writes a new policy oa-x"
expect_eq "$(printf '{"policy":"path \\"*\\" { capabilities = [\\"read\\"] }"}' | write_code "$oa_token" PUT sys/policies/acl/oa-req-oa-a)" "403" \
  "operator-access-admin rewrites the requesters' policy"
expect_eq "$(echo '{"token_policies":["provisioner"]}' | write_code "$oa_token" POST auth/oa-userpass/users/oa-req-1)" "403" \
  "operator-access-admin attaches provisioner to a user"
expect_eq "$(echo '{"token_policies":["oa-unlisted"]}' | write_code "$oa_token" POST auth/oa-userpass/users/oa-x)" "403" \
  "operator-access-admin creates a user with an unlisted policy"
expect_eq "$(printf '{"password":"%s","token_policies":["provisioner"]}' "$(gen_secret)" | write_code "$oa_token" POST auth/oa-userpass/users/oa-req-1/password)" "403" \
  "operator-access-admin passes token_policies with a password (allowed_parameters)"
expect_eq "$(echo '{"policies":["provisioner"]}' | write_code "$oa_token" POST identity/entity/name/oa-req-1)" "403" \
  "operator-access-admin attaches provisioner to an entity"
expect_eq "$(echo '{"policies":["provisioner"]}' | write_code "$oa_token" POST identity/group/name/oa-approvers)" "403" \
  "operator-access-admin attaches provisioner to a group"
expect_eq "$(echo '{"member_entity_ids":[]}' | write_code "$oa_token" POST identity/group/name/oa-approvers)" "403" \
  "operator-access-admin changes the approvers' members"
expect_eq "$(echo '{"name":"oa-x","canonical_id":"x","mount_accessor":"x"}' | write_code "$oa_token" POST identity/entity-alias)" "403" \
  "operator-access-admin creates an entity alias"
expect_eq "$(echo '{"type":"userpass"}' | write_code "$oa_token" POST sys/auth/oa-other)" "403" "operator-access-admin enables an auth method"
expect_eq "$(echo '{"type":"kv"}' | write_code "$oa_token" POST sys/mounts/oa-other)" "403" "operator-access-admin enables a secrets engine"
for p in sys/policies/acl/oa-admin sys/policies/acl/provisioner sys/policies/acl/tenant-acme \
         auth/kubernetes/role/provisioner auth/kubernetes/role/operator-access-admin auth/kubernetes/config \
         secret/data/tenants/tenant-acme/db secret/metadata/tenants/tenant-acme/db secret/data/tenants/tenant-acme/logins secret/metadata/tenants/tenant-acme/logins transit/keys/tenant-acme transit/encrypt/tenant-acme \
         sys/mounts/secret sys/mounts/oa-db sys/auth/kubernetes sys/auth/oa-userpass sys/audit sys/audit/to-file \
         oa-db/creds/oa-a-l1 oa-k8s/creds/oa-a-l1 auth/oa-userpass/users/oa-req-1 identity/entity-alias; do
  c="$(cap_of "$oa_token" "$p")"
  case "$c" in deny|read) ;; *) fail "operator-access-admin on ${p}: expected deny (or read), got ${c}" ;; esac
  case "$p" in sys/policies/acl/oa-admin|sys/mounts/oa-db) ;; *) expect_eq "$c" "deny" "operator-access-admin on ${p}" ;; esac
done
echo "  operator-access-admin: database connections and roles, Kubernetes roles, user passwords; read on oa- policies,"
echo "  mounts and identities; every policy write, policy attachment, alias, auth method and mount refused (403)"
prov_token="$(login provisioning provisioner provisioner)"
for p in sys/policies/acl/oa-req-oa-a sys/policies/acl/oa-admin sys/mounts/oa-db oa-db/creds/oa-a-l1 oa-db/roles/oa-a-l1 \
         oa-k8s/creds/oa-a-l1 sys/auth/oa-userpass auth/oa-userpass/users/oa-req-1 identity/group/name/oa-approvers; do
  expect_eq "$(cap_of "$prov_token" "$p")" "deny" "provisioner on ${p}"
done
echo "  provisioner: denied on every oa- object tried"
unset oa_token prov_token
# The database engine must not find a way into OpenBao's own database: no password in its environment that the
# engine's driver would use. The control shows that the refusal is about the password, not about the address.
connect() { # connect <name> <user:password@ or user@>: the answer to a connection to that database, as operator-access-admin
  jq -n --arg u "postgresql://$2openbao-db-rw.openbao.svc.cluster.local.:5432/openbao?sslmode=require" '{plugin_name: "postgresql-database-plugin", connection_url: $u, allowed_roles: ["none"], verify_connection: true}' \
    | bao_curl -s -X POST -H @<(printf 'X-Vault-Token: %s\n' "$oa_token") --data-binary @- "${B_BAO}/v1/oa-db/config/$1" | jq -r '(.errors // ["connected"]) | join(" ")'
}
oa_token="$(login operator-access operator-access-admin operator-access-admin)"
case "$(connect oa-probe openbao@)" in *"password authentication failed"* | *"no password"* | *"empty password"*) ;; *) fail "operator-access-admin reaches OpenBao's own database, or was refused for another reason: $(connect oa-probe openbao@ | cut -c1-300)" ;; esac
expect_eq "$(connect oa-probe "openbao:$(secret_field openbao openbao-db-app password)@")" "connected" "control: the same address with the right password"
expect_eq "$(write_code "$oa_token" DELETE oa-db/config/oa-probe </dev/null)" "204" "the probe's connection removed"
# The Kubernetes engine acts with OpenBao's service account, which may not take the identities that open other paths.
# sa_may <namespace:service account> <namespace> <resource> [subresource]. `serviceaccounts/token` in one word would
# ask for a service account named token.
sa_may() { kc auth can-i create "$3" ${4:+"--subresource=$4"} -n "$2" --as "system:serviceaccount:$1" 2>/dev/null || true; }
expect_eq "$(sa_may external-secrets:external-secrets provisioning serviceaccounts token)" "yes" "control: External Secrets may take a token"
for ns in provisioning control-plane external-secrets; do
  expect_eq "$(sa_may openbao:openbao "$ns" serviceaccounts token) $(sa_may openbao:openbao "$ns" serviceaccounts) $(sa_may openbao:openbao "$ns" pods)" "no no no" "OpenBao's service account in ${ns}: tokens, service accounts, Pods"
done
unset oa_token
pass "operator-access-admin: run-time paths only, no policy writes or attachments, no way into OpenBao's own database; the provisioner cannot touch oa- objects"

step "B15 tenants.git: main holds tenants/<id>.yaml and nothing else, whoever pushes"
# Pushed with tenant-manager's own credential, unsigned: the hook answers before Argo CD would
# look at a signature. A refused push leaves the repository as it was.
hook="${WORK}/hook"
pf_start gitops svc/git 8080
git_url="http://127.0.0.1:${PF_PORT}/git"
tm_auth="$(printf 'tenant-manager:%s' "$(secret_field gitops git-server-users users | sed -n 's/^tenant-manager://p')" | base64 | tr -d '\n')"
hook_git() { git -C "$hook" -c user.name=probe -c user.email=probe@cad.local -c commit.gpgsign=false "$@"; }
refs_before="$(git ls-remote "${git_url}/tenants.git")"
for bad in .argocd-source.yaml .argocd-source-tenant-acme.yaml tenants/.argocd-source.yaml planted.yaml tenants/sub/x.yaml tenants/link.yaml; do
  rm -rf "$hook"
  git clone --quiet "${git_url}/tenants.git" "$hook" 2>/dev/null
  hook_git checkout --quiet -B main
  mkdir -p "$(dirname "${hook}/${bad}")"
  if [ "$bad" = tenants/link.yaml ]; then ln -s /etc/passwd "${hook}/${bad}"
  else echo 'directory: {include: planted.yaml}' > "${hook}/${bad}"; fi
  hook_git add -A
  hook_git commit --quiet -m "probe ${bad}"
  if out="$(GIT_CONFIG_COUNT=1 GIT_CONFIG_KEY_0=http.extraHeader GIT_CONFIG_VALUE_0="Authorization: Basic ${tm_auth}" \
      git -C "$hook" push "${git_url}/tenants.git" main 2>&1)"; then
    fail "main of tenants.git accepted ${bad}: remove that commit before anything else"
  fi
  case "$out" in
    *"holds only regular files tenants/<id>.yaml, not: ${bad}"*) echo "  refused: ${bad}" ;;
    *) fail "${bad} was refused for another reason: ${out}" ;;
  esac
done
# The last probe commit, under names that Argo CD could read in place of branch main.
for ref in refs/tags/main refs/heads/refs/heads/main refs/heads/other refs/remotes/origin/main; do
  if out="$(GIT_CONFIG_COUNT=1 GIT_CONFIG_KEY_0=http.extraHeader GIT_CONFIG_VALUE_0="Authorization: Basic ${tm_auth}" \
      git -C "$hook" push "${git_url}/tenants.git" "main:${ref}" 2>&1)"; then
    fail "tenants.git accepted ${ref}: remove it before anything else"
  fi
  case "$out" in
    *"takes branch main only, not: ${ref}"*) echo "  refused: ${ref}" ;;
    *) fail "${ref} was refused for another reason: ${out}" ;;
  esac
done
unset tm_auth
expect_eq "$(git ls-remote "${git_url}/tenants.git")" "$refs_before" "references of tenants.git"
# Control: the same hook, in a throwaway repository of the Pod, accepts a commit with a tenant
# file. That main accepts tenant-manager's own commits is shown by task ref:control-plane.
verdict="$(kc -n gitops exec deploy/git -- sh -c '
  set -e; d="$(mktemp -d)"; cd "$d"; git init -q .; mkdir tenants; echo "id: probe" > tenants/probe.yaml; git add .
  git -c user.name=probe -c user.email=probe@cad.local commit -q -m control
  echo "0 $(git rev-parse HEAD) refs/heads/main" | GIT_DIR="$d/.git" /usr/local/share/git-hooks/tenants/pre-receive
  rm -rf "$d"; echo accepted')"
expect_eq "$verdict" "accepted" "the hook on a commit with a tenant file only"
pass "six files refused on main and four other references refused, with tenant-manager's credential; references unchanged; a tenant file accepted"

step "B16 releases.git and releases-prod.git: release files and waves.yaml of their own environments, whoever pushes"
# As B15, with the writers' own credentials: the rule of reference/gitops-promotion/git-server.
try_push() { # try_push <repository> <writer> <reference>: pushes the clone's commit; its output in $out
  out="$(GIT_CONFIG_COUNT=1 GIT_CONFIG_KEY_0=http.extraHeader GIT_CONFIG_VALUE_0="Authorization: Basic $(basic "$2")" \
    git -C "$hook" push "${git_url}/$1.git" "HEAD:$3" 2>&1)"
}
for r in "releases release-writer test prod" "releases-prod release-writer-prod prod test"; do
  read -r repo writer env foreign <<<"$r"
  refs_before="$(git ls-remote "${git_url}/${repo}.git")"
  for bad in .argocd-source.yaml "${env}/.argocd-source.yaml" "${env}/releases/local/.argocd-source.yaml" "${env}/notes.md" "${foreign}/waves.yaml" "${foreign}/releases/local/acme.yaml" tenants/acme.yaml; do
    rm -rf "$hook"
    git clone --quiet "${git_url}/${repo}.git" "$hook"
    mkdir -p "$(dirname "${hook}/${bad}")"
    echo 'directory: {include: planted.yaml}' > "${hook}/${bad}"
    hook_git add -A
    hook_git commit --quiet -m "probe ${bad}"
    if try_push "$repo" "$writer" refs/heads/main; then fail "main of ${repo}.git accepted ${bad}: remove that commit before anything else"; fi
    case "$out" in *"refused: only regular files"*"not: ${bad}"*) echo "  ${repo}.git refused ${bad}" ;; *) fail "${bad} was refused for another reason: ${out}" ;; esac
  done
  for ref in refs/tags/main refs/heads/other; do
    if try_push "$repo" "$writer" "$ref"; then fail "${repo}.git accepted ${ref}: remove it before anything else"; fi
    case "$out" in *"refused: branch main only, not: ${ref}"*) echo "  ${repo}.git refused ${ref}" ;; *) fail "${ref} was refused for another reason: ${out}" ;; esac
  done
  expect_eq "$(git ls-remote "${git_url}/${repo}.git")" "$refs_before" "references of ${repo}.git"
done
pass "both release repositories refuse seven other files and two other references, with their writer's own credential; references unchanged (that they take release files: task ref:control-plane, A13)"

step "B17 the service's signing key comes from OpenBao, through a role that reads nothing else"
key_token="$(login control-plane platform-secrets platform-tenant-manager-gpg)"
expect_eq "$(cap_of "$key_token" secret/data/platform/tenant-manager-gpg)" "read" "the role on the service's key"
for p in secret/metadata/platform/tenant-manager-gpg secret/data/platform/x secret/data/tenants/tenant-acme/db secret/data/tenants/tenant-acme/logins transit/keys/tenant-acme sys/policies/acl/provisioner auth/kubernetes/role/provisioner; do
  expect_eq "$(cap_of "$key_token" "$p")" "deny" "the role of the service's key on ${p}"
done
same="$(bao_curl -fsS -H @<(printf 'X-Vault-Token: %s\n' "$key_token") "${B_BAO}/v1/secret/data/platform/tenant-manager-gpg" \
  | jq --slurpfile s <(kc -n control-plane get secret tenant-manager-gpg -o json) '.data.data == ($s[0].data | map_values(@base64d))')"
expect_eq "$same" "true" "the Secret tenant-manager-gpg is what OpenBao holds"
expect_eq "$(kc -n control-plane get secret tenant-manager-gpg -o json | jq -r '.metadata.ownerReferences[0].kind')" "ExternalSecret" "who owns the Secret"
for who in "provisioning provisioner provisioner" "operator-access operator-access-admin operator-access-admin"; do
  read -r ns sa role <<<"$who"
  other="$(login "$ns" "$sa" "$role")"
  expect_eq "$(cap_of "$other" secret/data/platform/tenant-manager-gpg)" "deny" "${role} on the service's key"
done
arch_token="$(login control-plane platform-archiver platform-archiver)"
expect_eq "$(cap_of "$arch_token" transit/keys/tenant-acme)" "read" "the archiver on a Transit key's entry"
for p in transit/export/encryption-key/tenant-acme transit/decrypt/tenant-acme secret/data/platform/tenant-manager-gpg secret/data/tenants/tenant-acme/db secret/data/tenants/tenant-acme/logins; do
  expect_eq "$(cap_of "$arch_token" "$p")" "deny" "the archiver on ${p}"
done
# The names only: no entry of a key, which the archiver may read.
names_token="$(login control-plane platform-key-names platform-key-names)"
expect_eq "$(cap_of "$names_token" transit/keys)" "list" "the role of the names on the list of keys"
expect_eq "$(bao_curl -s -o /dev/null -w '%{http_code}' -X LIST -H @<(printf 'X-Vault-Token: %s\n' "$names_token") "${B_BAO}/v1/transit/keys" | sed 's/404/200/')" "200" "the list itself (404: Transit has no key yet)"
for p in transit/keys/tenant-acme transit/keys/tenant-acme/config transit/export/encryption-key/tenant-acme transit/decrypt/tenant-acme secret/data/tenants/tenant-acme/db secret/data/tenants/tenant-acme/logins secret/data/platform/tenant-manager-gpg sys/mounts; do
  expect_eq "$(cap_of "$names_token" "$p")" "deny" "the role of the names on ${p}"
done
unset key_token other arch_token names_token
pass "the service signs with the key that OpenBao holds; its role reads that entry only, and the two other roles do not; the archiver sees versions and public keys of Transit, no value, and the role of the names only names"

step "B18 OpenBao: a tenant reads its own credential only, and the provisioner cannot give rights to anybody"
# Two namespaces as the tenant chart makes them, with real requests. Each refusal has a control of the same login.
b18_down() { kc delete namespace tenant-b18-one tenant-b18-two b18-other --ignore-not-found --wait=false >/dev/null 2>&1 || true; }
trap 'b18_down; cleanup' EXIT
for ns in tenant-b18-one tenant-b18-two b18-other; do kc create namespace "$ns" >/dev/null; kc -n "$ns" create serviceaccount tenant-secrets >/dev/null; done
kc -n tenant-b18-one create serviceaccount somebody >/dev/null
prov="$(login provisioning provisioner provisioner)"
read_code() { bao_curl -s -o /dev/null -w '%{http_code}' -H @<(printf 'X-Vault-Token: %s\n' "$1") "${B_BAO}/v1/$2"; }
for t in one two; do
  for entry in db logins; do expect_eq "$(echo '{"data":{"password":"b18"}}' | write_code "$prov" POST "secret/data/tenants/tenant-b18-${t}/${entry}")" "200" "control: the provisioner writes the entry ${entry}"; done
done
expect_eq "$(echo '{"type":"aes256-gcm96"}' | write_code "$prov" POST transit/keys/tenant-b18-one)" "200" "control: the provisioner makes a tenant's key"
expect_eq "$(printf '{"policy":"path \\"secret/data/platform/*\\" { capabilities = [\\"read\\"] }"}' | write_code "$prov" PUT sys/policies/acl/tenant-b18-one)" "403" "the provisioner writes a policy tenant-*"
expect_eq "$(printf '{"policy":"path \\"*\\" { capabilities = [\\"read\\"] }"}' | write_code "$prov" PUT sys/policies/acl/tenant-credential)" "403" "the provisioner rewrites the tenants' policy"
for r in tenant-b18-one tenant-credential; do
  expect_eq "$(echo '{"bound_service_account_names":["provisioner"],"bound_service_account_namespaces":["provisioning"],"token_policies":["platform-tenant-manager-gpg"]}' | write_code "$prov" POST "auth/kubernetes/role/${r}")" "403" "the provisioner writes the role ${r}"
done
expect_eq "$(read_code "$prov" secret/data/platform/tenant-manager-gpg)" "403" "the provisioner reads the service's key"
expect_eq "$(echo '{"exportable":true}' | write_code "$prov" POST transit/keys/tenant-b18-one/config)" "403" "the provisioner makes a key exportable"
expect_eq "$(echo '{"type":"aes256-gcm96"}' | write_code "$prov" POST transit/keys/b18)" "403" "the provisioner makes a key that is no tenant's"
mine="$(login tenant-b18-one tenant-secrets tenant-credential)"
expect_eq "$(read_code "$mine" secret/data/tenants/tenant-b18-one/db) $(read_code "$mine" secret/data/tenants/tenant-b18-one/logins)" "200 200" "control: a tenant reads its own credential and its own logins"
for p in secret/data/tenants/tenant-b18-two/logins secret/metadata/tenants/tenant-b18-one/logins secret/data/tenants/tenant-b18-one/x secret/data/tenants/tenant-b18-two/db secret/data/platform/tenant-manager-gpg secret/metadata/tenants/tenant-b18-one/db transit/keys/tenant-b18-one; do
  expect_eq "$(read_code "$mine" "$p")" "403" "a tenant reads ${p}"
done
for entry in db logins; do expect_eq "$(echo '{"data":{"password":"x"}}' | write_code "$mine" POST "secret/data/tenants/tenant-b18-one/${entry}")" "403" "a tenant writes its entry ${entry}"; done
refused_login() { printf '{"role":"%s","jwt":"%s"}' "$3" "$(kc -n "$1" create token "$2" --duration=10m)" | bao_curl -s -o /dev/null -w '%{http_code}' -X POST --data-binary @- "${B_BAO}/v1/auth/kubernetes/login"; }
expect_eq "$(refused_login tenant-b18-one tenant-secrets tenant-credential)" "200" "control: the sign-in of a tenant"
expect_eq "$(refused_login b18-other tenant-secrets tenant-credential)" "403" "a sign-in from a namespace that is no tenant's"
expect_eq "$(refused_login tenant-b18-one somebody tenant-credential)" "403" "a sign-in of another service account of the tenant"
# The namespace's name gives the access: who can make one, or take the service account's place.
for sa in provisioning:provisioner control-plane:tenant-manager openbao:openbao control-plane:platform-secrets; do
  expect_eq "$(sa_may "$sa" tenant-b18-one namespaces) $(sa_may "$sa" tenant-b18-one serviceaccounts token) $(sa_may "$sa" tenant-b18-one pods) $(sa_may "$sa" tenant-b18-one serviceaccounts)" "no no no no" "${sa} in a tenant's namespace: the namespace, a token, a Pod, a service account"
done
for t in one two; do for entry in db logins; do expect_eq "$(write_code "$prov" DELETE "secret/metadata/tenants/tenant-b18-${t}/${entry}" </dev/null)" "204" "the purge of the entry ${entry}"; done; done
expect_eq "$(read_code "$mine" secret/data/tenants/tenant-b18-one/db) $(read_code "$mine" secret/data/tenants/tenant-b18-one/logins)" "404 404" "a tenant after its purge"
echo '{"deletion_allowed":true}' | write_code "$prov" POST transit/keys/tenant-b18-one/config >/dev/null
expect_eq "$(write_code "$prov" DELETE transit/keys/tenant-b18-one </dev/null)" "204" "the purge of a key"
unset prov mine
b18_down; trap cleanup EXIT
pass "a tenant's SecretStore reads its own path; another tenant's, the platform's and every write are refused; the provisioner writes no policy, no role and no exportable key, and reads nothing of the platform"

step "B19 OpenBao's connection to its own database is encrypted, and nothing else is let in"
db_sql() { kc -n openbao exec -i openbao-db-1 -c postgres -- psql -X -qtA -v ON_ERROR_STOP=1 -d openbao; }
sessions="$(db_sql <<<"SELECT count(*) || ' ' || count(*) FILTER (WHERE s.ssl) FROM pg_stat_activity a JOIN pg_stat_ssl s USING (pid) WHERE a.usename = 'openbao' AND a.client_addr IS NOT NULL")"
read -r all ssl <<<"$sessions"
[ "$all" -ge 1 ] || fail "no session of OpenBao in its database: nothing was shown"
expect_eq "$ssl" "$all" "sessions of OpenBao with TLS"
url="$(kc -n openbao get pod openbao-0 -o json | jq -r '.spec.containers[0].env[] | select(.name == "BAO_PG_CONNECTION_URL") | .value')"
case "$url" in *"sslmode=verify-full&sslrootcert=/db-ca/ca.crt"*) ;; *) fail "OpenBao does not check the certificate of its database" ;; esac
expect_eq "$(kc -n openbao exec openbao-0 -c openbao -- sh -c 'env | cut -d= -f1 | grep "^PG" || true' </dev/null)" "" "variables that a PostgreSQL driver would read"
# From the network, as OpenBao comes: the Pod's own address, not its socket.
try_tls() { # try_tls <sslmode>: the answer to a login with the right password
  { secret_field openbao openbao-db-app password; echo; } | kc -n openbao exec -i openbao-db-1 -c postgres -- sh -c \
    'read -r PGPASSWORD; export PGPASSWORD; psql -X -tA "host=$(hostname -i) user=openbao dbname=openbao connect_timeout=5 sslmode=$1" -c "SELECT ssl FROM pg_stat_ssl WHERE pid = pg_backend_pid()" 2>&1' _ "$1" || true
}
expect_eq "$(try_tls require)" "t" "control: the right password over TLS"
answer="$(try_tls disable)"
case "$answer" in *"pg_hba.conf rejects connection"*"no encryption"*) ;; *) fail "a login without TLS: expected a refusal by pg_hba, got '$(cut -c1-200 <<<"$answer")'" ;; esac
pass "${all} sessions of OpenBao, all with TLS and a checked certificate; a login without TLS is refused by the server, the same one with TLS is not"

# B20 to B24: the fence, the network of a move's files, the CA, the right of a move, the account of a product.
# shellcheck source=../fence/check-live.sh
. "${ROOT}/reference/gitops/fence/check-live.sh"

step "B25 OpenBao answers with TLS only, and a new certificate neither stops nor seals it"
bao_forward svc/openbao
expect_eq "$(kc -n openbao exec openbao-0 -c openbao -- bao status -format=json </dev/null | jq -r .sealed)" "false" "control: \`bao\` in the Pod, with the CA and the name"
if kc -n openbao exec openbao-0 -c openbao -- sh -c 'BAO_CACERT=/db-ca/ca.crt bao status' </dev/null >/dev/null 2>&1; then fail "\`bao\` takes the certificate with another CA"; fi
# To the port itself, without a token. Go's server says it in clear; any 200 would be the end of this.
plain="$(curl -s -m 10 "http://127.0.0.1:${PF_PORT}/v1/sys/health" || true)" # tls-only: this has to fail
case "$plain" in *"HTTP request to an HTTPS server"*) echo "  refused: a request without TLS" ;; *) fail "OpenBao answers without TLS: '$(cut -c1-120 <<<"$plain")'" ;; esac
expect_eq "$(kc -n openbao get secret openbao-tls -o json | jq -c '.data | keys')$(kc -n openbao get secret openbao-ca-cert -o json | jq -c '.data | keys')" '["tls.crt","tls.key"]["ca.crt"]' "keys of the two Secrets: not the key of the CA"
for ns in provisioning control-plane; do expect_eq "$(secret_field "$ns" openbao-ca-cert 'ca\.crt')" "$(secret_field openbao openbao-ca-cert 'ca\.crt')" "the CA in ${ns}"; done
expect_eq "$(kc -n argocd get configmap tenant-fence -o jsonpath='{.data.openbaoCaBundle}')" "$(bao_ca_bundle)" "the CA that the fence asks for"
# External Secrets, with a CA that is not OpenBao's: a second store beside the one that works, for the same entry.
b25_down() { kc -n control-plane delete externalsecret,secretstore b25-other-ca --ignore-not-found >/dev/null 2>&1 || true; kc -n control-plane delete secret b25-other-ca --ignore-not-found >/dev/null 2>&1 || true; }
trap 'b25_down; cleanup' EXIT
b25_down
yq -o=json -I=0 'select(.kind == "SecretStore" or .kind == "ExternalSecret")' "${HERE}/manifests/service-key.yaml" | jq -c --arg ca "$(kc -n control-plane get secret registry-ca -o jsonpath='{.data.ca\.crt}')" '
  .metadata.name = "b25-other-ca" | if .kind == "SecretStore" then .spec.provider.vault |= (del(.caProvider) | .caBundle = $ca) else .spec.secretStoreRef.name = "b25-other-ca" | .spec.target.name = "b25-other-ca" end' | kc apply -f - >/dev/null
b25_said() { kc -n control-plane get secretstore b25-other-ca -o json | jq -r '[.status.conditions[]? | select(.type == "Ready" and .status == "False") | .message] | join(" ")'; kc -n control-plane get events -o json --field-selector involvedObject.name=b25-other-ca | jq -r '[.items[].message] | join(" ")'; }
b25_refuses() { b25_said | grep -q "x509: certificate signed by unknown authority"; }
wait_for 120 "External Secrets to refuse the certificate" b25_refuses || fail "a store with another CA: $(b25_said | tr '\n' ' ' | cut -c1-300)"
if secret_exists control-plane b25-other-ca; then fail "a store with another CA got a value"; fi
expect_eq "$(kc -n control-plane get secretstore platform -o json | jq -r '.status.conditions[] | select(.type == "Ready") | .status')" "True" "control: the store with the right CA"
b25_down; trap cleanup EXIT
# The renewal, as reference/gitops/bootstrap/openbao-certificate.sh makes it.
b25_serial() { openssl s_client -connect "127.0.0.1:${PF_PORT}" -servername "$BAO_NAME" </dev/null 2>/dev/null | openssl x509 -noout -serial; }
b25_pod() { kc -n openbao get pod openbao-0 -o json | jq -c '[.metadata.uid, ([.status.containerStatuses[].restartCount] | add)]'; }
serial="$(b25_serial)" pod="$(b25_pod)"; [ -n "$serial" ] || fail "the certificate that OpenBao serves cannot be read"
CAD_BAO_CERT_NEW=1 bao_certificate "$KEYS"
b25_renewed() { local now; now="$(b25_serial)"; [ -n "$now" ] && [ "$now" != "$serial" ]; }
b25_from=$SECONDS
while ! b25_renewed; do
  [ "$((SECONDS - b25_from))" -lt 240 ] || fail "OpenBao still serves the old certificate after 240 s"
  [ "$(bao_curl -fsS -m 5 "${BAO}/v1/sys/seal-status" | jq -r .sealed)" = false ] || fail "OpenBao is closed during the renewal"
  sleep 3
done
expect_eq "$(b25_pod)" "$pod" "the Pod and its restarts"
expect_eq "$(bao_curl -fsS "${BAO}/v1/sys/seal-status" | jq -r .sealed)" "false" "OpenBao sealed, after the renewal"
pass "no answer without TLS; a store with another CA gets nothing; the new certificate was served after $((SECONDS - b25_from)) s, by the same Pod, open all the time"

echo
echo "All ${N} bootstrap assertions passed."
