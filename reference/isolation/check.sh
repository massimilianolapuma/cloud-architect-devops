#!/usr/bin/env bash
# Isolation proof for the standard tenant tier (design: tenancy-models,
# "Planned runnable piece"). Two tenants, tenant-a and tenant-b, each in its
# namespace with NetworkPolicy, ResourceQuota, LimitRange, Pod Security
# `restricted` and the Kyverno ValidatingPolicy `require-limits`.
#
# Order: P1-P6, setup, W1, A0, A0c, NetworkPolicies, W2, A1, A1b, A2, A2b, A2c,
# A3a, A3, A3b, A4, A5, A6a, A6b, A6, teardown. Prints PASS/FAIL per id with the
# observed exit code or message and exits non-zero at the first failure.
# Every kubectl call uses --context cad. Kyverno and the cluster stay up;
# the three namespaces are deleted at the start and at the end.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "${HERE}/../.." && pwd)"
CTX="cad"
WEB_IMAGE="nginxinc/nginx-unprivileged:1.31-alpine"
CLIENT_IMAGE="curlimages/curl:8.23.0"
PORT=8080
UID_NONROOT=101
NAMESPACES=(tenant-a tenant-b isolation-control)

kc() { kubectl --context "$CTX" "$@"; }

CURRENT="(start)"
step() { CURRENT="$1"; echo "==> ${CURRENT}: $2"; }
pass() { echo "PASS ${CURRENT}: $*"; }
fail() { echo "FAIL ${CURRENT}: $*"; exit 1; }

# --- Pod template ------------------------------------------------------------
# One `restricted`-compliant template. Variants:
#   nores       no resources block at all
#   small       requests cpu 50m / memory 32Mi, limits cpu 100m / memory 64Mi
#   cpu600      small, with cpu request and limit 600m
#   cpu200      small, with cpu request and limit 200m
#   privileged  small, with privileged: true and no allowPrivilegeEscalation
pod_yaml() { # <name> <namespace> <variant>
  local name="$1" ns="$2" variant="$3"
  local cpu_r=50m cpu_l=100m res="" sc
  case "$variant" in
    nores|small|privileged) ;;
    cpu600) cpu_r=600m; cpu_l=600m ;;
    cpu200) cpu_r=200m; cpu_l=200m ;;
    *) echo "unknown variant ${variant}" >&2; return 2 ;;
  esac
  if [ "$variant" != "nores" ]; then
    res="      resources:
        requests: {cpu: ${cpu_r}, memory: 32Mi}
        limits: {cpu: ${cpu_l}, memory: 64Mi}"
  fi
  if [ "$variant" = "privileged" ]; then
    sc="      securityContext:
        privileged: true
        capabilities: {drop: [ALL]}"
  else
    sc="      securityContext:
        allowPrivilegeEscalation: false
        capabilities: {drop: [ALL]}"
  fi
  cat <<YAML
apiVersion: v1
kind: Pod
metadata:
  name: ${name}
  namespace: ${ns}
spec:
  securityContext:
    runAsNonRoot: true
    runAsUser: ${UID_NONROOT}
    seccompProfile: {type: RuntimeDefault}
  containers:
    - name: main
      image: ${CLIENT_IMAGE}
      command: [sleep, "3600"]
${sc}
${res}
YAML
}

web_yaml() { # <namespace>
  cat <<YAML
apiVersion: apps/v1
kind: Deployment
metadata:
  name: web
  namespace: $1
spec:
  replicas: 1
  selector:
    matchLabels: {app: web}
  template:
    metadata:
      labels: {app: web}
    spec:
      securityContext:
        runAsNonRoot: true
        runAsUser: ${UID_NONROOT}
        seccompProfile: {type: RuntimeDefault}
      containers:
        - name: main
          image: ${WEB_IMAGE}
          ports: [{containerPort: ${PORT}}]
          securityContext:
            allowPrivilegeEscalation: false
            capabilities: {drop: [ALL]}
          resources:
            requests: {cpu: 50m, memory: 32Mi}
            limits: {cpu: 100m, memory: 64Mi}
---
apiVersion: v1
kind: Service
metadata:
  name: web
  namespace: $1
spec:
  selector: {app: web}
  ports: [{port: ${PORT}, targetPort: ${PORT}}]
YAML
}

