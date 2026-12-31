#!/usr/bin/env bash
# Assertions of the operator-access proof (design .work/operator-access, "Planned runnable
# piece", as amended by the user's decisions OA-D19, OA-D20, OA-D26, OA-D27): preflight,
# E1 to E10 and observation E12 (E11 comes after plan Task 13). Every refusal has a control
# that runs the same action where it must succeed. Exits 1 on the first failed assertion or
# setup error. Takes about 15 minutes: E7's credential lives 10 minutes by design, E9's lock
# 3, and the other assertions run while they wait.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=lib.sh
. "${HERE}/lib.sh"

require_machine "$OA_ROOT"
trap cleanup EXIT
T0=$SECONDS
N=0
pass() { echo "PASS $*"; }
expect_eq() { [ "$1" = "$2" ] || fail "$3: expected '$2', got '$1'"; }
now() { date -u +%Y-%m-%dT%H:%M:%SZ; }
sleep_until() { local t="$1"; while [ "$SECONDS" -lt "$t" ]; do sleep 2; done; }

# ======================================================================================
step "PREFLIGHT (setup errors, not assertions)"
mk status >/dev/null 2>&1 || setup_fail "minikube profile ${PROFILE} is not running: run task ref:gitops-bootstrap"
kc get --raw /readyz >/dev/null || setup_fail "context ${CTX} does not answer"
bash "${OA_ROOT}/reference/testbed/profile.sh" | sed 's/^/  /'
cnpg_img="$(kc -n cnpg-system get deployment cnpg-cloudnative-pg -o jsonpath='{.spec.template.spec.containers[0].image}' 2>/dev/null || true)"
case "$cnpg_img" in *":${CNPG_VERSION#v}") ;; *) setup_fail "CloudNativePG operator image '${cnpg_img}', the pin is ${CNPG_VERSION}" ;; esac
cluster_ready oa-data oa-pg || setup_fail "CloudNativePG cluster oa-data/oa-pg is not healthy: run reference/operator-access/up.sh"
expect_eq "$(kc -n oa-data get clusters.postgresql.cnpg.io oa-pg -o jsonpath='{.spec.imageName}')" "$OA_PG_IMAGE" "image of oa-pg"
kc -n operator-access rollout status deployment/oa-rustfs --timeout=60s >/dev/null || setup_fail "RustFS is not ready"
for ns in tenant-oa-a tenant-oa-b; do
  kc -n "$ns" wait --for=condition=Ready pod/oa-workload --timeout=60s >/dev/null || setup_fail "pod ${ns}/oa-workload not ready"
done
guard_pods
# Leftovers of an interrupted run (Jobs, their Secrets, the marker of E10).
for ns in oa-runner-a oa-runner-b; do kc -n "$ns" delete job,secret -l app=oa-sql --ignore-not-found --wait=true >/dev/null; done
kc -n tenant-oa-a delete secret oa-marker --ignore-not-found >/dev/null
# Memory (design point 6): the node of the profile is a container with a 6 GiB limit; the
# Kubernetes node reports the machine's memory, so both figures are compared.
read -r node_used node_limit <<EOF_MEM
$(node_memory)
EOF_MEM
alloc_mib="$(kc get node "$PROFILE" -o json | jq -r '.status.allocatable.memory | sub("Ki$"; "") | tonumber / 1024 | floor')"
all_req="$(mem_requests_mib 'true')"
echo "  node container: ${node_used} MiB used of ${node_limit} MiB; requests of all pods ${all_req} MiB of ${alloc_mib} MiB allocatable; the piece's requests (incl. two Jobs) ${OA_REQUESTS_MIB} MiB"
[ "$all_req" -le "$node_limit" ] || setup_fail "the sum of memory requests (${all_req} MiB) exceeds the node's limit (${node_limit} MiB)"
[ $((node_limit - node_used)) -ge $((2 * 32)) ] || setup_fail "no room for the Jobs: ${node_used} of ${node_limit} MiB used"
record_memory "after up.sh"
# Databases: both tenant databases exist, CONNECT revoked from PUBLIC on every database.
open="$(echo "SELECT coalesce(string_agg(datname, ','), '') FROM pg_database d WHERE datallowconn
  AND EXISTS (SELECT 1 FROM aclexplode(COALESCE(d.datacl, acldefault('d', d.datdba))) a WHERE a.grantee = 0 AND a.privilege_type = 'CONNECT')" | pgx postgres)"
expect_eq "$open" "" "databases open to PUBLIC on oa-pg"
expect_eq "$(echo "SELECT string_agg(datname, ',' ORDER BY datname) FROM pg_database WHERE datname LIKE 'tenant_oa_%'" | pgx postgres)" \
  "tenant_oa_a,tenant_oa_b" "tenant databases"
for r in oa_a_l1 oa_b_l1 oa_bao_a oa_bao_b oa_a_owner; do role_exists "$r" || setup_fail "PostgreSQL role ${r} is missing"; done
# The engine's database users exist on the piece's cluster only, never on the shared one
# (whoever writes database roles in OpenBao runs SQL as them).
expect_eq "$(kc -n data exec shared-1 -c postgres -- psql -X -tAc "SELECT count(*) FROM pg_roles WHERE rolname LIKE 'oa\\_%'")" "0" \
  "oa_ roles on the shared cluster data/shared"
# Kubernetes objects every assertion relies on.
for o in "tenant-oa-a role/oa-l1" "tenant-oa-b role/oa-l1" "tenant-oa-a role/oa-openbao-issuer" "oa-data role/oa-breakglass"; do
  set -- $o; kc -n "$1" get "$2" >/dev/null || setup_fail "missing $1/$2"
