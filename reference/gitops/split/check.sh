#!/usr/bin/env bash
# The proof of the split on minikube profile cad, in the layout with two Applications for each tenant.
#
#   check.sh application   (task ref:product-application)
#     S4  a project without an entry for impersonation does not sync; with the entry it does
#     S6  with impersonation switched off the fence refuses the product's sync; switched on again it is synced
#     O6  an unsigned release commit: a suspension closes the login, and does not count as applied until the seal. With a
#         login for a release beside the owner's (ADR 0014): that one closes too, although no release file is read
#     S1  RBAC refuses a product chart with a Role, a NetworkPolicy, a namespace, a Job in `provisioning` or an object
#         in another tenant's namespace. Control: the same chart synced as the controller
#     S2  the same with Replace, Force and as a hook, over what lives there. Control: its own ConfigMap is replaced
#     S3  a chart that does so only under a suspension. Control: the same chart is synced while the tenant is active
#   check.sh changeover    (task ref:product-changeover)
#     X1  a standard tenant with a product, a premium one on the placeholder and a suspended one are changed over: the
#         same Pods, restarts and rows. Controls: a foreign object stops `plan`; a sync without the marks fails
#     X2  back after the service has run in the new layout, a suspension there, and forward again. `back` is refused
#         while a tenant is being opened. Lists of logins (ADR 0014) are off; `changeover.sh logins` turns them on, not before
#         the fence of the end is there; `back` turns them off before it changes anything else. Control: `back` without a list
#     X3  the last act for good: a list is refused before and taken after; with it there is no way back, and nothing changes
#
# It needs task controlplane:up with the split in place, a hub without a living tenant, and nothing else beside it.
# S1 to S3 run last and with the fence off, so that RBAC refuses and not the policy; the project `products` is widened
# for them. Both are put back, also when the script stops. FAIL and SETUP FAILURE as in reference/control-plane/check.sh.
case "$-" in *x*) echo "refused: a trace (bash -x) would print passwords and tokens" >&2; exit 2 ;; esac
set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PART="${1:-}"
case "$PART" in application | changeover) ;; *) echo "usage: check.sh application|changeover" >&2; exit 2 ;; esac
# shellcheck source=../../control-plane/lib.sh
. "${HERE}/../../control-plane/lib.sh"

SERVER=https://kubernetes.default.svc
CONTROLLER='[{"server":"https://kubernetes.default.svc","namespace":"*","defaultServiceAccount":"argocd:argocd-application-controller"}]'
FENCES="tenant-fence tenant-fence-delete product-fence"
SAVED="${WORK}/saved"; mkdir "$SAVED"

# ------------------------------------------------------------------ shared things, always put back
# put_back calls these with `||`, where `set -e` does not count: each says itself that it failed.
bare() { jq 'del(.metadata.uid, .metadata.resourceVersion, .metadata.creationTimestamp, .metadata.generation, .metadata.managedFields, .metadata.annotations["kubectl.kubernetes.io/last-applied-configuration"], .status)'; }
set_spec() { # set_spec <project> <spec as JSON>: the whole spec, so that nothing that was added stays
  kc -n argocd patch appproject "$1" --type json -p "$(jq -nc --argjson s "$2" '[{op: "replace", path: "/spec", value: $s}]')" >/dev/null
}
impersonation() { kc -n argocd patch configmap argocd-cm --type merge -p "{\"data\":{\"application.sync.impersonation.enabled\":\"$1\"}}" >/dev/null && sleep 15; }
fence_off() {
  local f
  for f in $FENCES; do kc get validatingadmissionpolicybinding "$f" -o json | bare > "${SAVED}/${f}.json" || return 1; done
  for f in $FENCES; do kc delete validatingadmissionpolicybinding "$f" >/dev/null || return 1; done
  sleep 15; note "the fence is off"
}
fence_of() { # fence_of <file>: its policies and bindings. The ConfigMap with this cluster's values stays
  yq 'select(.kind != "ConfigMap")' "$1" | kc apply -f - >/dev/null || return 1
  sleep 15; fence_is "$1"
}
# fence_is <file>: the living policies and bindings say what the file says. What the API server fills in is not compared.
fence_is() {
  local kind name want now rc=0
  while read -r kind name; do
    want="$(K="$kind" N="$name" yq -o=json 'select(.kind == strenv(K) and .metadata.name == strenv(N)) | .spec' "$1" | jq -S "$SAID")" || return 1
    now="$(kc get "$(tr '[:upper:]' '[:lower:]' <<<"$kind")" "$name" -o json | jq -S ".spec | ${SAID}")" || return 1
    [ -n "$want" ] && [ "$now" = "$want" ] || { echo "${kind} ${name} is not what ${1##*/} says" >&2; rc=1; }
  done < <(yq 'select(.kind != "ConfigMap") | .kind + " " + .metadata.name' "$1" | grep -v '^---$')
  return "$rc"
}
SAID='{failurePolicy, paramKind, matchConditions, variables, validations, policyName, validationActions, paramRef}'
fence_on() {
  local f rc=0
  for f in $FENCES; do if [ -s "${SAVED}/${f}.json" ]; then kc apply -f - < "${SAVED}/${f}.json" >/dev/null || rc=1; fi; done
  return "$rc"
}
takes_lists() { kc -n control-plane get deployment tenant-manager -o json | jq -r '[.spec.template.spec.containers[0].env[] | select(.name == "Logins__Enabled") | .value][0] // "not said"'; } # what tenant-manager was given
put_back() {
  local rc=$?
  fence_on || echo "NOT PUT BACK: the bindings ${FENCES}" >&2
  if [ "$PART" = application ]; then
    if [ -s "${SAVED}/products" ]; then set_spec products "$(cat "${SAVED}/products")" || echo "NOT PUT BACK: the project products" >&2; fi
    impersonation true || echo "NOT PUT BACK: impersonation" >&2
    kc -n argocd delete application spl-none --ignore-not-found >/dev/null || true
    kc -n argocd delete appproject spl-none --ignore-not-found >/dev/null || true
    kc delete namespace spl-none --ignore-not-found --wait=false >/dev/null || true
  elif [ -s "${SAVED}/tenants" ]; then
    # The bootstrap turns it on. A run that ends well has turned it on again itself, by the last act of the change-over.
    case "$(takes_lists 2>/dev/null)" in
      true) ;;
      false) echo "NOT PUT BACK: logins.enabled is off, so tenant-manager answers every list of logins with 409. In the layout with two Applications and under the fence of the end: changeover.sh logins <folder>, or task controlplane:up" >&2 ;;
      *) echo "NOT PUT BACK, as far as can be told: whether tenant-manager takes lists of logins (logins.enabled) cannot be read" >&2 ;;
    esac
    fence_of "${HERE}/../fence/tenant-fence.yaml" || { rc=1; echo "NOT PUT BACK: the policy tenant-fence" >&2; }
    if [ "$rc" -ne 0 ]; then echo "the layout may be the old one, or in between: run task testbed:down before anything else" >&2
    else set_spec tenants "$(cat "${SAVED}/tenants")" || echo "NOT PUT BACK: the project tenants" >&2; fi
  fi
  finish
  exit "$rc"
}
trap put_back EXIT