# create_pod <name> <namespace> <variant>: sets RC (exit code) and OUT (output).
create_pod() {
  set +e
  OUT="$(pod_yaml "$1" "$2" "$3" | kc create -f - 2>&1)"
  RC=$?
  set -e
  echo "    create pod/$1 in $2 (${3}): exit ${RC}: ${OUT}"
}

# probe <from-namespace> <url>: prints curl's exit code (run in pod `client`).
probe() {
  local rc=0
  kc -n "$1" exec client -- curl -sS -o /dev/null --max-time 5 "$2" >/dev/null 2>&1 || rc=$?
  echo "$rc"
}

name_url() { echo "http://web.$1.svc.cluster.local.:${PORT}/"; }
ip_url() { echo "http://$(kc -n "$1" get service web -o jsonpath='{.spec.clusterIP}'):${PORT}/"; }

contains() { printf '%s' "$1" | grep -qF -- "$2"; }

# --- Preflight ---------------------------------------------------------------
step P1 "task machine:status exits 0"
(cd "$ROOT" && task machine:status) || fail "project machine cad is not active"
pass "machine cad is active"

step P2 "kubectl --context ${CTX} get nodes answers"
kc get nodes || fail "cluster ${CTX} does not answer (run reference/isolation/up.sh)"
pass "cluster answers"

step P3 "Calico Pods in kube-system are Ready"
kc -n kube-system get pods -l k8s-app=calico-node -o name | grep -q . || fail "no calico-node Pod"
kc -n kube-system wait --for=condition=Ready pod -l k8s-app=calico-node --timeout=120s \
  || fail "calico-node not Ready"
kc -n kube-system wait --for=condition=Ready pod -l k8s-app=calico-kube-controllers --timeout=120s \
  || fail "calico-kube-controllers not Ready"
pass "calico-node and calico-kube-controllers Ready"

step P4 "the Kyverno admission controller is Ready"
kc -n kyverno wait --for=condition=Available deployment/kyverno-admission-controller --timeout=180s \
  || fail "kyverno-admission-controller not Available"
pass "kyverno-admission-controller Available"

step P5 "ValidatingPolicy require-limits exists, autogen of a native policy off"
autogen="$(kc get validatingpolicies.policies.kyverno.io require-limits \
  -o jsonpath='{.spec.autogen.validatingAdmissionPolicy.enabled}')" \
  || fail "ValidatingPolicy require-limits not found"
case "$autogen" in
  ""|false) pass "require-limits exists, autogen.validatingAdmissionPolicy.enabled='${autogen}'" ;;
  *) fail "autogen.validatingAdmissionPolicy.enabled='${autogen}'" ;;
esac

step P6 "no native ValidatingAdmissionPolicy named like require-limits"
vaps="$(kc get validatingadmissionpolicies -o name)"
echo "    validatingadmissionpolicies: ${vaps:-<none>}"
if printf '%s\n' "$vaps" | grep -q 'require-limits'; then fail "native policy found: ${vaps}"; fi
pass "none"

# --- Setup -------------------------------------------------------------------
step SETUP "fresh namespaces, quota, LimitRange, policy, web and client in both tenants"
kc delete namespace "${NAMESPACES[@]}" --ignore-not-found --wait=true --timeout=300s
kc apply -f "${HERE}/namespaces.yaml"
kc apply -f "${HERE}/resourcequota.yaml"
kc apply -f "${HERE}/limitrange.yaml"
kc apply -f "${HERE}/kyverno/require-limits.yaml"
for ns in tenant-a tenant-b; do
  web_yaml "$ns" | kc apply -f -
  pod_yaml client "$ns" small | kc apply -f -
done
# Egress fixture for A0c and A2c: a web and a client in isolation-control,
# the namespace that never gets a NetworkPolicy.
web_yaml isolation-control | kc apply -f -
pod_yaml client isolation-control small | kc apply -f -
for ns in tenant-a tenant-b isolation-control; do
  kc -n "$ns" rollout status deployment/web --timeout=300s
  kc -n "$ns" wait --for=condition=Ready pod/client --timeout=300s
