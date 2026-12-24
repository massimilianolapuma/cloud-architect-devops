#!/usr/bin/env bash
# Sets the stage and runs the first half of P0: registry, tools and test keys in Podman, then the tasks of
# Build, Check and Sign for v1.6.0 on a network with no way out. Then Kyverno: the registry's certificate
# and the two policies.   up.sh [--memory <duration>] [--local]
#   --memory  how long Kyverno remembers a verified image (failures.sh uses 2m)
#   --local   stops before the cluster
set -euo pipefail
# shellcheck source=lib.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
MEMORY="" ; CLUSTER=yes ; WHOLE=1200
while [ $# -gt 0 ]; do case "$1" in --memory) MEMORY="$2"; WHOLE=2700; shift 2 ;; --local) CLUSTER=no; shift ;; *) echo "unknown option $1" >&2; exit 2 ;; esac; done
require_machine "$ROOT"
[ ! -e "$STATE" ] || setup_fail "${STATE} exists: run down.sh"
[ -z "$(pm ps -aq --filter name='^cad-pipelines-')" ] || setup_fail "containers cad-pipelines-* exist: run down.sh"
# A full disk stops everything on the machine, not only this piece (seen while it was built).
free="$(pm info --format json | jq '(.store.graphRootAllocated - .store.graphRootUsed) / 1048576 | floor')"
[ "$free" -ge "$FREE_MIB" ] || setup_fail "the machine has ${free} MiB free, the piece asks for ${FREE_MIB}"
mkdir -m 700 "$STATE"; date +%s > "${STATE}/started"; echo "$WHOLE" > "${STATE}/whole"
trap finish EXIT
watchdog "$WHOLE"

if [ "$CLUSTER" = yes ]; then
  step "preflight on the cluster"
  img="$(kc -n kyverno get deployment kyverno-admission-controller -o jsonpath='{.spec.template.spec.containers[0].image}' 2>/dev/null || true)"
  case "$img" in *":${KYVERNO_VERSION}") ;; *) setup_fail "Kyverno is '${img:-absent}', ${KYVERNO_VERSION} is needed: run task ref:isolation" ;; esac
  there="$(kc get namespace -o name | grep -E "/(${NS}|${PROD}|${DEV})$" || true)"
  [ -z "$there" ] || setup_fail "already there: ${there}. Run down.sh"
fi

step "networks, images, certificate"
mkdir -p "${STATE}"/{keys,tls,evidence,data/registry,data/registry2} "$TRIVY_CACHE"
pm network create "$OPEN" >/dev/null
pm network create --internal "$CLOSED" >/dev/null
pm image exists "$TOOLS_IMAGE" || pm build -q --target base -t "$TOOLS_IMAGE" "${PP}/../tools" >/dev/null
tools_unpack
pm image exists "$REGISTRY_IMAGE" || pm pull -q "$REGISTRY_IMAGE" >/dev/null
SERVICE_IP=127.0.0.1
if [ "$CLUSTER" = yes ]; then
  kc create namespace "$NS" >/dev/null; kc label namespace "$NS" cad.piece=pipelines >/dev/null
  # Two Services without a selector: their endpoint is a container of the Podman network of the node.
  for r in registry registry2; do
    kc -n "$NS" create service clusterip "$r" --tcp=5000:5000 >/dev/null
    kc -n "$NS" patch service "$r" --type json -p '[{"op":"remove","path":"/spec/selector"}]' >/dev/null
  done
  SERVICE_IP="$(kc -n "$NS" get service registry -o jsonpath='{.spec.clusterIP}')"
