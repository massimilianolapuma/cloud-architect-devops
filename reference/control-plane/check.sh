#!/usr/bin/env bash
# End-to-end proof of the tenant control plane (plan Task 11; design
# .work/control-plane/design.md, "Planned runnable piece", assertions A0-A11) on the
# bootstrap of reference/gitops/bootstrap/ (task controlplane:up), minikube profile cad.
#
# Run order of the design: preflight, A0, A1, A2, A3, A4, A5, A11, A6, A7, A7b, A8, A9.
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

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "${HERE}/../.." && pwd)"
BOOT="${ROOT}/reference/gitops/bootstrap"
# shellcheck source=../gitops/bootstrap/versions.sh
. "${BOOT}/versions.sh"
# shellcheck source=../gitops/bootstrap/lib.sh
. "${BOOT}/lib.sh"

require_machine "$ROOT"
GNUPG_DIR=""
finish() {
  if [ -n "$GNUPG_DIR" ]; then gpgconf --homedir "$GNUPG_DIR" --kill all >/dev/null 2>&1 || true; fi
  cleanup
}
trap finish EXIT
mk status >/dev/null 2>&1 || setup_fail "minikube profile ${PROFILE} is not running: run task controlplane:up"

STARTED_AT="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
RUN_START=$SECONDS
FAILED_AFTER=$((30 * 60))       # D7 / CP-D18: the failed deadline; for globex a setting of the proof (Q22)
RECONCILER_PERIOD="$(kc -n control-plane get deployment tenant-manager -o json \
  | jq -r '.spec.template.spec.containers[0].env[] | select(.name == "Reconciler__PeriodSeconds") | .value')"
case "$RECONCILER_PERIOD" in ''|*[!0-9]*) setup_fail "cannot read Reconciler__PeriodSeconds of tenant-manager" ;; esac
SHARED_HOST="shared-rw.data.svc.cluster.local."
PROBE_IMAGE="$PROVISIONER_IMAGE"
WEB_IMAGE="nginxinc/nginx-unprivileged:1.31-alpine"
CLIENT_IMAGE="curlimages/curl:8.23.0"
N=0
pass() { N=$((N + 1)); echo "PASS $*"; }
expect_eq() { [ "$1" = "$2" ] || fail "$3: expected '$2', got '$1'"; }
note() { echo "  $*"; }
MEASURE=()
measure() { MEASURE+=("$*"); echo "  measured: $*"; }

