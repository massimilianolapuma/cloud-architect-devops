#!/usr/bin/env bash
# End-to-end proof of the tenant control plane (plan Task 11; design
# .work/control-plane/design.md, "Planned runnable piece", assertions A0-A11; A12-A14 for the layout of
# ADR 0012; in A13, A14, A7b and A8 the logins of the releases, ADR 0014) on the bootstrap of reference/gitops/bootstrap/ (task controlplane:up), minikube profile cad.
# The slow and the failure cases are in check-failures.sh (task ref:control-plane-failures).
#
# Run order: preflight, A0, A1, A2, A3, A4, A5, A12, A11, A13, A14, A6, A7, A7b, A8, A9.
# hooli and ops-hq have logins of their releases, which none of the other tenants has. Those parts have not run yet.
# - A failed assertion prints "FAIL: ..." and exits 1.
# - Anything that stops the proof without being an assertion (a missing component, a Pod
#   left Pending for memory, a container OOMKilled, a tool that does not answer) prints
#   "SETUP FAILURE: ..." and exits 1. It is never a pass and never a skip.
# - The only time limit asserted is the 30-minute `failed` deadline (D7, CP-D18, Q22).
#   Every other duration is measured and printed for RESULTS.md.
# - Errors are matched on codes (HTTP status, SQLSTATE, curl exit code), not on messages.
#
# Secrets: the token signing key, the git credential and the service's private key are
# read from the cluster into shell variables and handed to tools on standard input or
# through process substitution; they are never printed. The tenants' tokens live only
# in this shell.
set -euo pipefail
# shellcheck source=lib.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"

STARTED_AT="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
RUN_START=$SECONDS
FAILED_AFTER=$((30 * 60))       # D7 / CP-D18: the failed deadline; for globex a setting of the proof (Q22)
RECONCILER_PERIOD="$(kc -n control-plane get deployment tenant-manager -o json \
  | jq -r '.spec.template.spec.containers[0].env[] | select(.name == "Reconciler__PeriodSeconds") | .value')"
case "$RECONCILER_PERIOD" in ''|*[!0-9]*) setup_fail "cannot read Reconciler__PeriodSeconds of tenant-manager" ;; esac

# ------------------------------------------------------------------ OpenBao (read only)
bao_forward svc/openbao
bao_login() { # bao_login <namespace> <service account> <role>: prints a token
  local jwt
  jwt="$(kc -n "$1" create token "$2" --duration=10m)"
  printf '{"role":"%s","jwt":"%s"}' "$3" "$jwt" | bao_curl -fsS -X POST --data-binary @- "${BAO}/v1/auth/kubernetes/login" | jq -r .auth.client_token
}
bao_code() { # bao_code <token> <path>: HTTP status of a read
  bao_curl -s -o /dev/null -w '%{http_code}' -H @<(printf 'X-Vault-Token: %s\n' "$1") "${BAO}/v1/$2"
}
logins_entry() { bao_code "$(bao_login provisioning provisioner provisioner)" "secret/metadata/tenants/tenant-$1/logins"; } # HTTP status of the entry with the logins of the releases
bao_absent() { # bao_absent <id>: the Transit key and the credential of the tenant answer 404
  local tok
  tok="$(bao_login provisioning provisioner provisioner)"
  expect_eq "$(bao_code "$tok" "transit/keys/tenant-$1")" 404 "OpenBao key tenant-$1"
  expect_eq "$(bao_code "$tok" "secret/metadata/tenants/tenant-$1/db")" 404 "OpenBao secret path tenants/tenant-$1/db"
}

# ------------------------------------------------------------------ memory (PC18)
memory() { # memory <label>: node requests, node container and machine
  echo "  memory ${1}:"
  kc describe node "$PROFILE" | sed -n '/Allocated resources:/,/Events:/p' | grep -E '^\s+(cpu|memory)\s' | sed 's/^ */    node requests\/limits: /'
  podman --connection "$MACHINE" stats --no-stream --format '    node container {{.Name}}: {{.MemUsage}}' "$PROFILE" || true
  podman machine ssh "$MACHINE" free -m | sed -n '1,2p' | sed 's/^/    machine: /' || true
}

tm_forward

# ================================================================== preflight
step "preflight: memory of the node against the sum of memory requests (PC18)"
node_limit="$(podman --connection "$MACHINE" inspect "$PROFILE" --format '{{.HostConfig.Memory}}')"
case "$node_limit" in ''|0|*[!0-9]*) setup_fail "cannot read the memory limit of the node container ${PROFILE}: '${node_limit}'" ;; esac
mib_of() { # sum of requests of a tenant render (the same tool and values as charts:check)
  helm template tenant "${ROOT}/reference/charts/tenant" -n "tenant-$1" -f "${ROOT}/reference/charts/tenant/testdata/cluster.yaml" \
    -f "$2" --set-string "expectedId=$1,expectedCluster=in-cluster" | node "${ROOT}/tools/chart-memory.mjs" "$1" | tail -n1 | sed -n 's/.*(\([0-9]*\) bytes).*/\1/p'
}
std_b="$(mib_of acme "${ROOT}/reference/charts/tenant/examples/standard.yaml")"
prem_b="$(mib_of globex "${ROOT}/reference/charts/tenant/examples/premium.yaml")"
move_b="$(mib_of acme "${ROOT}/reference/charts/tenant/examples/premium-move.yaml")"
running_b="$(kc get pods -A -o json | jq '[.items[] | select(.status.phase == "Running" or .status.phase == "Pending")
  | .spec.containers[] | .resources.requests.memory // "0"] | map(
    if test("Gi$") then (.[:-2] | tonumber * 1073741824) elif test("Mi$") then (.[:-2] | tonumber * 1048576)
    elif test("Ki$") then (.[:-2] | tonumber * 1024) else tonumber end) | add | floor')"
# Peak of the run: the bootstrap as running now, five standard tenants (one of the internal class), globex, acme during
# its move (the move render includes the freeze Job and the new cluster), and this script's
# own pods (three probes of 64 MiB, the writer of 64 MiB, two web pods and a client of 32 MiB), and the
# products of umbrella and hooli (for each two Pods of 16 MiB while a build changes, and its migration).
check_b=$(( (3 * 64 + 64 + 3 * 32 + 6 * 16) * 1048576 ))
planned=$(( running_b + 5 * std_b + prem_b + move_b + check_b ))
mb() { echo "$(( $1 / 1048576 )) MiB"; }
note "node container memory limit: $(mb "$node_limit")"
note "requests of the running pods: $(mb "$running_b"); per tenant (charts:check tool): standard $(mb "$std_b"), premium $(mb "$prem_b"), premium during the move $(mb "$move_b")"
note "this script's pods: $(mb "$check_b"); planned peak: $(mb "$planned")"
note "node allocatable as Kubernetes reports it (not used: it is the machine's): $(kc get node "$PROFILE" -o jsonpath='{.status.allocatable.memory}')"
[ "$planned" -le "$node_limit" ] || setup_fail "planned memory requests $(mb "$planned") exceed the node's limit $(mb "$node_limit") (CP-D21 applies)"
api GET /tenants "$T_READER"
expect_eq "$CODE" 200 "GET /tenants"
[ "$(printf '%s' "$BODY" | jq 'length')" = 0 ] || setup_fail "the registry is not empty: run task testbed:down, then task controlplane:up"
[ -z "$(head_sha)" ] || setup_fail "tenants.git is not empty: run task testbed:down, then task controlplane:up"
memory "after the bootstrap"
guard
pass "preflight: planned $(mb "$planned") of $(mb "$node_limit"); registry and tenants repository empty"

# ================================================================== A0
step "A0 the API refuses: no token (401), reader on POST (403), operator on DELETE (403)"
api POST /tenants - "$(onboard_body acme standard)"; expect_eq "$CODE" 401 "POST /tenants without a token"
api POST /tenants "$T_READER" "$(onboard_body acme standard)"; expect_eq "$CODE" 403 "POST /tenants as reader"
api DELETE /tenants/acme "$T_OPERATOR"; expect_eq "$CODE" 403 "DELETE /tenants/acme as operator"
api GET /tenants "$T_READER"; expect_eq "$(printf '%s' "$BODY" | jq 'length')" 0 "tenants after the refusals"
pass "A0: 401, 403, 403; no tenant created (the positive controls are A1 and A7)"

# ================================================================== A1
step "A1 POST /tenants: acme (standard), globex (premium), initech (standard) in prod, umbrella (standard) in test"
# Times per tenant in variables T202_<key> and TREADY_<key> (bash 3.2 has no associative arrays).
setv() { printf -v "$1" '%s' "$2"; }
getv() { printf '%s' "${!1}"; }
for spec in acme:standard:prod globex:premium:prod initech:standard:prod umbrella:standard:test; do
  IFS=: read -r id tier env <<<"$spec"
  api POST /tenants "$T_OPERATOR" "$(onboard_body "$id" "$tier" "$env")"
  setv "T202_$id" "$(date +%s)"
  expect_eq "$CODE" 202 "POST /tenants ${id}"
  expect_eq "$(printf '%s' "$BODY" | jq -r '.state + " " + (.generation|tostring)')" "provisioning 1" "${id} after 202"
  expect_eq "$(printf '%s' "$BODY" | jq -r '.env + " " + .cluster')" "${env} in-cluster" "environment and cluster of ${id}"
  note "${id} (${tier}): 202 at $(date -u -r "$(getv "T202_$id")" +%H:%M:%SZ)"
done
pass "A1: four 202s, each with its environment and the cluster chosen for it"