fi
openssl req -x509 -newkey rsa:2048 -nodes -days 2 -subj "/CN=cad-pipelines" -keyout "${STATE}/tls/ca.key" -out "${STATE}/tls/ca.crt" 2>/dev/null
openssl req -newkey rsa:2048 -nodes -subj "/CN=registry" -keyout "${STATE}/tls/tls.key" -out "${STATE}/tls/tls.csr" 2>/dev/null
printf 'subjectAltName=DNS:%s,DNS:%s,IP:%s\nextendedKeyUsage=serverAuth\n' "${REG%:*}" "${REG2%:*}" "$SERVICE_IP" > "${STATE}/tls/ext"
openssl x509 -req -days 2 -in "${STATE}/tls/tls.csr" -CA "${STATE}/tls/ca.crt" -CAkey "${STATE}/tls/ca.key" -CAcreateserial -extfile "${STATE}/tls/ext" -out "${STATE}/tls/tls.crt" 2>/dev/null

step "two registries and the tools container"
for r in registry registry2; do
  pm run -d --name "cad-pipelines-${r}" --network "${OPEN}:alias=${r}.pl-registry" -v "${STATE}/tls:/tls:ro" -v "${STATE}/data/${r}:/var/lib/registry" \
    -e REGISTRY_HTTP_TLS_CERTIFICATE=/tls/tls.crt -e REGISTRY_HTTP_TLS_KEY=/tls/tls.key "$REGISTRY_IMAGE" >/dev/null
  pm network connect --alias "${r}.pl-registry" "$CLOSED" "cad-pipelines-${r}"
done
# The only two steps that need the internet: the mirror's image, and Trivy's database.
opened() {
  pm run --rm --network "$OPEN" -v "${STATE}:/w" "${MOUNTS[@]}" "$TOOLS_IMAGE" \
    sh -euc "cat /etc/ssl/certs/ca-certificates.crt /w/tls/ca.crt > /tmp/ca; export SSL_CERT_FILE=/tmp/ca; $1"
}
opened "crane copy --platform linux/arm64 docker.io/library/busybox@${BUSYBOX_IMAGE##*@} ${REG}/mirror/busybox:1.38.0" 2>/dev/null
opened "crane digest ${REG}/mirror/busybox:1.38.0" > "${STATE}/mirror"
opened "trivy --quiet --cache-dir /trivy image --download-db-only" || setup_fail "Trivy's database could not be downloaded"
tools_env > "${STATE}/tools.env"
pm run -d --name "$TOOLS" --network "$CLOSED" -v "${STATE}:/w" "${MOUNTS[@]}" --env-file "${STATE}/tools.env" "$TOOLS_IMAGE" sleep 7200 >/dev/null
note "base image and mirror: ${REG}/mirror/busybox@$(cat "${STATE}/mirror")"

step "test keys, and the product's repository with the tag v1.6.0 made by the release workflow"
mkdir "${STATE}/repo"
cp -R "${PRODUCT}/." "${STATE}/repo/"
cat > "${STATE}/prepare.sh" <<'EOF_PREPARE'
set -eu
mkdir -m 700 /gnupg
gpg --batch --quiet --pinentry-mode loopback --passphrase '' --quick-generate-key 'cut <cut@example.invalid>' ed25519 sign never 2>/dev/null
gpg --batch --armor --export cut > /w/keys/cut.asc
CUT_KEY_ID="$(gpg --batch --with-colons --list-keys cut | awk -F: '/^fpr:/ {print $10; exit}')"; export CUT_KEY_ID
cd /w/keys
for k in release snapshot other; do cosign generate-key-pair --output-key-prefix "$k" 2>/dev/null; done
cosign signing-config create --out /w/empty.json
git config --global user.name ada; git config --global user.email ada@example.invalid
cd /w/repo
git init -q -b main .; git add .; git commit -q -m 'feat: the shop'
git clone -q --bare . /w/remote.git
git remote add origin /w/remote.git; git fetch -q origin
commit="$(git rev-parse HEAD)"
printf '{"commit":"%s","conclusion":"success"}\n' "$commit" > /w/checks.json
node ci/release.mjs cut --release --commit "$commit" --checks /w/checks.json --confirm 1.6.0
git checkout -q v1.6.0
EOF_PREPARE
t -- sh /w/prepare.sh

