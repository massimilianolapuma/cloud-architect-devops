#!/usr/bin/env bash
# Assertions on the bootstrap that up.sh brought up (plan Task 10, Step 4), and the
# memory of node and machine after it (PC18). Exits 1 on the first failed assertion.
# Read-only, apart from short-lived port-forwards and the probe of B9 (a branch of
# tenants.git and an Application, both removed before B9 ends).
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "${HERE}/../../.." && pwd)"
# shellcheck source=versions.sh
. "${HERE}/versions.sh"
# shellcheck source=lib.sh
. "${HERE}/lib.sh"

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
for c in "control-plane registry" "data shared"; do
  set -- $c
  expect_eq "$(kc -n "$1" get clusters.postgresql.cnpg.io "$2" -o jsonpath='{.status.phase}')" "Cluster in healthy state" "cluster $1/$2"
  expect_eq "$(kc -n "$1" get clusters.postgresql.cnpg.io "$2" -o jsonpath='{.status.readyInstances}')" "1" "cluster $1/$2 ready instances"
  echo "  CloudNativePG cluster $1/$2: healthy, 1 instance"
done
pass "Argo CD, CloudNativePG (operator, registry, shared), OpenBao, External Secrets, git server and tenant-manager ready, one replica each"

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
for c in "control-plane registry" "data shared"; do
  set -- $c
  expect_eq "$(kc -n "$1" get clusters.postgresql.cnpg.io "$2" -o jsonpath='{.spec.imageName}')" "$PG_IMAGE" "PostgreSQL image of $1/$2"
done
pg_version="$(kc -n data exec shared-1 -c postgres -- psql -tAc 'SHOW server_version')"
echo "  Argo CD ${argocd_img}"
echo "  CloudNativePG ${cnpg_img}"
echo "  External Secrets ${eso_img}"
echo "  OpenBao ${bao_img}"
echo "  PostgreSQL ${PG_IMAGE} (server_version ${pg_version})"
pass "images match versions.sh"

step "B4 OpenBao is initialised, unsealed, not in dev mode, storage pebbledb"
pf_start openbao svc/openbao 8200
BAO_PF_PORT="$PF_PORT" # B14 uses it again after other port-forwards
status="$(curl -fsS "http://127.0.0.1:${PF_PORT}/v1/sys/seal-status")"
expect_eq "$(printf '%s' "$status" | jq -r .initialized)" "true" "OpenBao initialized"
expect_eq "$(printf '%s' "$status" | jq -r .sealed)" "false" "OpenBao sealed"
expect_eq "$(printf '%s' "$status" | jq -r .storage_type)" "pebbledb" "OpenBao storage"
args="$(kc -n openbao get pod openbao-0 -o json | jq -r '[.spec.containers[0].command, .spec.containers[0].args] | flatten | map(select(. != null)) | join(" ")')"
case "$args" in *-dev*) fail "OpenBao runs with a -dev flag: ${args}" ;; esac
expect_eq "$(kc -n openbao get pod openbao-0 -o json | jq -r '.spec.volumes[] | select(.name == "data") | has("emptyDir")')" "true" "OpenBao data on emptyDir"
echo "  version $(printf '%s' "$status" | jq -r .version), storage $(printf '%s' "$status" | jq -r .storage_type), data volume emptyDir"
pass "OpenBao initialised and unsealed, not dev mode, pebbledb on emptyDir"

step "B5 OpenBao: the provisioner logs in with its service account and may only touch tenant paths"
jwt="$(kc -n provisioning create token provisioner --duration=10m)"
token="$(printf '{"role":"provisioner","jwt":"%s"}' "$jwt" | curl -fsS -X POST --data-binary @- \
  "http://127.0.0.1:${PF_PORT}/v1/auth/kubernetes/login" | jq -r .auth.client_token)"