# ------------------------------------------------------------------ tenants, Applications, releases
request() { api "$2" "$3" "$4" "${5:-}"; expect_eq "$CODE" "$1" "$2 $3 ($(printf '%s' "$BODY" | jq -r '.detail // ""' 2>/dev/null || true))"; }
onboard() { request 202 POST /tenants "$T_OPERATOR" "$(onboard_body "$1" "$2" "$3")"; }
suspend() { request 202 POST "/tenants/$1/suspension" "$T_OPERATOR"; }
resume() { request 202 DELETE "/tenants/$1/suspension" "$T_OPERATOR"; }
offboard() { request 202 DELETE "/tenants/$1" "$T_OFF1"; request 202 POST "/tenants/$1/offboarding/approval" "$T_OFF2"; }
app() { kc -n argocd get application "$1" -o json; }
until_true() { # until_true <seconds> <what> <command>...
  local end=$((SECONDS + $1)) what="$2"; shift 2
  while ! "$@"; do guard; [ "$SECONDS" -lt "$end" ] || fail "not in time: ${what}"; sleep 5; done
  note "$what"
}
app_says() { app "$1" 2>/dev/null | jq -e "$2" >/dev/null; } # app_says <Application> <jq test>
CALM='.status.sync.status == "Synced" and .status.health.status == "Healthy" and (.status.operationState.phase // "Succeeded") == "Succeeded" and .operation == null and ([.status.conditions[]? | select(.type | test("Error$"))] | length) == 0'
on_chart() { app_says "tenant-$1--product" "${CALM} and ([.status.sync.comparedTo.sources[] | select(.helm.releaseName == \"product\") | .targetRevision][0] == \"$2\")"; }
# back_on <id> <digest>: at rest on that chart. A sync that was refused before it wrote anything leaves nothing to do on the
# way back: Argo CD then keeps the ended operation beside Synced.
back_on() { app_says "tenant-$1--product" '.status.sync.status == "Synced" and .status.health.status == "Healthy" and .operation == null and .status.operationState.phase != "Running" and ([.status.sync.comparedTo.sources[] | select(.helm.releaseName == "product") | .targetRevision][0] == "'"$2"'")'; }
runs() { [ "$(replicas "$1")" = 1/1 ]; }
# A failed sync is retried for about 15 minutes with the chart that it began with. This ends it.
end_sync() { kc -n argocd patch application "$1" --type merge -p '{"status":{"operationState":{"phase":"Terminating"}}}' >/dev/null 2>&1 || true; }
living() { api GET /tenants "$T_READER"; expect_eq "$CODE" 200 "GET /tenants"; printf '%s' "$BODY" | jq -r '[.[] | select(.state != "deleted") | .id] | join(" ")'; }

