#!/usr/bin/env bash
# task charts:check (plan Task 10, PC18). Offline apart from downloads of pinned
# schemas; needs no cluster and no Podman machine, so it runs in verify and CI.
#   1. helm lint --strict on each chart with each example values file, and the tenant files of a move (reference/gitops/tenants/examples);
#   2. helm template, then kubeconform -strict against Kubernetes 1.37.0 and the
#      CRDs of the pinned CloudNativePG, External Secrets and Argo CD versions;
#   3. the behaviour assertions of each chart (tests.sh);
#   4. the sum of the memory requests of each render, and a failure if any
#      container lacks a CPU or memory request or limit;
#   5. the policies around a tenant's two Applications (reference/gitops/fence), against what the tenant chart and the sample product render;
#   6. the assertions on the ApplicationSets and the AppProject (reference/gitops/tests.sh), and
#      kubeconform on them and on the bootstrap manifests.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "${HERE}/../.." && pwd)"
# shellcheck source=../gitops/bootstrap/versions.sh
. "${ROOT}/reference/gitops/bootstrap/versions.sh"

for tool in helm kubeconform yq node curl go; do
  command -v "$tool" >/dev/null || { echo "charts:check needs ${tool}" >&2; exit 1; }
done

TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT

echo "==> CRD schemas (CloudNativePG ${CNPG_VERSION}, External Secrets ${ESO_VERSION}, Argo CD ${ARGOCD_VERSION})"
mkdir -p "${TMP}/crds"
crd_urls=(
  "https://raw.githubusercontent.com/cloudnative-pg/cloudnative-pg/${CNPG_VERSION}/config/crd/bases/postgresql.cnpg.io_clusters.yaml"
  "https://raw.githubusercontent.com/cloudnative-pg/cloudnative-pg/${CNPG_VERSION}/config/crd/bases/postgresql.cnpg.io_databases.yaml"
  "https://raw.githubusercontent.com/cloudnative-pg/cloudnative-pg/${CNPG_VERSION}/config/crd/bases/postgresql.cnpg.io_databaseroles.yaml"
  "https://raw.githubusercontent.com/external-secrets/external-secrets/${ESO_VERSION}/config/crds/bases/external-secrets.io_externalsecrets.yaml"
  "https://raw.githubusercontent.com/external-secrets/external-secrets/${ESO_VERSION}/config/crds/bases/external-secrets.io_secretstores.yaml"
  "https://raw.githubusercontent.com/external-secrets/external-secrets/${ESO_VERSION}/config/crds/bases/generators.external-secrets.io_passwords.yaml"
  "https://raw.githubusercontent.com/argoproj/argo-cd/${ARGOCD_VERSION}/manifests/crds/application-crd.yaml"
  "https://raw.githubusercontent.com/argoproj/argo-cd/${ARGOCD_VERSION}/manifests/crds/applicationset-crd.yaml"
  "https://raw.githubusercontent.com/argoproj/argo-cd/${ARGOCD_VERSION}/manifests/crds/appproject-crd.yaml"
)
i=0
for url in "${crd_urls[@]}"; do
  i=$((i + 1))
  curl -fsSL --retry 3 -o "${TMP}/crds/${i}.yaml" "$url"
