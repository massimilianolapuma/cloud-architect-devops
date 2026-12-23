#!/usr/bin/env bash
# Brings up the control plane of the proof on minikube profile cad (plan Task 10,
# ADR 0006): CloudNativePG with the registry and the shared tenant cluster, OpenBao (not
# in dev mode) and External Secrets, the in-cluster Git server, Argo CD with the
# AppProject `tenants` (sourceIntegrity strict) and the ApplicationSet, and tenant-manager.
# Idempotent: what exists is kept; per-run secrets are generated only when absent.
# Versions: versions.sh. Assertions: check.sh. Remove everything: task testbed:down.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "${HERE}/../../.." && pwd)"
# shellcheck source=versions.sh
. "${HERE}/versions.sh"
# shellcheck source=lib.sh
. "${HERE}/lib.sh"

require_machine "$ROOT"
trap cleanup EXIT

GIT_SVC="git.gitops.svc.cluster.local.:8080"
started=$SECONDS

# One helper creates the profile for the three scripts that can (OA-D27): same size as
# before (6 GiB, 4 CPUs; CP-D21), with the API-server audit flags and policy.
step "cluster: minikube profile ${PROFILE} (reference/testbed/profile.sh)"
bash "${ROOT}/reference/testbed/profile.sh"
restore_context
kc get nodes -o wide

step "images, built in the cluster"
mk image build -t "$GIT_SERVER_IMAGE" "${HERE}/git-server"
mk image build -t "$TENANT_MANAGER_IMAGE" "${ROOT}/reference/control-plane/tenant-manager"
mk image build -t "$PROVISIONER_IMAGE" "${ROOT}/reference/control-plane/provisioning"
mk image ls --format table | grep -E 'cad/|IMAGE' || true
# `minikube image build` exits 0 when a build fails (seen on 2026-12-23, when the machine's DNS
# did not answer AAAA queries).
built="$(mk image ls)"
for image in "$GIT_SERVER_IMAGE" "$TENANT_MANAGER_IMAGE" "$PROVISIONER_IMAGE"; do
  grep -qF "$image" <<<"$built" || setup_fail "image ${image} was not built: see the build output above"
done

step "CloudNativePG operator ${CNPG_VERSION} (chart ${CNPG_CHART_VERSION})"
hc upgrade --install cnpg cloudnative-pg --repo "$CNPG_CHART_REPO" --version "$CNPG_CHART_VERSION" \
  -n cnpg-system --create-namespace -f "${HERE}/values/cnpg.yaml" --wait --timeout 10m

step "External Secrets ${ESO_VERSION} (chart ${ESO_CHART_VERSION})"
hc upgrade --install external-secrets external-secrets --repo "$ESO_CHART_REPO" --version "$ESO_CHART_VERSION" \
  -n external-secrets --create-namespace -f "${HERE}/values/external-secrets.yaml" --wait --timeout 10m

step "OpenBao ${OPENBAO_VERSION} (chart ${OPENBAO_CHART_VERSION}), standalone, storage on emptyDir"
hc upgrade --install openbao openbao --repo "$OPENBAO_CHART_REPO" --version "$OPENBAO_CHART_VERSION" \
  -n openbao --create-namespace -f "${HERE}/values/openbao.yaml"
wait_for 300 "pod openbao-0 running" \
  sh -c "[ \"\$(kubectl --context ${CTX} -n openbao get pod openbao-0 -o jsonpath='{.status.phase}')\" = Running ]"

step "platform namespaces, network policies, StorageClass tenant-data-retain"
kc apply -f "${HERE}/manifests/namespaces.yaml"
kc apply -f "${HERE}/manifests/platform-policies.yaml"
default_provisioner="$(kc get storageclass -o json | jq -r '.items[]
  | select(.metadata.annotations["storageclass.kubernetes.io/is-default-class"] == "true") | .provisioner' | head -n1)"
[ -n "$default_provisioner" ] || setup_fail "no default StorageClass in profile ${PROFILE}"
echo "default StorageClass provisioner: ${default_provisioner}"
sed "s|__DEFAULT_PROVISIONER__|${default_provisioner}|" "${HERE}/manifests/storageclass.yaml" | kc apply -f -

step "PostgreSQL clusters: registry (control-plane), shared (data)"
kc apply -f "${HERE}/manifests/postgres.yaml"