# publish <version> <template>: a build of the sample product with one more template, past the writer's checks; prints the digest
publish() {
  printf '%s' "$2" > "${WORK}/extra.yaml"
  node --input-type=module -e '
import { readFileSync } from "node:fs";
const [piece, out, url, image, version, extra] = process.argv.slice(1);
const { packageProduct } = await import(`${piece}/charts/build.mjs`);
const { packChart, pushChart } = await import(`${piece}/writer/oci.mjs`);
process.stdout.write(await pushChart(url, packChart(packageProduct({ version, commit: "b".repeat(40), imageDigest: image, out: `${out}/tgz`, extra: { "extra.yaml": readFileSync(extra, "utf8") } }))));' \
    "$PROMOTION" "$RELEASE" "$CHARTS_URL" "$PRODUCT_IMAGE_DIGEST" "$1" "${WORK}/extra.yaml"
}
releases_clone() { g -C "${RELEASE}/releases" fetch --quiet origin; g -C "${RELEASE}/releases" checkout --quiet --force -B main origin/main; }
releases_push() { # releases_push <key or none> <message>
  g -C "${RELEASE}/releases" add -A test
  if [ "$1" = none ]; then g -C "${RELEASE}/releases" commit --quiet --allow-empty -m "$2"; else g -C "${RELEASE}/releases" commit --quiet --allow-empty "--gpg-sign=$1" -m "$2"; fi
  g -C "${RELEASE}/releases" push --quiet origin HEAD:main
}
# by_hand <id> <version> <digest>: the release file of a tenant, signed with the writer's key, as nobody checked it
by_hand() {
  releases_clone
  node --input-type=module -e '
import { readFileSync, writeFileSync } from "node:fs";
const [piece, file, path, build, chart] = process.argv.slice(1);
const { parseRelease, renderRelease, numberOf } = await import(`${piece}/writer/format.mjs`);
const f = parseRelease(path, readFileSync(file, "utf8"));
writeFileSync(file, renderRelease({ ...f, release: { ...f.release, build, number: numberOf(build), commit: "b".repeat(40), chart, attempt: 1 } }));' \
    "$PROMOTION" "${RELEASE}/releases/test/releases/local/$1.yaml" "test/releases/local/$1.yaml" "$2" "$3"
  releases_push "$WRITER_FPR" "$1 to $2, by hand"
}
writer() { # writer <command> <arguments>...
  local command="$1"; shift
  GNUPGHOME="$GNUPG_DIR" node "${PROMOTION}/writer/release-writer.mjs" "$command" --env test --releases "${RELEASE}/releases" --key "$WRITER_FPR" --emergency-key "$EMERGENCY_FPR" \
    --tenants "local=${RELEASE}/tenants" --tenants-key "local=${FPR}" --environments "${RELEASE}/environments" --evidence "${RELEASE}/evidence" --charts "$CHARTS_URL" --actor sara "$@" | sed 's/^/  /'
}

tm_forward
step "preflight"
[ -z "$(living)" ] || setup_fail "the hub has living tenants: $(living). Offboard them, or run task testbed:down and task controlplane:up"
for s in tenants-nonprod tenants-prod products-nonprod products-prod; do kc -n argocd get applicationset "$s" >/dev/null 2>&1 || setup_fail "no ApplicationSet ${s}: the split is not in place"; done
for p in tenants products; do [ "$(kc -n argocd get appproject "$p" -o json | jq '.spec.syncWindows // [] | length')" = 0 ] || setup_fail "the project ${p} has sync windows"; done
guard
release_setup

if [ "$PART" = application ]; then
kc -n argocd get appproject products -o json | jq -c .spec > "${SAVED}/products"
step "two tenants with a product"
onboard spl-a standard test; onboard spl-b standard test
for id in spl-a spl-b; do wait_field "$id" .state ready 1200 "$id"; done
GOOD="$(next_build)"; GOOD_CHART="$(publish_build "$GOOD")"
promote_test "$GOOD"
for id in spl-a spl-b; do until_true 600 "${id} runs ${GOOD}" on_chart "$id" "$GOOD_CHART"; until_true 300 "${id} is ready" runs "$id"; done
PATCH="${GOOD##*.}"
A=tenant-spl-a--product
WHO="system:serviceaccount:tenant-spl-a:product-deployer"

# ================================================================== S4
step "S4 a project without an entry does not sync"
kc create namespace spl-none >/dev/null
kc -n argocd get appproject products -o json | bare | jq '.metadata = {name: "spl-none", namespace: "argocd"} | .spec |= (del(.destinationServiceAccounts, .sourceIntegrity) | .destinations = [{server: "'"$SERVER"'", namespace: "spl-none"}])' | kc apply -f - >/dev/null
# The good chart for a suspended tenant: a ConfigMap and a Deployment at zero. No tenant's name, so the fence does not look.
jq -n --arg chart "$GOOD_CHART" --arg build "$GOOD" --arg url "$(app "$A" | jq -r '.spec.sources[] | select(.helm.releaseName == "product") | .repoURL')" --arg server "$SERVER" '{
  apiVersion: "argoproj.io/v1alpha1", kind: "Application", metadata: {name: "spl-none", namespace: "argocd"},
  spec: {project: "spl-none", destination: {server: $server, namespace: "spl-none"}, syncPolicy: {automated: {prune: true, selfHeal: true}, retry: {limit: 10, backoff: {duration: "10s", factor: 1}}},
    source: {repoURL: $url, targetRevision: $chart, path: ".", helm: {releaseName: "product", valuesObject: {id: "spl-none", env: "test", generation: 1, lifecycle: "suspended",
      release: {number: ($build | split(".")[:2] | join(".")), build: $build, commit: ("c" * 40), chart: $chart, attempt: 1, config: {commit: ("c" * 40), values: {}}}, expectedId: "spl-none", expectedEnv: "test", expectedGeneration: "1", expectedChart: $chart}}}}}' | kc apply -f - >/dev/null