unset jwt
cap() { # cap <path>: the provisioner's capabilities on a path
  printf '{"paths":["%s"]}' "$1" | curl -fsS -X POST -H @<(printf 'X-Vault-Token: %s\n' "$token") --data-binary @- \
    "http://127.0.0.1:${PF_PORT}/v1/sys/capabilities-self" | jq -r --arg p "$1" '.[$p] | sort | join(",")'
}
expect_eq "$(cap sys/policies/acl/tenant-acme)" "create,delete,read,update" "provisioner on tenant policy"
expect_eq "$(cap secret/data/tenants/acme/db)" "create,read,update" "provisioner on tenant credential"
expect_eq "$(cap sys/policies/acl/provisioner)" "deny" "provisioner on its own policy"
expect_eq "$(cap sys/mounts/secret)" "deny" "provisioner on mounts"
expect_eq "$(cap secret/data/platform/x)" "deny" "provisioner outside tenants/"
unset token
pass "kubernetes auth works; the provisioner's rights stop at tenant-* objects"

step "B6 Argo CD: AppProject tenants verifies the tenants repository in mode strict with the service key"
fpr="$(secret_field control-plane tenant-manager-gpg fingerprint)"
key_id="${fpr: -16}"
proj="$(kc -n argocd get appproject tenants -o json)"
expect_eq "$(printf '%s' "$proj" | jq -r '.spec.sourceIntegrity.git.policies[0].gpg.mode')" "strict" "sourceIntegrity mode"
expect_eq "$(printf '%s' "$proj" | jq -r '.spec.sourceIntegrity.git.policies[0].gpg.keys | join(",")')" "$key_id" "trusted keys"
expect_eq "$(printf '%s' "$proj" | jq -r '.spec.sourceIntegrity.git.policies[0].repos[0].url')" \
  "http://git.gitops.svc.cluster.local.:8080/git/tenants.git" "verified repository"
expect_eq "$(printf '%s' "$proj" | jq -r '[.spec.destinations[].namespace] | map(select(. == "argocd")) | length')" "0" "argocd as a destination"
kc -n argocd get configmap argocd-gpg-keys-cm -o json | jq -e --arg k "$key_id" '.data | has($k)' >/dev/null \
  || fail "argocd-gpg-keys-cm has no key ${key_id}"
listed="$(kc -n argocd exec deploy/argocd-repo-server -c repo-server -- sh -c 'GNUPGHOME=/app/config/gpg/keys gpg --batch --with-colons --list-keys' 2>/dev/null \
  | awk -F: '/^fpr:/ { print $10 }' | grep -ci "$fpr" || true)"
expect_eq "$listed" "1" "service key in the repo-server keyring"
pass "AppProject tenants: strict, key ${key_id}, in argocd-gpg-keys-cm and in the repo-server keyring; argocd not a destination"

step "B7 ApplicationSet tenants: fixed project, id from the file name, requeue 30 s"
appset="$(kc -n argocd get applicationset tenants -o json)"
expect_eq "$(printf '%s' "$appset" | jq -r '.spec.template.spec.project')" "tenants" "project"
expect_eq "$(printf '%s' "$appset" | jq -r '.spec.generators[0].git.requeueAfterSeconds')" "30" "requeueAfterSeconds"
cond="$(printf '%s' "$appset" | jq -r '[.status.conditions[]? | select(.type == "ErrorOccurred") | "\(.status): \(.message)"] | join("; ")')"
echo "  ApplicationSet condition ErrorOccurred: ${cond:-none}"
echo "  Applications: $(kc -n argocd get applications -o name | wc -l | tr -d ' ')"
pass "ApplicationSet tenants present (its condition is recorded, not asserted: the tenants repository starts empty)"

step "B8 git server: anonymous read, push refused without the writer's credential"
pf_start gitops svc/git 8080
git_url="http://127.0.0.1:${PF_PORT}/git"
platform_head="$(git ls-remote "${git_url}/platform.git" refs/heads/main | cut -c1-12)"
[ -n "$platform_head" ] || fail "platform.git has no main branch"
tenants_refs="$(git ls-remote "${git_url}/tenants.git" | wc -l | tr -d ' ')"
code="$(curl -s -o /dev/null -w '%{http_code}' "${git_url}/tenants.git/info/refs?service=git-receive-pack")"
expect_eq "$code" "401" "anonymous push to tenants.git"
code="$(curl -s -o /dev/null -w '%{http_code}' -u "platform:wrong" "${git_url}/tenants.git/info/refs?service=git-receive-pack")"
expect_eq "$code" "401" "push to tenants.git with another user"
echo "  platform.git main ${platform_head}; tenants.git refs: ${tenants_refs}"
pass "reads anonymous, pushes to tenants.git refused without tenant-manager's credential"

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