done
kc get clusterrolebinding oa-baseline >/dev/null || setup_fail "missing clusterrolebinding oa-baseline"
kc get validatingadmissionpolicybinding oa-openbao-issuer >/dev/null || setup_fail "missing validatingadmissionpolicybinding oa-openbao-issuer"
# OpenBao: unsealed; the role of OA-D26 logs in; the bootstrap's objects and the piece's are there.
bao_open
expect_eq "$(bao_curl -fsS "${BAO}/v1/sys/seal-status" | jq -r .sealed)" "false" "OpenBao sealed"
admin_login
for p in oa-req-oa-a oa-req-oa-b oa-approver; do
  bao "$ADMIN_TOKEN" GET "sys/policies/acl/${p}" </dev/null; expect_eq "$BAO_CODE" "200" "policy ${p}"
done
bao "$ADMIN_TOKEN" GET identity/group/name/oa-approvers </dev/null
expect_eq "$(printf '%s' "$BAO_BODY" | jq -r '.data.member_entity_ids | length')" "2" "members of oa-approvers"
for p in oa-db/config/oa-a oa-db/config/oa-b oa-db/roles/oa-a-l1 oa-db/roles/oa-a-obs oa-db/roles/oa-b-l1 oa-k8s/roles/oa-a-l1; do
  bao "$ADMIN_TOKEN" GET "$p" </dev/null; expect_eq "$BAO_CODE" "200" "OpenBao ${p}"
done
for m in oa-db oa-k8s; do
  bao "$ADMIN_TOKEN" GET "sys/mounts/${m}/tune" </dev/null
  echo "  mount ${m}/: audit_non_hmac_response_keys $(printf '%s' "$BAO_BODY" | jq -c '.data.audit_non_hmac_response_keys // .audit_non_hmac_response_keys')"
done
kc -n openbao exec openbao-0 -- test -s /openbao/audit/audit.log || setup_fail "OpenBao's file audit device writes nothing to /openbao/audit/audit.log"
api_init
pass "PREFLIGHT: profile with audit flags, operator ${CNPG_VERSION}, oa-pg healthy, RustFS, OpenBao unsealed, roles and policies in place, memory fits"

# ======================================================================================
step "E1 closed by default: the operator identity holds namespaced rights only as bound"
canI() { kc auth can-i "$@" 2>/dev/null || true; }
op=(--as oa-operator --as-group oa-operators)
expect_eq "$(canI create pods --subresource=exec -n tenant-oa-a "${op[@]}")" "no" "operator pods/exec in tenant-oa-a"
expect_eq "$(canI get pods --subresource=log -n tenant-oa-a "${op[@]}")" "no" "operator pods/log in tenant-oa-a"
expect_eq "$(canI create pods --subresource=portforward -n tenant-oa-a "${op[@]}")" "no" "operator pods/portforward in tenant-oa-a"
expect_eq "$(canI get secrets -n tenant-oa-a "${op[@]}")" "no" "operator get secrets in tenant-oa-a"
expect_eq "$(canI create pods --subresource=exec -n oa-data "${op[@]}")" "no" "operator pods/exec in oa-data"
# Controls: the same identity is allowed what the baseline grants; break-glass is allowed exec.
expect_eq "$(canI get namespaces "${op[@]}")" "yes" "operator get namespaces (control)"
expect_eq "$(canI create pods --subresource=exec -n oa-data --as oa-breakglass)" "yes" "break-glass pods/exec in oa-data (control)"
pass "E1: operator refused exec, log, port-forward, secrets in tenant-oa-a and exec in oa-data; allowed get namespaces; break-glass allowed exec in oa-data"