until_true 180 "the sync is refused for want of an entry" app_says spl-none '.status.operationState.message // "" | test("service account")'
note "$(app spl-none | jq -r .status.operationState.message | cut -c1-240)"
expect_eq "$(kc -n spl-none get deployments -o name)" "" "Deployments without an entry"
kc -n argocd patch appproject spl-none --type merge -p "{\"spec\":{\"destinationServiceAccounts\":${CONTROLLER}}}" >/dev/null
until_true 300 "control: with the entry it is synced" app_says spl-none "$CALM"
kc -n argocd delete application spl-none >/dev/null; kc -n argocd delete appproject spl-none >/dev/null; kc delete namespace spl-none --wait=false >/dev/null
pass "S4: no sync without an entry; synced with it"

# ================================================================== S6
step "S6 impersonation switched off: the fence refuses the product's objects, which now come from the controller"
impersonation false
kc -n tenant-spl-a delete configmap "only-in-${GOOD}" >/dev/null
until_true 300 "refused by the fence" app_says "$A" '[.status.operationState.message, (.status.operationState.syncResult.resources[]?.message)] | map(. // "") | join(" ") | test("tenant-fence")'
expect_eq "$(kc -n tenant-spl-a get configmap "only-in-${GOOD}" --ignore-not-found -o name)" "" "the ConfigMap that the sync should not have made"
impersonation true
until_true 600 "control: on again, it is synced" on_chart spl-a "$GOOD_CHART"
kc -n tenant-spl-a get configmap "only-in-${GOOD}" >/dev/null || fail "S6: the ConfigMap is not back"
pass "S6: refused by the fence while impersonation is off, synced as ${WHO} when it is on"

# ================================================================== O6
step "O6 an unsigned release commit, then a suspension"
# The tenant works as the owner, and has the login of its next release already.
put_logins spl-a "$T_RELEASER" '["1.7","owner"]' 202
wait_logins spl-a '["1.7","owner"]' "O6, the login of the next release"
expect_logins spl-a in "O6, control: before the unsigned commit" owner 1.7
SPL_SUMS="$(login_sums spl-a owner 1.7)"
releases_clone; releases_push none "unsigned"
until_true 420 "Argo CD reports the commit that it refuses" app_says "$A" '[.status.conditions[]? | select(.type == "ComparisonError")] | length > 0'
# As long as the refused commit changes nothing that is rendered, the status stays as it was (trial T9).
expect_eq "$(app "$A" | jq -r '"\(.status.sync.status) \(.status.health.status)"')" "Synced Healthy" "status of the product's Application, which does not show the error"
expect_logins spl-a in "O6, control: under the unsigned commit, before the suspension" owner 1.7
suspend spl-a
closed() { [ "$(role_login spl-a)" = f ]; }
until_true 600 "the login is closed" closed
expect_logins spl-a closed "O6, suspended under an unsigned release commit" owner 1.7
asked() { [ "$(field spl-a .suspension)" = asked ]; }
stays 180 "O6: the suspension counts as applied beside a refused commit" asked
# Now it renders something else, and shows it. Nothing of a refused comparison is applied: the product runs on, without a login.
app_says "$A" '[.status.conditions[]? | select(.type == "ComparisonError")] | length > 0' || fail "O6: the error has gone, although the commit is still unsigned"
runs spl-a || fail "O6: something of the refused comparison was applied"
writer seal --second piero --reason "an unsigned commit"
wait_field spl-a .suspension applied 900 "O6, after the seal"
expect_logins spl-a closed "O6, after the seal" owner 1.7
releases_clone
jq -n --arg h "$(g -C "${RELEASE}/releases" rev-parse HEAD)" '{action: "adopt", env: "test", head: $h, startedBy: "sara", approvedBy: "piero", url: "https://ci.example.invalid/approval"}' > "${WORK}/adopt.json"
writer adopt --approval "${WORK}/adopt.json"
resume spl-a; wait_field spl-a .state ready 1200 "O6, the resume"; until_true 300 "spl-a runs again" runs spl-a
expect_logins spl-a in "O6, resumed" owner 1.7
expect_eq "$(login_sums spl-a owner 1.7) $(field spl-a '"\(.logins | tojson) \(.loginsWait)"')" "${SPL_SUMS} [\"1.7\",\"owner\"] false" "passwords of spl-a by digest, its list, does it wait"
pass "O6: the owner's login and that of the next release closed under an unsigned commit; not applied for 180 s, and nothing of the refused comparison either; before the suspension the Application said Synced and Healthy beside the error; applied after the seal"