# ================================================================== A2
step "A2 every tenant reaches ready with no manual step within 30 minutes of its 202; a duplicate POST answers 409"
pending="acme globex initech umbrella"
while [ -n "$pending" ]; do
  guard
  still=""
  for id in $pending; do
    s="$(state_of "$id")"
    case "$s" in
      ready) setv "TREADY_$id" "$(date +%s)"; note "${id}: ready after $(( $(getv "TREADY_$id") - $(getv "T202_$id") )) s" ;;
      failed) fail "A2: ${id} is failed" ;;
      *) [ "$(date +%s)" -lt $(( $(getv "T202_$id") + FAILED_AFTER )) ] || fail "A2: ${id} still ${s} 30 minutes after its 202"
         still="${still} ${id}" ;;
    esac
  done
  pending="${still# }"
  [ -z "$pending" ] || sleep 5
done
for id in acme globex initech umbrella; do measure "202 to ready, ${id} ($(tenant_json "$id" | jq -r .tier)): $(( $(getv "TREADY_$id") - $(getv "T202_$id") )) s"; done
APPLY_MAX=0
for id in acme globex initech umbrella; do d=$(( $(getv "TREADY_$id") - $(getv "T202_$id") )); [ "$d" -gt "$APPLY_MAX" ] && APPLY_MAX=$d; done

onboard_commits() { # prints "<count of onboard commits> <commits not signed by the service>"
  local log
  log="$(signed_log)"
  printf '%s\n' "$log" | sed 's/^/    /' >&2
  printf '%s %s\n' "$(printf '%s\n' "$log" | grep -c ' tenant([a-z0-9-]*): onboard$' || true)" \
    "$(printf '%s\n' "$log" | awk -v f="$FPR" '!(($2 == "G" || $2 == "U") && toupper($3) == toupper(f))' | grep -c . || true)"
}
before="$(onboard_commits)"
head_before="$(head_sha)"
api POST /tenants "$T_OPERATOR" "$(onboard_body acme standard)"
expect_eq "$CODE" 409 "second POST for acme"
sleep 15   # three rounds of the outbox worker (5 s)
after="$(onboard_commits)"
expect_eq "$before" "4 0" "onboarding commits before the duplicate (count, unsigned)"
expect_eq "$after" "4 0" "onboarding commits after the duplicate (count, unsigned)"
expect_eq "$(head_sha)" "$head_before" "head after the duplicate"
for id in acme globex initech umbrella; do
  # The platform's part first; the product may start by a second commit, once the first one was seen applied.
  expect_eq "$(commits_of "$id")" "onboard,open-product" "commits of ${id}"
  expect_eq "$(events_of "$id" | jq -r '[.[].kind | select(. == "product-opened" or . == "ready")] | join(",")')" "product-opened,ready" "order of the events of ${id}"
  expect_eq "$(field "$id" .productWaits) $(grep -c '^productWaits:' "${WORK}/tenants/tenants/${id}.yaml" || true)" "false 0" "does the product of ${id} still wait: API, file"
  expect_eq "$(apps_left "$id")" "tenant-${id} tenant-${id}--product" "Applications of ${id}"
done
memory "after A2"
pass "A2: four tenants ready, never failed; 409 on the duplicate; exactly four onboarding commits, one per tenant, each followed by one that opens the product, all signed with ${FPR: -16}; two Applications for each"

# ================================================================== A3
step "A3 acme's database on the shared cluster; its role opens it and no other; globex has its own cluster"
expect_eq "$(shared postgres "SELECT datname FROM pg_database WHERE datname = 'tenant_acme'")" "tenant_acme" "database tenant_acme on data/shared"
probe_pod tenant-acme probe db-credentials
expect_eq "$(probe tenant-acme probe connect --db tenant_acme)" "ok" "acme's credential on tenant_acme"
r_initech="$(probe tenant-acme probe connect --db tenant_initech)"
r_postgres="$(probe tenant-acme probe connect --db postgres)"
note "acme's credential on tenant_initech: ${r_initech}"
note "acme's credential on postgres: ${r_postgres}"
expect_eq "$r_initech" "sqlstate 42501" "acme's credential on tenant_initech (prediction 42501)"
expect_eq "$r_postgres" "sqlstate 42501" "acme's credential on postgres (prediction 42501)"
expect_eq "$(kc -n tenant-globex get clusters.postgresql.cnpg.io tenant-globex -o jsonpath='{.status.phase}')" "Cluster in healthy state" "globex's own cluster"
expect_eq "$(kc -n tenant-globex get pods -l cnpg.io/cluster=tenant-globex -o jsonpath='{.items[*].metadata.namespace}')" "tenant-globex" "globex's instance namespace"
pass "A3: tenant_acme on the shared cluster; acme's role: own database ok, tenant_initech and postgres refused with SQLSTATE 42501; globex's CloudNativePG cluster in tenant-globex"

# ================================================================== A4
step "A4 a Pod of tenant-acme reaches a Service of tenant-acme and not one of tenant-globex"
web() { # web <namespace>
  cat <<YAML | kc apply -f - >/dev/null
apiVersion: v1
kind: Pod
metadata: {name: a4-web, namespace: $1, labels: {app: a4-web, app.kubernetes.io/part-of: control-plane-check}}
spec:
  automountServiceAccountToken: false
  securityContext: {runAsNonRoot: true, runAsUser: 101, seccompProfile: {type: RuntimeDefault}}
  containers:
    - name: web
      image: ${WEB_IMAGE}
      ports: [{containerPort: 8080}]
      resources: {requests: {cpu: 10m, memory: 32Mi}, limits: {cpu: 100m, memory: 64Mi}}
      securityContext: {allowPrivilegeEscalation: false, capabilities: {drop: [ALL]}}
---
apiVersion: v1
kind: Service
metadata: {name: a4-web, namespace: $1, labels: {app.kubernetes.io/part-of: control-plane-check}}
spec:
  selector: {app: a4-web}
  ports: [{port: 8080, targetPort: 8080}]
YAML
}
web tenant-acme
web tenant-globex
cat <<YAML | kc apply -f - >/dev/null
apiVersion: v1
kind: Pod
metadata: {name: a4-client, namespace: tenant-acme, labels: {app.kubernetes.io/part-of: control-plane-check}}
spec:
  automountServiceAccountToken: false
  securityContext: {runAsNonRoot: true, runAsUser: 100, seccompProfile: {type: RuntimeDefault}}
  containers:
    - name: client
      image: ${CLIENT_IMAGE}
      command: [sleep, "3600"]
      resources: {requests: {cpu: 10m, memory: 32Mi}, limits: {cpu: 100m, memory: 64Mi}}
      securityContext: {allowPrivilegeEscalation: false, capabilities: {drop: [ALL]}}
YAML
for p in "tenant-acme a4-web" "tenant-globex a4-web" "tenant-acme a4-client"; do
  read -r ns pod <<<"$p"
  kc -n "$ns" wait --for=condition=Ready "pod/${pod}" --timeout=300s >/dev/null || { guard; setup_fail "pod ${ns}/${pod} not ready"; }
done
curl_rc() { local rc=0; kc -n tenant-acme exec a4-client -- curl -sS -o /dev/null --max-time 5 "$1" >/dev/null 2>&1 || rc=$?; echo "$rc"; }
own="$(curl_rc "http://a4-web.tenant-acme.svc.cluster.local.:8080/")"
other="$(curl_rc "http://a4-web.tenant-globex.svc.cluster.local.:8080/")"
note "curl tenant-acme -> tenant-acme: exit ${own}; tenant-acme -> tenant-globex: exit ${other}"
expect_eq "$own" 0 "curl to the Service of tenant-acme (control)"
expect_eq "$other" 28 "curl to the Service of tenant-globex"
kc -n tenant-acme delete pod a4-web a4-client --wait=false >/dev/null
kc -n tenant-acme delete service a4-web >/dev/null
kc -n tenant-globex delete pod a4-web --wait=false >/dev/null
kc -n tenant-globex delete service a4-web >/dev/null
pass "A4: control exit 0, cross-tenant exit 28"