done
pass "web and client Ready in tenant-a, tenant-b and isolation-control"

# --- W1 ----------------------------------------------------------------------
step W1 "Kyverno is enforcing (gate-no-limits in isolation-control is rejected)"
tries=0; ok=0
while [ "$tries" -lt 30 ]; do
  tries=$((tries + 1))
  create_pod gate-no-limits isolation-control nores
  if [ "$RC" -ne 0 ] && contains "$OUT" "require-limits:"; then ok=1; break; fi
  if [ "$RC" -eq 0 ]; then kc -n isolation-control delete pod gate-no-limits --wait=true; fi
  sleep 2
done
[ "$ok" -eq 1 ] || fail "not enforcing after ${tries} tries"
pass "rejected after ${tries} tries; message: ${OUT}"

# --- A0 ----------------------------------------------------------------------
step A0 "before any NetworkPolicy, cross-tenant traffic works (name and ClusterIP, both ways)"
IP_A="$(ip_url tenant-a)"; IP_B="$(ip_url tenant-b)"
NAME_A="$(name_url tenant-a)"; NAME_B="$(name_url tenant-b)"
echo "    ${NAME_A} = ${IP_A}; ${NAME_B} = ${IP_B}"
for pair in "tenant-a ${NAME_B}" "tenant-a ${IP_B}" "tenant-b ${NAME_A}" "tenant-b ${IP_A}"; do
  from="${pair%% *}"; url="${pair#* }"
  tries=0; rc=1
  while [ "$tries" -lt 15 ]; do
    tries=$((tries + 1)); rc="$(probe "$from" "$url")"
    [ "$rc" -eq 0 ] && break
    sleep 2
  done
  echo "    ${from} -> ${url}: curl exit ${rc} after ${tries} tries"
  [ "$rc" -eq 0 ] || fail "${from} -> ${url}: curl exit ${rc}"
done
pass "all four curls exit 0"

# --- A0c ---------------------------------------------------------------------
step A0c "before any NetworkPolicy, both tenants reach web in isolation-control (name and ClusterIP)"
IP_C="$(ip_url isolation-control)"; NAME_C="$(name_url isolation-control)"
echo "    ${NAME_C} = ${IP_C}"
for pair in "tenant-a ${NAME_C}" "tenant-a ${IP_C}" "tenant-b ${NAME_C}" "tenant-b ${IP_C}"; do
  from="${pair%% *}"; url="${pair#* }"
  tries=0; rc=1
  while [ "$tries" -lt 15 ]; do
    tries=$((tries + 1)); rc="$(probe "$from" "$url")"
    [ "$rc" -eq 0 ] && break
    sleep 2
  done
  echo "    ${from} -> ${url}: curl exit ${rc} after ${tries} tries"
  [ "$rc" -eq 0 ] || fail "${from} -> ${url}: curl exit ${rc}"
done
pass "all four curls exit 0"

# --- NetworkPolicies, W2 -----------------------------------------------------
step NETPOL "apply networkpolicy.yaml"
kc apply -f "${HERE}/networkpolicy.yaml"
pass "applied"

step W2 "NetworkPolicies enforced (ClusterIP probes both ways exit 28)"
tries=0; ab=0; ba=0
while [ "$tries" -lt 15 ]; do
  tries=$((tries + 1))
  ab="$(probe tenant-a "$IP_B")"; ba="$(probe tenant-b "$IP_A")"
  [ "$ab" -eq 28 ] && [ "$ba" -eq 28 ] && break
  sleep 2
done
echo "    tenant-a -> ${IP_B}: exit ${ab}; tenant-b -> ${IP_A}: exit ${ba}; ${tries} tries"
{ [ "$ab" -eq 28 ] && [ "$ba" -eq 28 ]; } || fail "not enforced after ${tries} tries"
pass "both exit 28 after ${tries} tries"

