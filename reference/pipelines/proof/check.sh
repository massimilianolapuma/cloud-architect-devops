#!/usr/bin/env bash
# Assertions P0 to P11. The answer of admission counts only with the policy's own message.
#   check.sh [--local]   --local: only the checks that need no cluster (P6 to P11)
set -euo pipefail
# shellcheck source=lib.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
require_machine "$ROOT"
[ -s "${STATE}/chart" ] || setup_fail "the stage is not set: run up.sh"
trap finish EXIT
watchdog "$(cat "${STATE}/whole")"
GOOD="$(cat "${STATE}/good")"; CHART="$(cat "${STATE}/chart")"
KEY=/w/keys/release.key; OTHER=/w/keys/other.key
prov() { # prov <repository>: a provenance as the tasks make it, for another repository
  jq --arg r "$1" '.buildDefinition.externalParameters.repository = $r' "${STATE}/repo/out/provenance.json" > "${STATE}/prov-$2.json"
}
prov example/shop ours; prov example/other foreign

if [ "${1:-}" != --local ]; then
  # shellcheck source=admission.sh
  . "${PP}/admission.sh"
fi

# stops <what> <text expected> <command...>: the command fails, for the reason expected.
stops() {
  local what="$1" why="$2" out; shift 2
  if out="$("$@" 2>&1)"; then fail "${what}: passed, a refusal was expected: ${out}"; fi
  case "$out" in *"$why"*) pass "${what}: stopped with \"${why}\"" ;; *) fail "${what}: stopped for another reason: ${out}" ;; esac
}
verify() { t -- task verify:release -- "$1"; }

step "P6 the verification that the release writer is to call"
verify "$CHART" >/dev/null; pass "P6 control: the chart of v1.6.0 and its images are verified from the chart's digest alone"
# push_chart <expression for yq on the values>: the chart of v1.6.0 with other content, under the same tag.
push_chart() {
  t -- sh -euc "d=\$(mktemp -d); cd \$d; helm pull oci://${REG}/shop/charts/product@${CHART} >/dev/null 2>&1; tar -xzf ./*.tgz; rm ./*.tgz; yq -i '$1' product/values.yaml
    helm package product >/dev/null; helm push product-1.6.0.tgz oci://${REG}/shop/charts 2>&1 | sed -n 's/^Digest: //p'"
}
UNSIGNED="$(variant unsigned)"
changed="$(push_chart '.product.note = "changed"')"
[ "$changed" != "$CHART" ] || fail "the changed chart has the digest of the good one"
stops "P6 a chart whose content changed, under the same tag" "no signatures found" verify "$changed"
points="$(push_chart ".product.images.orders = \"${UNSIGNED}\"")"
csign "$KEY" "${REG}/shop/charts/product@${points}"; cattest "$KEY" /w/prov-ours.json "${REG}/shop/charts/product@${points}"
stops "P6 a signed chart that names an unsigned image" "no signatures found" verify "$points"
outside="$(push_chart '.product.images.orders = "docker.io/library/busybox:1"')"
csign "$KEY" "${REG}/shop/charts/product@${outside}"; cattest "$KEY" /w/prov-ours.json "${REG}/shop/charts/product@${outside}"
stops "P6 a signed chart that names an image from elsewhere, by tag" "is not an image of the product by digest" verify "$outside"
bare="$(push_chart '.product.note = "no provenance"')"; csign "$KEY" "${REG}/shop/charts/product@${bare}"
stops "P6 a signed chart without provenance" "none of the attestations matched" verify "$bare"
foreign="$(push_chart '.product.note = "other repository"')"; csign "$KEY" "${REG}/shop/charts/product@${foreign}"; cattest "$KEY" /w/prov-foreign.json "${REG}/shop/charts/product@${foreign}"
stops "P6 a signed chart with the provenance of another repository" "names another repository" verify "$foreign"
verify "$CHART" >/dev/null; pass "P6 the good digest is still verified after its tag has moved"