step "B10 shared and registry clusters: CONNECT revoked from PUBLIC on every non-tenant database"
for c in "data shared-1" "control-plane registry-1"; do
  set -- $c
  open="$(kc -n "$1" exec "$2" -c postgres -- psql -tAc "SELECT string_agg(datname, ',') FROM pg_database d
    WHERE datallowconn AND EXISTS (SELECT 1 FROM aclexplode(COALESCE(d.datacl, acldefault('d', d.datdba))) a
    WHERE a.grantee = 0 AND a.privilege_type = 'CONNECT')")"
  expect_eq "$open" "" "databases open to PUBLIC on $1/$2"
  echo "  $1/$2: no database grants CONNECT to PUBLIC ($(kc -n "$1" exec "$2" -c postgres -- psql -tAc "SELECT string_agg(datname, ',' ORDER BY datname) FROM pg_database WHERE datallowconn"))"
done
pass "REVOKE CONNECT ... FROM PUBLIC holds on postgres, template1 and the initdb database of both clusters"

step "B11 StorageClass tenant-data-retain"
sc="$(kc get storageclass tenant-data-retain -o json)"
default_provisioner="$(kc get storageclass -o json | jq -r '.items[] | select(.metadata.annotations["storageclass.kubernetes.io/is-default-class"] == "true") | .provisioner' | head -n1)"
expect_eq "$(printf '%s' "$sc" | jq -r .reclaimPolicy)" "Retain" "reclaimPolicy"
expect_eq "$(printf '%s' "$sc" | jq -r .provisioner)" "$default_provisioner" "provisioner"
pass "tenant-data-retain: Retain, provisioner ${default_provisioner} (the default StorageClass's)"

step "B12 tenant-manager answers, refuses a request without a token, and may only read Applications"
pf_start control-plane svc/tenant-manager 80
expect_eq "$(curl -s -o /dev/null -w '%{http_code}' "http://127.0.0.1:${PF_PORT}/tenants")" "401" "GET /tenants without a token"
sa="system:serviceaccount:control-plane:tenant-manager"
expect_eq "$(kc auth can-i list applications.argoproj.io -n argocd --as "$sa")" "yes" "list applications"
expect_eq "$(kc auth can-i watch applications.argoproj.io -n argocd --as "$sa")" "yes" "watch applications"
for verb in create update patch delete; do
  expect_eq "$(kc auth can-i "$verb" applications.argoproj.io -n argocd --as "$sa" || true)" "no" "${verb} applications"
done
expect_eq "$(kc auth can-i get secrets -n argocd --as "$sa" || true)" "no" "get secrets in argocd"
pass "tenant-manager: 401 without a token; read-only on Applications in argocd, nothing else there"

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
  t="$(printf '{"role":"%s","jwt":"%s"}' "$3" "$jwt" | curl -fsS -X POST --data-binary @- \
    "http://127.0.0.1:${BAO_PF_PORT}/v1/auth/kubernetes/login" | jq -r .auth.client_token)"
  printf '%s' "$t"
}
cap_of() { # cap_of <token> <path>
  printf '{"paths":["%s"]}' "$2" | curl -fsS -X POST -H @<(printf 'X-Vault-Token: %s\n' "$1") --data-binary @- \
    "http://127.0.0.1:${BAO_PF_PORT}/v1/sys/capabilities-self" | jq -r --arg p "$2" '.[$p] | sort | join(",")'
}
write_code() { # write_code <token> <method> <path>, JSON body on stdin: the HTTP status
  curl -s -o /dev/null -w '%{http_code}' -X "$2" -H @<(printf 'X-Vault-Token: %s\n' "$1") --data-binary @- \
    "http://127.0.0.1:${BAO_PF_PORT}/v1/$3"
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
         secret/data/tenants/acme/db secret/metadata/tenants/acme/db transit/keys/tenant-acme transit/encrypt/tenant-acme \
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
pass "operator-access-admin: run-time paths only, no policy writes or attachments; the provisioner cannot touch oa- objects"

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

echo
echo "All ${N} bootstrap assertions passed."
