#!/usr/bin/env bash
# The stage of the promotion piece, then this piece's tenant chart, product charts and image.
set -euo pipefail
# shellcheck source=lib.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
bash "${GP}/up.sh"
require_machine "$ROOT"
trap finish EXIT
step "the image of the ${DR_STACK} stack, built in the cluster"
if [ "$DR_STACK" = dotnet ]; then
  context="${STATE}/image"; dockerfile=Dockerfile.dotnet; bash "${DRC}/image.sh" "$context"
else context="$DR"; dockerfile=cluster/Dockerfile; fi
# A failed build ends with 0 and may say nothing, so the image is looked up afterwards.
mk image build -t "$DR_IMAGE" -f "$dockerfile" "$context" 2>&1 | tail -3
image_there "$DR_IMAGE" || setup_fail "the image was not built"
connect
step "the tenant chart with one login per release; the ApplicationSet hands it the release file"
sync_clone platform
node "${DR}/charts/compose.mjs" tenant "${STATE}/platform/tenant" >/dev/null
push_as platform none "one login per release"
f="${STATE}/applicationset.yaml"
sed "s#valueFiles: \['\$tenants/tenants/{{ .id }}.yaml', values.yaml\]#ignoreMissingValueFiles: true\n            valueFiles: ['\$tenants/tenants/{{ .id }}.yaml', '\$releases/{{ .env }}/releases/local/{{ .id }}.yaml', values.yaml]#; s|__NAME__|gp-prod|; s|__ENVS__|prod|; s|__RELEASES__|releases-prod|g; s|__CHART__|{{ dig \"release\" \"chart\" \"$(digest placeholder)\" . }}|g; s|__REFRESH__|true|" "${GP}/manifests/applicationset.yaml" > "$f"
grep -q "releases/local/{{ .id }}.yaml', values.yaml" "$f" || setup_fail "the ApplicationSet was not changed"
kc apply -f "$f"
kc -n argocd patch appproject gitops-promotion --type json -p '[{"op": "add", "path": "/spec/namespaceResourceWhitelist/-", "value": {"group": "batch", "kind": "CronJob"}}]' >/dev/null
step "the certificate of the server's CA, without its key, for the tenants"
kc apply -f "${DRC}/ca.yaml" >/dev/null
ca_there() { [ "$(secret_field data shared-ca-cert 'ca\.crt')" = "$(secret_field data shared-ca 'ca\.crt')" ]; }
until_ok 120 ca_there || setup_fail "the Secret data/shared-ca-cert was not made"
[ "$(kc -n data get secret shared-ca-cert -o json | jq -r '.data | keys | join(" ")')" = ca.crt ] || setup_fail "data/shared-ca-cert holds more than the certificate"
step "the product's charts"
node --input-type=module - "$DR" "$GP" "$STATE" "$CHARTS_URL" "$GP_PRODUCT_DIGEST" "$DR_IMAGE" <<'EOF_JS'
import { execFileSync } from 'node:child_process';
import { writeFileSync } from 'node:fs';
const [dr, gp, state, url, imageDigest, localImage] = process.argv.slice(2);
const { composeProduct } = await import(`${dr}/charts/compose.mjs`); const { packChart, pushChart } = await import(`${gp}/writer/oci.mjs`);
for (const version of ['1.5.1', '1.6.1', '1.6.2', '1.7.0', '1.7.1']) {
  const dir = composeProduct(`${state}/dr/${version}/product`, { version, commit: '5'.repeat(40), imageDigest, localImage, schedule: '* * * * *', batchPause: 0.8 });
  execFileSync('helm', ['package', dir, '-d', `${state}/dr/tgz`], { stdio: 'ignore' });
  const d = await pushChart(url, packChart(`${state}/dr/tgz/product-${version}.tgz`)); writeFileSync(`${state}/digests/${version}`, d); console.log(`  ${version}: ${d}`);
}
EOF_JS
for id in gp-acme gp-beta gp-full; do expect 420 "${id}, without a release file, is as before" "$id" on_placeholder "$id"; done
FINISHED=yes