# ======================================================================================
step "E2 approval: a request is held until a member of oa-approvers authorises it"
user_login oa-approver; AP_TOKEN="$LOGIN_TOKEN"
user_login oa-outsider; OUT_TOKEN="$LOGIN_TOKEN"
user_login oa-req-2; R2_TOKEN="$LOGIN_TOKEN"
user_login oa-req-1; R1_TOKEN="$LOGIN_TOKEN"; R1_ENTITY="$LOGIN_ENTITY"
echo "  identities (userpass oa-userpass): oa-req-1 (requester, also in oa-approvers), oa-approver, oa-outsider (may call authorize, not in the group), oa-req-2"
# request <token> <method> <path> [body]: sets WRAP and ACC (wrapping token and accessor)
request() {
  bao "$1" "$2" "$3" < <(printf '%s' "${4:-}")
  expect_eq "$BAO_CODE" "200" "request $3"
  WRAP="$(printf '%s' "$BAO_BODY" | jq -r '.wrap_info.token // empty')"
  ACC="$(printf '%s' "$BAO_BODY" | jq -r '.wrap_info.accessor // empty')"
  [ -n "$WRAP" ] && [ -n "$ACC" ] || fail "request $3 was not held: no wrap_info in the response"
  expect_eq "$(printf '%s' "$BAO_BODY" | jq -r '.data == null')" "true" "no data in the held response of $3"
  echo "  $3: held; wrap_info ttl $(printf '%s' "$BAO_BODY" | jq -r .wrap_info.ttl), creation_path $(printf '%s' "$BAO_BODY" | jq -r .wrap_info.creation_path)"
}
authorize() { bao "$1" POST sys/control-group/authorize < <(printf '{"accessor":"%s"}' "$2"); }
approved() { bao "$AP_TOKEN" POST sys/control-group/request < <(printf '{"accessor":"%s"}' "$1"); printf '%s' "$BAO_BODY" | jq -r '.data.approved'; }
unwrap() { bao "$1" POST sys/wrapping/unwrap < <(printf '{"token":"%s"}' "$2"); }
# (a)
request "$R1_TOKEN" GET oa-db/creds/oa-a-l1
W1="$WRAP"; A1="$ACC"
# (b)
unwrap "$R1_TOKEN" "$W1"
[ "$BAO_CODE" != "200" ] || fail "E2 (b): unwrapped before any authorisation"
echo "  (b) unwrap before authorisation: HTTP ${BAO_CODE}: $(bao_errors)"
# (c)
authorize "$R1_TOKEN" "$A1"
echo "  (c) requester's own authorisation: HTTP ${BAO_CODE}: $(bao_errors)$(printf '%s' "$BAO_BODY" | jq -r 'if .data then " data \(.data|tojson)" else "" end' 2>/dev/null)"
expect_eq "$(approved "$A1")" "false" "E2 (c) approved after the requester's own authorisation"
# (d)
authorize "$OUT_TOKEN" "$A1"
echo "  (d) authorisation by oa-outsider: HTTP ${BAO_CODE}: $(bao_errors)$(printf '%s' "$BAO_BODY" | jq -r 'if .data then " data \(.data|tojson)" else "" end' 2>/dev/null)"
expect_eq "$(approved "$A1")" "false" "E2 (d) approved after the outsider's authorisation"
unwrap "$R1_TOKEN" "$W1"
[ "$BAO_CODE" != "200" ] || fail "E2 (d): unwrapped after the outsider's authorisation"
echo "  (d) unwrap after it: HTTP ${BAO_CODE}: $(bao_errors)"
# (e) control
authorize "$AP_TOKEN" "$A1"
expect_eq "$BAO_CODE" "200" "E2 (e) authorisation by oa-approver"
expect_eq "$(approved "$A1")" "true" "E2 (e) approved"
bao "$AP_TOKEN" POST sys/control-group/request < <(printf '{"accessor":"%s"}' "$A1")
echo "  request as the approver sees it: $(printf '%s' "$BAO_BODY" | jq -c '.data | {approved, request_path, request_operation, request_entity: .request_entity.name, authorizations}')"
unwrap "$R1_TOKEN" "$W1"
expect_eq "$BAO_CODE" "200" "E2 (e) unwrap after the approver's authorisation"
U1="$(printf '%s' "$BAO_BODY" | jq -r '.data.username // empty')"
P1="$(printf '%s' "$BAO_BODY" | jq -r '.data.password // empty')"
L1_DUR="$(printf '%s' "$BAO_BODY" | jq -r .lease_duration)"
[ -n "$U1" ] && [ -n "$P1" ] || fail "E2 (e): no credential in the unwrapped response"
T_E2=$SECONDS
echo "  (e) credential issued: user ${U1}, lease ${L1_DUR} s"
pass "E2: held (a), unwrap refused before authorisation (b), requester's own (c) and outsider's (d) authorisations do not release it, approver's does (e)"

# ======================================================================================
step "E3 one tenant's database opens, from a Job in its runner namespace (OA-D16, OA-D19)"
run_sql_job oa-runner-a oa-e3 tenant_oa_a 60 "SELECT note FROM records ORDER BY id" < <(printf '%s\n%s\n' "$U1" "$P1")
echo "  Job oa-runner-a/oa-e3: ${JOB_STATUS}; output: ${JOB_LOG}"
expect_eq "$JOB_STATUS" "Complete" "E3 Job"
case "$JOB_LOG" in *"oa-a row"*) ;; *) fail "E3: the row of tenant_oa_a was not read" ;; esac
pass "E3: the credential issued for oa-a reads tenant_oa_a"

# ======================================================================================
step "E4 the other tenant's database does not open"
for db in tenant_oa_b postgres; do
  run_sql_job oa-runner-a "oa-e4-${db//_/-}" "$db" 60 "SELECT 1" < <(printf '%s\n%s\n' "$U1" "$P1")
  echo "  ${db}: Job ${JOB_STATUS}; ${JOB_LOG}"
  expect_eq "$JOB_STATUS" "Failed" "E4 login to ${db} with the oa-a credential"
  case "$JOB_LOG" in *"permission denied for database \"${db}\""*) ;; *) fail "E4: unexpected error on ${db}: ${JOB_LOG}" ;; esac
done
sleep 2
state="$(kc -n oa-data logs oa-pg-1 -c postgres --since=5m | jq -rc --arg u "$U1" 'select(.record.user_name? == $u and .record.error_severity? == "FATAL")
  | "\(.record.database_name) \(.record.sql_state_code) \(.record.message)"' 2>/dev/null || true)"
echo "  server log, FATAL records of ${U1}:"; printf '%s\n' "$state" | sed 's/^/    /'
for db in tenant_oa_b postgres; do
  printf '%s\n' "$state" | grep -q "^${db} 42501 permission denied for database" || fail "E4: no FATAL 42501 for ${db} in the server log"
done
# Control: a credential issued for oa-b, to a second requester, opens tenant_oa_b.
request "$R2_TOKEN" GET oa-db/creds/oa-b-l1
W2="$WRAP"; A2="$ACC"
authorize "$AP_TOKEN" "$A2"; expect_eq "$BAO_CODE" "200" "authorisation of oa-req-2's request"
unwrap "$R2_TOKEN" "$W2"; expect_eq "$BAO_CODE" "200" "unwrap of oa-req-2's credential"
U2="$(printf '%s' "$BAO_BODY" | jq -r '.data.username')"; P2="$(printf '%s' "$BAO_BODY" | jq -r '.data.password')"
run_sql_job oa-runner-b oa-e4-control tenant_oa_b 60 "SELECT note FROM records ORDER BY id" < <(printf '%s\n%s\n' "$U2" "$P2")
echo "  control: ${U2} on tenant_oa_b from oa-runner-b: ${JOB_STATUS}; output: ${JOB_LOG}"
expect_eq "$JOB_STATUS" "Complete" "E4 control Job"
case "$JOB_LOG" in *"oa-b row"*) ;; *) fail "E4 control: the row of tenant_oa_b was not read" ;; esac
unset P2
pass "E4: the oa-a credential is refused on tenant_oa_b and postgres (FATAL 42501, permission denied for database); an oa-b credential opens tenant_oa_b"

