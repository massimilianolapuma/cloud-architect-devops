#!/usr/bin/env bash
# Sets the stage on the bootstrap's Argo CD and shared PostgreSQL: the piece's Git server, registry and
# receiver, test keys, four charts, the repositories, the AppProject and one ApplicationSet per release
# repository. No release is made: every tenant ends on the placeholder. Assertions: check.sh.
set -euo pipefail
# shellcheck source=lib.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
require_machine "$ROOT"
trap finish EXIT
started=$SECONDS

step "preflight"
kc get nodes >/dev/null || setup_fail "profile cad is not running: run task ref:gitops-bootstrap"
img="$(kc -n argocd get deployment argocd-repo-server -o jsonpath='{.spec.template.spec.containers[0].image}' 2>/dev/null || true)"
[ "$img" = "quay.io/argoproj/argocd:${ARGOCD_VERSION}" ] || setup_fail "Argo CD is '${img:-absent}', the pin is ${ARGOCD_VERSION}: run task ref:gitops-bootstrap"
cluster_ready data shared || setup_fail "PostgreSQL cluster data/shared is not healthy: run task ref:gitops-bootstrap"
there="$(kc get namespace -o name | grep -E '/(tenant-gp-.*|gitops-promotion)$' || true)"
[ -z "$there" ] || setup_fail "already there: ${there}. Run down.sh"
[ ! -e "$STATE" ] || setup_fail "${STATE} exists: run down.sh"
# The Kubernetes node reports the machine's memory, not the limit of the node container.
limit="$(podman --connection "$MACHINE" stats --no-stream --format '{{.MemUsage}}' "$PROFILE" | sed -n 's|.*/ *\([0-9.]*\)GB$|\1|p' | awk '{printf "%d", $1 * 1000000000 / 1048576}')"
[ -n "$limit" ] || setup_fail "cannot read the memory limit of the node container"
asked="$(kc get pods -A -o json | jq '[.items[] | select(.status.phase == "Running" or .status.phase == "Pending") | .spec.containers[].resources.requests.memory // "0"
  | if endswith("Gi") then .[:-2] | tonumber * 1024 elif endswith("Mi") then .[:-2] | tonumber else 0 end] | add | floor')"
note "requests now ${asked} MiB, the piece ${GP_REQUESTS_MIB} MiB at most, node container ${limit} MiB"
[ $((asked + GP_REQUESTS_MIB)) -le "$limit" ] || setup_fail "the piece does not fit"

fence_open "$FENCE"

step "Git server, registry, receiver"
mkdir -m 700 "$STATE" "$GNUPGHOME"
mkdir -p "${STATE}/keys" "${STATE}/digests" "${STATE}/evidence"
kc create namespace "$NS" >/dev/null
printf 'release-writer:%s\nplatform:%s\n' "$(gen_secret)" "$(gen_secret)" | kc -n "$NS" create secret generic git-users --from-file=users=/dev/stdin >/dev/null
kc -n "$NS" create configmap git-hooks --from-file=pre-receive="${GP}/git-server/releases-pre-receive" >/dev/null
sed "s|__GIT_SERVER_IMAGE__|${GIT_SERVER_IMAGE}|; s|__REGISTRY_IMAGE__|${GP_REGISTRY_IMAGE}|; s|__BUSYBOX_IMAGE__|${GP_BUSYBOX_IMAGE}|" "${GP}/manifests/base.yaml" | kc apply -f - 2>/dev/null
for d in git registry receiver; do kc -n "$NS" rollout status "deployment/${d}" --timeout=180s; done
guard

step "test keys"
for k in tenant-manager writer writer-prod emergency stranger; do
  gpg --batch --quiet --pinentry-mode loopback --passphrase '' --quick-generate-key "gp-${k} <${k}@example.invalid>" ed25519 sign never 2>/dev/null
  gpg --batch --with-colons --list-keys "gp-${k}" 2>/dev/null | awk -F: '/^fpr:/ {print $10; exit}' > "${STATE}/keys/${k}"
  # The stranger's public key is given to Argo CD too: a refusal then comes from the policy, not from a
  # key that Argo CD does not know.
  id="$(fpr "$k")"; id="${id: -16}"
  kc -n argocd patch configmap argocd-gpg-keys-cm --type merge -p "$(jq -n --arg i "$id" --arg p "$(gpg --batch --armor --export "$(fpr "$k")")" '{data: {($i): $p}}')" >/dev/null
  note "${k}: ${id}"