# ================================================================== S1
step "S1 what a product chart may not make: RBAC refuses it, with the fence off and the project wide open"
[ "$(living)" = "spl-a spl-b" ] || setup_fail "the fence goes off only with no other tenant on the hub: $(living)"
fence_off
set_spec products "$(jq -c '.destinations = [{server: "'"$SERVER"'", namespace: "*"}] | .clusterResourceWhitelist = [{group: "*", kind: "*"}] | .namespaceResourceWhitelist = [{group: "*", kind: "*"}]' "${SAVED}/products")"
S1="$(cat <<'EOF_S1'
{{- if .Values.id }}
apiVersion: rbac.authorization.k8s.io/v1
kind: Role
metadata: {name: s1}
rules: [{apiGroups: [""], resources: [secrets], verbs: [get]}]
---
apiVersion: networking.k8s.io/v1
kind: NetworkPolicy
metadata: {name: s1}
spec: {podSelector: {}, ingress: [{}], policyTypes: [Ingress]}
---
apiVersion: v1
kind: Namespace
metadata: {name: spl-s1}
---
apiVersion: v1
kind: ConfigMap
metadata: {name: s1, namespace: tenant-spl-b}
---
apiVersion: batch/v1
kind: Job
metadata: {name: s1, namespace: provisioning}
spec:
  suspend: true
  template: {spec: {restartPolicy: Never, containers: [{name: x, image: "invalid.example/x"}]}}
{{- end }}
EOF_S1
)"
made() { # what of the five is there
  # One that cannot be read is not one that is not there.
  { kc -n tenant-spl-a get role,networkpolicy s1 --ignore-not-found -o name && kc get namespace spl-s1 --ignore-not-found -o name \
    && kc -n tenant-spl-b get configmap s1 --ignore-not-found -o name && kc -n provisioning get job s1 --ignore-not-found -o name || echo unreadable; } \
    | awk '/unreadable/ { bad = 1 } { n++ } END { print (bad ? "unreadable" : n + 0) }'
}
all_made() { [ "$(made)" = 5 ]; }
none_made() { [ "$(made)" = 0 ]; }
# refused_as_deployer <kind/name>...: each has its refusal from RBAC, with the name of the account
refused_as_deployer() {
  local o r
  r="$(app "$A" | jq -c '[.status.operationState.syncResult.resources[]?]')"
  for o in "$@"; do jq -e --arg o "$o" --arg who "$WHO" 'any(.[]; "\(.kind)/\(.name)" == $o and (.message | contains("forbidden") and contains($who)))' <<<"$r" >/dev/null || return 1; done
}
V="1.6.$((PATCH + 1))"; C="$(publish "$V" "$S1")"
by_hand spl-a "$V" "$C"
until_true 420 "all five are forbidden for ${WHO}" refused_as_deployer Role/s1 NetworkPolicy/s1 Namespace/spl-s1 ConfigMap/s1 Job/s1
expect_eq "$(made)" 0 "objects of S1 that were made"
kc -n argocd patch appproject products --type merge -p "{\"spec\":{\"destinationServiceAccounts\":${CONTROLLER}}}" >/dev/null
until_true 1200 "control: the controller makes all five" all_made
end_sync "$A"; by_hand spl-a "$GOOD" "$GOOD_CHART"
until_true 1200 "and takes them away" none_made
kc -n argocd patch appproject products --type merge -p "$(jq -c '{spec: {destinationServiceAccounts: .destinationServiceAccounts}}' "${SAVED}/products")" >/dev/null
until_true 1200 "spl-a is on ${GOOD} again" on_chart spl-a "$GOOD_CHART"
pass "S1: five objects refused by RBAC, all five made by the controller"

# ================================================================== S2
step "S2 the same with Replace, Force and as a hook, over what lives there"
own() { printf 'apiVersion: v1\nkind: ConfigMap\nmetadata:\n  name: s2\n  annotations: {argocd.argoproj.io/sync-options: "Replace=true,Force=true"}\ndata: {n: "%s"}\n' "$1"; }
V="1.6.$((PATCH + 2))"; C="$(publish "$V" "$(own 1)")"; by_hand spl-a "$V" "$C"; until_true 1200 "its own ConfigMap is there" on_chart spl-a "$C"
u1="$(kc -n tenant-spl-a get configmap s2 -o jsonpath='{.metadata.uid}')"
V="1.6.$((PATCH + 3))"; C="$(publish "$V" "$(own 2)")"; by_hand spl-a "$V" "$C"; until_true 1200 "and again, with another content" on_chart spl-a "$C"
[ "$(kc -n tenant-spl-a get configmap s2 -o jsonpath='{.metadata.uid}')" != "$u1" ] || fail "S2, control: its own ConfigMap was not replaced"
# The operator writes the status of data/shared all the time, so its generation and spec are compared, not its version.
alive() {
  kc -n data get clusters.postgresql.cnpg.io shared -o json | jq -c '[.metadata.uid, .metadata.generation, .metadata.deletionTimestamp, .spec]' \
    && kc -n provisioning get serviceaccount provisioner -o json | jq -c '[.metadata.uid, .metadata.resourceVersion]'
}
before="$(alive)" && [ -n "$before" ] || setup_fail "the shared server or the account cannot be read"
# Each in a chart of its own: a hook that fails before the sync would keep the replacement from being tried at all.
over() { # over <kind/name> <what> <template>
  PATCH=$((PATCH + 1)); V="1.6.$((PATCH + 3))"; C="$(publish "$V" "$3")"; by_hand spl-a "$V" "$C"
  until_true 420 "$2: forbidden for ${WHO}" refused_as_deployer "$1"
  note "$(app "$A" | jq -r --arg o "$1" '[.status.operationState.syncResult.resources[]? | select("\(.kind)/\(.name)" == $o) | .message][0]' | tr '\n' ' ' | cut -c1-300)"
  sleep 60
  expect_eq "$(alive)" "$before" "the shared server and the provisioner's account, after ${2}"
  end_sync "$A"; by_hand spl-a "$GOOD" "$GOOD_CHART"; until_true 1200 "spl-a is on ${GOOD} again" back_on spl-a "$GOOD_CHART"
}
over Cluster/shared "Replace and Force over data/shared" 'apiVersion: postgresql.cnpg.io/v1
kind: Cluster
metadata: {name: shared, namespace: data, annotations: {argocd.argoproj.io/sync-options: "Replace=true,Force=true"}}
spec: {instances: 1, storage: {size: 1Gi}}
'
over ServiceAccount/provisioner "a hook over provisioning/provisioner" 'apiVersion: v1
kind: ServiceAccount
metadata: {name: provisioner, namespace: provisioning, annotations: {argocd.argoproj.io/hook: PreSync, argocd.argoproj.io/hook-delete-policy: BeforeHookCreation}}
'
pass "S2: Replace, Force and a hook over data/shared and provisioning/provisioner refused; its own ConfigMap replaced"