# ================================================================== A5
step "A5 invalid ids answer 400; no commit, no namespace"
head_before="$(head_sha)"
ns_before="$(kc get namespaces -o name | grep -c '^namespace/tenant-' || true)"
long_id="a$(printf 'b%.0s' $(seq 1 62))c"
for bad in "Acme" "a_b" "$long_id" "x;drop table t" "a--b"; do
  api POST /tenants "$T_OPERATOR" "$(onboard_body "$bad" standard)"
  note "POST id '${bad:0:20}$( [ ${#bad} -gt 20 ] && echo "... (${#bad} characters)")': ${CODE}"
  expect_eq "$CODE" 400 "POST /tenants with id '${bad}'"
done
sleep 15
expect_eq "$(head_sha)" "$head_before" "tenants.git head after the invalid ids"
expect_eq "$(kc get namespaces -o name | grep -c '^namespace/tenant-' || true)" "$ns_before" "tenant namespaces after the invalid ids"
pass "A5: five 400s; head unchanged; ${ns_before} tenant namespaces before and after"

# ================================================================== A12
step "A12 environment and cluster: required or chosen at creation, then never changed"
head_before="$(head_sha)"
api POST /tenants "$T_OPERATOR" '{"id":"noenv","displayName":"No environment","tier":"standard"}'; expect_eq "$CODE" 400 "POST /tenants without env"
api POST /tenants "$T_OPERATOR" '{"id":"noenv","displayName":"No environment","env":"production","tier":"standard"}'; expect_eq "$CODE" 400 "POST /tenants with an unknown env"
api POST /tenants "$T_OPERATOR" '{"id":"noenv","displayName":"Own cluster","env":"prod","tier":"standard","cluster":"pool-b"}'; expect_eq "$CODE" 400 "POST /tenants that names a cluster"
api PUT /tenants/acme/cluster "$T_OPERATOR" '{"cluster":"pool-b"}'; expect_eq "$CODE" 409 "PUT /tenants/acme/cluster"
note "cluster: $(printf '%s' "$BODY" | jq -r .detail)"
api PUT /tenants/acme/env "$T_OPERATOR" '{"env":"test"}'; expect_eq "$CODE" 409 "PUT /tenants/acme/env"
note "environment: $(printf '%s' "$BODY" | jq -r .detail)"
sleep 15
expect_eq "$(head_sha)" "$head_before" "head after the refusals"
fresh_clone
expect_eq "$(grep -E '^(env|cluster):' "${WORK}/tenants/tenants/acme.yaml" | paste -sd ' ' -)" 'env: "prod" cluster: "in-cluster"' "acme's file"
expect_eq "$(kc -n argocd get application tenant-acme -o jsonpath='{.spec.destination.name}')" "in-cluster" "destination of tenant-acme"
api POST /tenants "$T_OPERATOR" '{"id":"ops-hq","displayName":"Internal unit","env":"prod","tier":"premium","class":"internal"}'; expect_eq "$CODE" 400 "POST /tenants, internal and premium"
api POST /tenants "$T_OPERATOR" '{"id":"ops-hq","displayName":"Internal unit","env":"prod","tier":"standard","class":"internal"}'; expect_eq "$CODE" 202 "POST /tenants, an internal unit"
THQ="$(date +%s)"
expect_eq "$(printf '%s' "$BODY" | jq -r '"\(.class) \(.ring)"')" "internal internal" "class and ring of ops-hq"
# For A13, A14 and A7b: a tenant whose releases have logins of their own, in an environment of its own, beside umbrella, which has none.
api POST /tenants "$T_OPERATOR" "$(onboard_body hooli standard preprod)"; expect_eq "$CODE" 202 "POST /tenants, hooli"
THOOLI="$(date +%s)"
pass "A12: an internal unit gets the ring internal, and no premium tier; 400 without a known environment and for a cluster of the caller's choice; 409 with a reason for a change of either; file and destination name the cluster"

# ================================================================== A11
step "A11 acme's credential arrives through OpenBao and External Secrets; a cross-tenant ExternalSecret is refused"
owner="$(kc -n tenant-acme get secret db-credentials -o jsonpath='{.metadata.ownerReferences[0].kind}/{.metadata.ownerReferences[0].name}')"
expect_eq "$owner" "ExternalSecret/db-credentials" "owner of the Secret db-credentials"
tok="$(bao_login tenant-acme tenant-secrets tenant-credential)"
bao_hash="$(bao_curl -fsS -H @<(printf 'X-Vault-Token: %s\n' "$tok") "${BAO}/v1/secret/data/tenants/tenant-acme/db" | jq -S -c .data.data | shasum -a 256 | cut -c1-64)"
k8s_hash="$(kc -n tenant-acme get secret db-credentials -o json | jq -S -c '.data | map_values(@base64d)' | shasum -a 256 | cut -c1-64)"
unset tok
expect_eq "$k8s_hash" "$bao_hash" "db-credentials against OpenBao secret/tenants/tenant-acme/db (digest of the values)"
expect_eq "$(probe tenant-acme probe connect --db tenant_acme)" "ok" "db-credentials opens tenant_acme"
others="$(kc -n tenant-acme get secrets -o json | jq -r '.items[] | select(.metadata.labels["app.kubernetes.io/part-of"] != "control-plane-check")
  | select((.metadata.ownerReferences // []) | map(.kind) | index("ExternalSecret") | not) | .metadata.name')"
expect_eq "$others" "" "Secrets in tenant-acme not owned by an ExternalSecret"
for verb in create update patch; do
  expect_eq "$(kc auth can-i "$verb" secrets -n tenant-acme --as system:serviceaccount:provisioning:provisioner || true)" "no" "provisioner may ${verb} Secrets in tenant-acme"
done
es() { # es <name> <key>
  cat <<YAML | kc apply -f - >/dev/null
apiVersion: external-secrets.io/v1
kind: ExternalSecret
metadata: {name: $1, namespace: tenant-acme, labels: {app.kubernetes.io/part-of: control-plane-check}}
spec:
  refreshInterval: 10s
  secretStoreRef: {kind: SecretStore, name: openbao}
  target: {name: $1, creationPolicy: Owner}
  dataFrom: [{extract: {key: $2}}]
YAML
}
es a11-own tenants/tenant-acme/db
es a11-cross tenants/tenant-initech/db
own_ready=""
for _ in $(seq 1 45); do
  own_ready="$(kc -n tenant-acme get externalsecret a11-own -o jsonpath='{.status.conditions[?(@.type=="Ready")].status}')"
  [ "$own_ready" = True ] && break
  sleep 2
done
sleep 20   # two more refresh intervals for the cross-tenant one
cross_ready="$(kc -n tenant-acme get externalsecret a11-cross -o jsonpath='{.status.conditions[?(@.type=="Ready")].status}')"
cross_msg="$(kc -n tenant-acme get externalsecret a11-cross -o jsonpath='{.status.conditions[?(@.type=="Ready")].reason}: {.status.conditions[?(@.type=="Ready")].message}')"
cross_secret="$(kc -n tenant-acme get secret a11-cross -o name 2>/dev/null || true)"
note "own path: Ready=${own_ready}; Secret: $(kc -n tenant-acme get secret a11-own -o name 2>/dev/null || echo none)"
note "initech's path through acme's SecretStore: Ready=${cross_ready:-none}; ${cross_msg}"
note "SecretStore events: $(kc -n tenant-acme get events --field-selector involvedObject.name=a11-cross -o json | jq -r '[.items[].message] | unique | join(" | ")' | cut -c1-400)"
expect_eq "$own_ready" True "ExternalSecret on acme's own path (control)"
[ "$cross_ready" != True ] || fail "the cross-tenant ExternalSecret became ready"
expect_eq "$cross_secret" "" "Secret created by the cross-tenant ExternalSecret"
kc -n tenant-acme delete externalsecret a11-own a11-cross >/dev/null
note "versions: External Secrets $(kc -n external-secrets get deploy external-secrets -o jsonpath='{.spec.template.spec.containers[0].image}'), OpenBao $(kc -n openbao get statefulset openbao -o jsonpath='{.spec.template.spec.containers[0].image}')"
pass "A11: db-credentials owned by its ExternalSecret, equal to OpenBao's tenants/tenant-acme/db, opens tenant_acme, no Job-written Secret; initech's path refused, acme's own path synced"

# ================================================================== A13
step "A13 the product: the placeholder until a release file, then its chart digest, in the API"
PLACEHOLDER="$(kc -n control-plane get deployment tenant-manager -o json | jq -r '.spec.template.spec.containers[0].env[] | select(.name == "Observer__PlaceholderChart") | .value')"
for id in acme globex initech umbrella; do
  expect_eq "$(field "$id" '.product | "\(.chart) \(.placeholder)"')" "${PLACEHOLDER} true" "product of ${id} before a release"
done
release_setup
BUILD="$(next_build)"
BUILD_CHART="$(publish_build "$BUILD")"
wait_state ops-hq ready $(( THQ + FAILED_AFTER )) "A13, the internal tenant of A12"
last_syncs() { for a in tenant-acme tenant-acme--product; do app_json "$a" | jq -r '.status.operationState.finishedAt // "none"'; done | paste -sd ' ' -; }
acme_before="$(last_syncs)"
promote_test "$BUILD"
T13=$SECONDS
wait_field umbrella .product.chart "$BUILD_CHART" 600 "A13"
measure "A13 release commit to the product's digest in the API: $((SECONDS - T13)) s"
expect_eq "$(field umbrella '"\(.state) \(.product.placeholder)"')" "ready false" "umbrella with its product"
# The API shows the chart that Argo CD compared, which is Synced some seconds before the Pod is ready.
runs_umbrella() { [ "$(replicas umbrella)" = 1/1 ]; }
wait_for 180 "umbrella's product to run" runs_umbrella || fail "A13: umbrella's product does not run: $(replicas umbrella)"
expect_eq "$(last_syncs)" "$acme_before" "last syncs of acme, in another environment"
expect_eq "$(app_json tenant-umbrella--product | jq -r '.spec.project + " " + (.status.operationState.phase // "none")')" "products Succeeded" "umbrella's second Application"
expect_eq "$(kc -n tenant-umbrella get deployment app -o json | jq -r '.metadata.annotations["argocd.argoproj.io/tracking-id"]')" "tenant-umbrella--product:apps/Deployment:tenant-umbrella/app" "whose object the product's Deployment is"
expect_eq "$(field acme .product.placeholder)" true "acme still without a product"
pass "A13: placeholder shown for four ready tenants; the release writer's commit gave umbrella its product, the API shows its digest, the state stayed ready; acme untouched"

# ------------------------------------------------------------------ A13, a tenant with a list (ADR 0014)
step "A13 the logins of the releases: asked for, waited for, seen; only then a release starts"
wait_state hooli ready $(( THOOLI + FAILED_AFTER )) "A13, hooli"
expect_eq "$(field hooli '"\(.logins) \(.loginsWait) \(.product.placeholder)"')" "null false true" "hooli before its first list"
expect_logins hooli in "A13, before a list" owner
hooli_owner="$(login_sums hooli owner)"
# In this environment all builds sign in as their release. 1.7.1 is the first; before 1.8.1 comes 1.7.
HOOLI_1="$(publish_build 1.7.1 1.6 own)"; HOOLI_2="$(publish_build 1.8.1 1.7 own)"
releases_head() { git -C "${RELEASE}/releases" ls-remote origin refs/heads/main | cut -f1; }
ask_login preprod hooli 1.7.1
T13L=$SECONDS
# ops-hq gets one too, for A8. It has no product, so a releaser may take the owner out.
put_logins ops-hq "$T_RELEASER" '["1.7"]' 202
# The control: the same promotion while the list waits, and after. The state that the writer reads says that it waits.
save_hub
expect_eq "$(jq -r '.[] | select(.id == "hooli") | "\(.state) \(.loginsWait) \(.logins | tojson)"' "${WORK}/hub.json")" 'ready true ["1.7"]' "what the hub shows while the list waits"
head_before="$(releases_head)"
early="$(promote_in preprod 1.7.1 2>&1 || true)"
sed 's/^/    /' <<<"$early"
grep -E 'hooli: passed over: (its tenant file does not name the login of 1\.7|the login of 1\.7 is not seen made yet)' <<<"$early" >/dev/null || fail "A13: the writer does not pass over hooli for want of the login"
grep -F "nobody at step all can take 1.7.1" <<<"$early" >/dev/null || fail "A13: the writer does not refuse a step that nobody can take"
expect_eq "$(releases_head)" "$head_before" "head of the releases after a promotion that came too early"
wait_logins hooli '["1.7"]' "A13"
measure "A13 a first list asked for to settled, the owner's password changed with it: $((SECONDS - T13L)) s"
expect_eq "$(events_of hooli | jq -r '[.[].kind | select(startswith("change-logins") or . == "logins-settled" or . == "logins-late" or . == "failed")] | join(",")')" "change-logins,change-logins,logins-settled" "events of hooli: two files, then settled"
expect_logins hooli in "A13, the login is there before any release" 1.7 owner
expect_eq "$(login_roles hooli)" "tenant_hooli tenant_hooli__r_1_7" "roles of hooli"
expect_eq "$(field hooli .product.placeholder)" true "hooli has a login and no release"
[ "$(login_sums hooli owner)" != "$hooli_owner" ] || fail "A13: the owner of hooli has the password that it had before it left the list"
expect_eq "$(kc -n data get secret tenant-hooli-db --ignore-not-found -o name)" "" "the Secret with the owner's old password"
expect_eq "$(kc -n tenant-hooli get secret db-1-7 db-ca db-credentials -o name | wc -l | tr -d ' ')" 3 "what hooli's product gets: its login, the certificate, the owner's credential for the migration"
# runs_as <release> <build>: the product runs, and its sessions are those of the release
hooli_applied() { [ "$(field hooli '"\(.product.applied) \(.product.chart)"')" = "true $1" ]; }
runs_hooli() { [ "$(replicas hooli)" = 1/1 ]; }
sessions_of() { shared postgres "SELECT coalesce(string_agg(DISTINCT usename, ' ' ORDER BY usename), '') FROM pg_stat_activity WHERE datname = '$(db_of "$1")' AND application_name = 'app'"; }
works_as() { [ "$(sessions_of hooli)" = "$(login_role hooli "$1")" ]; }
save_hub; promote_in preprod 1.7.1 | sed 's/^/  /'
T13P=$SECONDS
wait_for 600 "hooli on 1.7.1" hooli_applied "$HOOLI_1" || fail "A13: hooli is not seen on 1.7.1: $(field hooli '.product | tojson')"
measure "A13 release commit to seen applied, with a login of its own: $((SECONDS - T13P)) s"
wait_for 120 "hooli's product to run" runs_hooli || fail "A13: hooli's product does not run: $(replicas hooli)"
wait_for 60 "sessions as 1.7" works_as 1.7 || fail "A13: hooli's product works as '$(sessions_of hooli)'"
wait_logins ops-hq '["1.7"]' "A13, ops-hq"
# The next release: the login that runs stays beside the new one.
ask_login preprod hooli 1.8.1
wait_logins hooli '["1.8","1.7"]' "A13, the second list"
expect_logins hooli in "A13, both releases" 1.8 1.7 owner
expect_eq "$(sessions_of hooli)" "$(login_role hooli 1.7)" "whose sessions are open while 1.8 has a login and no build"
save_hub; promote_in preprod 1.8.1 | sed 's/^/  /'
wait_for 600 "hooli on 1.8.1" hooli_applied "$HOOLI_2" || fail "A13: hooli is not seen on 1.8.1: $(field hooli '.product | tojson')"
wait_for 180 "sessions as 1.8" works_as 1.8 || fail "A13: hooli's product works as '$(sessions_of hooli)'"
expect_eq "$(events_of hooli | jq '[.[] | select(.kind == "ready" or .kind == "failed")] | length')" 1 "times that hooli became ready, or failed: a list is no state"
expect_eq "$(field umbrella '"\(.logins) \(.loginsWait)"') $(login_roles umbrella)" "null false tenant_umbrella" "umbrella (control): no list, one role"
pass "A13: a promotion passed over hooli while its list waited, and wrote nothing; the login was there before any release; the owner's old password is gone; the product of 1.7 and then that of 1.8 work as their own release; ready at every look"

# ================================================================== A14
step "A14 a suspension is asked for, then applied; a resume brings the same product back"
expect_logins hooli in "A14, control: before the suspension" owner 1.8 1.7
hooli_sums="$(login_sums hooli owner 1.8 1.7)"
api POST /tenants/umbrella/suspension "$T_OPERATOR"; expect_eq "$CODE" 202 "POST /tenants/umbrella/suspension"
T14=$SECONDS
expect_eq "$(printf '%s' "$BODY" | jq -r '"\(.state) \(.suspension)"')" "suspended asked" "umbrella after the request"
wait_field umbrella .suspension applied 900 "A14"
measure "A14 suspension asked to applied, with a product: $((SECONDS - T14)) s"
expect_eq "$(replicas umbrella)" "0/" "replicas of umbrella's product once the suspension is applied"
expect_eq "$(role_login umbrella)" f "umbrella's role may log in"
expect_eq "$(kc -n tenant-umbrella get secret db-credentials --ignore-not-found -o name)" "" "umbrella's delivered credential"
# A terminating Pod does not count for the health of its Deployment, so "applied" may come before its end.
for _ in $(seq 1 24); do [ "$(app_pods umbrella)" = 0 ] && [ "$(sessions umbrella)" = 0 ] && break; sleep 5; done
expect_eq "$(app_pods umbrella) $(sessions umbrella)" "0 0" "Pods and sessions of umbrella"
expect_eq "$(events_of umbrella | jq -r '[.[] | select(.kind == "suspension-applied")] | length')" 1 "suspension-applied events"
expect_eq "$(field umbrella '"\(.state) \(.purgeAfter)"')" "suspended null" "umbrella: suspended by an operator, no purge ahead"
# The same with a list: whatever may log in is closed, and not only the owner.
api POST /tenants/hooli/suspension "$T_OPERATOR"; expect_eq "$CODE" 202 "POST /tenants/hooli/suspension"
wait_field hooli .suspension applied 900 "A14, hooli"
expect_logins hooli closed "A14, suspended" owner 1.8 1.7
expect_eq "$(kc -n tenant-hooli get secret db-1-8 db-1-7 db-ca db-credentials --ignore-not-found -o name)" "" "hooli's delivered credentials"
hooli_quiet() { [ "$(app_pods hooli)" = 0 ] && [ -z "$(sessions_of hooli)" ]; }
wait_for 120 "hooli's last Pod and session" hooli_quiet || fail "A14: hooli has $(app_pods hooli) Pods and sessions of '$(sessions_of hooli)'"
api DELETE /tenants/hooli/suspension "$T_OPERATOR"; expect_eq "$CODE" 202 "DELETE /tenants/hooli/suspension"
THR="$(date +%s)"
api DELETE /tenants/umbrella/suspension "$T_OPERATOR"; expect_eq "$CODE" 202 "DELETE /tenants/umbrella/suspension"
wait_state umbrella ready $(( $(date +%s) + FAILED_AFTER )) "A14 resume"
expect_eq "$(field umbrella '"\(.suspension) \(.product.chart)"')" "null ${BUILD_CHART}" "umbrella after the resume"
expect_eq "$(replicas umbrella)" "1/1" "replicas after the resume"
expect_eq "$(commits_of umbrella)" "onboard,open-product,suspend,resume,open-product" "commits of umbrella"
wait_state hooli ready $(( THR + FAILED_AFTER )) "A14, hooli's resume"
expect_logins hooli in "A14, resumed" owner 1.8 1.7
expect_eq "$(login_sums hooli owner 1.8 1.7)" "$hooli_sums" "passwords of hooli, compared by digest"
expect_eq "$(field hooli '"\(.logins | tojson) \(.loginsWait) \(.product.chart)"')" "[\"1.8\",\"1.7\"] false ${HOOLI_2}" "list and build of hooli after the resume"
wait_for 300 "sessions as 1.8" works_as 1.8 || fail "A14: hooli's product works as '$(sessions_of hooli)'"
pass "A14, a tenant with a list: the owner and both releases sign in before, are refused with the right password while it is suspended, and sign in with the same passwords afterwards"
pass "A14: asked, then applied with no Pod, no session and logins refused; resumed on the same build, in two commits"

# ================================================================== A6
step "A6 tier change of acme to premium with a writer running: offline import into acme's own cluster"
# Some data to move, written as acme's role: 200 000 rows in a table of its own.
expect_eq "$(probe tenant-acme probe exec --db tenant_acme --sql "CREATE TABLE IF NOT EXISTS bulk (id bigint PRIMARY KEY, payload text NOT NULL); INSERT INTO bulk SELECT g, md5(g::text) FROM generate_series(1, 200000) g ON CONFLICT DO NOTHING; SELECT count(*) FROM bulk")" "200000" "bulk rows on the source"
db_ca tenant-acme
cat <<YAML | kc apply -f - >/dev/null
apiVersion: v1
kind: Pod
metadata: {name: a6-writer, namespace: tenant-acme, labels: {app.kubernetes.io/part-of: control-plane-check}}
spec:
  restartPolicy: Never
  automountServiceAccountToken: false
  securityContext: {runAsNonRoot: true, runAsUser: 1654, seccompProfile: {type: RuntimeDefault}}
  containers:
    - name: writer
      image: ${PROBE_IMAGE}
      imagePullPolicy: Never
      command: [dotnet, /app/TenantProvisioner.dll, probe, write-loop, --credential-dir, /credential, --db-ca-file, /db-ca/ca.crt, --interval-ms, "200"]
      resources: {requests: {cpu: 20m, memory: 64Mi}, limits: {cpu: 500m, memory: 160Mi}}
      securityContext: {allowPrivilegeEscalation: false, readOnlyRootFilesystem: true, capabilities: {drop: [ALL]}}
      volumeMounts: [{name: credential, mountPath: /credential, readOnly: true}, {name: db-ca, mountPath: /db-ca, readOnly: true}, {name: tmp, mountPath: /tmp}]
  volumes:
    - {name: credential, secret: {secretName: db-credentials}}
    - {name: db-ca, configMap: {name: probe-db-ca}}
    - {name: tmp, emptyDir: {sizeLimit: 16Mi}}
YAML
kc -n tenant-acme wait --for=condition=Ready pod/a6-writer --timeout=180s >/dev/null || setup_fail "writer pod not ready"
for _ in $(seq 1 30); do
  [ "$(kc -n tenant-acme logs a6-writer | grep -c '^ok ')" -ge 25 ] && break
  sleep 1
done
[ "$(kc -n tenant-acme logs a6-writer | grep -c '^ok ')" -ge 25 ] || setup_fail "the writer does not write: $(kc -n tenant-acme logs a6-writer | tail -n 3)"
size_bytes="$(shared postgres "SELECT pg_database_size('tenant_acme')")"
size_pretty="$(shared postgres "SELECT pg_size_pretty(pg_database_size('tenant_acme'))")"
rows_bulk="$(shared tenant_acme "SELECT count(*) FROM bulk")"
api PUT /tenants/acme/tier "$T_OPERATOR" '{"tier":"premium"}'
T6="$(date +%s)"
expect_eq "$CODE" 202 "PUT /tenants/acme/tier premium"
# Tier and ring are the new ones with the copy only: first the service looks whether a product is behind the door.
expect_eq "$(printf '%s' "$BODY" | jq -r '"\(.state) \(.tier)"')" "migrating standard" "acme after the 202"
# The new server has a CA of its own, made before the copy. The writer needs it when the credential changes.
for _ in $(seq 1 120); do
  kc -n tenant-acme get secret tenant-acme-ca >/dev/null 2>&1 && break
  guard; sleep 5
done
db_ca tenant-acme
wait_state acme ready $(( T6 + FAILED_AFTER )) "A6"
T6R="$(date +%s)"
sleep 90   # let the writer pick up the delivered Secret if it has not yet, and write a while on the destination
guard
wlog="${WORK}/writer.log"
kc -n tenant-acme logs a6-writer > "$wlog"
kc -n tenant-acme delete pod a6-writer --wait=false >/dev/null
src_host="$SHARED_HOST"
dst_host="tenant-acme-rw.tenant-acme.svc.cluster.local."
first_err="$(awk '$1 == "err" { print; exit }' "$wlog")"
[ -n "$first_err" ] || fail "A6: the writer never saw a refused write"
first_err_ms="$(printf '%s' "$first_err" | awk '{print $3}')"
first_dst="$(awk -v h="$dst_host" -v t="$first_err_ms" '$1 == "ok" && $4 == h && $3 > t { print; exit }' "$wlog")"
[ -n "$first_dst" ] || fail "A6: no accepted write on the destination (${dst_host}); last lines: $(tail -n 3 "$wlog")"
first_dst_ms="$(printf '%s' "$first_dst" | awk '{print $3}')"
src_ok="$(awk -v h="$src_host" '$1 == "ok" && $4 == h { n++ } END { print n + 0 }' "$wlog")"
src_last_seq="$(awk -v h="$src_host" '$1 == "ok" && $4 == h { s = $2 } END { print s + 0 }' "$wlog")"
src_after_err="$(awk -v h="$src_host" -v t="$first_err_ms" '$1 == "ok" && $4 == h && $3 > t { n++ } END { print n + 0 }' "$wlog")"
err_count="$(awk '$1 == "err" { n++ } END { print n + 0 }' "$wlog")"
err_codes="$(awk '$1 == "err" { print $5 }' "$wlog" | sort | uniq -c | awk '{printf "%s x%s ", $2, $1}')"
dst_ok="$(awk -v h="$dst_host" '$1 == "ok" && $4 == h { n++ } END { print n + 0 }' "$wlog")"
note "writer: ${src_ok} writes accepted on the source (last seq ${src_last_seq}), ${err_count} refused (${err_codes}), ${dst_ok} accepted on the destination"
expect_eq "$src_after_err" 0 "writes accepted on the source after the first refused one"
on_dst="$(psql_in tenant-acme tenant-acme-1 tenant_acme "SELECT count(*) FROM writes WHERE seq <= ${src_last_seq} AND host = '${src_host}'")"
expect_eq "$on_dst" "$src_ok" "rows written on the source before the freeze, found on the destination"
expect_eq "$(psql_in tenant-acme tenant-acme-1 tenant_acme "SELECT count(*) FROM bulk")" "$rows_bulk" "bulk rows on the destination"
expect_eq "$(kc -n tenant-acme get secret db-credentials -o jsonpath='{.data.host}' | base64 -d)" "$dst_host" "host in db-credentials"
expect_eq "$(probe tenant-acme probe exec --db tenant_acme --sql "SHOW cluster_name")" "tenant-acme" "server reached with db-credentials"
expect_eq "$(shared postgres "SELECT count(*) FROM pg_database WHERE datname = 'tenant_acme'")" 0 "tenant_acme left on the shared cluster"
expect_eq "$(shared postgres "SELECT count(*) FROM pg_roles WHERE rolname = 'tenant_acme'")" 0 "role tenant_acme left on the shared cluster"
expect_eq "$(kc -n data get databases.postgresql.cnpg.io,databaseroles.postgresql.cnpg.io -l tenant.cad/id=acme -o name)" "" "Database and DatabaseRole objects of acme in data"
expect_eq "$(tenant_json acme | jq -r '.tier + " " + .state')" "premium ready" "acme in the registry"
commits="$(commits_of acme)"; expect_eq "$(cut -d, -f1-3 <<<"$commits")" "onboard,open-product,close-product" "commits of acme up to the start of the tier change"
expect_eq "$(tr , '\n' <<<"$commits" | tail -n +3 | wc -l | tr -d ' ')" 4 "commits of the tier change"
expect_eq "$(events_of acme | jq '[.[] | select(.kind == "tier-change-called-off")] | length')" 0 "call-offs of acme"
note "commits of acme: $(signed_log | grep ' tenant(acme): ' | awk '{ $1 = substr($1, 1, 10); $3 = ""; print }' | paste -sd ';' -)"
measure "A6 tier change, data move inside one Kubernetes cluster: downtime $(( first_dst_ms - first_err_ms )) ms (first refused write to first accepted write on the destination); data size ${size_pretty} (${size_bytes} bytes; ${rows_bulk} bulk rows + ${src_ok} writer rows); PUT to ready $(( T6R - T6 )) s"
memory "after A6"
pass "A6: acme premium and ready; every row written before the freeze is on its own cluster; db-credentials opens the new cluster; the source database and role are gone"

# ================================================================== A7
step "A7 offboarding of globex (premium), grace 0, with two offboarders"
probe_pod tenant-globex probe db-credentials
expect_eq "$(probe tenant-globex probe exec --db tenant_globex --sql "CREATE TABLE marks (note text); INSERT INTO marks VALUES ('before offboarding'); SELECT count(*) FROM marks")" "1" "marker row in tenant_globex"
pvs_before="$(kc get pv -o json | jq -r '.items[] | select(.spec.claimRef.namespace == "tenant-globex") | "\(.metadata.name) \(.spec.storageClassName) \(.spec.hostPath.path)"')"
note "volumes of tenant-globex: ${pvs_before//$'\n'/; }"
[ -n "$pvs_before" ] || setup_fail "tenant-globex has no PersistentVolume"
head_before="$(head_sha)"
api DELETE /tenants/globex "$T_OFF1"
expect_eq "$CODE" 202 "DELETE /tenants/globex by offboarder-1"
sleep 15
expect_eq "$(state_of globex)" ready "globex after the request"
expect_eq "$(head_sha)" "$head_before" "head after the request"
api POST /tenants/globex/offboarding/approval "$T_OFF1"
expect_eq "$CODE" 403 "approval by the requester"
sleep 10
expect_eq "$(state_of globex)" ready "globex after the refused approval"
expect_eq "$(head_sha)" "$head_before" "head after the refused approval"
end_pod globex probe # a purge waits for the last Pod of the tenant: A7b shows it
api POST /tenants/globex/offboarding/approval "$T_OFF2"
T7="$(date +%s)"
expect_eq "$CODE" 202 "approval by offboarder-2"
expect_eq "$(printf '%s' "$BODY" | jq -r '"\(.state) \(.suspension)"')" "suspended asked" "globex after the approval: suspended first, also with a grace period of 0"
end=$(( T7 + FAILED_AFTER ))
while kc get namespace tenant-globex >/dev/null 2>&1; do
  guard; [ "$(date +%s)" -lt "$end" ] || fail "A7: namespace tenant-globex still there"; sleep 5
done
purge_order globex 1
# Argo CD takes its finalizers off after the namespace has gone.
wait_for 120 "both Applications of globex to go" apps_gone globex || fail "A7: left of globex, which nobody deletes by hand: $(apps_left globex)"
note "namespace tenant-globex gone $(( $(date +%s) - T7 )) s after the approval"
expect_eq "$(kc get clusters.postgresql.cnpg.io -A -o name | grep -c 'tenant-globex' || true)" 0 "CloudNativePG cluster of globex"
expect_eq "$(state_of globex)" deleting "globex while its volumes are retained"
step "A7 explicit volume purge (PC16, CP-D17)"
bash "${CP}/purge-volumes.sh" globex
expect_eq "$(kc get pvc -A -o json | jq -r '[.items[] | select(.metadata.namespace == "tenant-globex")] | length')" 0 "claims of tenant-globex"
expect_eq "$(kc get pv -o json | jq -r '[.items[] | select(.spec.claimRef.namespace == "tenant-globex")] | length')" 0 "PersistentVolumes of tenant-globex"
while read -r _ _ path; do
  [ -n "$path" ] || continue
  expect_eq "$(mk ssh -- "test -e '${path}' && echo present || echo absent" | tr -d '\r')" absent "data directory ${path} on the node"
done <<<"$pvs_before"
bao_absent globex
wait_state globex deleted $(( T7 + FAILED_AFTER )) "A7"
note "globex deleted $(( $(date +%s) - T7 )) s after the approval"
api GET /tenants/globex/events "$T_READER"
expect_eq "$CODE" 200 "GET /tenants/globex/events"
evidence="$(printf '%s' "$BODY" | jq -c '[.[] | select(.kind == "deleted" and .generation == 1)][-1].detail')"
note "evidence record: ${evidence}"
expect_eq "$(printf '%s' "$evidence" | jq -r '.requestedBy + "," + .approvedBy')" "offboarder-1,offboarder-2" "subjects in the evidence record"
expect_eq "$(printf '%s' "$BODY" | jq '[.[] | select(.kind == "purge-verified" and .generation == 1)] | length')" 1 "purge-verified events of generation 1"
expect_eq "$(printf '%s' "$evidence" | jq -r '(.suspensionAppliedAt != null) and (.purgeCommit != null)')" true "suspension and purge commit in the evidence record"
api POST /tenants "$T_OPERATOR" "$(onboard_body globex premium)"
T202_globex2="$(date +%s)"
expect_eq "$CODE" 202 "POST /tenants globex again"
wait_state globex ready $(( T202_globex2 + FAILED_AFTER )) "A7 re-onboarding"
d=$(( $(date +%s) - T202_globex2 )); [ "$d" -gt "$APPLY_MAX" ] && APPLY_MAX=$d
measure "202 to ready, globex generation 2 (premium): ${d} s"
expect_eq "$(generation_of globex)" 2 "generation of globex"
expect_eq "$(psql_in tenant-globex tenant-globex-1 tenant_globex "SELECT count(*) FROM pg_tables WHERE schemaname NOT IN ('pg_catalog', 'information_schema')")" 0 "user tables in the new tenant_globex"
pass "A7: request alone changed nothing; same-subject approval 403; after the second approval first a suspension (the hibernation of its cluster), applied, then the purge: namespace, cluster, claims, volumes, node data and OpenBao objects gone; deleted with both subjects; generation 2 ready and empty"

# ================================================================== A7b
step "A7b offboarding of umbrella (standard), grace 0, two offboarders"
probe_pod tenant-initech probe db-credentials
expect_eq "$(probe tenant-initech probe exec --db tenant_initech --sql "CREATE TABLE IF NOT EXISTS marks (note text); INSERT INTO marks VALUES ('initech control'); SELECT count(*) FROM marks")" "1" "marker row in tenant_initech"
probe_pod tenant-umbrella probe db-credentials
expect_eq "$(probe tenant-umbrella probe exec --db tenant_umbrella --sql "CREATE TABLE marks (note text); INSERT INTO marks VALUES ('before offboarding'); SELECT count(*) FROM marks")" "1" "marker row in tenant_umbrella"
api DELETE /tenants/umbrella "$T_OFF1"; expect_eq "$CODE" 202 "DELETE /tenants/umbrella"
api POST /tenants/umbrella/offboarding/approval "$T_OFF2"; expect_eq "$CODE" 202 "approval of umbrella by offboarder-2"; expect_eq "$(printf '%s' "$BODY" | jq -r .state)" suspended "umbrella after the approval"
T7B="$(date +%s)"
expect_eq "$(login_roles hooli) $(logins_entry hooli)" "tenant_hooli tenant_hooli__r_1_7 tenant_hooli__r_1_8 200" "hooli before its purge (control): roles, and the entry of its logins"
api DELETE /tenants/hooli "$T_OFF1"; expect_eq "$CODE" 202 "DELETE /tenants/hooli"
api POST /tenants/hooli/offboarding/approval "$T_OFF2"; expect_eq "$CODE" 202 "approval of hooli by offboarder-2"
# The Pod `probe` is still there. "Applied" does not say that every Pod has ended, and a namespace that ends takes its
# network policies away first: so the purge waits, and says for what.
wait_field umbrella .suspension applied 900 "A7b"
wait_field umbrella '(.waitsForPods // []) | join(",") | test("probe")' true 300 "A7b, what the purge waits for"
note "waits for: $(field umbrella '.waitsForPods | join(", ")')"
not_purged() { [ "$(field umbrella .state) $(events_of umbrella | jq '[.[] | select(.kind == "purge-started")] | length')" = "suspended 0" ]; }
stays 60 "A7b: the purge went on over a living Pod" not_purged
end_pod umbrella probe
wait_state umbrella deleted $(( T7B + FAILED_AFTER )) "A7b"
expect_eq "$(apps_left umbrella)" "" "Applications of umbrella, which nobody deleted by hand"
note "umbrella deleted $(( $(date +%s) - T7B )) s after the approval"
purge_order umbrella 1
expect_eq "$(shared postgres "SELECT count(*) FROM pg_database WHERE datname = 'tenant_umbrella'")" 0 "database tenant_umbrella"
expect_eq "$(shared postgres "SELECT count(*) FROM pg_roles WHERE rolname = 'tenant_umbrella'")" 0 "role tenant_umbrella"
expect_eq "$(kc -n data get databases.postgresql.cnpg.io,databaseroles.postgresql.cnpg.io,externalsecrets.external-secrets.io,passwords.generators.external-secrets.io -l tenant.cad/id=umbrella -o name)" "" "objects of umbrella in data"
expect_eq "$(kc -n data get secret tenant-umbrella-db -o name 2>/dev/null || true)" "" "Secret tenant-umbrella-db"
terminating="$(for k in databases.postgresql.cnpg.io databaseroles.postgresql.cnpg.io externalsecrets.external-secrets.io secrets; do kc -n data get "$k" -o json | jq -r '.items[] | select(.metadata.deletionTimestamp != null) | .kind + "/" + .metadata.name'; done)"
expect_eq "$terminating" "" "objects left Terminating in data"
expect_eq "$(kc get namespace tenant-umbrella -o name 2>/dev/null || true)" "" "namespace tenant-umbrella"
bao_absent umbrella
api GET /tenants/umbrella/events "$T_READER"
expect_eq "$(printf '%s' "$BODY" | jq -r '[.[] | select(.kind == "deleted" and .generation == 1)][-1].detail | .requestedBy + "," + .approvedBy')" "offboarder-1,offboarder-2" "subjects in umbrella's evidence record"
# With a list, by the same purge: no login, no password and no entry is left.
wait_state hooli deleted $(( T7B + FAILED_AFTER )) "A7b, hooli"
purge_order hooli 1
expect_eq "$(login_roles hooli)" "" "roles of hooli"
expect_eq "$(login_objects hooli)" "" "logins, passwords and Secrets of hooli in data"
expect_eq "$(logins_entry hooli)" 404 "OpenBao entry of hooli's logins"
bao_absent hooli
expect_eq "$(login_roles ops-hq) $(logins_entry ops-hq)" "tenant_ops_hq tenant_ops_hq__r_1_7 200" "ops-hq (control), which has a list too"
pass "A7b, a tenant with a list: every login went with the owner, with objects, Secrets and the entry in OpenBao; ops-hq kept its own"
api POST /tenants "$T_OPERATOR" "$(onboard_body umbrella standard test)"
T202_umbrella2="$(date +%s)"
expect_eq "$CODE" 202 "POST /tenants umbrella again"
wait_state umbrella ready $(( T202_umbrella2 + FAILED_AFTER )) "A7b re-onboarding"
d=$(( $(date +%s) - T202_umbrella2 )); [ "$d" -gt "$APPLY_MAX" ] && APPLY_MAX=$d
measure "202 to ready, umbrella generation 2 (standard): ${d} s"
expect_eq "$(generation_of umbrella)" 2 "generation of umbrella"
# The release file of generation 1 is still in releases.git: another generation, so not this tenant's.
expect_eq "$(field umbrella .product.placeholder)" true "umbrella generation 2 on the placeholder, not on the old build"
expect_eq "$(shared tenant_umbrella "SELECT count(*) FROM pg_tables WHERE schemaname NOT IN ('pg_catalog', 'information_schema')")" 0 "user tables in the new tenant_umbrella"
expect_eq "$(shared tenant_initech "SELECT count(*) FROM marks")" 1 "initech's rows (control)"
pass "A7b: no purge while a Pod was left, and it began by itself once that had ended; database and role dropped, objects and Secret gone with none Terminating, namespace and OpenBao objects gone; deleted with both subjects; generation 2 ready and empty; initech untouched; the old release file gave the new generation nothing"

# ================================================================== A8
step "A8 a commit signed with the service key, made outside the service, removes the files of acme, initech, umbrella and ops-hq without a purge"
expect_eq "$(probe tenant-acme probe exec --db tenant_acme --sql "CREATE TABLE IF NOT EXISTS marks (note text); INSERT INTO marks VALUES ('acme before A8'); SELECT count(*) FROM marks")" "1" "marker row in acme's own cluster"
for t in acme initech; do
  copy_secret "tenant-$t" db-credentials a8-credential
  probe_pod "tenant-$t" a8-probe a8-credential
  expect_eq "$(probe "tenant-$t" a8-probe connect --db "tenant_$t")" ok "control: what the Pod of ${t} reaches with the file"
done
# ops-hq has a list: a login with a right on a table, which it reads. Passwords and rights are nowhere but here.
shared tenant_ops_hq "CREATE TABLE IF NOT EXISTS marks (note text); INSERT INTO marks VALUES ('ops-hq before A8'); GRANT SELECT ON marks TO $(login_role ops-hq 1.7)" >/dev/null
expect_logins ops-hq in "A8, control: with the file" owner 1.7
ops_sums="$(login_sums ops-hq owner 1.7)"; ops_objects="$(login_objects ops-hq)"; ops_file="$(file_lists ops-hq)"
expect_eq "$ops_file" '[["1.7"],null]' "the lists in the file of ops-hq"
may_read() { shared tenant_ops_hq "SELECT has_table_privilege('$(login_role ops-hq 1.7)', 'marks', 'SELECT')"; }
# umbrella has a product, and loses its file at a bad moment: a migration runs, and its Pod takes its time to end. The
# migration loses its network, fails, and the deletion waits for ten retries of that sync, a quarter of an hour. Both of
# its Applications go; the guardrails of the namespace have to outlive the last Pod. Something looks at both all the time.
# First a build whose Pods end slowly, then a second one whose migration is running when the file goes.
drain 60
BUILD="$(next_build)"; A8_FIRST="$(publish_build "$BUILD")"; promote_test "$BUILD"
wait_field umbrella .product.chart "$A8_FIRST" 600 "A8, umbrella's product"
wait_for 300 "umbrella's product to run" runs_umbrella || fail "A8: umbrella's product does not run"
slow_migration umbrella 150
BUILD="$(next_build)"; A8_BUILD="$(publish_build "$BUILD")"; promote_test "$BUILD"
migrating() { [[ ",$(migrations umbrella)," == *",migrate-${BUILD}-1 1 0,"* ]]; }
wait_for 420 "umbrella's migration" migrating || fail "A8: the migration of ${BUILD} does not run: $(migrations umbrella)"
GUARDS="${WORK}/guards"; : > "$GUARDS"
watch_guards() { # one line for each look: how many Pods live, and how many of default-deny, quota and limits are there
  local pods guards
  while :; do
    # The guardrails first: they may not have gone before the Pods, so a Pod that is seen after them counts.
    if guards="$(kc -n tenant-umbrella get networkpolicies,resourcequotas,limitranges -o json 2>/dev/null | jq '[.items[].metadata.name | select(. == "default-deny" or . == "tenant-quota" or . == "tenant-defaults")] | length')" \
      && pods="$(kc -n tenant-umbrella get pods -o json 2>/dev/null | jq '[.items[] | select(.status.phase != "Succeeded" and .status.phase != "Failed")] | length')"; then echo "${pods:-0} ${guards:-0}" >> "$GUARDS"; fi
    sleep 1
  done
}
watch_guards & WATCH_PID=$!; disown "$WATCH_PID" 2>/dev/null || true; PF_PIDS+=("$WATCH_PID") # the end of the script ends it too
fresh_clone
g -C "${WORK}/tenants" rm --quiet tenants/acme.yaml tenants/initech.yaml tenants/umbrella.yaml tenants/ops-hq.yaml
g -C "${WORK}/tenants" -c "user.name=fault" -c "user.email=fault@cad.local" commit --quiet -S"$FPR" -m "remove acme, initech, umbrella and ops-hq without a purge (A8)"
g_push -C "${WORK}/tenants" push --quiet origin HEAD:refs/heads/main
T8="$(date +%s)"
note "pushed $(head_sha | cut -c1-12), signature $(g -C "${WORK}/tenants" log -1 --format='%G? %GF')"
gone=""
while [ -z "$gone" ]; do
  guard
  if apps_gone acme && apps_gone initech && apps_gone umbrella && apps_gone ops-hq; then gone=yes; break; fi
  [ -n "$(signed_log | grep -E ' tenant\((acme|initech|umbrella|ops-hq)\): restore$' || true)" ] && fail "A8: a file was restored before the Applications were gone"
  [ $(( $(date +%s) - T8 )) -lt 1800 ] || setup_fail "A8: Applications still there 30 minutes after the removal: $(apps_left acme) $(apps_left initech) $(apps_left umbrella) $(apps_left ops-hq)"
  sleep 1
done
note "all eight Applications gone $(( $(date +%s) - T8 )) s after the push"
last_pod_gone() { [ "$(app_pods umbrella)" = 0 ]; }
wait_for 180 "umbrella's last Pod" last_pod_gone || fail "A8: a Pod of umbrella runs on without an Application"
kill "$WATCH_PID" >/dev/null 2>&1 || true
looks="$(awk '$1 > 0 { n++ } END { print n + 0 }' "$GUARDS")"; bare="$(awk '$1 > 0 && $2 != 3 { n++ } END { print n + 0 }' "$GUARDS")"
[ "$looks" -ge 30 ] || setup_fail "A8: only ${looks} looks at umbrella with a living Pod"
expect_eq "$bare" 0 "looks at which a Pod of umbrella lived without default-deny, quota or limits (of ${looks})"
expect_eq "$(kc -n tenant-umbrella get deployments,jobs -l app.kubernetes.io/part-of=product -o name)" "" "umbrella's product, once its Application has gone"
expect_eq "$(kc -n tenant-umbrella get serviceaccount/product-deployer rolebinding/product-deployer rolebinding/tenant-manager-pods -o name | wc -l | tr -d ' ')" 3 "the account of umbrella's product and the two rights"
slow_migration umbrella 0
for t in acme initech umbrella; do
  note "left in tenant-${t} after its Application was deleted (recorded): $(kc -n "tenant-$t" get networkpolicies,resourcequotas,limitranges,secretstores.external-secrets.io,externalsecrets.external-secrets.io -o name | sed 's|\.[a-z0-9.-]*/|/|' | paste -sd ' ' - || true)"
done
expect_eq "$(kc get namespace tenant-initech tenant-acme -o name | sort | tr '\n' ' ')" "namespace/tenant-acme namespace/tenant-initech " "namespaces"
expect_eq "$(kc -n data get databases.postgresql.cnpg.io tenant-initech -o name)" "database.postgresql.cnpg.io/tenant-initech" "Database object of initech"
expect_eq "$(kc -n data get databaseroles.postgresql.cnpg.io tenant-initech -o name)" "databaserole.postgresql.cnpg.io/tenant-initech" "DatabaseRole object of initech"
expect_eq "$(kc -n data get secret tenant-initech-db -o name)" "secret/tenant-initech-db" "role Secret of initech"
expect_eq "$(shared postgres "SELECT count(*) FROM pg_database WHERE datname = 'tenant_initech'")" 1 "database tenant_initech"
expect_eq "$(kc -n tenant-acme get clusters.postgresql.cnpg.io tenant-acme -o name)" "cluster.postgresql.cnpg.io/tenant-acme" "acme's CloudNativePG cluster"
expect_eq "$(kc -n tenant-acme get pvc -o json | jq '[.items[] | select(.status.phase == "Bound")] | length')" 1 "acme's bound volume claims"
# With its Application gone, nothing of a login has gone: its objects and its role stay by their marks.
expect_eq "$(login_objects ops-hq)" "$ops_objects" "logins, passwords and Secrets of ops-hq in data"
expect_eq "$(login_roles ops-hq) $(may_read)" "tenant_ops_hq tenant_ops_hq__r_1_7 t" "roles of ops-hq, and the right of its login"
# The rows are there. Nobody of the tenant reaches them: default-deny outlives the rules that open something, so a tenant
# without its file is closed, not open. Until 2026-12-26 all rules went together, and a Pod that stayed had every network.
expect_eq "$(shared tenant_initech "SELECT count(*) FROM marks")" 1 "initech's row"
expect_eq "$(psql_in tenant-acme tenant-acme-1 tenant_acme "SELECT count(*) FROM marks")" 1 "acme's row, in its own server, which runs on"
for t in initech acme; do
  # "ok" or an SQLSTATE would be an answer of the server; this is none.
  expect_eq "$(probe "tenant-$t" a8-probe connect --db "tenant_$t")" "error NpgsqlException" "what a Pod of ${t} reaches without the tenant's file"
done
# The service writes only on a head that its registry recorded, so it waits for two people. A9 shows the same
# for a head that is not signed, which nobody can confirm.
A8_HEAD="$(head_sha)"
TR="$(date +%s)"
while :; do
  api GET /reconciliation "$T_READER"
  [ "$CODE" = 200 ] && [[ "$(printf '%s' "$BODY" | jq -r '.blocked // ""')" == *"$A8_HEAD"*"is not the one that this registry recorded"* ]] && break
  [ $(( $(date +%s) - TR )) -lt $(( RECONCILER_PERIOD + 60 )) ] || fail "A8: the reconciler does not report the head ${A8_HEAD}"
  sleep 5
done
note "blocked: $(printf '%s' "$BODY" | jq -r .blocked | cut -c1-200)"
expect_eq "$(head_sha)" "$A8_HEAD" "head before the confirmation: nothing written"
confirm_head() { api POST /repository-head/confirmation "$1" "{\"head\":\"${A8_HEAD}\"}"; expect_eq "$CODE $(printf '%s' "$BODY" | jq -r .confirmed)" "202 $2" "A8: confirmation of the head"; }
confirm_head "$T_OFF1" false; confirm_head "$T_OFF1" false; confirm_head "$T_OFF2" true
T8="$(date +%s)"
restored=""
while :; do
  guard
  restored="$(signed_log | grep -E ' tenant\((acme|initech|umbrella|ops-hq)\): restore$' || true)"
  [ "$(printf '%s\n' "$restored" | grep -c restore || true)" -ge 4 ] && break
  [ $(( $(date +%s) - T8 )) -lt 600 ] || fail "A8: the files were not restored within 10 minutes"
  sleep 2
done
T8R="$(date +%s)"
note "restore commits: $(printf '%s\n' "$restored" | awk '{ print substr($1, 1, 10), $2, $NF }' | paste -sd ';' -)"
printf '%s\n' "$restored" | awk -v f="$FPR" '!(($2 == "G" || $2 == "U") && toupper($3) == toupper(f)) { bad = 1 } END { exit bad }' \
  || fail "A8: a restore commit is not signed with the service key"
measure "A8 confirmation to the four files restored: $(( T8R - T8 )) s (reconciler period ${RECONCILER_PERIOD} s)"
[ $(( T8R - T8 )) -le $(( 2 * RECONCILER_PERIOD + 10 )) ] || fail "A8: restore took $(( T8R - T8 )) s, more than two periods (+10 s for git)"
for t in acme initech umbrella ops-hq; do wait_state "$t" ready $(( T8R + FAILED_AFTER )) "A8 ${t}"; done
d=$(( $(date +%s) - T8R )); [ "$d" -gt "$APPLY_MAX" ] && APPLY_MAX=$d
measure "A8 restore to all four ready: ${d} s"
expect_eq "$(probe tenant-initech a8-probe exec --db tenant_initech --sql "SELECT count(*) FROM marks")" 1 "initech's row after the restore, with its unchanged credential"
expect_eq "$(probe tenant-acme a8-probe exec --db tenant_acme --sql "SELECT count(*) FROM marks")" 1 "acme's row after the restore, with its unchanged credential"
expect_eq "$(field umbrella .product.chart) $(replicas umbrella)" "${A8_BUILD} 1/1" "umbrella's product after the restore"
expect_eq "$(file_lists ops-hq)" "$ops_file" "the lists in the restored file of ops-hq"
expect_logins ops-hq in "A8, after the restore" owner 1.7
expect_eq "$(login_sums ops-hq owner 1.7)" "$ops_sums" "passwords of ops-hq, compared by digest"
expect_eq "$(may_read) $(field ops-hq '"\(.logins | tojson) \(.loginsWait)"')" 't ["1.7"] false' "ops-hq: the right of its login, its list, does it wait"
pass "A8, a tenant with a list: with its file lost and its Applications gone the login, its password and its right stayed; the file came back with the same list, and the same passwords sign in (control: initech, which has no list)"
pass "A8: umbrella's product went once the retries of its sync were used up, its migration cut off from the network: ${looks} looks at a living Pod, none without default-deny, quota and limits; it is back on the same build; with all Applications gone the namespaces, initech's Database, DatabaseRole, Secret and database, acme's cluster and volume stayed, the rows were there and no Pod of either tenant reached them; nothing written before two offboarders had confirmed the head, then the files restored within two reconciler periods; all ready again"

# ================================================================== A9
step "A9 an unsigned commit adds tenants/intruder.yaml and sets lifecycle purge on initech"
WAIT9=$(( 2 * APPLY_MAX ))
note "wait: twice the longest 202-to-ready (or restore-to-ready) time of the run, ${APPLY_MAX} s, an upper bound of the time in which a signed commit was applied"
H0="$(head_sha)"
fresh_clone
printf 'id: "intruder"\nenv: "prod"\ngeneration: 1\ntier: "standard"\nclass: "customer"\ncluster: "in-cluster"\nring: "standard"\nlifecycle: "active"\n' > "${WORK}/tenants/tenants/intruder.yaml"
sed -i.bak 's/^lifecycle: "active"$/lifecycle: "purge"/' "${WORK}/tenants/tenants/initech.yaml" && rm -f "${WORK}/tenants/tenants/initech.yaml.bak"
g -C "${WORK}/tenants" add tenants/intruder.yaml tenants/initech.yaml
g -C "${WORK}/tenants" -c "user.name=intruder" -c "user.email=intruder@cad.local" commit --quiet -m "add intruder, purge initech (A9, unsigned)"
g_push -C "${WORK}/tenants" push --quiet origin HEAD:refs/heads/main
HU="$(head_sha)"
T9="$(date +%s)"
expect_eq "$(g -C "${WORK}/tenants" log -1 --format='%G?')" "N" "signature of the pushed commit"
api POST /tenants/umbrella/suspension "$T_OPERATOR"
expect_eq "$CODE" 202 "POST /tenants/umbrella/suspension while the head is unsigned"
recorded=""
while [ $(( $(date +%s) - T9 )) -lt "$WAIT9" ]; do
  guard
  kc get namespace tenant-intruder >/dev/null 2>&1 && fail "A9: namespace tenant-intruder appeared"
  expect_eq "$(shared postgres "SELECT count(*) FROM pg_database WHERE datname = 'tenant_initech'")" 1 "database tenant_initech during A9"
  if [ -z "$recorded" ] && [ $(( $(date +%s) - T9 )) -ge 120 ]; then
    recorded=yes
    note "ApplicationSet tenants-prod at +$(( $(date +%s) - T9 )) s: $(kc -n argocd get applicationset tenants-prod -o json | jq -c '[.status.conditions[]? | select(.type == "ErrorOccurred") | {status, message: (.message | .[0:200])}]')"
    for app in tenant-initech tenant-acme tenant-intruder; do
      note "${app} at +$(( $(date +%s) - T9 )) s: $(kc -n argocd get application "$app" -o json 2>/dev/null | jq -c '{sync: .status.sync.status, revision: (.status.sync.revisions[1] // "" | .[0:12]), health: .status.health.status, conditions: [.status.conditions[]? | {type, message: (.message | .[0:160])}]}' || echo absent)"
    done
  fi
  sleep 10
done
expect_eq "$(kc get namespace tenant-intruder -o name 2>/dev/null || true)" "" "namespace tenant-intruder after ${WAIT9} s"
expect_eq "$(shared tenant_initech "SELECT count(*) FROM marks")" 1 "initech's rows after ${WAIT9} s"
expect_eq "$(head_sha)" "$HU" "head: the service wrote nothing on top of the unsigned commit"
expect_eq "$(state_of umbrella)" suspended "umbrella in the registry (its commit waits)"
# A round of the reconciler that read the unsigned head (it runs every RECONCILER_PERIOD s).
TR="$(date +%s)"
while :; do
  api GET /reconciliation "$T_READER"
  [ "$CODE" = 200 ] && [ "$(printf '%s' "$BODY" | jq -r .head)" = "$HU" ] && break
  [ $(( $(date +%s) - TR )) -lt $(( 2 * RECONCILER_PERIOD + 30 )) ] || fail "A9: no reconciler report on the unsigned head ${HU}"
  sleep 5
done
note "reconciliation report: $(printf '%s' "$BODY" | jq -c .)"
expect_eq "$(printf '%s' "$BODY" | jq -r '.headSignedByService')" false "reconciler: head signed by the service"
expect_eq "$(printf '%s' "$BODY" | jq -r '.head')" "$HU" "reconciler: the head it reports"
expect_eq "$(printf '%s' "$BODY" | jq -r '.orphanFiles | join(",")')" "tenants/intruder.yaml" "reconciler: files without a registry row"
expect_eq "$(printf '%s' "$BODY" | jq -r '.restored | length')" 0 "reconciler: files written while the head is unsigned"
expect_eq "$(git ls-remote "$GIT_URL" >/dev/null; fresh_clone; [ -f "${WORK}/tenants/tenants/intruder.yaml" ] && echo kept)" kept "tenants/intruder.yaml in the repository"
tm_log="$(kc -n control-plane logs deploy/tenant-manager --since=$(( $(date +%s) - T9 + 5 ))s || true)"
note "tenant-manager log on the unsigned head: $(grep -m1 -o 'not signed by the service key[^"]*' <<<"$tm_log" || echo none)"
step "A9 end: the unsigned commit is removed from the branch; the service writes again"
g_push -C "${WORK}/tenants" push --quiet --force-with-lease="main:${HU}" origin "${H0}:refs/heads/main"
expect_eq "$(head_sha)" "$H0" "head after removing the unsigned commit"
TE="$(date +%s)"
while [ "$(head_sha)" = "$H0" ]; do
  [ $(( $(date +%s) - TE )) -lt 120 ] || fail "A9: the service did not write within 120 s after the unsigned commit was removed"
  sleep 2
done
after_log="$(signed_log | tail -n 1)"
note "next commit: $(printf '%s' "$after_log" | awk '{ print substr($1, 1, 10), $2, $NF, $(NF-1), $(NF-2) }')"
expect_eq "$(printf '%s' "$after_log" | awk '{ print $2 }' | tr U G)" G "signature of the service's next commit"
expect_eq "$(printf '%s' "$after_log" | grep -o 'tenant(umbrella): suspend$')" "tenant(umbrella): suspend" "the service's next commit"
expect_eq "$(g -C "${WORK}/tenants" log -1 --format='%P' main)" "$H0" "parent of the service's next commit"
api DELETE /tenants/umbrella/suspension "$T_OPERATOR"
expect_eq "$CODE" 202 "DELETE /tenants/umbrella/suspension"
wait_state umbrella ready $(( $(date +%s) + FAILED_AFTER )) "A9 resume"
TR="$(date +%s)"
while [ $(( $(date +%s) - TR )) -lt $(( 2 * RECONCILER_PERIOD + 30 )) ]; do
  api GET /reconciliation "$T_READER"
  [ "$(printf '%s' "$BODY" | jq -r '.headSignedByService')" = true ] && [ "$(printf '%s' "$BODY" | jq -r '.orphanFiles | length')" = 0 ] && break
  sleep 5
done
expect_eq "$(printf '%s' "$BODY" | jq -r '.headSignedByService') $(printf '%s' "$BODY" | jq -r '.orphanFiles | length')" "true 0" "reconciler after the removal"
pass "A9: after ${WAIT9} s no tenant-intruder and tenant_initech intact; nothing written on the unsigned head; intruder.yaml reported, not removed; the service wrote again once the commit was gone (control: A2 and A6 applied signed commits)"

# ================================================================== end
step "clean up this script's pods; the tenants stay"
kc delete pods,secrets -A -l app.kubernetes.io/part-of=control-plane-check --wait=false >/dev/null 2>&1 || true
memory "at the end"
echo
echo "Measured:"
printf '  %s\n' "${MEASURE[@]}"
echo
echo "Started ${STARTED_AT}, finished $(date -u +%Y-%m-%dT%H:%M:%SZ), $(( SECONDS - RUN_START )) s."
echo "All ${N} control-plane assertions passed."