step "per-run secrets (generated only when absent; values never printed)"
if ! secret_exists gitops git-server-users; then
  TM_GIT_PW="$(gen_secret)"
  PLATFORM_GIT_PW="$(gen_secret)"
  printf 'tenant-manager:%s\nplatform:%s\n' "$TM_GIT_PW" "$PLATFORM_GIT_PW" \
    | kc -n gitops create secret generic git-server-users --from-file=users=/dev/stdin
  printf 'http://tenant-manager:%s@%s/git/tenants.git' "$TM_GIT_PW" "$GIT_SVC" \
    | kc -n control-plane create secret generic tenant-manager-git --from-file=remote=/dev/stdin
  unset TM_GIT_PW
  echo "created git-server-users and tenant-manager-git"
else
  echo "git-server-users exists; kept"
fi
PLATFORM_GIT_PW="$(secret_field gitops git-server-users users | sed -n 's/^platform://p')"

if ! secret_exists control-plane tenant-manager-gpg; then
  # The service's signing key, made for this run in a temporary GnuPG home outside the
  # repository, moved into a Secret through a pipe, and the home removed at once.
  gh="$(mktemp -d "${WORK}/gnupg.XXXXXX")"
  chmod 700 "$gh"
  GNUPGHOME="$gh" gpg --batch --quiet --pinentry-mode loopback --passphrase '' \
    --quick-gen-key 'tenant-manager <tenant-manager@cad.local>' ed25519 sign never
  fpr="$(GNUPGHOME="$gh" gpg --batch --with-colons --list-keys | awk -F: '/^fpr:/ { print $10; exit }')"
  pub="$(GNUPGHOME="$gh" gpg --batch --armor --export "$fpr")"
  priv_b64="$(GNUPGHOME="$gh" gpg --batch --armor --export-secret-keys "$fpr" | base64 | tr -d '\n')"
  gpgconf --homedir "$gh" --kill all >/dev/null 2>&1 || true
  rm -rf "$gh"
  printf 'apiVersion: v1\nkind: Secret\nmetadata:\n  name: tenant-manager-gpg\n  namespace: control-plane\ntype: Opaque\ndata:\n  private-key: %s\n  fingerprint: %s\n  public-key: %s\n' \
    "$priv_b64" "$(printf '%s' "$fpr" | base64)" "$(printf '%s\n' "$pub" | base64 | tr -d '\n')" \
    | kc apply -f -
  unset priv_b64
  echo "created tenant-manager-gpg (fingerprint ${fpr})"
else
  echo "tenant-manager-gpg exists; kept"
fi
FPR="$(secret_field control-plane tenant-manager-gpg fingerprint)"
KEY_ID="${FPR: -16}"
secret_field control-plane tenant-manager-gpg public-key > "${WORK}/service-key.asc"

if ! secret_exists control-plane tenant-manager-auth; then
  openssl rand -base64 32 | tr -d '\n' \
    | kc -n control-plane create secret generic tenant-manager-auth --from-file=signing-key=/dev/stdin
  echo "created tenant-manager-auth"
else
  echo "tenant-manager-auth exists; kept"
fi

step "OpenBao: initialise, unseal, configure (keys and root token only in this script's environment)"
pf_start openbao svc/openbao 8200
BAO="http://127.0.0.1:${PF_PORT}"
bao_root() { # bao_root <method> <path>, JSON body (if any) on standard input
  curl -fsS -X "$1" -H @<(printf 'X-Vault-Token: %s\n' "$BAO_ROOT_TOKEN") \
    -H 'Content-Type: application/json' --data-binary @- "${BAO}/v1/$2"
}
wait_for 120 "OpenBao API" curl -fsS -o /dev/null "${BAO}/v1/sys/seal-status"
initialized="$(curl -fsS "${BAO}/v1/sys/init" | jq -r '.initialized')"
sealed="$(curl -fsS "${BAO}/v1/sys/seal-status" | jq -r '.sealed')"
if [ "$initialized" = "false" ]; then
  init="$(printf '{"secret_shares":1,"secret_threshold":1}' | curl -fsS -X PUT --data-binary @- "${BAO}/v1/sys/init")"
  BAO_UNSEAL_KEY="$(printf '%s' "$init" | jq -r '.keys_base64[0]')"
  BAO_ROOT_TOKEN="$(printf '%s' "$init" | jq -r '.root_token')"
  unset init
  printf '{"key":"%s"}' "$BAO_UNSEAL_KEY" | curl -fsS -X PUT --data-binary @- "${BAO}/v1/sys/unseal" | jq -r '"sealed: \(.sealed), storage: \(.storage_type // "?")"'
  unset BAO_UNSEAL_KEY
  api_ip="$(kc get service kubernetes -n default -o jsonpath='{.spec.clusterIP}')"
  echo '{"type":"kubernetes"}' | bao_root POST sys/auth/kubernetes
  printf '{"kubernetes_host":"https://%s:443"}' "$api_ip" | bao_root POST auth/kubernetes/config
  echo '{"type":"kv","options":{"version":"2"}}' | bao_root POST sys/mounts/secret
  echo '{"type":"transit"}' | bao_root POST sys/mounts/transit
  # The provisioning Job's policy: tenant policies, roles, transit keys and credentials,
  # nothing else.
  jq -n --arg p 'path "sys/policies/acl/tenant-*" { capabilities = ["create", "read", "update", "delete"] }