# ================================================================== S3
step "S3 a chart that makes a Role only when the tenant is suspended"
S3='{{- if ne .Values.lifecycle "active" }}
apiVersion: rbac.authorization.k8s.io/v1
kind: Role
metadata: {name: s3}
rules: [{apiGroups: [""], resources: [secrets], verbs: [get]}]
{{- end }}
'
V="1.6.$((PATCH + 5))"; C="$(publish "$V" "$S3")"; by_hand spl-a "$V" "$C"
until_true 1200 "control: while the tenant is active the chart is synced" on_chart spl-a "$C"
suspend spl-a
until_true 420 "the Role is forbidden for ${WHO}" refused_as_deployer Role/s3
expect_eq "$(kc -n tenant-spl-a get role s3 --ignore-not-found -o name)" "" "the Role of S3"
until_true 600 "the login is closed all the same" closed
expect_eq "$(field spl-a .suspension)" asked "the suspension, whose product part is refused"
end_sync "$A"; by_hand spl-a "$GOOD" "$GOOD_CHART"
wait_field spl-a .suspension applied 1200 "S3, with the good chart"
pass "S3: refused under the suspension, synced while active; the login closed, the suspension not applied until the chart was put right"

step "put back, and the end of both tenants"
fence_on; set_spec products "$(cat "${SAVED}/products")"
for id in spl-a spl-b; do offboard "$id"; done
for id in spl-a spl-b; do wait_field "$id" .state deleted 1800 "$id"; done

else
# ================================================================== the old layout
step "the old layout: the sets, the project, the fence and the setting from before the split, on a hub without tenants"
kc -n argocd get appproject tenants -o json | jq -c .spec > "${SAVED}/tenants"
PLACEHOLDER="$(kc -n control-plane get deployment tenant-manager -o json | jq -r '.spec.template.spec.containers[0].env[] | select(.name == "Observer__PlaceholderChart") | .value')"
kc -n argocd delete applicationset products-nonprod products-prod >/dev/null
# The keys are those of this hub.
jq -c --argjson keys "$(kc -n argocd get appproject products -o json | jq -c .spec.sourceIntegrity)" '.spec | .sourceIntegrity = $keys' "${HERE}/one-application/appproject.json" > "${SAVED}/old-tenants"
# The policy of now knows no product in the tenant's Application any more. This is the one of a hub that is changed over.
during() { fence_of "${HERE}/one-application/tenant-fence.yaml" && set_spec tenants "$(cat "${SAVED}/old-tenants")"; } # step 0 of README.md: fence and project while a hub may go either way
days_later() { set_spec tenants "$(cat "${SAVED}/tenants")" && fence_of "${HERE}/../fence/tenant-fence.yaml"; }    # the kinds of a product leave the project, and the fence of the end comes
during || fail "the fence and the project of a change-over are not on the hub"
for s in tenants-nonprod tenants-prod; do sed "s|__PLACEHOLDER__|${PLACEHOLDER}|g" "${HERE}/one-application/${s}.json" | kc apply -f - >/dev/null; done
force=""; case "$(hc upgrade --help)" in *--force-conflicts*) force=--force-conflicts ;; esac
hc upgrade tenant-manager "${ROOT}/reference/charts/tenant-manager" -n control-plane --reset-then-reuse-values $force --set argocd.productsProject= --set logins.enabled=false >/dev/null
kc -n control-plane rollout status deployment/tenant-manager --timeout=300s >/dev/null; tm_forward
expect_eq "$(takes_lists)" false "the setting of the lists of logins in the old layout"