step "P7 copy to a second registry"
t TARGET_REGISTRY="$REG2" -- task copy:release
there="$(t -- crane digest "${REG2}/shop/orders@${GOOD##*@}")"
[ "$there" = "${GOOD##*@}" ] || fail "the digest in the second registry is ${there}"
pass "P7 same digest; signature, provenance and scan are verified in the second registry"
t -- crane copy "${GOOD}" "${REG2}/shop/plain:1" >/dev/null 2>&1
stops "P7 a plain copy of the image leaves the signature behind" "no signatures found" t -- cosign verify --key /w/keys/release.pub --insecure-ignore-tlog=true "${REG2}/shop/plain@${GOOD##*@}"
t -- cosign copy "$GOOD" "${REG2}/shop/cosign-copy" >/dev/null 2>&1 || true
if t -- cosign verify --key /w/keys/release.pub --insecure-ignore-tlog=true "${REG2}/shop/cosign-copy@${GOOD##*@}" >/dev/null 2>&1; then record "P7 cosign copy takes the signature along"; else record "P7 cosign copy (3.1.7, deprecated) loses the signature on this registry"; fi

step "P8 no way out of the network used for signing"
# shellcheck disable=SC2016 # Go template, not shell
[ "$(pm inspect "$TOOLS" --format '{{range $n, $_ := .NetworkSettings.Networks}}{{$n}} {{end}}')" = "${CLOSED} " ] || fail "the tools container is on another network too"
for a in https://rekor.sigstore.dev/ https://tuf-repo-cdn.sigstore.dev/ https://1.1.1.1/ http://192.168.49.1/; do
  if t -- wget -T 5 -qO /dev/null "$a" >/dev/null 2>&1; then fail "P8 ${a} answers"; fi
done
pm run --rm --network "$OPEN" "$TOOLS_IMAGE" wget -T 20 -qO /dev/null https://tuf-repo-cdn.sigstore.dev/ || fail "P8 control: the address does not answer from the open network either"
pass "P8 four outside addresses do not answer; one of them does from a network with a way out"

step "P9 a key in OpenBao, checked with its public key only"
had=yes; pm image exists "$OPENBAO_IMAGE" || { had=no; pm pull -q "$OPENBAO_IMAGE" >/dev/null; }
pm run -d --name cad-pipelines-openbao --network "${CLOSED}:alias=openbao" -e BAO_DEV_ROOT_TOKEN_ID=trial -e BAO_DEV_LISTEN_ADDRESS=0.0.0.0:8200 --hostname openbao "$OPENBAO_IMAGE" server -dev -dev-tls -dev-tls-cert-dir=/tmp >/dev/null
# With -dev-tls it makes a CA of its own, and a certificate for its host name and 127.0.0.1.
bao() { pm exec -e BAO_ADDR=https://127.0.0.1:8200 -e BAO_CACERT=/tmp/vault-ca.pem -e BAO_TOKEN=trial cad-pipelines-openbao bao "$@"; }
wait_for "$LIMIT" "OpenBao" bao status
bao secrets enable transit >/dev/null
bao write -f transit/keys/release type=ecdsa-p256 >/dev/null
# The right of Sign: use the key, read its public half, nothing else.
printf 'path "transit/sign/release/*" { capabilities = ["update"] }\npath "transit/sign/release" { capabilities = ["update"] }\npath "transit/keys/release" { capabilities = ["read"] }\n' > "${STATE}/sign.hcl"
pm cp "${STATE}/sign.hcl" cad-pipelines-openbao:/tmp/sign.hcl
bao policy write sign /tmp/sign.hcl >/dev/null
TOKEN="$(bao token create -policy=sign -no-default-policy -field=token)"
# Cosign trusts what SSL_CERT_FILE names: the CA of the registries, and here that of OpenBao beside it.
pm exec cad-pipelines-openbao cat /tmp/vault-ca.pem > "${STATE}/openbao-ca.pem"; cat "${STATE}/tls/ca.crt" "${STATE}/openbao-ca.pem" > "${STATE}/tls/with-openbao.crt"
if t BAO_ADDR=https://openbao:8200 BAO_TOKEN="$TOKEN" -- cosign public-key --key openbao://release >/dev/null 2>&1; then fail "P9 Cosign takes an OpenBao whose CA it does not know"; fi
b() { t BAO_ADDR=https://openbao:8200 SSL_CERT_FILE=/w/tls/with-openbao.crt BAO_TOKEN="$TOKEN" "$@"; }
b -- sh -c 'cosign public-key --key openbao://release > /w/keys/openbao.pub'
baoimage="$(variant openbao)"
b -- cosign sign --yes --key openbao://release --signing-config /w/empty.json "$baoimage" >/dev/null 2>&1 || fail "P9 signing with the key in OpenBao"
pm rm -f -v -t 0 cad-pipelines-openbao >/dev/null # the check needs the public key only
[ "$had" = yes ] || pm rmi "$OPENBAO_IMAGE" >/dev/null
t -- cosign verify --key /w/keys/openbao.pub --insecure-ignore-tlog=true "$baoimage" >/dev/null 2>&1 || fail "P9 the signature is not verified"
stops "P9 the same image against the key in a file" "no matching" t -- cosign verify --key /w/keys/release.pub --insecure-ignore-tlog=true "$baoimage"
pass "P9 signed with a key that never left OpenBao, by a token that may only use it; verified with OpenBao gone"

step "P10 the gate of the scan"
flawed="$(t -- sh -euc "d=\$(mktemp -d); mkdir -p \$d/app/node_modules/lodash; echo '{\"name\":\"lodash\",\"version\":\"4.17.20\"}' > \$d/app/node_modules/lodash/package.json
  tar -cf \$d/l.tar -C \$d app; crane append --base '${GOOD}' --new_layer \$d/l.tar --new_tag '${REG}/shop/orders:flawed' 2>/dev/null")"
# A clone of its own, with the flawed image in the hand-over.
t -- sh -euc "rm -rf /w/scan; cp -R /w/repo /w/scan; cd /w/scan; rm -rf out; mkdir out; D='${flawed##*@}' yq -o=json '.images.orders = strenv(D)' /w/repo/out/handover.json > out/handover.json"
scan() { t -- sh -c 'cd /w/scan && task exceptions:check check:scan'; }
stops "P10 lodash 4.17.20 in the image" "CVE-2021-23337 HIGH in lodash" scan
exceptions() { # exceptions <end date>: one for every flaw that stops the build
  # A new file each time, copied inside the container: a file rewritten on the Mac was read there with its
  # old length.
  local new="exceptions-$1.yaml"
  jq -r --arg end "$1" '"vulnerabilities:", (.Results[].Vulnerabilities[]? | select((.Severity == "HIGH" or .Severity == "CRITICAL") and .FixedVersion)
    | "  - id: \(.VulnerabilityID)\n    expired_at: \($end)\n    statement: \"\(.Severity) SHOP-214: the function is not called by the product\"")' "${STATE}/flaws.json" > "${STATE}/${new}"
  t -- cp "/w/${new}" /w/scan/.trivyignore.yaml
}
cp "${STATE}/scan/out/scan-orders.json" "${STATE}/flaws.json"
exceptions "$(date -v+20d +%Y-%m-%d)"; scan >/dev/null; pass "P10 with a valid exception for each: the build goes on"
shown="$(jq '[.Results[].ExperimentalModifiedFindings[]?] | length' "${STATE}/scan/out/scan-orders.json")"
[ "$shown" -gt 0 ] || fail "P10 the report does not show what was excepted"
note "the report still lists ${shown} excepted flaws"
exceptions "$(date -v-1d +%Y-%m-%d)"
stops "P10 with the exception expired, our check" "expired on" scan
stops "P10 with the exception expired, Trivy by itself" "CVE-2021-23337 HIGH in lodash" t -- sh -c 'cd /w/scan && task check:scan'

step "P11 the GitHub wrapper with act: the logic of its jobs only"
printf 'FROM %s\nCOPY keys/cut.asc /etc/shop/cut-key.asc\nCOPY keys/release.pub /etc/shop/release.pub\nCOPY keys/release.key /etc/shop/test-only.key\nCOPY tls/ca.crt /etc/shop/ca.crt\nENV PATH=%s SSL_CERT_FILE=/etc/shop/ca.crt COSIGN_PASSWORD= PLATFORM=linux/arm64 TRIVY_CACHE_DIR=/trivy TRIVY_SKIP_DB_UPDATE=true TRIVY_SKIP_JAVA_DB_UPDATE=true TRIVY_OFFLINE_SCAN=true BASE_IMAGE=%s/mirror/busybox@%s\n' \
  "$TOOLS_IMAGE" "$TOOLS_PATH" "$REG" "$(cat "${STATE}/mirror")" > "${STATE}/act.Containerfile"
pm build -q -t localhost/cad/pipelines-act:run -f "${STATE}/act.Containerfile" "$STATE" >/dev/null
rm -rf "${STATE}/act"; git clone -q "${STATE}/remote.git" "${STATE}/act"; git -C "${STATE}/act" -c advice.detachedHead=false checkout -q v1.6.0
note "$(node "${PP}/act-workflow.mjs" "${STATE}/act/.github/workflows/release.yml" "${STATE}/act-release.yml" localhost/cad/pipelines-act:run "-v ${TRIVY_CACHE}:/trivy -v ${BIN}:/tools:ro")"
printf '{"ref":"refs/tags/v1.6.0","ref_name":"v1.6.0","ref_type":"tag","repository":{"full_name":"example/shop","name":"shop","owner":{"login":"example"}}}\n' > "${STATE}/act-event.json"
SOCK="$(podman machine inspect "$MACHINE" --format '{{.ConnectionInfo.PodmanSocket.Path}}')"
actrun() {
  (cd "${STATE}/act" && DOCKER_HOST="unix://${SOCK}" ACTIONS_RUNTIME_URL=http://host.containers.internal:34567/ ACTIONS_RESULTS_URL=http://host.containers.internal:34567/ \
    tmo 420 act push -W "$1" -e "${STATE}/act-event.json" --actor rita --pull=false --rm --network "$OPEN" --container-daemon-socket - --container-options-policy allow \
      --no-cache-server --artifact-server-addr 127.0.0.1 --artifact-server-path "${STATE}/act-artifacts" --var SIGNING_KEY=/etc/shop/test-only.key --var EVIDENCE_STORE=file:///tmp/evidence -P ubuntu-24.04=localhost/cad/pipelines-act:run) > "${STATE}/act.log" 2>&1
}
pm volume exists act-toolcache || touch "${STATE}/toolcache-is-ours"
actrun "${STATE}/act-release.yml" || { tail -40 "${STATE}/act.log" >&2; fail "P11 act"; }
for want in 'product:push' 'handover:verify' 'check:scan' 'sign:release' 'verify:release' 'evidence:store'; do
  awk -v w="task ${want}" 'index($0, w) && /Success/ {f = 1} END {exit !f}' "${STATE}/act.log" || fail "P11 act did not run ${want}"
done
pass "P11 the three jobs run in order and hand their results over; permissions, environments, limits and OIDC are not exercised"

if [ -d "$STATE" ]; then echo; echo "check OK, $(($(date +%s) - $(cat "${STATE}/started"))) s since the start of the run"; fi
FINISHED=yes