path "auth/kubernetes/role/tenant-*" { capabilities = ["create", "read", "update", "delete"] }
path "secret/data/tenants/*" { capabilities = ["create", "read", "update"] }
path "secret/metadata/tenants/*" { capabilities = ["read", "delete"] }
path "transit/keys/tenant-*" { capabilities = ["create", "read", "update", "delete"] }
' '{policy: $p}' | bao_root PUT sys/policies/acl/provisioner
  echo '{"bound_service_account_names":["provisioner"],"bound_service_account_namespaces":["provisioning"],"token_policies":["provisioner"],"token_ttl":900}' \
    | bao_root POST auth/kubernetes/role/provisioner
  # reference/operator-access (OA-D26). Everything that can be fixed in advance is created
  # here, with the root token, from the files in openbao/: the piece's ACL policies, its two
  # secrets engines with the response keys left in clear in the audit log, the Kubernetes
  # engine's connection, its userpass mount and users (policies fixed here; passwords random
  # and not kept), one entity and alias per user, and the approvers' group. The role
  # operator-access-admin (policy oa-admin) keeps only what needs run-time values.
  for p in oa-admin oa-req-oa-a oa-req-oa-b oa-approver; do
    jq -n --rawfile p "${HERE}/openbao/${p}.hcl" '{policy: $p}' | bao_root PUT "sys/policies/acl/${p}"
  done
  echo '{"type":"database","config":{"audit_non_hmac_response_keys":["username"]}}' | bao_root POST sys/mounts/oa-db
  echo '{"type":"kubernetes","config":{"audit_non_hmac_response_keys":["service_account_name","service_account_namespace"]}}' \
    | bao_root POST sys/mounts/oa-k8s
  printf '{"kubernetes_host":"https://%s:443"}' "$api_ip" | bao_root POST oa-k8s/config
  echo '{"type":"userpass"}' | bao_root POST sys/auth/oa-userpass
  oa_accessor="$(curl -fsS -H @<(printf 'X-Vault-Token: %s\n' "$BAO_ROOT_TOKEN") "${BAO}/v1/sys/auth" | jq -r '.data["oa-userpass/"].accessor // .["oa-userpass/"].accessor')"
  approver_ids=()
  while read -r user; do
    name="$(printf '%s' "$user" | jq -r .name)"
    # The password is random and dropped at once: the piece sets its own per run.
    printf '%s' "$user" | jq -c --rawfile pw <(gen_secret) '{password: ($pw | rtrimstr("\n")), token_policies, token_ttl, token_max_ttl}' \
      | bao_root POST "auth/oa-userpass/users/${name}"
    echo '{}' | bao_root POST "identity/entity/name/${name}" >/dev/null
    eid="$(curl -fsS -H @<(printf 'X-Vault-Token: %s\n' "$BAO_ROOT_TOKEN") "${BAO}/v1/identity/entity/name/${name}" | jq -r .data.id)"
    jq -n --arg n "$name" --arg c "$eid" --arg a "$oa_accessor" '{name: $n, canonical_id: $c, mount_accessor: $a}' \
      | bao_root POST identity/entity-alias >/dev/null
    if [ "$(printf '%s' "$user" | jq -r .approver_group)" = "true" ]; then approver_ids+=("$eid"); fi
    echo "userpass user ${name}: policies $(printf '%s' "$user" | jq -r '.token_policies | join(",")'), entity ${eid}"
  done < <(jq -c '.[]' "${HERE}/openbao/oa-users.json")
  printf '%s\n' "${approver_ids[@]}" | jq -R . | jq -sc '{type: "internal", member_entity_ids: .}' \
    | bao_root POST identity/group/name/oa-approvers >/dev/null
  echo '{"bound_service_account_names":["operator-access-admin"],"bound_service_account_namespaces":["operator-access"],"token_policies":["oa-admin"],"token_ttl":3600}' \
    | bao_root POST auth/kubernetes/role/operator-access-admin
  curl -fsS -H @<(printf 'X-Vault-Token: %s\n' "$BAO_ROOT_TOKEN") "${BAO}/v1/sys/audit" \
    | jq -r '.data // . | to_entries[] | select(.value | type == "object" and has("type")) | "audit device \(.key) type \(.value.type) file_path \(.value.options.file_path)"' || true
  echo '{}' | bao_root POST auth/token/revoke-self
  unset BAO_ROOT_TOKEN
  echo "initialised, unsealed and configured; root token revoked"