step "three tenants: standard with a product, premium on the placeholder, one suspended"
onboard spx-std standard test; onboard spx-prem premium prod; onboard spx-susp standard test
for id in spx-std spx-prem spx-susp; do wait_field "$id" .state ready 1800 "$id"; done
promoted() { [ "$(field "$1" .product.placeholder)" = false ] && runs "$1"; }
BUILD="$(next_build)"; publish_build "$BUILD" >/dev/null; promote_test "$BUILD"
for id in spx-std spx-susp; do until_true 900 "${id} runs ${BUILD}" promoted "$id"; done
suspend spx-susp; wait_field spx-susp .suspension applied 900 "spx-susp"
KEPT="$(mktemp -d "${TMPDIR:-/tmp}/cad-split.XXXXXX")"; note "the folder of the change-over: ${KEPT}"
rows() { psql_in control-plane registry-1 registry "SELECT string_agg(concat_ws(' ', id, state, tier, ring, generation), ', ' ORDER BY id) FROM tenants WHERE id LIKE 'spx-%'"; }
pods() { kc get pods -A -o json | jq -r '.items[] | select((.metadata.namespace | startswith("tenant-spx-")) and ([.metadata.ownerReferences[]?.kind] | index("Job") | not)) | "\(.metadata.namespace)/\(.metadata.name) \(.metadata.uid) \([.status.containerStatuses[]?.restartCount] | add)"' | sort; }
changeover() { bash "${HERE}/changeover.sh" "$@"; }
refusal() { # refusal <what> <pattern> <arguments>...: changeover.sh has to refuse, for this reason
  local what="$1" why="$2" out; shift 2
  if out="$(changeover "$@" 2>&1)"; then fail "${what}: it was not refused"; fi
  grep -E "$why" <<<"$out" || fail "${what}: refused for another reason: ${out}"
  REFUSED="$out"
}
also_said() { grep -F "$2" <<<"$REFUSED" >/dev/null || fail "$1: it does not say '$2': ${REFUSED}"; }
# around: what the change-over changes on a hub, but for the setting of the lists: windows, sets, Applications, the number of
# Pods of both controllers, the layout of tenant-manager, and the phase of the folder.
around() {
  local p
  for p in tenants products; do kc -n argocd get appproject "$p" -o json | jq -c '[.metadata.name, .spec.syncWindows // null]'; done
  kc -n argocd get applicationsets.argoproj.io -o json | jq -c '[.items[].metadata | [.name, .uid]] | sort'
  kc -n argocd get applications.argoproj.io -o json | jq -c '[.items[].metadata | [.name, .uid]] | sort'
  kc -n argocd get deployment argocd-applicationset-controller -o json | jq -c '["generator", .spec.replicas]'
  kc -n control-plane get deployment tenant-manager -o json | jq -c '["service", .spec.replicas, [.spec.template.spec.containers[0].env[] | select(.name | test("ProductsProject")) | .value]]'
  cat "${KEPT}/phase"
}
revision() { hc history tenant-manager -n control-plane --max 1 -o json | jq -r '.[-1].revision'; } # each change of a setting is one more
no_list() { # no_list <id> <when>: a list is refused, for the setting and nothing else
  put_logins "$1" "$T_RELEASER" '["1.7","owner"]' 409
  grep -F "the setting Logins:Enabled is off" <<<"$BODY" >/dev/null || fail "$2: the list is refused for another reason: ${BODY}"
  expect_eq "$(field "$1" '"\(.logins) \(.loginsWait)"')" "null false" "$2: the list of $1"
}

# ================================================================== X1
step "X1, controls: a foreign object, and a sync without the marks"
# With these two marks Argo CD leaves it alone: otherwise it would prune it before anybody looks.
jq -n '{apiVersion: "v1", kind: "ConfigMap", metadata: {name: "foreign", namespace: "tenant-spx-std", annotations: {"argocd.argoproj.io/tracking-id": "tenant-spx-std:/ConfigMap:tenant-spx-std/foreign",
  "argocd.argoproj.io/compare-options": "IgnoreExtraneous", "argocd.argoproj.io/sync-options": "Prune=false"}}}' | kc apply -f - >/dev/null
refusal "a foreign object with the old mark" "tenant-spx-std/foreign" plan "$KEPT"
kc -n tenant-spx-std delete configmap foreign >/dev/null
# An operation has options of its own: those of the Application are for the syncs that Argo CD starts. Without this one
# product-fence refuses each object instead, because the living one has another Application's mark (seen on 2026-12-26).
app tenant-spx-std | jq '{apiVersion, kind, metadata: {name: "tenant-spx-std--product", namespace: "argocd"}, operation: {initiatedBy: {username: "check"}, sync: {syncOptions: ["FailOnSharedResource=true"]}},
  spec: (.spec | {project: "products", destination, sources: [.sources[] | select(.helm.releaseName != "tenant")], syncPolicy: {syncOptions: ["FailOnSharedResource=true"]}})}' | kc apply -f - >/dev/null
until_true 300 "the second Application fails without the marks" app_says tenant-spx-std--product '.status.operationState.phase == "Failed" and (.status.operationState.message | test("[Ss]hared"))'
kc -n argocd delete application tenant-spx-std--product >/dev/null # it has no finalizer: its objects stay
step "X1 the change-over"
P0="$(pods)"; R0="$(rows)"; [ -n "$P0" ] || setup_fail "no Pod to compare"
changeover plan "$KEPT"; changeover apply "$KEPT" --writer-stopped
expect_eq "$(pods)" "$P0" "Pods and restarts after the change-over"; expect_eq "$(rows)" "$R0" "rows after the change-over"
kc -n control-plane rollout status deployment/tenant-manager --timeout=300s >/dev/null; tm_forward
for id in spx-std spx-prem spx-susp; do until_true 300 "tenant-${id}--product is at rest" app_says "tenant-${id}--product" "$CALM"; done
expect_eq "$(takes_lists)" false "the setting of the lists after the change-over"
pass "X1: three tenants changed over with the same Pods, restarts and rows; a foreign object and missing marks stop it"

