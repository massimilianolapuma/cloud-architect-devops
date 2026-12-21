#!/usr/bin/env bash
# Proof of the identity-routing design ("Planned runnable piece"): a tenant's token opens that
# tenant's host only, checked by a ForwardAuth validator behind Traefik Proxy and again by the
# service. Expects what up.sh installed.
#
# Order: preflight PF1-PF10 (without the NetworkPolicies), W1, A0, A0b, NetworkPolicies, W2,
# restart of the services, W3, A1-A9, A12, A13c, A13-A16, A10, OB2, A11, OB1, OB4, A17 + OB3.
# Prints PASS/FAIL per id with the observed status and x-refused-by.
# Exit: 0 every assertion passed, 1 the first failed assertion, 2 a setup error.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=lib.sh
. "${HERE}/lib.sh"

HOST_A="${TENANT_A}.${BASE_DOMAIN}"
HOST_B="${TENANT_B}.${BASE_DOMAIN}"
NS_A="tenant-${TENANT_A}"
NS_B="tenant-${TENANT_B}"
CONTROL="identity-control"
EDGE_URL="http://traefik.edge.svc.cluster.local.:80/"
VALIDATOR_URL="http://validator.edge.svc.cluster.local.:8080"
PASSED=0
VALIDATOR_SCALED=0
STARTED=$SECONDS

piece_cleanup() {
  if [ "$VALIDATOR_SCALED" -eq 1 ]; then kc -n edge scale deployment/validator --replicas=1 >/dev/null 2>&1; fi
}

pass() { PASSED=$((PASSED + 1)); echo "PASS ${STAGE}: $*"; }
assertion() { STAGE="$1"; }
preflight() { STAGE="$1"; echo; echo "==> $1: $2"; }

# --- Requests ------------------------------------------------------------------
# http <namespace of the client Pod> <url> [curl config line...]
# Sets RC (curl's exit code), STATUS, REFUSED (x-refused-by or "none"), HEADERS, BODY, TIME.
# The request, token included, goes to curl on standard input: an argument of kubectl exec
# would be written to the API server's audit log.
http() {
  local ns="$1" url="$2" raw line limit='max-time = 15'; shift 2
  RC=0; STATUS=000; REFUSED=none; HEADERS=""; BODY=""; TIME=""
  case "$*" in *max-time*) limit="" ;; esac
  raw="$({ printf 'url = "%s"\nsilent\ninclude\nconnect-timeout = 5\nwrite-out = "\\n%%{time_total}"\n' "$url"
    printf '%s\n' "$limit" "$@"
  } | kc -n "$ns" exec -i client -- curl -q -K - 2>"${WORK}/http.err")" || RC=$?
  raw="$(printf '%s' "$raw" | tr -d '\r')"
  TIME="$(printf '%s' "$raw" | tail -n 1)"
  if [ "$RC" -ne 0 ]; then
    grep -q "exit code ${RC}\$" "${WORK}/http.err" || setup_fail "kubectl exec in ${ns}: $(cat "${WORK}/http.err")"
    return 0
  fi
  STATUS="$(printf '%s\n' "$raw" | sed -n '1s/^HTTP[^ ]* \([0-9]*\).*/\1/p')"
  HEADERS="$(printf '%s\n' "$raw" | sed '/^$/q')"
  BODY="$(printf '%s\n' "$raw" | sed '1,/^$/d' | sed '$d')"
  line="$(printf '%s\n' "$HEADERS" | sed -n 's/^[Xx]-[Rr]efused-[Bb]y: *//p' | paste -sd, -)"
  REFUSED="${line:-none}"
}
auth() { if [ "$1" != "-" ]; then printf 'header = "Authorization: Bearer %s"' "$1"; fi; }

# edge <host> <token or -> [curl config line...]: through Traefik, from identity-control.
edge() { local h="$1" t="$2"; shift 2; http "$CONTROL" "$EDGE_URL" "header = \"Host: ${h}\"" "$(auth "$t")" "$@"; }
# direct <namespace of the client> <tenant> <token or ->: the tenant's Service, no gateway.
direct() { http "$1" "http://web.tenant-$2.svc.cluster.local.:8080/" "$(auth "$3")" "max-time = 5"; }

