#!/usr/bin/env bash
# Assertions on the ApplicationSets and the AppProject of the tenants, without a cluster; run by
# reference/charts/check.sh.
#   tests.sh <tmpdir>
# What they must keep: a fixed project, five values and no more from the generator, no source of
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

expect "one ApplicationSet per release repository" "$(s '.metadata.name')" "tenants-nonprod tenants-prod"
expect "each reads its own environments" "$(s '.spec.generators[0].selector.matchExpressions[0].values | join(",")')" "dev,test,preprod prod"
expect "the tenant files are the base, the release files are joined" "$(s '.spec.generators[0].merge.generators[].git | (.repoURL | sub(".*/", "")) + ":" + .files[0].path')" \
  "tenants.git:tenants/*.yaml releases.git:*/releases/local/*.yaml tenants.git:tenants/*.yaml releases-prod.git:*/releases/local/*.yaml"
expect "joined on env, id and generation" "$(s '.spec.generators[0].merge.mergeKeys | join(",")')" "env,id,generation env,id,generation"
expect "the project is fixed" "$(s '.spec.template.spec.project')" "tenants tenants"
expect "the destination is the cluster of the tenant file" "$(s '.spec.template.spec.destination | .name + "/" + .namespace')" \
  "{{ .cluster }}/tenant-{{ .id }} {{ .cluster }}/tenant-{{ .id }}"
expect "a sync stops at an object of another Application" "$(s '.spec.template.spec.syncPolicy.syncOptions | join(",")')" "RespectIgnoreDifferences=true,FailOnSharedResource=true RespectIgnoreDifferences=true,FailOnSharedResource=true"
expect "a retry takes the newest commit" "$(s '.spec.template.spec.syncPolicy.retry.refresh')" "true true"
expect "what the template takes from the generator" "$(yq -o=json '.spec.template' "$SETS" | grep -o '{{[^}]*}}' | sort -u | tr '\n' ' ')" \
  "{{ .cluster }} {{ .env }} {{ .generation }} {{ .id }} {{ dig \\\"release\\\" \\\"chart\\\" \\\"${PLACEHOLDER}\\\" . }} "
expect "the product chart is taken by digest and told which" "$(s '.spec.template.spec.sources[1] | (.targetRevision == (.helm.parameters[] | select(.name == "expectedChart") | .value))')" "true true"
expect "values files of the product chart: its own values win" "$(yq -r 'select(.metadata.name == "tenants-prod") | .spec.template.spec.sources[1].helm.valueFiles | join(" ")' "$SETS")" \
  '$tenants/tenants/{{ .id }}.yaml $releases/{{ .env }}/releases/local/{{ .id }}.yaml values.yaml'

# A source used only for its values files is not verified (reference/charts/README.md): each has a path
# that makes Argo CD generate it, and renders nothing.
expect "every source of files is generated, so verified, and renders nothing" \
  "$(s '.spec.template.spec.sources[] | select(has("ref")) | .ref + ":" + .path + ":" + .directory.include')" \
  "tenants:.:verify-only.none releases:.:verify-only.none tenants:.:verify-only.none releases:.:verify-only.none"
while read -r url; do
  expect "project knows ${url##*/}" "$(url="$url" p '.spec.sourceRepos[] | select(. == strenv(url))')" "$url"
done < <(yq -r '.spec.template.spec.sources[].repoURL' "$SETS" | grep -v '^---$' | sort -u)
while read -r url; do
  expect "${url##*/} is verified in mode strict" "$(url="$url" p '.spec.sourceIntegrity.git.policies[] | select(.repos[].url == strenv(url)) | .gpg.mode')" "strict"
done < <(yq -r '.spec.template.spec.sources[] | select(has("ref")) | .repoURL' "$SETS" | grep -v '^---$' | sort -u)
expect "keys: the tenants repository trusts the service, a release repository its writer and the emergency key" \
  "$(p '.spec.sourceIntegrity.git.policies[] | (.repos[0].url | sub(".*/", "")) + ":" + (.gpg.keys | join(","))')" \
  "tenants.git:__SERVICE_KEY_ID__ releases.git:__WRITER_KEY_ID__,__EMERGENCY_KEY_ID__ releases-prod.git:__WRITER_PROD_KEY_ID__,__EMERGENCY_KEY_ID__"
expect "argocd is not a destination" "$(p '.spec.destinations[].namespace')" "tenant-* data provisioning"
expect "one cluster-scoped kind" "$(p '.spec.clusterResourceWhitelist[].kind')" "Namespace"