# E5 (c) needs a session opened before the expiry: start it now.
start_sql_job oa-runner-a oa-e5-session tenant_oa_a 400 "SELECT 1; SELECT pg_sleep(300)" < <(printf '%s\n%s\n' "$U1" "$P1")
end=$((SECONDS + 60))
until [ "$(echo "SELECT count(*) FROM pg_stat_activity WHERE usename = '${U1}'" | pgx postgres)" -ge 1 ]; do
  [ "$SECONDS" -lt "$end" ] || setup_fail "E5 (c): the session Job did not open a session"
  sleep 1
done
echo "  E5 (c) setup: a session of ${U1} is open ($((SECONDS - T_E2)) s after the issue, lease ${L1_DUR} s)"
[ $((SECONDS - T_E2)) -lt "$L1_DUR" ] || setup_fail "E5 (c): the session opened after the expiry"

# ======================================================================================
step "E6 the activity record names the tenant's database and the generated user"
for db in tenant_oa_a tenant_oa_b; do
  expect_eq "$(echo "SELECT count(*) FROM pg_extension WHERE extname = 'pgaudit'" | pgx "$db")" "1" "pgaudit extension in ${db}"
done
owner_pw="$(secret_field oa-data oa-a-owner password)"
run_sql_job oa-runner-a oa-e6-owner tenant_oa_a 60 "SELECT count(*) FROM records" < <(printf '%s\n%s\n' oa_a_owner "$owner_pw")
unset owner_pw
expect_eq "$JOB_STATUS" "Complete" "E6 control Job (the tenant's own role)"
sleep 2
pglog="$(kc -n oa-data logs oa-pg-1 -c postgres --since=10m)"
rec_gen="$(printf '%s\n' "$pglog" | jq -c --arg u "$U1" 'select(.logger? == "pgaudit" and .record.user_name == $u and .record.database_name == "tenant_oa_a")
  | {logger, user_name: .record.user_name, database_name: .record.database_name, class: .record.audit.class, command: .record.audit.command, object_name: .record.audit.object_name, statement: .record.audit.statement}' 2>/dev/null | head -n1)"
rec_own="$(printf '%s\n' "$pglog" | jq -c 'select(.logger? == "pgaudit" and .record.user_name == "oa_a_owner" and .record.database_name == "tenant_oa_a")
  | {logger, user_name: .record.user_name, database_name: .record.database_name, class: .record.audit.class, command: .record.audit.command, object_name: .record.audit.object_name}' 2>/dev/null | head -n1)"
echo "  generated user: ${rec_gen:-none}"
echo "  tenant's own role (control): ${rec_own:-none}"
[ -n "$rec_gen" ] || fail "E6: no pgaudit record of ${U1} in tenant_oa_a"
[ -n "$rec_own" ] || fail "E6 control: no pgaudit record of oa_a_owner in tenant_oa_a"
echo "  observation: lines of the PostgreSQL log holding the issued password in clear: $(printf '%s\n' "$pglog" | grep -cF -- "$P1" || true)"
echo "  observation: pgaudit records of class ROLE by oa_bao_a (the engine's CREATE ROLE): $(printf '%s\n' "$pglog" | jq -c 'select(.logger? == "pgaudit" and .record.user_name == "oa_bao_a" and .record.audit.class == "ROLE") | .record.audit.command' 2>/dev/null | sort | uniq -c | tr '\n' ' ')"
unset pglog
pass "E6: pgaudit record with database tenant_oa_a and user ${U1}; extension in both tenant databases; the tenant's own role is logged under its own name"

# ======================================================================================
step "E7 a Kubernetes credential for one tenant namespace (OpenBao's service account on the reduced set)"
SA_BAO="system:serviceaccount:openbao:openbao"
# Reach of OpenBao's service account: nothing cluster-wide, no escalate, bind on oa-l1 only.
expect_eq "$(canI create serviceaccounts -n default --as "$SA_BAO")" "no" "OpenBao creates service accounts in default"
expect_eq "$(canI create rolebindings -n tenant-oa-b --as "$SA_BAO")" "yes" "OpenBao creates RoleBindings in tenant-oa-b (control)"
expect_eq "$(canI escalate roles -n tenant-oa-a --as "$SA_BAO")" "no" "OpenBao escalate on roles"
expect_eq "$(canI create clusterrolebindings --as "$SA_BAO")" "no" "OpenBao creates ClusterRoleBindings"
expect_eq "$(canI bind clusterroles/cluster-admin -n tenant-oa-a --as "$SA_BAO")" "no" "OpenBao bind cluster-admin"
rb_err="$(kc --as "$SA_BAO" -n tenant-oa-a create rolebinding oa-probe --clusterrole=cluster-admin --serviceaccount=tenant-oa-a:default --dry-run=server 2>&1 || true)"
echo "  RoleBinding to cluster-admin as OpenBao (server dry run): ${rb_err}"
case "$rb_err" in *[Ff]orbidden*) ;; *) fail "E7: OpenBao's service account could bind cluster-admin" ;; esac
kc --as "$SA_BAO" -n tenant-oa-a create rolebinding oa-bao-probe --role=oa-l1 --serviceaccount=tenant-oa-a:oa-bao-probe --dry-run=server >/dev/null \
  || fail "E7 control: OpenBao's service account cannot bind oa-l1"
