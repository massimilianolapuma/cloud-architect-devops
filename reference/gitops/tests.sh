#!/usr/bin/env bash
# Assertions on the ApplicationSets and the AppProject of the tenants, without a cluster; run by
# reference/charts/check.sh.
#   tests.sh <tmpdir>
# What they must keep: a fixed project, two values and no more from the generator, five for a product, no source of
# files that is read without being verified, and a project that knows every repository and kind.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "${HERE}/../.." && pwd)"
TMP="${1:?usage: tests.sh <tmpdir>}"
SETS="${TMP}/applicationsets.yaml"
PROJECT="${HERE}/bootstrap/manifests/appproject.yaml"
PLACEHOLDER="sha256:$(printf '0%.0s' $(seq 64))"
fails=0
expect() { # expect <description> <actual> <expected>
  if [ "$2" = "$3" ]; then echo "  ok   $1"; else echo "  FAIL $1: expected '$3', got '$2'"; fails=$((fails + 1)); fi
}
lines() { grep -v '^---$' | sed '/^$/d' | tr '\n' ' ' | sed 's/ $//'; }
s() { yq -r "$1" "$SETS" | lines; }
p() { yq -r "$1" "$PROJECT" | lines; }

bash "${HERE}/applicationsets.sh" "$PLACEHOLDER" > "$SETS"

# --- two Applications for each tenant: the platform's part, and the product's -----------------------------------------
of() { yq -r "select(.metadata.name == \"$1\") | $2" "$SETS" | lines; } # of <ApplicationSet> <expression>
expect "two ApplicationSets for the platform's part, two for the products', by environment" "$(s '.metadata.name + ":" + (.spec.generators[0].selector.matchExpressions[0].values | join(","))')" \
  "tenants-nonprod:dev,test,preprod tenants-prod:prod products-nonprod:dev,test,preprod products-prod:prod"
expect "nothing of the templates is left" "$(grep -v '^ *#' "$SETS" | grep -c '__[A-Z]*__' || true)" "0"
expect "a retry takes the newest commit, in all of them" "$(s '.spec.template.spec.syncPolicy.retry.refresh')" "true true true true"
expect "a refused build is given up after five tries: a returned file waits for their end; the platform's part tries ten times" "$(s '.metadata.name + ":" + (.spec.template.spec.syncPolicy.retry | (.limit | tostring) + " " + .backoff.duration + " " + (.backoff.factor | tostring) + " " + .backoff.maxDuration)')" \
  "tenants-nonprod:10 10s 2 2m tenants-prod:10 10s 2 2m products-nonprod:5 10s 2 2m products-prod:5 10s 2 2m"
expect "each has the finalizer: with it goes what it made" "$(s '.spec.template.metadata.finalizers | join(",")' | tr ' ' '\n' | sort -u)" "resources-finalizer.argocd.argoproj.io"
for set in tenants-nonprod tenants-prod; do
  expect "${set}: project, name and label" "$(of "$set" '.spec.template | .spec.project + " " + .metadata.name + " " + (.metadata.labels | to_entries | .[] | .key + "=" + .value)')" "tenants tenant-{{ .id }} tenant.cad/id={{ .id }}"
  expect "${set}: only the tenant files: a release repository that is ill holds nobody's platform part up" "$(of "$set" '.spec.generators[] | (keys | sort | join(",")) + " " + (.git.repoURL | sub(".*/", "")) + ":" + .git.files[0].path')" "git,selector tenants.git:tenants/*.yaml"
  expect "${set}: the platform's chart and the tenant files, no product" "$(of "$set" '.spec.template.spec.sources[] | (.repoURL | sub(".*/", "")) + ":" + (.helm.releaseName // .ref)')" "platform.git:tenant tenants.git:tenants"
  expect "${set}: a sync stops at an object of another Application, and never empties a tenant by itself" "$(of "$set" '.spec.template.spec.syncPolicy | (.syncOptions | join(",")) + " " + (.automated | to_json(0))')" 'RespectIgnoreDifferences=true,FailOnSharedResource=true {"prune":true,"selfHeal":true}'
  expect "${set}: what a premium server was made from is not compared" "$(of "$set" '.spec.template.spec.ignoreDifferences[] | .kind + ":" + (.jsonPointers | join(","))')" "Cluster:/spec/bootstrap,/spec/externalClusters"
  expect "${set}: what the template takes from the generator" "$(yq -o=json "select(.metadata.name == \"${set}\") | .spec.template" "$SETS" | grep -o '{{[^}]*}}' | sort -u | tr '\n' ' ')" "{{ .cluster }} {{ .id }} "