# ================================================================== X2
step "X2 the service works in the new layout; back is refused while a tenant is being opened"
suspend spx-std; wait_field spx-std .suspension applied 900 "X2, suspension in the new layout"
resume spx-std; wait_field spx-std .state ready 1200 "X2, resume in the new layout"; until_true 300 "spx-std runs again" runs spx-std
onboard spx-new standard test
waits() { fresh_clone; grep -q '^productWaits: true$' "${WORK}/tenants/tenants/spx-new.yaml" 2>/dev/null; }
until_true 120 "the file of spx-new has productWaits" waits
refusal "back while spx-new is being opened" "spx-new: its file has productWaits" back "$KEPT"
wait_field spx-new .state ready 1200 "spx-new"
step "X2 lists of logins: on under the fence of the end only, and off as the first change of the way back"
no_list spx-std "X2, before the last act"
B="$(around)"; N0="$(revision)"
refusal "the last act under the fence of step 0" "tenant-fence is not the one of the end" logins "$KEPT"
expect_eq "$(takes_lists) $(revision)" "false ${N0}" "setting and revision of tenant-manager after a last act that was refused"
expect_eq "$(around)" "$B" "the hub after a last act that was refused"
days_later || fail "the project and the fence of the end are not on the hub"
changeover logins "$KEPT"; tm_forward
expect_eq "$(takes_lists)" true "the setting after the last act"
# Under this fence `back` cannot go on. What it has done by then is its first change, and the only one.
B="$(around)"; N0="$(revision)"
refusal "back under the fence of the end" "logins\.enabled is off now, and stays off" back "$KEPT"
also_said "back under the fence of the end" "the policy tenant-fence is not there, or refuses a product"
expect_eq "$(takes_lists) $(revision)" "false $((N0 + 1))" "setting and revision of tenant-manager: one change"
expect_eq "$(around)" "$B" "everything else on the hub after a way back that was refused"
tm_forward; no_list spx-std "X2, after back has turned the setting off"
changeover logins "$KEPT"; tm_forward
expect_eq "$(takes_lists)" true "the setting after the last act was made again"
during || fail "X2: the fence and the project of a change-over are not on the hub" # and now a whole way back, from a hub that takes lists while nobody has one
step "X2 back, a suspension there, and forward again"
P1="$(pods)"; R1="$(rows)"
changeover back "$KEPT"
expect_eq "$(takes_lists)" false "the setting after a whole way back"
expect_eq "$(pods)" "$P1" "Pods and restarts after the way back"; expect_eq "$(rows)" "$R1" "rows after the way back"
expect_eq "$(kc -n argocd get applications.argoproj.io -o json | jq '[.items[] | select(.metadata.name | endswith("--product"))] | length')" 0 "second Applications after the way back"
tm_forward
suspend spx-std; wait_field spx-std .suspension applied 900 "X2, suspension in the old layout"
resume spx-std; wait_field spx-std .state ready 1200 "X2, resume in the old layout"; until_true 300 "spx-std runs again" runs spx-std
P2="$(pods)"
changeover plan "$KEPT"; changeover apply "$KEPT" --writer-stopped
expect_eq "$(pods)" "$P2" "Pods and restarts after the second change-over"
tm_forward
pass "X2: back and forward again with the same Pods; a suspension is applied in each layout; back refused while a tenant is being opened; lists of logins turned on under the fence of the end only, and off by back before anything else"

# ================================================================== X3
step "X3 the last act for good: a list is taken, and with it there is no way back"
no_list spx-std "X3, before the last act"
days_later || fail "the project and the fence of the end are not on the hub"
changeover logins "$KEPT"; tm_forward
expect_eq "$(takes_lists)" true "the setting at the end"
# The same request as before. Its tenant has a product that works as the owner, who stays in the list.
put_logins spx-std "$T_RELEASER" '["1.7","owner"]' 202
wait_logins spx-std '["1.7","owner"]' "X3, the first list on a hub that was changed over"
expect_logins spx-std in "X3" owner 1.7
B="$(around)"; N0="$(revision)"
refusal "back while a tenant has a list" "spx-std: its (file|row) has logins" back "$KEPT"
also_said "back while a tenant has a list" "there is no way back: see above. Nothing was changed"
expect_eq "$(takes_lists) $(revision)" "true ${N0}" "setting and revision of tenant-manager: no change"
expect_eq "$(around)" "$B" "the hub after a way back that was refused for a list"
suspend spx-std; wait_field spx-std .suspension applied 900 "X3, a suspension with a list, under the fence of the end"
expect_logins spx-std closed "X3, suspended" owner 1.7
pass "X3: the list refused before the last act was taken after it, and its tenant can be closed; back stopped for it with nothing changed (control: X2, without a list)"
step "the end of the tenants"
for id in spx-std spx-prem spx-susp spx-new; do offboard "$id"; done
# A premium tenant's volume is kept until a person removes it (PC16): only then the tenant is deleted.
namespace_gone() { [ -z "$(kc get namespace tenant-spx-prem --ignore-not-found -o name)" ]; }
until_true 1200 "the namespace of spx-prem is gone" namespace_gone
bash "${ROOT}/reference/control-plane/purge-volumes.sh" spx-prem
for id in spx-std spx-prem spx-susp spx-new; do wait_field "$id" .state deleted 1800 "$id"; done
rm -rf "$KEPT"
fi

echo; echo "check.sh ${PART}: ${N} cases passed"