echo "  control: RoleBinding oa-bao-probe to Role oa-l1 as OpenBao (server dry run): allowed"
# Admission (manifests/issuer-policy.yaml): RBAC lets OpenBao take a token of any service
# account of the namespace, `default` included; the policy refuses all but oa-bao-*. The
# same call on an oa-bao-* account is the control.
policy_refuses() { # policy_refuses <what> <kubectl args...>
  local what="$1" out; shift
  if out="$(kc --as "$SA_BAO" -n tenant-oa-a "$@" 2>&1 >/dev/null)"; then fail "E7: OpenBao's service account could ${what}"; fi
  case "$out" in *ValidatingAdmissionPolicy*oa-openbao-issuer*) echo "  refused by the admission policy: ${what}" ;;
    *) fail "E7: ${what}: refused, but not by the admission policy: ${out}" ;; esac
}
expect_eq "$(canI create serviceaccounts --subresource=token -n tenant-oa-a --as "$SA_BAO")" "yes" "RBAC alone lets OpenBao take any token in tenant-oa-a"
policy_refuses "take a token of service account default" create token default
policy_refuses "create a service account outside the prefix" create serviceaccount oa-probe --dry-run=server
policy_refuses "delete service account default" delete serviceaccount default --wait=false --dry-run=server
policy_refuses "bind oa-l1 to service account default" create rolebinding oa-bao-probe --role=oa-l1 --serviceaccount=tenant-oa-a:default --dry-run=server
policy_refuses "bind oa-l1 to a service account of another namespace" create rolebinding oa-bao-probe --role=oa-l1 --serviceaccount=tenant-oa-b:oa-bao-probe --dry-run=server
policy_refuses "bind oa-l1 to a user" create rolebinding oa-bao-probe --role=oa-l1 --user=oa-operator --dry-run=server
policy_refuses "bind its own Role, oa-openbao-issuer, to an oa-bao-* service account" create rolebinding oa-bao-probe --role=oa-openbao-issuer --serviceaccount=tenant-oa-a:oa-bao-probe --dry-run=server
kc -n tenant-oa-a create serviceaccount oa-bao-probe >/dev/null
kc --as "$SA_BAO" -n tenant-oa-a create token oa-bao-probe >/dev/null || fail "E7 control: OpenBao cannot take a token of an oa-bao-* service account"
kc --as "$SA_BAO" -n tenant-oa-a delete serviceaccount oa-bao-probe --wait=false >/dev/null || fail "E7 control: OpenBao cannot delete an oa-bao-* service account"
echo "  control: a token of oa-bao-probe, and its deletion, as OpenBao: allowed"
request "$R1_TOKEN" POST oa-k8s/creds/oa-a-l1 '{"kubernetes_namespace":"tenant-oa-a","ttl":"10m"}'
W7="$WRAP"; A7="$ACC"
authorize "$AP_TOKEN" "$A7"; expect_eq "$BAO_CODE" "200" "authorisation of the Kubernetes request"
unwrap "$R1_TOKEN" "$W7"
if [ "$BAO_CODE" != "200" ]; then
  fail "E7: OpenBao did not issue the Kubernetes credential with the reduced permission set: HTTP ${BAO_CODE}: $(bao_errors)"
fi
K_TOKEN="$(printf '%s' "$BAO_BODY" | jq -r .data.service_account_token)"
K_SA="$(printf '%s' "$BAO_BODY" | jq -r .data.service_account_name)"
K_NS="$(printf '%s' "$BAO_BODY" | jq -r .data.service_account_namespace)"
K_LEASE="$(printf '%s' "$BAO_BODY" | jq -r .lease_duration)"
T_E7=$SECONDS
jwt_life="$(printf '%s' "$K_TOKEN" | cut -d. -f2 | tr '_-' '/+' | awk '{ n = length($0) % 4; if (n == 2) $0 = $0 "=="; else if (n == 3) $0 = $0 "="; print }' \
  | base64 -d 2>/dev/null | jq -r '"\(.exp - .iat) s (iat \(.iat | todate), exp \(.exp | todate))"')"
case "$K_SA" in oa-bao-*) ;; *) fail "E7: the issued service account ${K_SA} is not named oa-bao-*" ;; esac
echo "  issued: service account ${K_NS}/${K_SA}; OpenBao lease ${K_LEASE} s; token lifetime ${jwt_life}"
rb_names="$(kc -n tenant-oa-a get rolebindings -o json | jq -r --arg sa "$K_SA" '[.items[] | select(any(.subjects[]?; .name == $sa)) | "\(.metadata.name) -> \(.roleRef.kind)/\(.roleRef.name)"] | join(", ")')"
echo "  RoleBinding created by OpenBao: ${rb_names}"
api_get "$K_TOKEN" /api/v1/namespaces/tenant-oa-a/pods
expect_eq "$API_CODE" "200" "E7 list pods in tenant-oa-a (control)"
echo "  tenant-oa-a: HTTP 200, pods: $(printf '%s' "$API_BODY" | jq -r '[.items[].metadata.name] | join(",")')"
api_get "$K_TOKEN" /api/v1/namespaces/tenant-oa-b/pods
expect_eq "$API_CODE" "403" "E7 list pods in tenant-oa-b"
echo "  tenant-oa-b: HTTP 403: $(printf '%s' "$API_BODY" | jq -r .message)"
pass "E7 (issue): the token reads Pods in tenant-oa-a and is refused in tenant-oa-b; expiry is checked at the end"