elif [ "$sealed" = "true" ]; then
  setup_fail "OpenBao is initialised and sealed: its unseal key went with the bootstrap that created it. Run task testbed:down, then this again."
else
  echo "OpenBao is initialised and unsealed; configuration kept"
fi
kc -n openbao wait --for=condition=Ready pod/openbao-0 --timeout=120s

step "Git server ($(basename "$GIT_SERVER_IMAGE"))"
kc apply -f "${HERE}/manifests/git-server.yaml"
# The image tag does not change between builds of the proof: restart to run the build
# above. The repositories are on the volume and survive the restart.
kc -n gitops rollout restart deployment/git
kc -n gitops rollout status deployment/git --timeout=300s

step "Argo CD ${ARGOCD_VERSION} (chart ${ARGOCD_CHART_VERSION}), service key ${KEY_ID} in argocd-gpg-keys-cm"
hc upgrade --install argocd argo-cd --repo "$ARGOCD_CHART_REPO" --version "$ARGOCD_CHART_VERSION" \
  -n argocd --create-namespace -f "${HERE}/values/argocd.yaml" \
  --set-file "configs.gpg.keys.${KEY_ID}=${WORK}/service-key.asc" --wait --timeout 10m

step "platform repository: the tenant chart and this cluster's values"
api_endpoint="$(kc get endpointslices -n default -l kubernetes.io/service-name=kubernetes -o json \
  | jq -r '.items[0] | "\(.endpoints[0].addresses[0]) \(.ports[0].port)"')"
read -r api_addr api_port <<EOF_API
${api_endpoint}
EOF_API
echo "API server endpoint: ${api_addr}:${api_port}"
pf_start gitops svc/git 8080
GIT_URL="http://127.0.0.1:${PF_PORT}/git"
repo="${WORK}/platform"
git_local() { git -c "user.name=platform" -c "user.email=platform@cad.local" -c commit.gpgsign=false -C "$repo" "$@"; }
wait_for 60 "git server" git ls-remote "${GIT_URL}/platform.git"
git clone --quiet "${GIT_URL}/platform.git" "$repo" 2>/dev/null
git_local checkout --quiet -B main
rm -rf "${repo}/charts/tenant"
mkdir -p "${repo}/charts/tenant"
cp -R "${ROOT}/reference/charts/tenant/Chart.yaml" "${ROOT}/reference/charts/tenant/values.yaml" \
  "${ROOT}/reference/charts/tenant/values.schema.json" "${ROOT}/reference/charts/tenant/templates" "${repo}/charts/tenant/"
printf '# Written by reference/gitops/bootstrap/up.sh for cluster %s.\nplatform:\n  apiServer:\n    cidr: %s/32\n    port: %s\n' \
  "$PROFILE" "$api_addr" "$api_port" > "${repo}/charts/tenant/values-cluster.yaml"
git_local add -A .
if git_local diff --cached --quiet; then
  echo "platform repository unchanged"
else
  git_local commit --quiet -m "platform: tenant chart $(yq -r .version "${ROOT}/reference/charts/tenant/Chart.yaml")"
  GIT_CONFIG_COUNT=1 GIT_CONFIG_KEY_0=http.extraHeader \
    GIT_CONFIG_VALUE_0="Authorization: Basic $(printf 'platform:%s' "$PLATFORM_GIT_PW" | base64 | tr -d '\n')" \
    git -C "$repo" push --quiet origin main
  echo "platform repository: pushed $(git_local rev-parse --short HEAD)"
fi
unset PLATFORM_GIT_PW

step "AppProject tenants (sourceIntegrity strict, key ${KEY_ID}) and ApplicationSet tenants"
sed "s/__SERVICE_KEY_ID__/${KEY_ID}/" "${HERE}/manifests/appproject.yaml" | kc apply -f -
kc apply -f "${ROOT}/reference/gitops/applicationset.yaml"

step "registry cluster, shared cluster, tenant-manager"
wait_for 600 "CloudNativePG cluster control-plane/registry" cluster_ready control-plane registry
wait_for 600 "CloudNativePG cluster data/shared" cluster_ready data shared
hc upgrade --install tenant-manager "${ROOT}/reference/charts/tenant-manager" -n control-plane \
  -f "${ROOT}/reference/charts/tenant-manager/examples/proof.yaml" --wait --timeout 5m
# The image tag does not change between builds of the proof: restart to run the build above.
kc -n control-plane rollout restart deployment/tenant-manager
kc -n control-plane rollout status deployment/tenant-manager --timeout=300s

echo
echo "bootstrap done in $((SECONDS - started)) s"