seen() { if [ "$RC" -ne 0 ]; then echo "curl exit ${RC}"; else echo "${STATUS}, x-refused-by: ${REFUSED}"; fi; }
want() { # want <status> <refused-by> <what the request was>
  [ "$RC" -eq 0 ] && [ "$STATUS" = "$1" ] && [ "$REFUSED" = "$2" ] \
    || fail "$3: expected $1, x-refused-by: $2; saw $(seen)"
}
want_timeout() { [ "$RC" -eq 28 ] || fail "$1: expected curl exit 28; saw $(seen)"; }
body() { printf '%s' "$BODY" | jq -r "$1"; }

# --- Tokens --------------------------------------------------------------------
claims() { # claims <token>: the payload, as JSON
  local p; p="$(printf '%s' "$1" | cut -d. -f2 | tr '_-' '/+')"
  while [ $(( ${#p} % 4 )) -ne 0 ]; do p="${p}="; done
  printf '%s' "$p" | base64 -d
}
claim() { claims "$1" | jq -r "$2"; }
password() { kc -n keycloak get secret identity-passwords -o "jsonpath={.data.$1}" | base64 -d; }
# token <realm> <form...>: sets TOKEN, or leaves it empty and STATUS/BODY tell why.
token() {
  local realm="$1" form; shift
  form="$(printf '%s&' "$@")"
  http "$CONTROL" "${KC_URL}/realms/${realm}/protocol/openid-connect/token" "data = \"${form%&}\""
  TOKEN="$(printf '%s' "$BODY" | jq -r '.access_token // empty' 2>/dev/null || true)"
}
user_token() { # user_token <realm> <user> <password> [extra form field]
  token "$1" grant_type=password client_id=cad-test "username=$2" "password=$3" "${4:-scope=openid}"
}
need_token() { [ -n "$TOKEN" ] || setup_fail "no token for $1: HTTP ${STATUS} $(printf '%s' "$BODY" | jq -c '{error,error_description}' 2>/dev/null)"; }
json_line() { local s="${1//\\/\\\\}"; printf 'data = "%s"' "${s//\"/\\\"}"; }
# admin <method> <path under /admin/realms/> [json]
admin() {
  local lines=("request = \"$1\"" "$(auth "$ADMIN_TOKEN")")
  if [ $# -gt 2 ]; then lines+=('header = "Content-Type: application/json"' "$(json_line "$3")"); fi
  http "$CONTROL" "${KC_URL}/admin/realms/$2" "${lines[@]}"
}
admin_ok() { case "$STATUS" in 2??) ;; *) setup_fail "Keycloak admin, $1: HTTP ${STATUS} ${BODY}" ;; esac; }

# --- Preflight -------------------------------------------------------------------
preflight PF1 "machine cad is the running one"
require_machine
guard_namespaces

preflight PF2 "the node answers, Kubernetes ${KUBERNETES_VERSION}, Calico Ready"
v="$(kc get nodes -o jsonpath='{.items[0].status.nodeInfo.kubeletVersion}')" || setup_fail "cluster cad does not answer: run up.sh"
[ "$v" = "$KUBERNETES_VERSION" ] || setup_fail "the node runs ${v}"
kc -n kube-system wait --for=condition=Ready pod -l k8s-app=calico-node --timeout=120s
for ns in $ID_NAMESPACES; do kc get namespace "$ns" >/dev/null 2>&1 || setup_fail "namespace ${ns} is missing: run up.sh"; done

preflight PF3 "Gateway API CRDs Standard ${GATEWAY_API_VERSION}, Traefik ${TRAEFIK_VERSION}, GatewayClass"
crds="$(kc get crd -o json | jq -r '.items[] | select(.spec.group | test("^gateway\\.networking\\.(x-)?k8s\\.io$"))
  | "\(.metadata.name) \(.metadata.annotations["gateway.networking.k8s.io/channel"]) \(.metadata.annotations["gateway.networking.k8s.io/bundle-version"])"')"
[ -n "$crds" ] || setup_fail "no Gateway API CRD"
wrong="$(printf '%s\n' "$crds" | grep -v " standard ${GATEWAY_API_VERSION}\$" || true)"
[ -z "$wrong" ] || setup_fail "not Standard ${GATEWAY_API_VERSION}: ${wrong}"
echo "$(printf '%s\n' "$crds" | wc -l | tr -d ' ') Gateway API CRDs, all standard ${GATEWAY_API_VERSION}"
kc get crd middlewares.traefik.io -o name
kc -n edge rollout status deployment/traefik --timeout=120s
image="$(kc -n edge get deployment traefik -o jsonpath='{.spec.template.spec.containers[0].image}')"
[ "${image##*:}" = "$TRAEFIK_VERSION" ] || setup_fail "Traefik's image is ${image}"
echo "Traefik ${image}, chart $(hc -n edge list -o json | jq -r '.[] | select(.name == "traefik") | .chart')"
kc wait --for=condition=Accepted gatewayclass/traefik --timeout=60s

step "reset: no NetworkPolicy in the tenants, the limits as written, the validator up"
for ns in "$NS_A" "$NS_B"; do kc -n "$ns" delete networkpolicy --all; done
apply_tenants >/dev/null
kc -n edge scale deployment/validator --replicas=1

preflight PF8 "Traefik's Pods: one namespace, one label set; the port of its entry point web"
pods="$(kc get pods -A -l app.kubernetes.io/name=traefik -o json)"
sel="$(printf '%s' "$pods" | jq -r '[.items[] | "\(.metadata.namespace) \(.metadata.labels["app.kubernetes.io/name"]) \(.metadata.labels["app.kubernetes.io/instance"])"] | unique | .[]')"
[ "$(printf '%s\n' "$sel" | grep -c .)" -eq 1 ] || setup_fail "Traefik's Pods are not one namespace and one label set: ${sel}"
read -r T_NS T_NAME T_INSTANCE <<<"$sel"
WEB_PORT="$(printf '%s' "$pods" | jq -r '.items[0].spec.containers[0].ports[] | select(.name == "web") | .containerPort')"
echo "namespace ${T_NS}; app.kubernetes.io/name=${T_NAME}, app.kubernetes.io/instance=${T_INSTANCE}; entry point web on ${WEB_PORT}"
[ "$(kc -n edge get gateway tenants -o jsonpath='{.spec.listeners[0].port}')" = "$WEB_PORT" ] || setup_fail "the Gateway's listener is not on ${WEB_PORT}"

preflight PF9 "a key pair for the run, its public half in validator-local, four minted tokens"
node "${HERE}/fixtures/mint.mjs" "$WORK" "$TENANT_A"
kc -n edge create configmap validator-local-keys --from-file="jwks.json=${WORK}/jwks.json" --dry-run=client -o yaml | kc apply -f -
render "${HERE}/gateway/validator-local.yaml" "KEYS_HASH=$(shasum -a 256 "${WORK}/jwks.json" | cut -c1-16)" | kc apply -f -
kc -n edge rollout status deployment/validator-local --timeout=120s
L_OK="$(cat "${WORK}/L_ok")"; L_EXPIRED="$(cat "${WORK}/L_expired")"; L_AUD="$(cat "${WORK}/L_aud")"; L_ISS="$(cat "${WORK}/L_iss")"
for pair in "L_expired exp" "L_aud aud" "L_iss iss"; do
  read -r name only <<<"$pair"
  diff="$(jq -rn --argjson a "$(claims "$L_OK")" --argjson b "$(claims "$(cat "${WORK}/${name}")")" '[$a | keys[] | select($a[.] != $b[.])] | join(",")')"
  [ "$diff" = "$only" ] || setup_fail "${name} differs from L_ok in: ${diff}"
  echo "${name} differs from L_ok in ${diff} only: $(claims "$(cat "${WORK}/${name}")" | jq -c '{iss,aud,exp}')"
done

preflight PF4 "the Gateway is programmed; every HTTPRoute accepted, its references resolved"
kc -n edge wait --for=condition=Programmed gateway/tenants --timeout=90s
routes_ok() {
  kc get httproute -A -o json | jq -e --arg ns " ${ID_NAMESPACES} " '[.items[] | select(.metadata.namespace as $n | $ns | contains(" \($n) "))]
    | length == 5 and all(.[]; (.status.parents // []) | length > 0 and all(.[]; [.conditions[] | select((.type == "Accepted" or .type == "ResolvedRefs") and .status == "True")] | length == 2))'
}
wait_for 30 2 "five HTTPRoutes accepted and resolved" routes_ok
kc -n edge rollout status deployment/validator --timeout=120s
for ns in "$NS_A" "$NS_B"; do kc -n "$ns" rollout status deployment/web --timeout=120s; done
kc -n "$CONTROL" rollout status deployment/echo --timeout=120s
for ns in "$CONTROL" "$NS_A" "$NS_B"; do kc -n "$ns" wait --for=condition=Ready pod/client --timeout=120s; done

preflight PF5 "realm cad: discovery, issuer, keys, seen from inside the cluster"
http "$CONTROL" "${KC_URL}/realms/cad/.well-known/openid-configuration"
[ "$STATUS" = 200 ] || setup_fail "discovery: $(seen)"
[ "$(body .issuer)" = "$ISSUER" ] || setup_fail "the issuer is $(body .issuer), the validator has ${ISSUER}"
http "$CONTROL" "${KC_URL}/realms/cad/protocol/openid-connect/certs"
[ "$STATUS" = 200 ] && [ "$(body '.keys | length')" -ge 1 ] || setup_fail "key set: $(seen)"
echo "issuer ${ISSUER}; keys: $(body '[.keys[] | "\(.alg)/\(.use)"] | join(", ")')"

preflight PF6 "five tokens from Keycloak"
ALICE_PASSWORD="$(password ALICE_PASSWORD)"
user_token cad alice "$ALICE_PASSWORD"; need_token alice; T_ACME="$TOKEN"
user_token cad bob "$(password BOB_PASSWORD)"; need_token bob; T_GLOBEX="$TOKEN"
user_token cad carol "$(password CAROL_PASSWORD)"; need_token carol; T_NONE="$TOKEN"
token cad grant_type=client_credentials "client_id=${TENANT_A}-batch" "client_secret=$(password BATCH_SECRET)"; need_token "${TENANT_A}-batch"; T_BATCH="$TOKEN"
user_token other mallory "$(password MALLORY_PASSWORD)"; need_token mallory; T_OTHER="$TOKEN"
check_token() { # check_token <name> <token> <issuer> <tenant>
  claims "$2" | jq -e --arg i "$3" --arg t "$4" '.iss == $i and ([.aud] | flatten | index("cad-api") != null) and .exp > now and (.tenant // "absent") == $t' >/dev/null \
    || setup_fail "$1 is not as expected: $(claims "$2" | jq -c '{iss,aud,exp,tenant}')"
  echo "$1: $(claims "$2" | jq -c '{iss,aud,tenant,lifetime:(.exp-.iat)}')"
}
check_token T_acme "$T_ACME" "$ISSUER" "$TENANT_A"
check_token T_globex "$T_GLOBEX" "$ISSUER" "$TENANT_B"
check_token T_none "$T_NONE" "$ISSUER" absent
check_token T_batch "$T_BATCH" "$ISSUER" "$TENANT_A"
check_token T_other "$T_OTHER" "${ISSUER%/cad}/other" "$TENANT_A"
sig="${T_ACME##*.}"; c=A; [ "${sig:0:1}" != A ] || c=B
T_BAD="${T_ACME%.*}.${c}${sig:1}"
[ "$(claims "$T_BAD")" = "$(claims "$T_ACME")" ] && [ "$T_BAD" != "$T_ACME" ] || setup_fail "T_bad is not T_acme with another signature"
echo "T_bad: T_acme with the first character of its signature changed"

preflight PF7 "each service answers 200 to its own tenant's token inside its namespace"
direct "$NS_A" "$TENANT_A" "$T_ACME"; [ "$STATUS" = 200 ] || setup_fail "web in ${NS_A}: $(seen)"
direct "$NS_B" "$TENANT_B" "$T_GLOBEX"; [ "$STATUS" = 200 ] || setup_fail "web in ${NS_B}: $(seen)"
echo "200 and 200"

preflight PF10 "the validator, called directly, before Traefik is on the path"
http "$CONTROL" "${VALIDATOR_URL}/verify" "$(auth "$T_ACME")" "header = \"X-Forwarded-Host: ${HOST_A}\""
xt="$(printf '%s\n' "$HEADERS" | sed -n 's/^[Xx]-[Tt]enant-[Ii]d: *//p')"
[ "$STATUS" = 200 ] && [ "$xt" = "$TENANT_A" ] || setup_fail "with T_acme: $(seen), X-Tenant-Id: ${xt}"
http "$CONTROL" "${VALIDATOR_URL}/verify" "header = \"X-Forwarded-Host: ${HOST_A}\""
[ "$STATUS" = 401 ] || setup_fail "with no token: $(seen)"
echo "200 with X-Tenant-Id: ${xt}; 401 with no token"
guard_pods

STAGE=W1; step "W1: Traefik has loaded the routes and their middlewares"
edge_ready() { edge "$HOST_A" "$T_ACME"; [ "$STATUS" = 200 ] || return 1; edge "$HOST_A" -; [ "$STATUS" = 401 ]; }
wait_for 30 2 "200 with a token and 401 without on ${HOST_A}" edge_ready

# --- Assertions --------------------------------------------------------------------
step "controls before the NetworkPolicies"
assertion A0
direct "$CONTROL" "$TENANT_A" "$T_ACME"; want 200 none "direct call from ${CONTROL}"
pass "before the policies, ${CONTROL} reaches web in ${NS_A} directly: $(seen)"
assertion A0b
echo_direct() { http "$1" "http://echo.${CONTROL}.svc.cluster.local.:8080/" "max-time = 5"; }
echo_direct "$NS_A"; want 200 none "direct call to echo"
pass "before the policies, ${NS_A} reaches echo in ${CONTROL} directly: $(seen)"

STAGE=policies; step "NetworkPolicies: the baseline of ADR 0004 and the two rules of D12"
for id in "$TENANT_A" "$TENANT_B"; do
  render "${HERE}/tenants/networkpolicy.yaml" "ID=${id}" "TRAEFIK_NAMESPACE=${T_NS}" "TRAEFIK_NAME=${T_NAME}" "TRAEFIK_INSTANCE=${T_INSTANCE}" | kc apply -f -
done
STAGE=W2
blocked() { direct "$CONTROL" "$TENANT_A" "$T_ACME"; [ "$RC" -eq 28 ]; }
wait_for 15 2 "W2: the direct call from ${CONTROL} to ${NS_A} times out" blocked
STAGE=W3
for ns in "$NS_A" "$NS_B"; do kc -n "$ns" rollout restart deployment/web; done
for ns in "$NS_A" "$NS_B"; do kc -n "$ns" rollout status deployment/web --timeout=60s; done
web_ready() { edge "$HOST_A" "$T_ACME"; [ "$STATUS" = 200 ] || return 1; edge "$HOST_B" "$T_GLOBEX"; [ "$STATUS" = 200 ]; }
wait_for 30 2 "W3: both services Ready again, their keys fetched under the policies" web_ready

step "assertions"
assertion A1
edge "$HOST_A" "$T_ACME"; want 200 none "T_acme on ${HOST_A}"
[ "$(body .tenant)" = "$TENANT_A" ] && [ "$(body .xTenantId)" = "$TENANT_A" ] || fail "body: ${BODY}"
pass "T_acme on ${HOST_A}: $(seen); the service read tenant=$(body .tenant) from the token and received X-Tenant-Id: $(body .xTenantId)"
assertion A1b
edge "$HOST_B" "$T_GLOBEX"; want 200 none "T_globex on ${HOST_B}"; pass "T_globex on ${HOST_B}: $(seen)"
assertion A1c
edge "$HOST_A" "$T_BATCH"; want 200 none "T_batch on ${HOST_A}"; pass "T_batch (machine client) on ${HOST_A}: $(seen)"
assertion A2
edge "$HOST_B" "$T_ACME"; want 403 validator "T_acme on ${HOST_B}"; pass "T_acme on ${HOST_B}: $(seen)"
assertion A2b
edge "$HOST_A" "$T_GLOBEX"; want 403 validator "T_globex on ${HOST_A}"; pass "T_globex on ${HOST_A}: $(seen)"
assertion A2c
edge "$HOST_B" "$T_BATCH"; want 403 validator "T_batch on ${HOST_B}"; pass "T_batch on ${HOST_B}: $(seen)"
assertion A3
edge "$HOST_A" -; want 401 validator "no token on ${HOST_A}"; pass "no token on ${HOST_A}: $(seen)"
assertion A4c
edge "probe.${BASE_DOMAIN}" "$T_NONE"; want 200 none "T_none on probe"; pass "T_none on probe.${BASE_DOMAIN}, token check only: $(seen)"
assertion A4d
edge "probe.${BASE_DOMAIN}" -; want 401 validator "no token on probe"; pass "no token on probe.${BASE_DOMAIN}: $(seen)"
assertion A4
edge "$HOST_A" "$T_NONE"; want 403 validator "T_none on ${HOST_A}"; pass "T_none (no tenant claim) on ${HOST_A}: $(seen)"
assertion A5
edge "$HOST_A" "$T_OTHER"; want 401 validator "T_other on ${HOST_A}"; pass "T_other (tenant=${TENANT_A}, signed by realm other) on ${HOST_A}: $(seen)"
assertion A6
edge "open.${BASE_DOMAIN}" "$T_ACME"; want 200 none "T_acme on open"; a="$(seen)"
[ "$(body .xTenantId)" = null ] || fail "X-Tenant-Id on a route with no validator: ${BODY}"
edge "open.${BASE_DOMAIN}" "$T_GLOBEX"; want 403 service "T_globex on open"; b="$(seen)"
edge "open.${BASE_DOMAIN}" -; want 401 service "no token on open"
pass "route with no filter: T_acme ${a}; T_globex ${b}; no token $(seen)"
assertion A7
edge "$HOST_A" "$T_ACME" "header = \"X-Tenant-Id: ${TENANT_B}\""; want 200 none "forged X-Tenant-Id"
[ "$(body .xTenantId)" = "$TENANT_A" ] || fail "the service received X-Tenant-Id: $(body .xTenantId)"
a="$(seen), the service received X-Tenant-Id: $(body .xTenantId)"
edge "$HOST_B" "$T_ACME" "header = \"X-Forwarded-Host: ${HOST_A}\""; want 403 validator "forged X-Forwarded-Host"
pass "(i) client-sent X-Tenant-Id: ${TENANT_B} on ${HOST_A}: ${a}; (ii) client-sent X-Forwarded-Host: ${HOST_A} on ${HOST_B}: $(seen)"
assertion A8
direct "$NS_A" "$TENANT_A" "$T_ACME"; want 200 none "T_acme, direct"; a="$(seen)"
direct "$NS_A" "$TENANT_A" "$T_GLOBEX"; want 403 service "T_globex, direct"; b="$(seen)"
direct "$NS_A" "$TENANT_A" -; want 401 service "no token, direct"; c="$(seen)"
direct "$NS_A" "$TENANT_A" "$T_NONE"; want 403 service "T_none, direct"
pass "directly inside ${NS_A}: T_acme ${a}; T_globex ${b}; no token ${c}; T_none $(seen)"
assertion A9
ip="$(kc -n "$NS_A" get service web -o jsonpath='{.spec.clusterIP}')"
http "$CONTROL" "http://${ip}:8080/" "$(auth "$T_ACME")" "max-time = 5"; want_timeout "direct call by ClusterIP"
pass "T_acme from ${CONTROL} directly to web in ${NS_A} by ClusterIP: $(seen)"
assertion A12
http "$NS_A" "${KC_URL}/realms/cad/protocol/openid-connect/certs" "max-time = 5"; want 200 none "key set from ${NS_A}"; a="$(seen)"
echo_direct "$NS_A"; want_timeout "echo from ${NS_A}"
pass "from ${NS_A}: Keycloak's key set ${a}; echo in ${CONTROL}: $(seen)"
assertion A13c
edge "forged.${BASE_DOMAIN}" "$L_OK"; want 200 none "L_ok on forged"; pass "L_ok on forged.${BASE_DOMAIN}: $(seen)"
assertion A13
edge "forged.${BASE_DOMAIN}" "$L_EXPIRED"; want 401 validator "L_expired"; pass "L_expired: $(seen)"
assertion A14
edge "forged.${BASE_DOMAIN}" "$L_AUD"; want 401 validator "L_aud"; pass "L_aud (audience other-api): $(seen)"
assertion A15
edge "forged.${BASE_DOMAIN}" "$L_ISS"; want 401 validator "L_iss"; pass "L_iss (issuer https://other.test): $(seen)"
assertion A16
edge "$HOST_A" "$T_BAD"; want 401 validator "T_bad"; pass "T_bad (broken signature) on ${HOST_A}: $(seen)"

assertion A10
limit() { # limit <average> <period> <burst>, in both tenants
  local ns
  for ns in "$NS_A" "$NS_B"; do
    kc -n "$ns" patch middleware.traefik.io tenant-limit --type=merge \
      -p "{\"spec\":{\"rateLimit\":{\"average\":$1,\"period\":\"$2\",\"burst\":$3}}}" >/dev/null
  done
  sleep 10 # Traefik reloads; a probe here would use up the bucket under test
}
limit 3 1m 3
first=""; admitted=0; limited=0; t0=$SECONDS; retry=""
for i in $(seq 1 20); do
  edge "$HOST_A" "$T_ACME"
  [ -n "$first" ] || first="$(seen)"
  case "$STATUS" in
    200) admitted=$((admitted + 1)) ;;
    429) want 429 none "request ${i}"; limited=$((limited + 1)); [ -n "$retry" ] || retry="$(printf '%s\n' "$HEADERS" | grep -i '^\(retry-after\|x-retry-in\):' | paste -sd' ' -)" ;;
    *) fail "request ${i} of the burst: $(seen)" ;;
  esac
done
burst_time=$((SECONDS - t0))
[ "$first" = "200, x-refused-by: none" ] || fail "the first request of the burst: ${first}"
[ "$limited" -ge 1 ] || fail "20 requests in ${burst_time} s, none limited"
STAGE=OB2; edge "$HOST_A" -; ob2="$(seen)"
STAGE=A10
edge "$HOST_B" "$T_GLOBEX"; want 200 none "T_globex during ${TENANT_A}'s limit"
pass "limit 3 per minute, burst 3; 20 requests of T_acme in ${burst_time} s: first ${first}; ${admitted} admitted, ${limited} got 429, x-refused-by: none (${retry}); T_globex on ${HOST_B}: $(seen)"
echo "OB2 (recorded): no token on ${HOST_A} straight after the burst: ${ob2}"
limit 1000 1s 1000

assertion A11
ADMIN_USER="$(kc -n keycloak get secret keycloak-initial-admin -o jsonpath='{.data.username}' | base64 -d)"
ADMIN_PASSWORD="$(kc -n keycloak get secret keycloak-initial-admin -o jsonpath='{.data.password}' | base64 -d)"
token master grant_type=password client_id=admin-cli "username=${ADMIN_USER}" "password=${ADMIN_PASSWORD}"; need_token "the administrator"; ADMIN_TOKEN="$TOKEN"
account() { http "$CONTROL" "${KC_URL}/realms/cad/account/" "$(auth "$ALICE_TOKEN")" 'header = "Accept: application/json"' "$@"; }
save_account() { account 'request = "POST"' 'header = "Content-Type: application/json"' "$(json_line "$1")"; }
user_token cad alice "$ALICE_PASSWORD"; need_token alice; ALICE_TOKEN="$TOKEN"
account; [ "$STATUS" = 200 ] || setup_fail "alice cannot read her account: HTTP ${STATUS} ${BODY}"
profile="$(printf '%s' "$BODY" | jq -c '{username,email,firstName,lastName,attributes:(.attributes // {})}')"
# Control: this interface does change what a user may change.
save_account "$(printf '%s' "$profile" | jq -c '.firstName = "Alicia"')"; control_status="$STATUS"
account; [ "$(body .firstName)" = Alicia ] || setup_fail "control: alice cannot change her first name (HTTP ${control_status}), so the attempt on tenant shows nothing"
save_account "$(printf '%s' "$profile" | jq -c --arg t "$TENANT_B" '.attributes.tenant = [$t]')"; attempt="HTTP ${STATUS} $(printf '%s' "$BODY" | head -c 200)"
user_token cad alice "$ALICE_PASSWORD"; need_token alice
[ "$(claim "$TOKEN" .tenant)" = "$TENANT_A" ] || fail "alice set her own tenant: the new token says $(claim "$TOKEN" .tenant)"
after="$(claim "$TOKEN" .tenant)"
save_account "$profile"
# Control: an administrator's change does reach the next token.
P="$(openssl rand -hex 16)"
admin GET "cad/users?username=throwaway&exact=true"; old="$(body '.[0].id // empty')"
[ -z "$old" ] || { admin DELETE "cad/users/${old}"; admin_ok "delete the old throwaway user"; }
new="$(jq -cn --arg t "$TENANT_A" --arg p "$P" '{username:"throwaway",enabled:true,email:"throwaway@cad.test",emailVerified:true,firstName:"Throw",lastName:"Away",attributes:{tenant:[$t]},credentials:[{type:"password",value:$p,temporary:false}]}')"
admin POST cad/users "$new"; admin_ok "create the throwaway user"
admin GET "cad/users?username=throwaway&exact=true"; admin_ok "find the throwaway user"; uid="$(body '.[0].id')"
user_token cad throwaway "$P"; need_token throwaway; t1="$(claim "$TOKEN" .tenant)"
admin GET "cad/users/${uid}"; admin_ok "read the throwaway user"
admin PUT "cad/users/${uid}" "$(printf '%s' "$BODY" | jq -c --arg t "$TENANT_B" '.attributes.tenant = [$t]')"; admin_ok "change the attribute"
user_token cad throwaway "$P"; need_token throwaway; t2="$(claim "$TOKEN" .tenant)"
admin DELETE "cad/users/${uid}"; admin_ok "delete the throwaway user"
[ "$t1" = "$TENANT_A" ] && [ "$t2" = "$TENANT_B" ] || fail "control: the administrator's change gave ${t1} then ${t2}"
pass "alice posts tenant=${TENANT_B} to the account interface: ${attempt}; her new token says tenant=${after} (control: the same interface changed her first name, HTTP ${control_status}); an administrator's change on a throwaway user: ${t1}, then ${t2}"

# --- Observations: recorded, never a failure -----------------------------------------
step "OB1 (recorded): the organization claim of a member of organization ${TENANT_A}"
STAGE=OB1
observe_organization() {
  local alice org
  admin PUT cad '{"organizationsEnabled":true}'; echo "enable organizations: HTTP ${STATUS}"
  admin GET "cad/users?username=alice&exact=true"; alice="$(body '.[0].id // empty')"
  admin POST cad/organizations "$(jq -cn --arg t "$TENANT_A" '{name:$t,alias:$t,enabled:true,domains:[{name:($t + ".test"),verified:true}]}')"; echo "create the organization: HTTP ${STATUS}"
  admin GET "cad/organizations?search=${TENANT_A}"; org="$(body '.[0].id // empty')"
  admin POST "cad/organizations/${org}/members" "$alice"; echo "add alice: HTTP ${STATUS}"
  user_token cad alice "$ALICE_PASSWORD" "scope=openid organization"
  if [ -n "$TOKEN" ]; then echo "OB1: scope=organization: $(claims "$TOKEN" | jq -c '{organization,tenant,scope}')"
  else echo "OB1: no token: HTTP ${STATUS} ${BODY}"; fi
  user_token cad alice "$ALICE_PASSWORD"
  if [ -n "$TOKEN" ]; then echo "OB1: without the scope: $(claims "$TOKEN" | jq -c '{organization,tenant,scope}')"; fi
}
observe_organization

STAGE=OB4; step "OB4 (recorded): a Host with a port"
edge "${HOST_A}:8080" "$T_ACME"
fh="$(kc -n edge logs deployment/validator --tail=20 | jq -rR 'fromjson? | select(.path == "/verify") | .forwardedHost' | tail -n 1)"
echo "OB4: Host: ${HOST_A}:8080: $(seen); the validator's log has X-Forwarded-Host: ${fh}"

step "the validator is down"
assertion A17
edge "$HOST_A" "$T_ACME"; want 200 none "control: T_acme on ${HOST_A} before"
served() { kc -n "$NS_A" logs deployment/web --tail=-1 | grep -c '"mode":"service"' || true; }
before="$(served)"
VALIDATOR_SCALED=1
kc -n edge scale deployment/validator --replicas=0
no_validator() { [ -z "$(kc -n edge get pods -l app=validator -o name)" ]; }
wait_for 30 2 "no validator Pod left" no_validator
times=""
for i in 1 2 3 4 5; do
  edge "$HOST_A" "$T_ACME" "max-time = 45"
  case "$STATUS" in 2??) fail "THE EDGE FAILS OPEN: request ${i} with the validator down got $(seen)" ;; esac
  want 500 none "request ${i} with the validator down"
  times="${times}${times:+, }${TIME} s"
done
down_seen="$(seen)"
after="$(served)"
[ "$before" = "$after" ] || fail "the service saw $((after - before)) requests while the validator was down"
kc -n edge scale deployment/validator --replicas=1
wait_for 45 2 "the edge answers 200 to T_acme again" web_ready
VALIDATOR_SCALED=0
pass "validator scaled to zero: five requests of T_acme on ${HOST_A}, each ${down_seen}; none reached the service (${before} requests logged before and after); 200 again with the validator back"
echo "OB3 (recorded): time to the answer with the validator down: ${times}"

STAGE=end
guard_pods
echo
echo "node memory: $(node_memory); restarts in the piece: $(for ns in $ID_NAMESPACES; do kc -n "$ns" get pods -o json; done | jq -s '[.[].items[].status.containerStatuses[]?.restartCount] | add')"
[ "$PASSED" -eq 26 ] || setup_fail "${PASSED} assertions ran, 26 expected"
echo "All ${PASSED} assertions passed in $((SECONDS - STARTED)) s (tenants ${TENANT_A} and ${TENANT_B})."