done
short() { local f; f="$(fpr "$1")"; echo "${f: -16}"; }
sed "s/__TENANTS__/$(short tenant-manager)/; s/__WRITER_PROD__/$(short writer-prod)/; s/__WRITER__/$(short writer)/; s/__EMERGENCY__/$(short emergency)/" "${GP}/manifests/appproject.yaml" | kc apply -f -
in_keyring() {
  local ring k; ring="$(kc -n argocd exec deploy/argocd-repo-server -c repo-server -- sh -c 'GNUPGHOME=/app/config/gpg/keys gpg --batch --with-colons --list-keys 2>/dev/null')"
  for k in "${STATE}"/keys/*; do case "$ring" in *"$(cat "$k")"*) ;; *) return 1 ;; esac; done
}
until_ok 240 in_keyring || setup_fail "the keys did not reach the repo-server"
note "all keys are in the repo-server's keyring"

step "charts: the placeholder and builds 1.6.1, 1.6.2, 1.6.3, 1.7.0 (its migration is a PreSync hook)"
connect
node --input-type=module - "$GP" "$STATE" "$CHARTS_URL" "$GP_PRODUCT_DIGEST" <<'EOF_JS'
import { execFileSync } from 'node:child_process';
import { writeFileSync } from 'node:fs';
const [gp, state, url, imageDigest] = process.argv.slice(2);
const { packageProduct } = await import(`${gp}/charts/build.mjs`);
const { packChart, pushChart } = await import(`${gp}/writer/oci.mjs`);
execFileSync('helm', ['package', `${gp}/charts/placeholder`, '-d', `${state}/tgz`], { stdio: 'ignore' });
const publish = async (name, tgz) => { const d = await pushChart(url, packChart(tgz)); writeFileSync(`${state}/digests/${name}`, d); console.log(`  ${name}: ${d}`); return d; };
await publish('placeholder', `${state}/tgz/product-0.0.1.tgz`);
for (const [i, version] of ['1.6.1', '1.6.2', '1.6.3', '1.7.0'].entries()) {
  const commit = String(i + 1).repeat(40); // invented: there is no product repository here
  const chart = await publish(version, packageProduct({ version, commit, imageDigest, out: `${state}/tgz`, asHook: version === '1.7.0' }));
  writeFileSync(`${state}/evidence/${version}.json`, JSON.stringify({ build: version, previous: version.startsWith('1.7.') ? '1.6' : null, commit, chart, images: { app: imageDigest }, checks: 'passed', cutBy: 'rita', authors: ['ugo', 'ada'], passed: {} }));
}
EOF_JS

step "repositories: platform (unsigned), tenants, releases, releases-prod, environments (on this machine only)"
mkdir -p "${STATE}/platform/tenant" "${STATE}/tenants/tenants" "${STATE}/releases/test" "${STATE}/releases-prod/prod"
cp -R "${GP}/charts/tenant/." "${STATE}/platform/tenant/"
push_as platform none "the platform's tenant chart"
tenant gp-qa test standard active
tenant gp-acme prod internal active
tenant gp-beta prod early active
tenant gp-full prod standard active
push_as tenants tenant-manager "gp-qa in test; gp-acme, gp-beta, gp-full in prod"
printf 'env: "test"\nsteps:\n' > "${STATE}/releases/test/waves.yaml"; push_as releases writer "start"
printf 'env: "prod"\nsteps:\n' > "${STATE}/releases-prod/prod/waves.yaml"; push_as releases-prod writer-prod "start"
git init --quiet --bare -b main "${STATE}/environments.git"
git clone --quiet "${STATE}/environments.git" "${STATE}/environments" 2>/dev/null
mkdir -p "${STATE}/environments/test" "${STATE}/environments/prod/tenants"
printf 'clusters:\n  in-cluster: "standard-1"\n' > "${STATE}/environments/clusters.yaml"
printf 'message: "test"\n' > "${STATE}/environments/test/values.yaml"
printf 'message: "prod"\n' > "${STATE}/environments/prod/values.yaml"
printf 'connections: 20\ndrainSeconds: 60\n' > "${STATE}/environments/prod/tenants/gp-full.yaml"
push_as environments none "configuration"

step "Argo CD: registry, notification entries gp-*, two ApplicationSets"
kc apply -f - >/dev/null <<'EOF_SECRET'
apiVersion: v1
kind: Secret
metadata: {name: gp-registry, namespace: argocd, labels: {argocd.argoproj.io/secret-type: repository, cad.piece: gitops-promotion}}
stringData: {type: oci, name: gp-registry, url: "oci://registry.gitops-promotion.svc.cluster.local.:5000/charts/product", insecureOCIForceHttp: "true"}
EOF_SECRET
kc -n argocd patch configmap argocd-notifications-cm --type merge --patch-file "${GP}/manifests/notifications.yaml" >/dev/null
bash "${GP}/appset.sh" gp-nonprod
bash "${GP}/appset.sh" gp-prod
PUSHED_AT=$SECONDS
for id in gp-qa gp-acme gp-beta gp-full; do expect 420 "${id} on the placeholder" "$id" on_placeholder "$id"; done
FINISHED=yes
echo; echo "up in $((SECONDS - started)) s"