# ------------------------------------------------------------------ guards (PC18)
# A Pod left Pending for memory, or a container OOMKilled, stops the proof as a setup
# failure. Called from every wait loop.
guard() {
  local bad
  bad="$(kc get pods -A -o json | jq -r '.items[]
    | (.metadata.namespace + "/" + .metadata.name) as $p
    | ( [(.status.containerStatuses // []) + (.status.initContainerStatuses // []) | .[]
          | select(.state.terminated.reason == "OOMKilled" or .lastState.terminated.reason == "OOMKilled")
          | "\($p)/\(.name) OOMKilled"]
      + [ select(.status.phase == "Pending") | .status.conditions[]?
          | select(.type == "PodScheduled" and .status == "False" and ((.message // "") | test("Insufficient memory")))
          | "\($p) Pending: \(.message)"] ) | .[]')"
  [ -z "$bad" ] || setup_fail "memory: ${bad}"
}

# ------------------------------------------------------------------ tenant-manager API
TM_PORT=""
tm_forward() { pf_start control-plane svc/tenant-manager 80; TM_PORT="$PF_PORT"; }
SIGNING_KEY="$(secret_field control-plane tenant-manager-auth signing-key)"
# mint <role> <subject>: an HS256 token for the proof's issuer and audience (bootstrap
# README, "For Task 11"). The key goes to node on standard input.
mint() {
  printf '%s' "$SIGNING_KEY" | node --input-type=module -e '
import { createHmac } from "node:crypto";
import { readFileSync } from "node:fs";
const key = Buffer.from(readFileSync(0, "utf8").trim(), "base64");
const [role, sub] = process.argv.slice(1);
const now = Math.floor(Date.now() / 1000);
const b64 = (o) => Buffer.from(JSON.stringify(o)).toString("base64url");
const body = `${b64({ alg: "HS256", typ: "JWT" })}.${b64({ iss: "cad-proof", aud: "tenant-manager", sub, role, iat: now, nbf: now - 60, exp: now + 4 * 3600 })}`;
process.stdout.write(`${body}.${createHmac("sha256", key).update(body).digest("base64url")}`);
' "$1" "$2"
}
T_READER="$(mint reader reader-1)"
T_OPERATOR="$(mint operator operator-1)"
T_OFF1="$(mint offboarder offboarder-1)"
T_OFF2="$(mint offboarder offboarder-2)"
unset SIGNING_KEY

# api <method> <path> <token or -> [json body]: sets CODE and BODY. Retries once through a
# new port-forward if the old one is gone (curl exit 7).
api() {
  local method="$1" path="$2" token="$3" body="${4:-}" rc attempt
  for attempt in 1 2; do
    rc=0
    if [ "$token" = "-" ]; then
      CODE="$(printf '%s' "$body" | curl -sS -o "${WORK}/api.out" -w '%{http_code}' -X "$method" \
        -H 'Content-Type: application/json' --data-binary @- "http://127.0.0.1:${TM_PORT}${path}")" || rc=$?
    else
      CODE="$(printf '%s' "$body" | curl -sS -o "${WORK}/api.out" -w '%{http_code}' -X "$method" \
        -H @<(printf 'Authorization: Bearer %s\n' "$token") \
        -H 'Content-Type: application/json' --data-binary @- "http://127.0.0.1:${TM_PORT}${path}")" || rc=$?
    fi
    if [ "$rc" -eq 0 ]; then BODY="$(cat "${WORK}/api.out")"; return 0; fi
    [ "$attempt" -eq 1 ] && [ "$rc" -eq 7 ] || setup_fail "tenant-manager API: curl exit ${rc} on ${method} ${path}"
    tm_forward
  done
}
tenant_json() { api GET "/tenants/$1" "$T_READER"; [ "$CODE" = 200 ] || setup_fail "GET /tenants/$1 answered ${CODE}"; printf '%s' "$BODY"; }
state_of() { tenant_json "$1" | jq -r .state; }
generation_of() { tenant_json "$1" | jq -r .generation; }
onboard_body() { jq -cn --arg id "$1" --arg tier "$2" '{id: $id, displayName: ("Tenant " + $id), tier: $tier}'; }

# wait_state <id> <state> <deadline epoch> <what>: polls every 5 s; a `failed` that is not
# awaited fails the run; prints the seconds waited.
wait_state() {
  local id="$1" want="$2" deadline="$3" what="$4" s
  while :; do
    guard
    s="$(state_of "$id")"
    [ "$s" = "$want" ] && return 0
    [ "$s" = failed ] && [ "$want" != failed ] && fail "${what}: tenant ${id} is failed"
    [ "$(date +%s)" -lt "$deadline" ] || fail "${what}: tenant ${id} still ${s} at its deadline"
    sleep 5
  done
}

# ------------------------------------------------------------------ git (tenants.git)
pf_start gitops svc/git 8080
GIT_URL="http://127.0.0.1:${PF_PORT}/git/tenants.git"
GIT_AUTH="$(printf 'tenant-manager:%s' "$(secret_field gitops git-server-users users | sed -n 's/^tenant-manager://p')" | base64 | tr -d '\n')"
FPR="$(secret_field control-plane tenant-manager-gpg fingerprint)"
GNUPG_DIR="$(mktemp -d "${WORK}/g.XXXXXX")"
chmod 700 "$GNUPG_DIR"
# The service's key, imported for A8 (a commit signed with it outside the service) and to
# check signatures. It goes from the Secret to gpg through a pipe; GNUPG_DIR is removed at exit.
secret_field control-plane tenant-manager-gpg private-key | GNUPGHOME="$GNUPG_DIR" gpg --batch --quiet --import 2>/dev/null
g() { GNUPGHOME="$GNUPG_DIR" git -c "user.name=check" -c "user.email=check@cad.local" -c commit.gpgsign=false "$@"; }
g_push() { GNUPGHOME="$GNUPG_DIR" GIT_CONFIG_COUNT=1 GIT_CONFIG_KEY_0=http.extraHeader \
  GIT_CONFIG_VALUE_0="Authorization: Basic ${GIT_AUTH}" git "$@"; }
head_sha() { git ls-remote "$GIT_URL" refs/heads/main | cut -f1; }
fresh_clone() { rm -rf "${WORK}/tenants"; g clone --quiet "$GIT_URL" "${WORK}/tenants"; }
# signed_log: "<sha> <signature status> <signing fingerprint> <subject>", oldest first
signed_log() { fresh_clone; g -C "${WORK}/tenants" log --reverse --format='%H %G? %GF %s' main; }

# ------------------------------------------------------------------ databases and probes
psql_in() { # psql_in <namespace> <pod> <database> <sql>: as postgres over the local socket
  kc -n "$1" exec "$2" -c postgres -- psql -X -v ON_ERROR_STOP=1 -tA -d "$3" -c "$4"
}
shared() { psql_in data shared-1 "$1" "$2"; }

probe_pod() { # probe_pod <namespace> <pod name> <secret name>
  cat <<YAML | kc apply -f - >/dev/null
apiVersion: v1
kind: Pod
metadata:
  name: $2
  namespace: $1
  labels: {app.kubernetes.io/part-of: control-plane-check}
spec:
  restartPolicy: Never
  automountServiceAccountToken: false
  securityContext: {runAsNonRoot: true, runAsUser: 1654, seccompProfile: {type: RuntimeDefault}}
  containers:
    - name: probe
      image: ${PROBE_IMAGE}
      imagePullPolicy: Never
      command: [sleep, "86400"]
      resources:
        requests: {cpu: 10m, memory: 64Mi}
        limits: {cpu: 500m, memory: 160Mi}
      securityContext: {allowPrivilegeEscalation: false, readOnlyRootFilesystem: true, capabilities: {drop: [ALL]}}
      volumeMounts:
        - {name: credential, mountPath: /credential, readOnly: true}
        - {name: tmp, mountPath: /tmp}
  volumes:
    - {name: credential, secret: {secretName: $3}}
    - {name: tmp, emptyDir: {sizeLimit: 16Mi}}
YAML
  kc -n "$1" wait --for=condition=Ready "pod/$2" --timeout=180s >/dev/null || setup_fail "probe pod $1/$2 not ready"
}
# probe <namespace> <pod> <probe arguments...>: the provisioner image's probe commands
probe() { local ns="$1" pod="$2"; shift 2; kc -n "$ns" exec "$pod" -- dotnet /app/TenantProvisioner.dll probe "$@" --credential-dir /credential; }

# copy_secret <namespace> <from> <to>: the values go through a pipe, never printed
copy_secret() {
  kc -n "$1" get secret "$2" -o json | jq --arg n "$3" \
    '{apiVersion: "v1", kind: "Secret", type: .type, metadata: {name: $n, namespace: .metadata.namespace, labels: {"app.kubernetes.io/part-of": "control-plane-check"}}, data: .data}' \
    | kc apply -f - >/dev/null
}

# ------------------------------------------------------------------ OpenBao (read only)
pf_start openbao svc/openbao 8200
BAO="http://127.0.0.1:${PF_PORT}"
bao_login() { # bao_login <namespace> <service account> <role>: prints a token
  local jwt
  jwt="$(kc -n "$1" create token "$2" --duration=10m)"
  printf '{"role":"%s","jwt":"%s"}' "$3" "$jwt" | curl -fsS -X POST --data-binary @- "${BAO}/v1/auth/kubernetes/login" | jq -r .auth.client_token
}
bao_code() { # bao_code <token> <path>: HTTP status of a read
  curl -s -o /dev/null -w '%{http_code}' -H @<(printf 'X-Vault-Token: %s\n' "$1") "${BAO}/v1/$2"
}
bao_absent() { # bao_absent <id>: policy, role and secret path of the tenant all answer 404
  local tok
  tok="$(bao_login provisioning provisioner provisioner)"
  expect_eq "$(bao_code "$tok" "sys/policies/acl/tenant-$1")" 404 "OpenBao policy tenant-$1"
  expect_eq "$(bao_code "$tok" "auth/kubernetes/role/tenant-$1")" 404 "OpenBao role tenant-$1"
  expect_eq "$(bao_code "$tok" "secret/metadata/tenants/$1/db")" 404 "OpenBao secret path tenants/$1/db"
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
    -f "$2" --set "expectedId=$1" | node "${ROOT}/tools/chart-memory.mjs" "$1" | tail -n1 | sed -n 's/.*(\([0-9]*\) bytes).*/\1/p'
}
std_b="$(mib_of acme "${ROOT}/reference/charts/tenant/examples/standard.yaml")"
prem_b="$(mib_of globex "${ROOT}/reference/charts/tenant/examples/premium.yaml")"
move_b="$(mib_of acme "${ROOT}/reference/charts/tenant/examples/premium-move.yaml")"
running_b="$(kc get pods -A -o json | jq '[.items[] | select(.status.phase == "Running" or .status.phase == "Pending")
  | .spec.containers[] | .resources.requests.memory // "0"] | map(
    if test("Gi$") then (.[:-2] | tonumber * 1073741824) elif test("Mi$") then (.[:-2] | tonumber * 1048576)
    elif test("Ki$") then (.[:-2] | tonumber * 1024) else tonumber end) | add | floor')"
# Peak of the run: the bootstrap as running now, three standard tenants, globex, acme during
# its move (the move render includes the freeze Job and the new cluster), and this script's
# own pods (three probes of 64 MiB, the writer of 64 MiB, two web pods and a client of 32 MiB).
check_b=$(( (3 * 64 + 64 + 3 * 32) * 1048576 ))
planned=$(( running_b + 3 * std_b + prem_b + move_b + check_b ))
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
step "A1 POST /tenants: acme (standard), globex (premium), initech (standard), umbrella (standard)"
# Times per tenant in variables T202_<key> and TREADY_<key> (bash 3.2 has no associative arrays).
setv() { printf -v "$1" '%s' "$2"; }
getv() { printf '%s' "${!1}"; }
for spec in acme:standard globex:premium initech:standard umbrella:standard; do
  id="${spec%%:*}"; tier="${spec##*:}"
  api POST /tenants "$T_OPERATOR" "$(onboard_body "$id" "$tier")"
  setv "T202_$id" "$(date +%s)"
  expect_eq "$CODE" 202 "POST /tenants ${id}"
  expect_eq "$(printf '%s' "$BODY" | jq -r '.state + " " + (.generation|tostring)')" "provisioning 1" "${id} after 202"
  note "${id} (${tier}): 202 at $(date -u -r "$(getv "T202_$id")" +%H:%M:%SZ)"
done
pass "A1: four 202s"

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
  expect_eq "$(signed_log | grep -c " tenant(${id}): onboard$")" 1 "onboarding commits of ${id}"
done
memory "after A2"
pass "A2: four tenants ready, never failed; 409 on the duplicate; exactly four onboarding commits, one per tenant, all signed with ${FPR: -16}"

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
  set -- $p
  kc -n "$1" wait --for=condition=Ready "pod/$2" --timeout=300s >/dev/null || { guard; setup_fail "pod $1/$2 not ready"; }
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

# ================================================================== A11
step "A11 acme's credential arrives through OpenBao and External Secrets; a cross-tenant ExternalSecret is refused"
owner="$(kc -n tenant-acme get secret db-credentials -o jsonpath='{.metadata.ownerReferences[0].kind}/{.metadata.ownerReferences[0].name}')"
expect_eq "$owner" "ExternalSecret/db-credentials" "owner of the Secret db-credentials"
tok="$(bao_login tenant-acme tenant-secrets tenant-acme)"
bao_hash="$(curl -fsS -H @<(printf 'X-Vault-Token: %s\n' "$tok") "${BAO}/v1/secret/data/tenants/acme/db" | jq -S -c .data.data | shasum -a 256 | cut -c1-64)"
k8s_hash="$(kc -n tenant-acme get secret db-credentials -o json | jq -S -c '.data | map_values(@base64d)' | shasum -a 256 | cut -c1-64)"
unset tok
expect_eq "$k8s_hash" "$bao_hash" "db-credentials against OpenBao secret/tenants/acme/db (digest of the values)"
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
es a11-own tenants/acme/db
es a11-cross tenants/initech/db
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
pass "A11: db-credentials owned by its ExternalSecret, equal to OpenBao's tenants/acme/db, opens tenant_acme, no Job-written Secret; initech's path refused, acme's own path synced"

# ================================================================== A6
step "A6 tier change of acme to premium with a writer running: offline import into acme's own cluster"
# Some data to move, written as acme's role: 200 000 rows in a table of its own.
expect_eq "$(probe tenant-acme probe exec --db tenant_acme --sql "CREATE TABLE IF NOT EXISTS bulk (id bigint PRIMARY KEY, payload text NOT NULL); INSERT INTO bulk SELECT g, md5(g::text) FROM generate_series(1, 200000) g ON CONFLICT DO NOTHING; SELECT count(*) FROM bulk")" "200000" "bulk rows on the source"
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
      command: [dotnet, /app/TenantProvisioner.dll, probe, write-loop, --credential-dir, /credential, --interval-ms, "200"]
      resources: {requests: {cpu: 20m, memory: 64Mi}, limits: {cpu: 500m, memory: 160Mi}}
      securityContext: {allowPrivilegeEscalation: false, readOnlyRootFilesystem: true, capabilities: {drop: [ALL]}}
      volumeMounts: [{name: credential, mountPath: /credential, readOnly: true}, {name: tmp, mountPath: /tmp}]
  volumes:
    - {name: credential, secret: {secretName: db-credentials}}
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
expect_eq "$(printf '%s' "$BODY" | jq -r .state)" "migrating" "acme after the 202"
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
api POST /tenants/globex/offboarding/approval "$T_OFF2"
T7="$(date +%s)"
expect_eq "$CODE" 202 "approval by offboarder-2"
expect_eq "$(printf '%s' "$BODY" | jq -r .state)" deleting "globex after the approval"
end=$(( T7 + FAILED_AFTER ))
while kc get namespace tenant-globex >/dev/null 2>&1; do
  guard; [ "$(date +%s)" -lt "$end" ] || fail "A7: namespace tenant-globex still there"; sleep 5
done
note "namespace tenant-globex gone $(( $(date +%s) - T7 )) s after the approval"
expect_eq "$(kc get clusters.postgresql.cnpg.io -A -o name | grep -c 'tenant-globex' || true)" 0 "CloudNativePG cluster of globex"
expect_eq "$(state_of globex)" deleting "globex while its volumes are retained"
step "A7 explicit volume purge (PC16, CP-D17)"
bash "${HERE}/purge-volumes.sh" globex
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
api POST /tenants "$T_OPERATOR" "$(onboard_body globex premium)"
T202_globex2="$(date +%s)"
expect_eq "$CODE" 202 "POST /tenants globex again"
wait_state globex ready $(( T202_globex2 + FAILED_AFTER )) "A7 re-onboarding"
d=$(( $(date +%s) - T202_globex2 )); [ "$d" -gt "$APPLY_MAX" ] && APPLY_MAX=$d
measure "202 to ready, globex generation 2 (premium): ${d} s"
expect_eq "$(generation_of globex)" 2 "generation of globex"
expect_eq "$(psql_in tenant-globex tenant-globex-1 tenant_globex "SELECT count(*) FROM pg_tables WHERE schemaname NOT IN ('pg_catalog', 'information_schema')")" 0 "user tables in the new tenant_globex"
pass "A7: request alone changed nothing; same-subject approval 403; after the second approval namespace, cluster, claims, volumes, node data and OpenBao objects gone; deleted with both subjects; generation 2 ready and empty"

# ================================================================== A7b
step "A7b offboarding of umbrella (standard), grace 0, two offboarders"
probe_pod tenant-initech probe db-credentials
expect_eq "$(probe tenant-initech probe exec --db tenant_initech --sql "CREATE TABLE IF NOT EXISTS marks (note text); INSERT INTO marks VALUES ('initech control'); SELECT count(*) FROM marks")" "1" "marker row in tenant_initech"
probe_pod tenant-umbrella probe db-credentials
expect_eq "$(probe tenant-umbrella probe exec --db tenant_umbrella --sql "CREATE TABLE marks (note text); INSERT INTO marks VALUES ('before offboarding'); SELECT count(*) FROM marks")" "1" "marker row in tenant_umbrella"
api DELETE /tenants/umbrella "$T_OFF1"; expect_eq "$CODE" 202 "DELETE /tenants/umbrella"
api POST /tenants/umbrella/offboarding/approval "$T_OFF2"; expect_eq "$CODE" 202 "approval of umbrella by offboarder-2"
T7B="$(date +%s)"
wait_state umbrella deleted $(( T7B + FAILED_AFTER )) "A7b"
note "umbrella deleted $(( $(date +%s) - T7B )) s after the approval"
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
api POST /tenants "$T_OPERATOR" "$(onboard_body umbrella standard)"
T202_umbrella2="$(date +%s)"
expect_eq "$CODE" 202 "POST /tenants umbrella again"
wait_state umbrella ready $(( T202_umbrella2 + FAILED_AFTER )) "A7b re-onboarding"
d=$(( $(date +%s) - T202_umbrella2 )); [ "$d" -gt "$APPLY_MAX" ] && APPLY_MAX=$d
measure "202 to ready, umbrella generation 2 (standard): ${d} s"
expect_eq "$(generation_of umbrella)" 2 "generation of umbrella"
expect_eq "$(shared tenant_umbrella "SELECT count(*) FROM pg_tables WHERE schemaname NOT IN ('pg_catalog', 'information_schema')")" 0 "user tables in the new tenant_umbrella"
expect_eq "$(shared tenant_initech "SELECT count(*) FROM marks")" 1 "initech's rows (control)"
pass "A7b: database and role dropped, objects and Secret gone with none Terminating, namespace and OpenBao objects gone; deleted with both subjects; generation 2 ready and empty; initech untouched"

# ================================================================== A8
step "A8 a commit signed with the service key, made outside the service, removes acme's and initech's files without a purge"
expect_eq "$(probe tenant-acme probe exec --db tenant_acme --sql "CREATE TABLE IF NOT EXISTS marks (note text); INSERT INTO marks VALUES ('acme before A8'); SELECT count(*) FROM marks")" "1" "marker row in acme's own cluster"
for t in acme initech; do
  copy_secret "tenant-$t" db-credentials a8-credential
  probe_pod "tenant-$t" a8-probe a8-credential
done
fresh_clone
g -C "${WORK}/tenants" rm --quiet tenants/acme.yaml tenants/initech.yaml
g -C "${WORK}/tenants" -c "user.name=fault" -c "user.email=fault@cad.local" commit --quiet -S"$FPR" -m "remove acme and initech without a purge (A8)"
g_push -C "${WORK}/tenants" push --quiet origin HEAD:refs/heads/main
T8="$(date +%s)"
note "pushed $(head_sha | cut -c1-12), signature $(g -C "${WORK}/tenants" log -1 --format='%G? %GF')"
gone=""
while [ -z "$gone" ]; do
  guard
  if ! kc -n argocd get application tenant-acme >/dev/null 2>&1 && ! kc -n argocd get application tenant-initech >/dev/null 2>&1; then gone=yes; break; fi
  [ -n "$(signed_log | grep -E ' tenant\((acme|initech)\): restore$' || true)" ] && fail "A8: a file was restored before both Applications were gone"
  [ $(( $(date +%s) - T8 )) -lt 600 ] || setup_fail "A8: Applications still there 10 minutes after the removal"
  sleep 1
done
note "both Applications gone $(( $(date +%s) - T8 )) s after the push"
for t in acme initech; do
  note "left in tenant-${t} after its Application was deleted (recorded): $(kc -n "tenant-$t" get networkpolicies,resourcequotas,limitranges,secretstores.external-secrets.io,externalsecrets.external-secrets.io -o name | sed 's|\.[a-z0-9.-]*/|/|' | paste -sd ' ' - || true)"
done
expect_eq "$(kc get namespace tenant-initech tenant-acme -o name | sort | tr '\n' ' ')" "namespace/tenant-acme namespace/tenant-initech " "namespaces"
expect_eq "$(kc -n data get databases.postgresql.cnpg.io tenant-initech -o name)" "database.postgresql.cnpg.io/tenant-initech" "Database object of initech"
expect_eq "$(kc -n data get databaseroles.postgresql.cnpg.io tenant-initech -o name)" "databaserole.postgresql.cnpg.io/tenant-initech" "DatabaseRole object of initech"
expect_eq "$(kc -n data get secret tenant-initech-db -o name)" "secret/tenant-initech-db" "role Secret of initech"
expect_eq "$(shared postgres "SELECT count(*) FROM pg_database WHERE datname = 'tenant_initech'")" 1 "database tenant_initech"
expect_eq "$(kc -n tenant-acme get clusters.postgresql.cnpg.io tenant-acme -o name)" "cluster.postgresql.cnpg.io/tenant-acme" "acme's CloudNativePG cluster"
expect_eq "$(kc -n tenant-acme get pvc -o json | jq '[.items[] | select(.status.phase == "Bound")] | length')" 1 "acme's bound volume claims"
expect_eq "$(probe tenant-initech a8-probe exec --db tenant_initech --sql "SELECT count(*) FROM marks")" 1 "initech's row with its unchanged credential"
expect_eq "$(probe tenant-acme a8-probe exec --db tenant_acme --sql "SELECT count(*) FROM marks")" 1 "acme's row with its unchanged credential"
restored=""
while :; do
  guard
  restored="$(signed_log | grep -E ' tenant\((acme|initech)\): restore$' || true)"
  [ "$(printf '%s\n' "$restored" | grep -c restore || true)" -ge 2 ] && break
  [ $(( $(date +%s) - T8 )) -lt 600 ] || fail "A8: the files were not restored within 10 minutes"
  sleep 2
done
T8R="$(date +%s)"
note "restore commits: $(printf '%s\n' "$restored" | awk '{ print substr($1, 1, 10), $2, $NF }' | paste -sd ';' -)"
printf '%s\n' "$restored" | awk -v f="$FPR" '!(($2 == "G" || $2 == "U") && toupper($3) == toupper(f)) { bad = 1 } END { exit bad }' \
  || fail "A8: a restore commit is not signed with the service key"
measure "A8 push to both files restored: $(( T8R - T8 )) s (reconciler period ${RECONCILER_PERIOD} s)"
[ $(( T8R - T8 )) -le $(( 2 * RECONCILER_PERIOD + 10 )) ] || fail "A8: restore took $(( T8R - T8 )) s, more than two periods (+10 s for git)"
for t in acme initech; do wait_state "$t" ready $(( T8R + FAILED_AFTER )) "A8 ${t}"; done
d=$(( $(date +%s) - T8R )); [ "$d" -gt "$APPLY_MAX" ] && APPLY_MAX=$d
measure "A8 restore to both ready: ${d} s"
expect_eq "$(probe tenant-initech a8-probe exec --db tenant_initech --sql "SELECT count(*) FROM marks")" 1 "initech's row after the restore"
expect_eq "$(probe tenant-acme a8-probe exec --db tenant_acme --sql "SELECT count(*) FROM marks")" 1 "acme's row after the restore"
pass "A8: with both Applications gone the namespaces, initech's Database, DatabaseRole, Secret and database, acme's cluster and volume stayed and the rows were readable; both files restored within two reconciler periods; both ready again"

# ================================================================== A9
step "A9 an unsigned commit adds tenants/intruder.yaml and sets lifecycle purge on initech"
WAIT9=$(( 2 * APPLY_MAX ))
note "wait: twice the longest 202-to-ready (or restore-to-ready) time of the run, ${APPLY_MAX} s, an upper bound of the time in which a signed commit was applied"
H0="$(head_sha)"
fresh_clone
printf 'id: "intruder"\ngeneration: 1\ntier: "standard"\nclass: "customer"\ncluster: "cad"\nlifecycle: "active"\n' > "${WORK}/tenants/tenants/intruder.yaml"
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
    note "ApplicationSet tenants at +$(( $(date +%s) - T9 )) s: $(kc -n argocd get applicationset tenants -o json | jq -c '[.status.conditions[]? | select(.type == "ErrorOccurred") | {status, message: (.message | .[0:200])}]')"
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
# grep -m1 closes the pipe early; the group keeps kubectl's SIGPIPE from tripping pipefail.
note "tenant-manager log on the unsigned head: $( { kc -n control-plane logs deploy/tenant-manager --since=$(( $(date +%s) - T9 + 5 ))s || true; } | grep -m1 -o 'not signed by the service key[^"]*' || echo none)"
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