# ======================================================================================
step "E9 object lock (write and refusals now; the control after the retain-until date)"
S3_AK="$(secret_field operator-access oa-rustfs access-key)"; S3_SK="$(secret_field operator-access oa-rustfs secret-key)"
pf_start operator-access svc/oa-rustfs 9000
S3_URL="http://127.0.0.1:${PF_PORT}"
s3() {
  AWS_ACCESS_KEY_ID="$S3_AK" AWS_SECRET_ACCESS_KEY="$S3_SK" AWS_DEFAULT_REGION=us-east-1 AWS_PAGER="" \
  AWS_CONFIG_FILE=/dev/null AWS_SHARED_CREDENTIALS_FILE=/dev/null AWS_EC2_METADATA_DISABLED=true \
    aws --endpoint-url "$S3_URL" --output json s3api "$@"
}
BUCKET="oa-evidence-$(date +%s)"
s3 create-bucket --bucket "$BUCKET" --object-lock-enabled-for-bucket >/dev/null
echo "  bucket ${BUCKET}: versioning $(s3 get-bucket-versioning --bucket "$BUCKET" | jq -r .Status), object lock $(s3 get-object-lock-configuration --bucket "$BUCKET" | jq -r .ObjectLockConfiguration.ObjectLockEnabled)"
printf '{"tenant":"oa-a","event":"operator access","at":"%s"}\n' "$(now)" > "${WORK}/evidence.json"
E9_MODE="COMPLIANCE"
RU="$(date -u -v+180S +%Y-%m-%dT%H:%M:%SZ)"
if ! put="$(s3 put-object --bucket "$BUCKET" --key oa-a/access-1.json --body "${WORK}/evidence.json" \
      --object-lock-mode COMPLIANCE --object-lock-retain-until-date "$RU" 2>&1)"; then
  echo "  COMPLIANCE with a retain-until date 3 minutes ahead refused: ${put}"
  echo "  fallback named by the design: GOVERNANCE mode; COMPLIANCE is not exercised"
  E9_MODE="GOVERNANCE"
  RU="$(date -u -v+180S +%Y-%m-%dT%H:%M:%SZ)"
  put="$(s3 put-object --bucket "$BUCKET" --key oa-a/access-1.json --body "${WORK}/evidence.json" \
      --object-lock-mode GOVERNANCE --object-lock-retain-until-date "$RU")"
fi
VID="$(printf '%s' "$put" | jq -r .VersionId)"
T_RU=$((SECONDS + 180))
echo "  object oa-a/access-1.json version ${VID}: retention $(s3 get-object-retention --bucket "$BUCKET" --key oa-a/access-1.json --version-id "$VID" | jq -c .Retention)"
if del="$(s3 delete-object --bucket "$BUCKET" --key oa-a/access-1.json --version-id "$VID" 2>&1)"; then
  fail "E9: the locked version was deleted before its retain-until date"
fi
echo "  delete of the version before the date: $(printf '%s' "$del" | tr '\n' ' ')"
if del="$(s3 delete-object --bucket "$BUCKET" --key oa-a/access-1.json --version-id "$VID" --bypass-governance-retention 2>&1)"; then
  [ "$E9_MODE" = "GOVERNANCE" ] || fail "E9: the COMPLIANCE-locked version was deleted with the governance bypass"
  echo "  GOVERNANCE: deleted with the bypass (the control of the fallback): $(printf '%s' "$del" | tr '\n' ' ')"
else
  echo "  delete with --bypass-governance-retention before the date: $(printf '%s' "$del" | tr '\n' ' ')"
fi
s3 head-object --bucket "$BUCKET" --key oa-a/access-1.json --version-id "$VID" >/dev/null || [ "$E9_MODE" = "GOVERNANCE" ] \
  || fail "E9: the locked version is gone"
pass "E9 (refusals): mode ${E9_MODE}, deletion of the locked version refused before ${RU}; the control runs after that date"

# ======================================================================================
step "E10 Kubernetes audit on the profile (the chapter's policy file, flags of profile.sh)"
# (a) a shell in the database Pod by the break-glass identity
kc --as oa-breakglass -n oa-data exec oa-pg-1 -c postgres -- true
# (b) a Secret with a marker value, read; the value must be nowhere in the log
MARKER="oa-marker-$(openssl rand -hex 12)"
printf '%s' "$MARKER" | kc -n tenant-oa-a create secret generic oa-marker --from-file=value=/dev/stdin >/dev/null
kc -n tenant-oa-a get secret oa-marker -o jsonpath='{.metadata.name}' >/dev/null
sleep 5
ev_a=""; ev_b=""; end=$((SECONDS + 60))
while [ -z "$ev_a" ] || [ -z "$ev_b" ]; do
  ev_a="$(apiserver_lines '"subresource":"exec"' | jq -c 'select(.objectRef.namespace == "oa-data" and .impersonatedUser.username? == "oa-breakglass" and .stage == "ResponseComplete")
    | {level, stage, verb, user: .user.username, impersonatedUser: .impersonatedUser.username, objectRef, code: .responseStatus.code}' | tail -n1)"
  ev_b="$(apiserver_lines '"name":"oa-marker"' | jq -c 'select(.objectRef.resource == "secrets" and .verb == "get" and .stage == "ResponseComplete")
    | {level, stage, verb, user: .user.username, objectRef, has_requestObject: has("requestObject"), has_responseObject: has("responseObject")}' | tail -n1)"
  [ "$SECONDS" -lt "$end" ] || break
  [ -n "$ev_a" ] && [ -n "$ev_b" ] || sleep 3
done
echo "  (a) ${ev_a:-none}"
echo "  (a) other exec events of oa-breakglass in oa-data (ResponseComplete): $(apiserver_lines '"subresource":"exec"' | jq -c 'select(.objectRef.namespace == "oa-data" and .impersonatedUser.username? == "oa-breakglass" and .stage == "ResponseComplete" and .verb != "create") | {verb, code: .responseStatus.code}' | sort | uniq -c | tr '\n' ' ')"
[ -n "$ev_a" ] || fail "E10 (a): no audit event for the break-glass exec in oa-data"
echo "  (b) ${ev_b:-none}"
[ -n "$ev_b" ] || fail "E10 (b): no audit event for the Secret read (control)"
expect_eq "$(printf '%s' "$ev_b" | jq -r '"\(.level) \(.has_requestObject) \(.has_responseObject)"')" "Metadata false false" "E10 (b) level of the Secret read"
marker_b64="$(printf '%s' "$MARKER" | base64)"
c_plain="$(apiserver_count "$MARKER")"; c_b64="$(apiserver_count "$marker_b64")"
echo "  (b) lines of the API server log holding the marker: ${c_plain} in clear, ${c_b64} in base64"
expect_eq "$c_plain" "0" "E10 (b) marker in clear in the audit log"
expect_eq "$c_b64" "0" "E10 (b) marker in base64 in the audit log"
kc -n tenant-oa-a delete secret oa-marker >/dev/null
# (c) the calls of E7 under the issued service account's name
K_USER="system:serviceaccount:${K_NS}:${K_SA}"
ev_c="$(apiserver_lines "\"username\":\"${K_USER}\"" | jq -c 'select(.stage == "ResponseComplete") | {verb, user: .user.username, objectRef, requestURI, code: .responseStatus.code}')"
echo "  (c) events of ${K_USER}:"; printf '%s\n' "$ev_c" | sed 's/^/    /'
printf '%s\n' "$ev_c" | jq -e 'select(.verb == "list" and .code == 200 and (.requestURI | startswith("/api/v1/namespaces/tenant-oa-a/pods")))' >/dev/null \
  || fail "E10 (c): no list in tenant-oa-a under ${K_USER}"