done
node "${ROOT}/tools/crd-schemas.mjs" "${TMP}/schemas" "${TMP}"/crds/*.yaml

validate() { # validate <file>...
  kubeconform -strict -summary -kubernetes-version "$K8S_SCHEMA_VERSION" \
    -cache "${TMP}/cache" -schema-location default \
    -schema-location "${TMP}/schemas/{{.Group}}/{{.ResourceKind}}_{{.ResourceAPIVersion}}.json" "$@"
}
mkdir -p "${TMP}/cache"

summary=()
for chart in tenant tenant-manager; do
  dir="${HERE}/${chart}"
  for example in "${dir}"/examples/*.yaml $( [ "$chart" = tenant ] && ls "${ROOT}"/reference/gitops/tenants/examples/*.yaml ); do
    name="${chart}/$(basename "$example" .yaml)"
    echo "==> ${name}"
    args=()
    if [ "$chart" = "tenant" ]; then
      # The tenant file first and the platform's values after it, and the id and the cluster that
      # the generator read, as in reference/gitops/applicationset.yaml.
      args+=(-f "$example" -f "${dir}/values.yaml" -f "${dir}/testdata/cluster.yaml" --set-string "expectedId=$(yq -r '.id' "$example"),expectedCluster=$(yq -r '.cluster' "$example")")
    else
      args+=(-f "$example")
    fi
    helm lint --strict "$dir" "${args[@]}"
    out="${TMP}/$(echo "$name" | tr '/' '_').yaml"
    helm template "$chart" "$dir" --namespace "$( [ "$chart" = tenant ] && echo "tenant-$(yq -r '.id' "$example")" || echo control-plane)" \
      "${args[@]}" > "$out"
    validate "$out"
    line="$(node "${ROOT}/tools/chart-memory.mjs" "$name" < "$out" | tee /dev/stderr | tail -n1)"
    summary+=("$line")
  done
  echo "==> ${chart}: behaviour assertions"
  bash "${dir}/tests.sh" "$TMP"
done

echo "==> the fence admits what the tenant chart renders, and nothing else"
node --test "${ROOT}/reference/gitops/fence/fence.check.mjs"

echo "==> OpenBao listens with TLS only, and nothing leaves the check out"
node --test "${ROOT}/reference/gitops/bootstrap/openbao-chart.check.mjs"

echo "==> ApplicationSets and AppProject: assertions"
bash "${ROOT}/reference/gitops/tests.sh" "$TMP"

echo "==> ApplicationSets and bootstrap manifests"
validate "${TMP}/applicationsets.yaml" "${ROOT}/reference/gitops/rehearsals.yaml" "${ROOT}/reference/gitops/fence/tenant-fence.yaml" "${ROOT}/reference/gitops/fence/product-fence.yaml" "${ROOT}"/reference/gitops/bootstrap/manifests/*.yaml

echo "==> pinned images agree with versions.sh"
same() { # same <what> <actual> <expected>
  if [ "$2" != "$3" ]; then echo "version drift: $1 is '$2', versions.sh says '$3'" >&2; exit 1; fi
  echo "  $1: $2"
}
same "PostgreSQL (tenant chart)" "$(yq -r '.platform.premium.image' "${HERE}/tenant/values.yaml")" "$PG_IMAGE"
for img in $(yq -r 'select(.kind == "Cluster") | .spec.imageName' "${ROOT}/reference/gitops/bootstrap/manifests/postgres.yaml" | grep -v '^---$'); do
  same "PostgreSQL (bootstrap clusters)" "$img" "$PG_IMAGE"
done
same "provisioner (tenant chart)" "$(yq -r '.platform.provisioning.image' "${HERE}/tenant/values.yaml")" "$PROVISIONER_IMAGE"
same "tenant-manager (chart)" "$(yq -r '.image' "${HERE}/tenant-manager/values.yaml")" "$TENANT_MANAGER_IMAGE"
same "registry" "$(yq -r 'select(.kind == "Deployment") | .spec.template.spec.containers[0].image' "${ROOT}/reference/gitops/bootstrap/manifests/registry.yaml" | grep -v '^---$')" "$REGISTRY_IMAGE"
same "git server" "$(yq -r 'select(.kind == "Deployment") | .spec.template.spec.containers[0].image' "${ROOT}/reference/gitops/bootstrap/manifests/git-server.yaml" | grep -v '^---$')" "$GIT_SERVER_IMAGE"

echo
echo "Sum of memory requests per render (PC18):"
printf '  %s\n' "${summary[@]}"
echo "charts:check OK"