# Every kind that the release writer lets into a product chart, and every kind of the tenant chart.
allowed=" $(p '.spec.namespaceResourceWhitelist[].kind') Namespace "
for kind in $(node --input-type=module -e "import { KINDS } from '${ROOT}/reference/gitops-promotion/writer/chart.mjs'; console.log([...KINDS].join(' '))") \
  $(for e in "${ROOT}"/reference/charts/tenant/examples/*.yaml "${HERE}"/tenants/examples/*.yaml; do helm template t "${ROOT}/reference/charts/tenant" -n t -f "$e" \
      -f "${ROOT}/reference/charts/tenant/testdata/cluster.yaml" --set-string "expectedId=$(yq -r .id "$e"),expectedCluster=in-cluster" | yq -r .kind | grep -v '^---$'; done | sort -u); do
  case "$allowed" in *" ${kind} "*) ;; *) expect "project allows ${kind}" "refused" "allowed" ;; esac
done
for kind in StatefulSet Secret ClusterRole; do
  case "$allowed" in *" ${kind} "*) expect "project refuses ${kind}" "allowed" "refused" ;; *) echo "  ok   project refuses ${kind}" ;; esac
done

# Two kinds that only the tenant chart may have, for the folder of a move.
expect "the release writer lets no claim and no Pod into a product chart" "$(node --input-type=module -e "import { KINDS } from '${ROOT}/reference/gitops-promotion/writer/chart.mjs'; console.log(['PersistentVolumeClaim', 'Pod'].filter((k) => KINDS.has(k)).join(' '))")" ""

# Both charts read the tenant file and both schemas are closed: a field that the product chart does not
# know stops the whole Application of the tenant.
expect "fields of a tenant file that the product chart refuses" "$(node --input-type=module -e "
  import { readFileSync } from 'node:fs';
  const fields = (f) => Object.keys(JSON.parse(readFileSync(f, 'utf8')).properties);
  const known = fields('${ROOT}/reference/gitops-promotion/charts/product/values.schema.json');
  console.log(fields('${ROOT}/reference/charts/tenant/values.schema.json').filter((f) => !['platform', 'expectedCluster'].includes(f) && !known.includes(f)).join(' '))")" ""

# The second Application of a tenant, its rehearsal at the source: the same project, tenant file, order of
# values and verified source as the first one, and one parameter more.
R="${HERE}/rehearsals.yaml"
r() { yq -r "$1" "$R" | lines; }
first() { yq -r "select(.metadata.name == \"tenants-prod\") | $1" "$SETS" | lines; }
expect "rehearsal: the same project, never templated" "$(r '.spec.template.spec.project')" "$(first '.spec.template.spec.project')"
expect "rehearsal: the platform's chart, with the same files" "$(r '.spec.template.spec.sources[0] | .repoURL + " " + .path + " " + (.helm.valueFiles | join(" "))')" \
  "$(first '.spec.template.spec.sources[0] | .repoURL + " " + .path + " " + (.helm.valueFiles | join(" "))')"
expect "rehearsal: one parameter more" "$(r '.spec.template.spec.sources[0].helm.parameters[] | .name + "=" + .value')" \
  "$(first '.spec.template.spec.sources[0].helm.parameters[] | .name + "=" + .value') platform.part=rehearsal"
expect "rehearsal: the tenants repository is verified in the same way" "$(r '.spec.template.spec.sources[1] | to_json(0)')" "$(first '.spec.template.spec.sources[2] | to_json(0)')"
expect "rehearsal: a sync stops at an object of another Application" "$(r '.spec.template.spec.syncPolicy.syncOptions | join(",")')" "FailOnSharedResource=true"
expect "rehearsal: two sources, no product" "$(r '.spec.template.spec.sources | length')" "2"
expect "rehearsal: only for an active tenant in no move" "$(r '.spec.generators[0].selector.matchExpressions[] | .key + ":" + .operator + ":" + ((.values // []) | join(","))')" \
  "rehearsal.stop:Exists: lifecycle:In:active move:DoesNotExist:"
expect "rehearsal: a name that no id can have, and gone with its Job" "$(r '.spec.template.metadata | .name + " " + .finalizers[0]')" "tenant-{{ .id }}--rehearsal resources-finalizer.argocd.argoproj.io"

# The placeholder of the ApplicationSet is a chart that renders nothing.
expect "the placeholder chart renders nothing" "$(helm template p "${ROOT}/reference/gitops-promotion/charts/placeholder")" ""

if [ "$fails" -ne 0 ]; then echo "ApplicationSets and AppProject: ${fails} assertion(s) failed" >&2; exit 1; fi
echo "ApplicationSets and AppProject: all assertions passed"