printf '%s\n' "$ev_c" | jq -e 'select(.verb == "list" and .code == 403)' >/dev/null || fail "E10 (c): the refused list in tenant-oa-b is not recorded"
# (d) recorded, no expected outcome: does a list inside one namespace carry objectRef.namespace?
echo "  (d) list inside one namespace: objectRef = $(printf '%s\n' "$ev_c" | jq -c 'select(.verb == "list") | .objectRef' | head -n1)"
pass "E10: break-glass exec recorded with user and namespace; Secret read at Metadata without its value; E7's calls under ${K_USER}"

# ======================================================================================
step "E12 observation (no expected outcome): what a lease does when its sign-in token ends"
user_login oa-req-short; S_TOKEN="$LOGIN_TOKEN"; S_PW="$LOGIN_PW"; T_S=$SECONDS
echo "  oa-req-short signed in: token TTL ${LOGIN_TTL} s, not renewed"
request "$S_TOKEN" GET oa-db/creds/oa-a-obs; WX="$WRAP"; AX="$ACC"
authorize "$AP_TOKEN" "$AX"; expect_eq "$BAO_CODE" "200" "E12 authorisation X"
unwrap "$S_TOKEN" "$WX"; expect_eq "$BAO_CODE" "200" "E12 unwrap X with the short token"
UX="$(printf '%s' "$BAO_BODY" | jq -r .data.username)"; PX="$(printf '%s' "$BAO_BODY" | jq -r .data.password)"
echo "  credential X: ${UX}, lease $(printf '%s' "$BAO_BODY" | jq -r .lease_duration) s"
T_X=$SECONDS
request "$S_TOKEN" GET oa-db/creds/oa-a-obs; WY="$WRAP"; AY="$ACC"
authorize "$AP_TOKEN" "$AY"; expect_eq "$BAO_CODE" "200" "E12 authorisation Y"
echo "  request Y held and authorised, not unwrapped yet"

# ======================================================================================
step "E12 observation, continued"
sleep_until $((T_S + 65))
bao "$S_TOKEN" GET auth/token/lookup-self </dev/null
echo "  first token after its TTL: lookup-self HTTP ${BAO_CODE}: $(bao_errors)"
if role_exists "$UX"; then x_role="still in pg_roles"; else x_role="not in pg_roles"; fi
run_sql_job oa-runner-a oa-e12-x tenant_oa_a 60 "SELECT 1" < <(printf '%s\n%s\n' "$UX" "$PX")
echo "  credential X $((SECONDS - T_X)) s after its issue (token expired, lease 180 s): role ${x_role}; new login: ${JOB_STATUS} ${JOB_LOG}"
LOGIN_PW="$S_PW"; user_relogin oa-req-short; S2_TOKEN="$LOGIN_TOKEN"
unwrap "$S2_TOKEN" "$WY"
if [ "$BAO_CODE" = "200" ]; then
  UY="$(printf '%s' "$BAO_BODY" | jq -r .data.username)"
  echo "  held request Y unwrapped with a new token of the same identity: HTTP 200, credential ${UY}"
else
  echo "  held request Y unwrapped with a new token of the same identity: HTTP ${BAO_CODE}: $(bao_errors)"
fi
unset PX S_PW
pass "E12 recorded"

# ======================================================================================
step "E5 expiry of the database credential"
sleep_until $((T_E2 + L1_DUR + 5))
run_sql_job oa-runner-a oa-e5-login tenant_oa_a 60 "SELECT 1" < <(printf '%s\n%s\n' "$U1" "$P1")
echo "  (a) new login $((SECONDS - T_E2)) s after the issue: ${JOB_STATUS}; ${JOB_LOG}"
expect_eq "$JOB_STATUS" "Failed" "E5 (a) login after the expiry"
end=$((SECONDS + 60))
while role_exists "$U1"; do [ "$SECONDS" -lt "$end" ] || fail "E5 (b): role ${U1} still in pg_roles 60 s after the lease end"; sleep 2; done
echo "  (b) ${U1} is not in pg_roles ($((SECONDS - T_E2)) s after the issue)"
sessions="$(echo "SELECT count(*) FROM pg_stat_activity WHERE usename = '${U1}'" | pgx postgres)"
s_ok="$(kc -n oa-runner-a get job oa-e5-session -o jsonpath='{.status.succeeded}')"; s_ko="$(kc -n oa-runner-a get job oa-e5-session -o jsonpath='{.status.failed}')"
if [ "${s_ko:-0}" -ge 1 ]; then JOB_STATUS="Failed"; elif [ "${s_ok:-0}" -ge 1 ]; then JOB_STATUS="Complete"; else JOB_STATUS="still running"; fi
JOB_LOG="$(kc -n oa-runner-a logs job/oa-e5-session 2>&1 | tr '\n' ' ' | sed 's/  */ /g')"
echo "  (c) the session opened before the expiry: sessions of ${U1} now ${sessions}; Job ${JOB_STATUS}; ${JOB_LOG}"
kc -n oa-runner-a delete job oa-e5-session --wait=false >/dev/null 2>&1 || true
kc -n oa-runner-a delete secret oa-e5-session >/dev/null 2>&1 || true
unset P1
pass "E5: after the lease, a new login is refused (a) and the role is gone (b); the open session: ${JOB_STATUS} (c, recorded)"