done
for pair in "products-nonprod releases" "products-prod releases-prod"; do
  read -r set repo <<<"$pair"
  # Not tenant.cad/id: whoever asks for a tenant's Application by that label means the platform's.
  expect "${set}: project, name and label" "$(of "$set" '.spec.template | .spec.project + " " + .metadata.name + " " + (.metadata.labels | to_entries | .[] | .key + "=" + .value)')" "products tenant-{{ .id }}--product tenant.cad/product-of={{ .id }}"
  expect "${set}: the tenant files are the base, the release files are joined on env, id and generation" "$(of "$set" '.spec.generators[0].merge | (.mergeKeys | join(",")) + " " + (.generators[] | (.git.repoURL | sub(".*/", "")) + ":" + .git.files[0].path)')" \
    "env,id,generation tenants.git:tenants/*.yaml env,id,generation ${repo}.git:*/releases/local/*.yaml"
  expect "${set}: the product's chart, the tenant files, the release files" "$(of "$set" '.spec.template.spec.sources[] | (.repoURL | sub(".*/", "")) + ":" + (.helm.releaseName // .ref)')" "product:product tenants.git:tenants ${repo}.git:releases"
  # A product is empty often: the placeholder, an arrival. Without allowEmpty Argo CD would keep its last objects.
  expect "${set}: a sync stops at an object of another Application, and may leave nothing" "$(of "$set" '.spec.template.spec.syncPolicy | (.syncOptions | join(",")) + " " + (.automated | to_json(0))')" 'FailOnSharedResource=true {"prune":true,"selfHeal":true,"allowEmpty":true}'
  expect "${set}: the chart is taken by digest and told which" "$(of "$set" '.spec.template.spec.sources[0] | (.targetRevision == (.helm.parameters[] | select(.name == "expectedChart") | .value))')" "true"
  expect "${set}: values files: the chart's own win, and a missing release file is for the chart to judge" "$(of "$set" '.spec.template.spec.sources[0].helm | (.valueFiles | join(" ")) + " " + (.ignoreMissingValueFiles | tostring)')" \
    '$tenants/tenants/{{ .id }}.yaml $releases/{{ .env }}/releases/local/{{ .id }}.yaml values.yaml true'
  expect "${set}: what the template takes from the generator" "$(yq -o=json "select(.metadata.name == \"${set}\") | .spec.template" "$SETS" | grep -o '{{[^}]*}}' | sort -u | tr '\n' ' ')" \
    "{{ .cluster }} {{ .env }} {{ .generation }} {{ .id }} {{ dig \\\"release\\\" \\\"chart\\\" \\\"${PLACEHOLDER}\\\" . }} "
done
expect "the destination is the cluster of the tenant file" "$(yq -r '.spec.template.spec.destination | .name + "/" + .namespace' "$SETS" | grep -v '^---$' | sort -u)" "{{ .cluster }}/tenant-{{ .id }}"

# A source used only for its values files is not verified (reference/charts/README.md): each has a path
# that makes Argo CD generate it, and renders nothing.
expect "every source of files is generated, so verified, and renders nothing" \
  "$(s '.spec.template.spec.sources[] | select(has("ref")) | .ref + ":" + .path + ":" + .directory.include')" \
  "tenants:.:verify-only.none tenants:.:verify-only.none tenants:.:verify-only.none releases:.:verify-only.none tenants:.:verify-only.none releases:.:verify-only.none"
for set in tenants products; do
  PROJECT="$([ "$set" = tenants ] && echo "$PROJECT" || echo "${HERE}/bootstrap/manifests/appproject-products.yaml")"
  expect "the file is the project ${set}" "$(p '.metadata.name')" "$set"
  while read -r url; do
    expect "project ${set} knows ${url##*/}" "$(url="$url" p '.spec.sourceRepos[] | select(. == strenv(url))')" "$url"
  done < <(yq -r "select(.spec.template.spec.project == \"${set}\") | .spec.template.spec.sources[].repoURL" "$SETS" | grep -v '^---$' | sort -u)
  while read -r url; do
    expect "project ${set}: ${url##*/} is verified in mode strict" "$(url="$url" p '.spec.sourceIntegrity.git.policies[] | select(.repos[].url == strenv(url)) | .gpg.mode')" "strict"
  done < <(yq -r "select(.spec.template.spec.project == \"${set}\") | .spec.template.spec.sources[] | select(has(\"ref\")) | .repoURL" "$SETS" | grep -v '^---$' | sort -u)
done
expect "keys: the tenants repository trusts the service, a release repository its writer and the emergency key" \
  "$(p '.spec.sourceIntegrity.git.policies[] | (.repos[0].url | sub(".*/", "")) + ":" + (.gpg.keys | join(","))')" \
  "tenants.git:__SERVICE_KEY_ID__ releases.git:__WRITER_KEY_ID__,__EMERGENCY_KEY_ID__ releases-prod.git:__WRITER_PROD_KEY_ID__,__EMERGENCY_KEY_ID__"
# The products are written as the account of their namespace: only with both of these, written out as text.
expect "impersonation is on, and a project without an entry does not sync" \
  "$(yq -r '.configs.cm | [.["application.sync.impersonation.enabled"], .["application.sync.impersonation.enforced"]] | map(tag + " " + .) | join(",")' "${HERE}/bootstrap/values/argocd.yaml")" "!!str true,!!str true"
PROJECT="${HERE}/bootstrap/manifests/appproject.yaml"
expect "keys of the platform's project" "$(p '.spec.sourceIntegrity.git.policies[] | (.repos[0].url | sub(".*/", "")) + ":" + (.gpg.keys | join(","))')" "tenants.git:__SERVICE_KEY_ID__"
expect "argocd is not a destination" "$(p '.spec.destinations[].namespace')" "tenant-* data provisioning"
expect "one cluster-scoped kind" "$(p '.spec.clusterResourceWhitelist[].kind')" "Namespace"

# Exactly the kinds of the tenant chart, in every state that has an example. What a product may have is the other project's.
expect "the project tenants has the kinds that the tenant chart renders, and no other" "$(p '.spec.namespaceResourceWhitelist[].kind' | tr ' ' '\n' | sort | tr '\n' ' ')" \
  "$(for e in "${ROOT}"/reference/charts/tenant/examples/*.yaml "${HERE}"/tenants/examples/*.yaml; do for part in tenant rehearsal; do helm template t "${ROOT}/reference/charts/tenant" -n t -f "$e" \
      -f "${ROOT}/reference/charts/tenant/testdata/cluster.yaml" --set-string "expectedId=$(yq -r .id "$e"),expectedCluster=in-cluster,platform.part=${part}" | yq -r .kind | grep -v '^---$' || true; done; done | grep -vx -e Namespace -e null | sort -u | tr '\n' ' ')"

# Two kinds that only the tenant chart may have, for the folder of a move.
expect "the release writer lets no claim and no Pod into a product chart" "$(node --input-type=module -e "import { KINDS } from '${ROOT}/reference/gitops-promotion/writer/chart.mjs'; console.log(['PersistentVolumeClaim', 'Pod'].filter((k) => KINDS.has(k)).join(' '))")" ""

# Both charts read the tenant file and both schemas are closed: a field that the product chart does not
# know stops the product's Application.
expect "fields of a tenant file that the product chart refuses" "$(node --input-type=module -e "
  import { readFileSync } from 'node:fs';
  const fields = (f) => Object.keys(JSON.parse(readFileSync(f, 'utf8')).properties);
  const known = fields('${ROOT}/reference/gitops-promotion/charts/product/values.schema.json');
  console.log(fields('${ROOT}/reference/charts/tenant/values.schema.json').filter((f) => !['platform', 'expectedCluster'].includes(f) && !known.includes(f)).join(' '))")" ""

# One Application more for a tenant, its rehearsal at the source: the same project, tenant file, order of
# values and verified source as the first one, and one parameter more.
R="${HERE}/rehearsals.yaml"
r() { yq -r "$1" "$R" | lines; }
first() { yq -r "select(.metadata.name == \"tenants-prod\") | $1" "$SETS" | lines; }
expect "rehearsal: the same project, never templated" "$(r '.spec.template.spec.project')" "$(first '.spec.template.spec.project')"
expect "rehearsal: the platform's chart, with the same files" "$(r '.spec.template.spec.sources[0] | .repoURL + " " + .path + " " + (.helm.valueFiles | join(" "))')" \
  "$(first '.spec.template.spec.sources[0] | .repoURL + " " + .path + " " + (.helm.valueFiles | join(" "))')"
expect "rehearsal: one parameter more" "$(r '.spec.template.spec.sources[0].helm.parameters[] | .name + "=" + .value')" \
  "$(first '.spec.template.spec.sources[0].helm.parameters[] | .name + "=" + .value') platform.part=rehearsal"
expect "rehearsal: the tenants repository is verified in the same way" "$(r '.spec.template.spec.sources[1] | to_json(0)')" "$(first '.spec.template.spec.sources[1] | to_json(0)')"
expect "rehearsal: a sync stops at an object of another Application" "$(r '.spec.template.spec.syncPolicy.syncOptions | join(",")')" "FailOnSharedResource=true"
expect "rehearsal: two sources, no product" "$(r '.spec.template.spec.sources | length')" "2"
expect "rehearsal: only for an active tenant in no move" "$(r '.spec.generators[0].selector.matchExpressions[] | .key + ":" + .operator + ":" + ((.values // []) | join(","))')" \
  "rehearsal.stop:Exists: lifecycle:In:active move:DoesNotExist:"
expect "rehearsal: a name that no id can have, and gone with its Job" "$(r '.spec.template.metadata | .name + " " + .finalizers[0]')" "tenant-{{ .id }}--rehearsal resources-finalizer.argocd.argoproj.io"

# The placeholder of the products' ApplicationSets is a chart that renders nothing.
expect "the placeholder chart renders nothing" "$(helm template p "${ROOT}/reference/gitops-promotion/charts/placeholder")" ""

if [ "$fails" -ne 0 ]; then echo "ApplicationSets and AppProject: ${fails} assertion(s) failed" >&2; exit 1; fi
echo "ApplicationSets and AppProject: all assertions passed"