# --- A1, A1b -----------------------------------------------------------------
same_ns() { # <ns> <name-url> <ip-url>
  local url tries rc
  for url in "$2" "$3"; do
    tries=0; rc=1
    while [ "$tries" -lt 15 ]; do
      tries=$((tries + 1)); rc="$(probe "$1" "$url")"
      [ "$rc" -eq 0 ] && break
      sleep 2
    done
    echo "    $1 -> ${url}: curl exit ${rc} after ${tries} tries"
    [ "$rc" -eq 0 ] || fail "$1 -> ${url}: curl exit ${rc}"
  done
}
step A1 "tenant-a reaches its own web by name and ClusterIP"
same_ns tenant-a "$NAME_A" "$IP_A"
pass "both exit 0"

step A1b "tenant-b reaches its own web by name and ClusterIP"
same_ns tenant-b "$NAME_B" "$IP_B"
pass "both exit 0"

# --- A2, A2b -----------------------------------------------------------------
cross_ns() { # <from-ns> <ip-url> <name-url>
  local url rc
  for url in "$2" "$3"; do
    rc="$(probe "$1" "$url")"
    echo "    $1 -> ${url}: curl exit ${rc} (one try)"
    [ "$rc" -eq 28 ] || fail "$1 -> ${url}: curl exit ${rc}, expected 28"
  done
}
step A2 "tenant-a -> web in tenant-b fails (ClusterIP and name, exit 28)"
cross_ns tenant-a "$IP_B" "$NAME_B"
pass "both exit 28"

step A2b "tenant-b -> web in tenant-a fails (ClusterIP and name, exit 28)"
cross_ns tenant-b "$IP_A" "$NAME_A"
pass "both exit 28"

# --- A2c ---------------------------------------------------------------------
# A2 and A2b pass on the target's ingress deny alone. Here the target has no
# NetworkPolicy, so a refusal can only come from the egress deny of the
# tenant's own namespace.
step A2c "tenant egress is denied: tenant-a and tenant-b -> web in isolation-control (no NetworkPolicy there) fail with exit 28"
nps="$(kc -n isolation-control get networkpolicy -o name)"
echo "    networkpolicies in isolation-control: ${nps:-<none>}"
[ -z "$nps" ] || fail "isolation-control has a NetworkPolicy: ${nps}"
tries=0; rc=1
while [ "$tries" -lt 15 ]; do
  tries=$((tries + 1)); rc="$(probe isolation-control "$IP_C")"
  [ "$rc" -eq 0 ] && break
  sleep 2
done
echo "    control: isolation-control -> ${IP_C}: curl exit ${rc} after ${tries} tries"
[ "$rc" -eq 0 ] || fail "control: web in isolation-control not reachable from its own namespace: curl exit ${rc}"
cross_ns tenant-a "$IP_C" "$NAME_C"
cross_ns tenant-b "$IP_C" "$NAME_C"
pass "control exit 0; all four tenant curls exit 28"

# --- A3a ---------------------------------------------------------------------
step A3a "LimitRange in tenant-a carries defaultRequest only"
lrs="$(kc -n tenant-a get limitrange -o name)"
echo "    limitranges: ${lrs}"
[ "$lrs" = "limitrange/tenant-defaults" ] || fail "expected exactly limitrange/tenant-defaults, got '${lrs}'"
jp() { kc -n tenant-a get limitrange tenant-defaults -o jsonpath="$1"; }
v_type="$(jp '{.spec.limits[0].type}')"
v_cpu="$(jp '{.spec.limits[0].defaultRequest.cpu}')"
v_mem="$(jp '{.spec.limits[0].defaultRequest.memory}')"
v_def="$(jp '{.spec.limits[*].default}')"
v_max="$(jp '{.spec.limits[*].max}')"
v_min="$(jp '{.spec.limits[*].min}')"
v_items="$(jp '{range .spec.limits[*]}x{end}')"
echo "    type='${v_type}' defaultRequest.cpu='${v_cpu}' defaultRequest.memory='${v_mem}'"
echo "    default='${v_def}' max='${v_max}' min='${v_min}' items='${v_items}'"
[ "$v_type" = "Container" ] || fail "type '${v_type}'"
[ "$v_cpu" = "50m" ] || fail "defaultRequest.cpu '${v_cpu}'"
[ "$v_mem" = "64Mi" ] || fail "defaultRequest.memory '${v_mem}'"
[ -z "$v_def" ] || fail "default is set: ${v_def}"
[ -z "$v_max" ] || fail "max is set: ${v_max}"
[ -z "$v_min" ] || fail "min is set: ${v_min}"
[ "$v_items" = "x" ] || fail "expected one item, got '${v_items}'"
pass "Container, defaultRequest 50m/64Mi, no default/max/min, one item"