# ======================================================================================
step "E8 the join: from OpenBao's audit file to the requester, the approver, the tenant and level"
hash_of() { bao "$ADMIN_TOKEN" POST sys/audit-hash/to-file < <(printf '{"input":"%s"}' "$1"); printf '%s' "$BAO_BODY" | jq -r '.data.hash // .hash // empty'; }
H_U1="$(hash_of "$U1")"; H_U2="$(hash_of "$U2")"; H_K="$(hash_of "$K_SA")"
[ -n "$H_U1" ] || fail "E8: sys/audit-hash/to-file returned no hash (HTTP ${BAO_CODE}: $(bao_errors))"
join="$(kc -n openbao exec openbao-0 -- cat /openbao/audit/audit.log | python3 "${HERE}/e8_join.py" \
  "db-oa-a=${U1}=${H_U1}" "db-oa-b=${U2}=${H_U2}" "k8s-oa-a=${K_SA}=${H_K}")"
printf '%s\n' "$join" | jq -c '.[]' | sed 's/^/  /'
check_join() { # check_join <label> <requester> <path>
  printf '%s\n' "$join" | jq -e --arg l "$1" --arg r "$2" --arg p "$3" '
    .[] | select(.label == $l) | .chains[]? | select((.requester.display_name // "" | contains($r)) and .requested_path == $p
      and any(.authorizations[]?; (.approver.display_name // "" | contains("oa-approver")) and .error == null and .approved == true))' >/dev/null \
    || fail "E8: no join from $1 to requester $2, path $3 and approver oa-approver"
}
check_join db-oa-a oa-req-1 oa-db/creds/oa-a-l1
check_join db-oa-b oa-req-2 oa-db/creds/oa-b-l1
check_join k8s-oa-a oa-req-1 oa-k8s/creds/oa-a-l1
E8_CLASS="$(printf '%s\n' "$join" | jq -r '[.[].class_of_name] | if all(. == "clear") then "joined in clear" else "joined only by hash lookups (" + (map(select(. != "clear")) | length | tostring) + " of 3 names)" end')"
echo "  class: ${E8_CLASS}"
pass "E8: ${E8_CLASS}; two requesters give two different names, each with oa-approver's authorisation"

# ======================================================================================
step "E9 object lock, control after the retain-until date"
sleep_until $((T_RU + 5))
if [ "$E9_MODE" = "COMPLIANCE" ] || s3 head-object --bucket "$BUCKET" --key oa-a/access-1.json --version-id "$VID" >/dev/null 2>&1; then
  s3 delete-object --bucket "$BUCKET" --key oa-a/access-1.json --version-id "$VID" >/dev/null \
    || fail "E9 control: the version cannot be deleted after ${RU}"
  echo "  delete of the version after ${RU}: done"
fi
s3 list-object-versions --bucket "$BUCKET" | jq -r '((.Versions // []) + (.DeleteMarkers // []))[] | "\(.Key) \(.VersionId)"' \
  | while read -r k v; do s3 delete-object --bucket "$BUCKET" --key "$k" --version-id "$v" >/dev/null; done
s3 delete-bucket --bucket "$BUCKET"
echo "  bucket ${BUCKET} deleted"
unset S3_AK S3_SK
pass "E9: mode ${E9_MODE}; refused before the date, deleted after it; bucket removed"

# ======================================================================================
step "E12 observation, end: credential X after its 180 s lease"
sleep_until $((T_X + 185))
end=$((SECONDS + 30)); while role_exists "$UX" && [ "$SECONDS" -lt "$end" ]; do sleep 2; done
if role_exists "$UX"; then echo "  X (${UX}) $((SECONDS - T_X)) s after issue: still in pg_roles"; else echo "  X (${UX}) $((SECONDS - T_X)) s after issue: not in pg_roles"; fi
pass "E12 recorded (observation, no expected outcome)"

# ======================================================================================
step "E7 expiry: after the lease the service account and the RoleBinding are gone and the token is refused"
sleep_until $((T_E7 + K_LEASE))
end=$((SECONDS + 90))
while kc -n tenant-oa-a get serviceaccount "$K_SA" >/dev/null 2>&1; do
  [ "$SECONDS" -lt "$end" ] || fail "E7: service account ${K_SA} still exists 90 s after the lease end"
  sleep 3
done
echo "  service account gone $((SECONDS - T_E7)) s after the issue"
expect_eq "$(kc -n tenant-oa-a get rolebindings -o json | jq --arg sa "$K_SA" '[.items[] | select(any(.subjects[]?; .name == $sa))] | length')" "0" \
  "RoleBindings of ${K_SA} after the lease"
api_get "$K_TOKEN" /api/v1/namespaces/tenant-oa-a/pods
echo "  the same call after the lease: HTTP ${API_CODE}: $(printf '%s' "$API_BODY" | jq -r .message 2>/dev/null)"
[ "$API_CODE" = "401" ] || [ "$API_CODE" = "403" ] || fail "E7: the token still works after the lease (HTTP ${API_CODE})"
unset K_TOKEN
pass "E7: service account and RoleBinding deleted at lease end; the token is refused (HTTP ${API_CODE}), accepted before"

guard_pods
step "memory at the end"
record_memory "end of check.sh"
echo
echo "All assertions passed (PREFLIGHT, E1-E10, E12 recorded) in $((SECONDS - T0)) s."