step "P0, first half: the tasks of Build, Check and Sign, with a local key and no way out"
t TAG=v1.6.0 -- task tag:verify product:test registry:login product:build product:push
t TAG=v1.6.0 -- task handover:verify exceptions:check registry:login check:sbom check:scan
t TAG=v1.6.0 SIGNING_KEY=/w/keys/release.key -- task tag:verify handover:verify registry:login chart:push sign:release verify:release evidence:store
t -- node ci/evidence.mjs check /w/evidence/1.6.0
t -- cosign verify-blob --key /w/keys/release.pub --insecure-ignore-tlog=true --bundle /w/evidence/1.6.0/index.sigstore.json /w/evidence/1.6.0/index.json
digest() { jq -r "$1" "${STATE}/repo/out/release.json"; }
echo "${REG}/shop/orders@$(digest .images.orders)" > "${STATE}/good"
echo "${REG}/shop/storefront@$(digest .images.storefront)" > "${STATE}/good2"
digest .chart > "${STATE}/chart"
pass "P0 (signing): v1.6.0 is built, scanned, signed, verified and its evidence stored, without a service"
[ "$CLUSTER" = yes ] || { FINISHED=yes; echo "up (local part) in $(($(date +%s) - $(cat "${STATE}/started"))) s"; exit 0; }

step "the cluster reaches the registries, and the node trusts the first"
ip="$REG_IP"
for r in registry registry2; do
  pm network connect --ip "$ip" "$PROFILE" "cad-pipelines-${r}"
  kc apply -f - >/dev/null <<EOF_SLICE
apiVersion: discovery.k8s.io/v1
kind: EndpointSlice
metadata: {name: ${r}, namespace: ${NS}, labels: {kubernetes.io/service-name: ${r}}}
addressType: IPv4
ports: [{name: "5000-5000", port: 5000, protocol: TCP}]
endpoints: [{addresses: ["${ip}"]}]
EOF_SLICE
  ip="$REG2_IP"
done
printf 'server = "https://%s:5000"\n\n[host."https://%s:5000"]\n  capabilities = ["pull", "resolve"]\n  ca = "%s/ca.crt"\n' "$SERVICE_IP" "$SERVICE_IP" "$CERTS" > "${STATE}/hosts.toml"
node_sh "sudo mkdir -p '${CERTS}' && echo $(base64 < "${STATE}/tls/ca.crt" | tr -d '\n') | base64 -d | sudo tee '${CERTS}/ca.crt' >/dev/null && echo $(base64 < "${STATE}/hosts.toml" | tr -d '\n') | base64 -d | sudo tee '${CERTS}/hosts.toml' >/dev/null"
node_sh "grep -q certs.d /etc/containerd/config.toml" || setup_fail "containerd on the node does not read /etc/containerd/certs.d"

step "Kyverno: the certificate of the registry${MEMORY:+, and a memory of ${MEMORY}}"
kyverno_change "$MEMORY"

step "namespaces and policies"
for e in prod dev; do
  kc create namespace "pl-shop-${e}" >/dev/null
  kc label namespace "pl-shop-${e}" cad.piece=pipelines "tenant.cad/env=${e}" pod-security.kubernetes.io/enforce=restricted >/dev/null
done
apply_policy prod release
# DEV also reads the repository in the provenance: P4 compares the two.
REPOSITORY_TOO=yes apply_policy dev release snapshot
UNSIGNED="$(variant not-signed)"
for ns in "$PROD" "$DEV"; do wait_for "$LIMIT" "the policies in ${ns}" policy_answers "$ns" "$UNSIGNED" || fail "the policies of ${ns} do not answer"; done
FINISHED=yes
echo; echo "up in $(($(date +%s) - $(cat "${STATE}/started"))) s"