# --- A3, A3b -----------------------------------------------------------------
step A3 "Pod without resources is rejected by require-limits in tenant-a"
create_pod a3-no-limits tenant-a nores
[ "$RC" -ne 0 ] || fail "admitted"
contains "$OUT" "require-limits:" || fail "message lacks 'require-limits:'"
if contains "$OUT" "exceeded quota"; then fail "message contains 'exceeded quota'"; fi
if kc -n tenant-a get pod a3-no-limits >/dev/null 2>&1; then fail "pod a3-no-limits exists"; fi
pass "exit ${RC}; message: ${OUT}"

step A3b "the same Pod with the small resources is admitted in tenant-a"
create_pod a3b-with-limits tenant-a small
[ "$RC" -eq 0 ] || fail "rejected"
kc -n tenant-a delete pod a3b-with-limits --wait=true
pass "admitted, then deleted"

# --- A4 ----------------------------------------------------------------------
step A4 "Pod with cpu request 600m is rejected by the quota in tenant-a"
create_pod a4-over-cpu tenant-a cpu600
[ "$RC" -ne 0 ] || fail "admitted"
contains "$OUT" "exceeded quota" || fail "message lacks 'exceeded quota'"
contains "$OUT" "requests.cpu" || fail "message lacks 'requests.cpu'"
pass "exit ${RC}; message: ${OUT}"

# --- A5 ----------------------------------------------------------------------
step A5 "tenant-b at its cpu quota does not stop tenant-a"
create_pod a5-fill-1 tenant-b cpu200
[ "$RC" -eq 0 ] || fail "filler a5-fill-1 rejected"
create_pod a5-fill-2 tenant-b cpu200
[ "$RC" -eq 0 ] || fail "filler a5-fill-2 rejected"
create_pod a5-extra tenant-b small
[ "$RC" -ne 0 ] || fail "a5-extra admitted: tenant-b is not saturated"
contains "$OUT" "exceeded quota" || fail "a5-extra message lacks 'exceeded quota'"
contains "$OUT" "requests.cpu" || fail "a5-extra message lacks 'requests.cpu'"
A5_MSG="$OUT"
create_pod a5-tenant-a tenant-a small
[ "$RC" -eq 0 ] || fail "a5-tenant-a rejected"
echo "    tenant-b quota: $(kc -n tenant-b get resourcequota tenant-quota -o jsonpath='{.status.used}')"
pass "fillers admitted; a5-extra rejected (${A5_MSG}); a5-tenant-a admitted"

# --- A6a, A6b, A6 ------------------------------------------------------------
step A6a "privileged spec is admitted in isolation-control (object validation accepts it)"
create_pod a6-privileged isolation-control privileged
[ "$RC" -eq 0 ] || fail "rejected"
kc -n isolation-control delete pod a6-privileged --wait=true
pass "admitted, then deleted"

step A6b "compliant Pod is admitted in tenant-a"
create_pod a6b-compliant tenant-a small
[ "$RC" -eq 0 ] || fail "rejected"
pass "admitted"

step A6 "privileged Pod is rejected by Pod Security in tenant-a"
create_pod a6-privileged tenant-a privileged
[ "$RC" -ne 0 ] || fail "admitted"
contains "$OUT" "PodSecurity" || fail "message lacks 'PodSecurity'"
if contains "$OUT" "require-limits:"; then fail "message contains 'require-limits:'"; fi
if contains "$OUT" "exceeded quota"; then fail "message contains 'exceeded quota'"; fi
pass "exit ${RC}; message: ${OUT}"

# --- Teardown ----------------------------------------------------------------
step TEARDOWN "delete the three namespaces (Kyverno stays installed)"
kc delete namespace "${NAMESPACES[@]}" --ignore-not-found --wait=true --timeout=300s
pass "deleted"

echo "All isolation checks passed (P1-P6, W1, W2, A0-A6)."
