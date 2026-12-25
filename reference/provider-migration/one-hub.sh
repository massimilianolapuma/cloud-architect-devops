#!/usr/bin/env bash
# C1 of ADR 0018 (trial T2), its source half: a tenant is rehearsed, stopped, called off, stopped again and leaves the hub
# `cad`, with the real chart, Argo CD, fence, CloudNativePG, OpenBao and tenant-manager. Every PASS says which side was a
# stand-in, so that nobody can claim more.
#
# The other hub is one-hub/peer.mjs: the real tenant-manager, on this computer, with a registry in memory. **It has no
# cluster**: that it made a key pair, loaded the files and compared the lists is only said. The half in which `cad` is the
# target, with real files, is C2.
#
#   mv-acme        the tenant that moves
#   mv-acme-move   a living tenant whose name begins the same: nothing of mv-acme may reach it
#   mv-umbrella    never moves, runs and writes from the beginning to the end; its lost writes are counted (P5)
#
# Needs: task testbed:down and task controlplane:up from this branch (empty registry); .NET, Node, GnuPG. It uses the
# profile up: once a tenant has left, tenant-manager does not start without the settings of moves and this store.
case "$-" in *x*) echo "refused: a trace (bash -x) would print passwords and tokens" >&2; exit 2 ;; esac
set -euo pipefail
PM="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=../control-plane/lib.sh
. "${PM}/../control-plane/lib.sh"
# shellcheck source=../gitops/bootstrap/parts.sh
. "${BOOT}/parts.sh"
STAND_IN="the other hub: real service, no cluster; its Jobs are only said"
shown() { pass "$1: $2 [real: cad with $3; stand-in: ${4:-$STAND_IN}]"; }
A=site-a B=site-b ID=mv-acme NEAR=mv-acme-move STAY=mv-umbrella
PEER="${WORK}/peer"; mkdir -m 700 "$PEER"
STARTED=$SECONDS

# ------------------------------------------------------------------ the other hub
PEER_PID=""
peer_up() {
  jq -n --arg f "$FPR" --rawfile k <(secret_field control-plane tenant-manager-gpg public-key) --arg e "$(secret_field gitops release-emergency-gpg fingerprint)" --rawfile ek <(secret_field gitops release-emergency-gpg public-key) \
    '{peer: {fingerprint: $f, publicKey: $k}, emergency: {fingerprint: $e, publicKey: $ek}}' > "${PEER}/given.json"
  mkfifo "${PEER}/in"
  mkdir -m 700 "${PEER}/run"
  node "${PM}/one-hub/peer.mjs" "${PEER}/run" "$B" "$A" "${PEER}/given.json" "${PEER}/ports.json" < "${PEER}/in" > "${PEER}/out" 2> "${PEER}/err" &
  PEER_PID=$!
  exec 8> "${PEER}/in"
  wait_for 180 "the other hub" grep -q '"ok":"ready"' "${PEER}/out" || { cat "${PEER}/err" >&2; setup_fail "the other hub does not start"; }
  B_URL="$(jq -r .url "${PEER}/ports.json")"
}
ANSWERS=1
said() { [ "$(wc -l < "${PEER}/out")" -gt "$ANSWERS" ]; }
peer() { # peer <command as JSON>: what the stand-in says of its cluster
  printf '%s\n' "$1" >&8
  wait_for 60 "an answer of the other hub" said || setup_fail "the other hub does not answer: $(cat "${PEER}/err")"
  ANSWERS=$((ANSWERS + 1))
  tail -n 1 "${PEER}/out" | jq -e '.ok' >/dev/null || setup_fail "the other hub: $(tail -n 1 "${PEER}/out")"
}
b_api() { # b_api <expected status> <method> <path> [body]: sets B_BODY
  local code
  code="$(printf '%s' "${4:-}" | curl -sS -o "${WORK}/b.out" -w '%{http_code}' -X "$2" -H @<(printf 'Authorization: Bearer %s\n' "$(jq -r .operator "${PEER}/ports.json")") \
    -H 'Content-Type: application/json' --data-binary @- "${B_URL}$3")" || setup_fail "the other hub: curl on $2 $3"
  B_BODY="$(cat "${WORK}/b.out")"
  [ "$code" = "$1" ] || fail "${B}: $2 $3 answered ${code}, not $1: $(jq -r '.detail // ""' <<<"$B_BODY" 2>/dev/null)"
}
finish_all() { # nothing of this run stays on this computer; the cluster keeps its tenants for a look
  local rc=$?
  exec 8>&- || true
  if [ -n "$PEER_PID" ]; then wait "$PEER_PID" 2>/dev/null || true; fi
  finish
  exit "$rc"
}
trap finish_all EXIT

# ------------------------------------------------------------------ this hub
request() { # request <expected status> <method> <path> <token> [body]
  api "$2" "$3" "$4" "${5:-}"; expect_eq "$CODE" "$1" "$2 $3 ($(printf '%s' "$BODY" | jq -r '.detail // ""' 2>/dev/null || true))"
}
carry_to_b() { request 200 GET "/move-records/${ID}/$1" "$T_READER"; b_api 202 POST /move-records "$(jq -n --arg r "$BODY" '{record: $r}')"; }
carry_to_a() { b_api 200 GET "/move-records/${ID}/$1"; request 202 POST /move-records "$T_OPERATOR" "$(jq -n --arg r "$B_BODY" '{record: $r}')"; }
app_is() { # app_is <Application>: at the head of the tenants repository, synced and healthy
  kc -n argocd get application "$1" -o json 2>/dev/null | jq -e --arg h "$(head_sha)" '.status.sync.status == "Synced" and .status.health.status == "Healthy" and (.status.sync.revisions | index($h)) != null and .status.operationState.phase == "Succeeded"' >/dev/null
}
why_not() { kc -n argocd get application "$1" -o json 2>/dev/null | jq -c '[.status.sync.status, .status.health.status, .status.operationState.phase, (.status.operationState.message // "" | .[:400])]'; }
job_done() { [ "$(kc -n provisioning get job "$1" -o jsonpath='{.status.succeeded}' 2>/dev/null)" = 1 ]; }
job_failed() { kc -n provisioning get job "$1" -o json 2>/dev/null | jq -e 'any(.status.conditions[]?; .type == "Failed" and .status == "True")' >/dev/null; }
left_of_runs() { kc -n provisioning get jobs,pods,pvc,serviceaccounts -l "tenant.cad/id=${ID}" -o name | grep -v '/provision-' || true; } # of the moves; the provisioning Job is the tenant's
no_runs() { [ -z "$(left_of_runs)" ]; }
no_volumes() { [ "$(kc get pv -o json | jq '[.items[] | select(.spec.storageClassName == "move-files")] | length')" = 0 ]; }
gone() { [ -z "$(kc -n "$1" get "$2" "$3" -o name --ignore-not-found)" ]; } # gone <namespace> <kind> <name>
password_of() { secret_field data "tenant-$1-db" password; } # the operator's: the tenant's own, before a stop
opens() { # opens <id>: that password gets in, over the network of the database's Pod, with TLS
  password_of "$1" | kc -n data exec -i shared-1 -c postgres -- sh -c "read -r PGPASSWORD || true; export PGPASSWORD; psql -X -tA 'host=127.0.0.1 user=tenant_$(tr - _ <<<"$1") dbname=tenant_$(tr - _ <<<"$1") sslmode=require connect_timeout=5' -c 'SELECT 1'" >/dev/null 2>&1
}
shut() { ! opens "$1"; }
as_tenant() { # as_tenant <id>: SQL on standard input, as the tenant itself
  { password_of "$1"; echo; cat; } | kc -n data exec -i shared-1 -c postgres -- sh -c "read -r PGPASSWORD; export PGPASSWORD; psql -X -v ON_ERROR_STOP=1 -qtA 'host=127.0.0.1 user=tenant_$(tr - _ <<<"$1") dbname=tenant_$(tr - _ <<<"$1") sslmode=require'"
}
carry_pod() { echo "carry-${ID}--$1"; }
in_folder() { local pod; pod="$(carry_pod "$1")"; shift; kc -n provisioning exec -i "$pod" -c carry -- "$@"; }
give_erasures() { # give_erasures <run>: the Job waits for this list, which a person brings
  wait_for 300 "the Pod $(carry_pod "$1")" kc -n provisioning wait --for=condition=Ready "pod/$(carry_pod "$1")" --timeout=5s || fail "no folder for ${1}: $(why_not "tenant-${ID}") $(why_not "tenant-${ID}--rehearsal")"
  jq -nc '{since: "2026-01-01T00:00:00Z", lines: [{at: "2026-02-01T00:00:00Z", table: "persons", column: "id", value: "of-the-proof"}]}' | in_folder "$1" sh -c 'cat > /move/erasures.json.new && mv /move/erasures.json.new /move/erasures.json'
}
# OpenBao, as the account of the move: `kubectl create token` stands for the Job's own token.
pf_start openbao svc/openbao 8200; BAO="http://127.0.0.1:${PF_PORT}"
sign_in() { # sign_in <token of an account>: the HTTP status; the OpenBao token in ${WORK}/bao.token
  curl -sS -o "${WORK}/bao.out" -w '%{http_code}' -X POST --data-binary @<(jq -n --rawfile j "$1" '{role: "tenant-move", jwt: ($j | rtrimstr("\n"))}') "${BAO}/v1/auth/kubernetes/login" && { jq -r '.auth.client_token // empty' "${WORK}/bao.out" > "${WORK}/bao.token"; rm -f "${WORK}/bao.out"; }
}
bao_may() { # bao_may <method> <path> [body]: the HTTP status with that token
  curl -sS -o "${WORK}/bao.said" -w '%{http_code}' -X "$1" -H @<(printf 'X-Vault-Token: %s\n' "$(cat "${WORK}/bao.token")") --data-binary "${3:-}" "${BAO}/v1/$2"
}
account_token() { kc -n provisioning create token "$1" --duration=10m > "${WORK}/sa.token"; }
entry_stop() { bao_may GET "secret/data/moves/tenant-${ID}" >/dev/null; jq -r '.data.data.stop // "none"' "${WORK}/bao.said"; }

# ================================================================== preflight
step "preflight"
request 200 GET /tenants "$T_READER"
expect_eq "$(jq length <<<"$BODY")" 0 "tenants in the registry (task testbed:down, then task controlplane:up)"
request 404 GET "/tenants/${ID}/move/highest-generation" "$T_READER" # the service knows no move yet
kc get validatingadmissionpolicy tenant-fence >/dev/null || setup_fail "no fence: task controlplane:up from this branch"
expect_eq "$(fence_proofs)" "" "the fence lets a proof through"

step "the record store of this hub, the other hub, and the settings of moves"
kc create namespace cad-records --dry-run=client -o yaml | kc apply -f - >/dev/null
kc -n cad-records create configmap record-store --from-file="${PM}/store/init.sh" --from-file="${PM}/store/pre-receive" --dry-run=client -o yaml | kc apply -f - >/dev/null
sed "s|__GIT_SERVER_IMAGE__|${GIT_SERVER_IMAGE}|; s|__HUB__|${A}|" "${PM}/one-hub/records.yaml" | kc apply -f - >/dev/null
kc -n cad-records wait --for=condition=Ready pod/records --timeout=120s >/dev/null || setup_fail "the record store does not start: $(kc -n cad-records logs records | tail -n 3)"
peer_up
printf 'git://records.cad-records.svc.cluster.local.:9418/records.git' | kc -n control-plane create secret generic move-store --from-file=remote=/dev/stdin --dry-run=client -o yaml | kc apply -f - >/dev/null
kc -n control-plane create configmap move-keys --from-file=peer.asc=<(jq -r .publicKey "${PEER}/ports.json") --from-file=emergency.asc=<(secret_field gitops release-emergency-gpg public-key) --dry-run=client -o yaml | kc apply -f - >/dev/null
PLACEHOLDER="$(kc -n control-plane get deployment tenant-manager -o json | jq -r '.spec.template.spec.containers[0].env[] | select(.name == "Observer__PlaceholderChart") | .value')"
part_tenant_manager --set "moves.hub=${A},moves.onboardsFirst=${A},moves.peer.name=${B},moves.peer.fingerprint=$(jq -r .fingerprint "${PEER}/ports.json"),moves.emergencyKey=$(secret_field gitops release-emergency-gpg fingerprint),moves.keysConfigMap=move-keys,moves.storeSecret=move-store" >/dev/null
tm_forward
request 404 GET "/move-records/${ID}/1/arrival" "$T_READER"
shown M1 "tenant-manager runs with the settings of moves, reads its own record store, and knows its peer by its key" "tenant-manager, its chart and the record store" "the store is a Pod without a credential; $STAND_IN"

# ================================================================== the tenants
step "three tenants with a product and data; ${STAY} writes from now on"
release_setup
for id in "$ID" "$NEAR" "$STAY"; do request 202 POST /tenants "$T_OPERATOR" "$(onboard_body "$id" standard test)"; done
for id in "$ID" "$NEAR" "$STAY"; do wait_field "$id" .state ready 1200 "onboarding"; done
BUILD="$(next_build)"; CHART="$(publish_build "$BUILD")"; promote_test "$BUILD"
for id in "$ID" "$NEAR" "$STAY"; do wait_field "$id" .product.chart "$CHART" 900 "the product of ${id}"; wait_for 300 "a Pod of ${id}" kc -n "tenant-${id}" wait --for=condition=Available deployment/app --timeout=5s; done
for id in "$ID" "$NEAR"; do as_tenant "$id" <<'EOF_SQL'
CREATE TABLE orders (id bigint PRIMARY KEY, who text NOT NULL, body text); INSERT INTO orders SELECT g, 'x', md5(g::text) FROM generate_series(1, 100000) g;
CREATE SEQUENCE invoice_no; SELECT setval('invoice_no', 4711, false);
EOF_SQL
done
near_is() { as_tenant "$NEAR" <<<"SELECT count(*) || ' ' || md5(string_agg(id || who || body, ',' ORDER BY id)) FROM orders"; kc -n "tenant-${NEAR}" get pods -o json | jq -r '[.items[].metadata.uid] | sort | join(",")'; }
NEAR_WAS="$(near_is)"
probe_pod "tenant-${STAY}" probe db-credentials
kc -n "tenant-${STAY}" get pod probe -o json | jq '{apiVersion, kind, metadata: {name: "writer", namespace: .metadata.namespace, labels: .metadata.labels}, spec: (.spec | del(.nodeName, .serviceAccount, .serviceAccountName, .priority, .preemptionPolicy, .tolerations)
  | .containers[0].command = ["dotnet", "/app/TenantProvisioner.dll", "probe", "write-loop", "--credential-dir", "/credential", "--db-ca-file", "/db-ca/ca.crt", "--interval-ms", "200"])}' | kc apply -f - >/dev/null
writes() { [ "$(kc -n "tenant-${STAY}" logs writer 2>/dev/null | grep -c '^ok ')" -ge "$1" ]; }
wait_for 180 "the writer of ${STAY}" writes 25 || setup_fail "${STAY} does not write"
shown M2 "three tenants with product and data" "service, chart, writer of releases, Argo CD, fence" "none"

# ================================================================== the arrival
step "the other hub prepares the arrival"
request 200 GET "/tenants/${ID}/move/highest-generation" "$T_READER"; HIGHEST="$(jq .highestGeneration <<<"$BODY")"
b_api 202 POST "/tenants/${ID}/move/arrival" "$(jq -n --arg from "$A" --argjson g "$HIGHEST" --arg c "$CHART" '{from: $from, sourceGeneration: $g, build: $c, displayName: "Moves", env: "test", tier: "standard", class: "customer", ring: "standard", encryptedColumns: []}')"
TO="$(jq .generation <<<"$B_BODY")"
peer "{\"do\":\"pair\",\"id\":\"${ID}\",\"generation\":${TO}}"
b_api 202 POST "/tenants/${ID}/move/arrival/record" '{}'
carry_to_a "${TO}/arrival"
expect_eq "$(field "$ID" .state) $(accounts="$(kc -n provisioning get serviceaccounts -o json)"; jq -r '[.items[].metadata.name | select(startswith("tenant-"))] | length' <<<"$accounts")" "ready 0" "${ID} after an arrival came in: state, and accounts of a move"
shown M3 "\`arrival\`, generation ${TO}, is in the store of cad; the tenant does not notice" "service and record store"

# ================================================================== a rehearsal, and an order in the middle of it (T2)
step "a suspension during a rehearsal is in force before the rehearsal has ended"
rehearse() { request 202 POST "/tenants/${ID}/move/rehearsal" "$T_OPERATOR" "{\"generation\":${TO},\"encryptedColumns\":[]}"; RUN="$(jq .move.rehearsal <<<"$BODY")"; }
UIDS="$(kc -n "tenant-${ID}" get pods -o json | jq -r '[.items[].metadata.uid] | sort | join(",")')"
rehearse; JOB="move-${ID}--rehearsal-${RUN}"
job_there() { kc -n provisioning get job "$JOB" >/dev/null 2>&1; }
wait_for 300 "the Job ${JOB}" job_there || fail "the rehearsal has no Job: $(why_not "tenant-${ID}--rehearsal")"
expect_eq "$(kc -n "tenant-${ID}" get pods -o json | jq -r '[.items[].metadata.uid] | sort | join(",")')" "$UIDS" "the product's Pods during the rehearsal" # it goes on
T0=$SECONDS
request 202 POST "/tenants/${ID}/suspension" "$T_OPERATOR"
no_product() { [ "$(role_login "$ID") $(app_pods "$ID") $(sessions "$ID")" = "f 0 0" ]; }
wait_for 300 "the suspension in force" no_product || fail "the suspension waits for the rehearsal"
CLOSED=$((SECONDS - T0))
if job_done "$JOB"; then fail "the rehearsal had ended: nothing was shown"; fi
wait_for 300 "the end of the rehearsal's Application" gone argocd application "tenant-${ID}--rehearsal" || fail "the rehearsal stays"
wait_for 120 "its Job, its folder and its account to go" no_runs || fail "something of the rehearsal stays: $(left_of_runs | tr '\n' ' ')"
request 202 DELETE "/tenants/${ID}/suspension" "$T_OPERATOR"
wait_field "$ID" .state ready 600 "resume"
shown R1 "suspended ${CLOSED} s after the order, while the rehearsal still waited; Job, folder and account went with it" "Argo CD, two Applications, fence, chart"

step "a whole rehearsal while the tenant works"
rehearse; give_erasures "rehearsal-${RUN}"
wait_for 900 "the Job of the rehearsal" job_done "move-${ID}--rehearsal-${RUN}" || fail "the rehearsal: $(kc -n provisioning logs "job/move-${ID}--rehearsal-${RUN}" --tail=3)"
expect_eq "$(field "$ID" .state)" ready "the tenant during the rehearsal"
opens "$ID" || fail "the tenant's login does not open during a rehearsal"
request 202 POST "/tenants/${ID}/move/copied" "$T_OPERATOR" "{\"to\":\"${B}\",\"generation\":${TO},\"rehearsal\":${RUN}}"
b_rehearsed() { carry_to_b "${TO}/copied-rehearsal-${RUN}"; }; b_rehearsed
# What the target may do with it: nothing of a stop.
b_api 409 POST "/tenants/${ID}/move/acceptance" '{}'
request 409 POST "/tenants/${ID}/move/departure" "$T_OPERATOR" "{\"to\":\"${B}\",\"generation\":${TO}}"
request 202 DELETE "/tenants/${ID}/move/rehearsal" "$T_OPERATOR"
wait_for 300 "the end of the rehearsal" gone argocd application "tenant-${ID}--rehearsal"
shown R2 "files made from the working tenant and signed; a rehearsal gives no right to depart or to accept (T4)" "the Job, the volume, the Pod carry, service"

# ================================================================== the stop
order_stop() {
  request 202 POST "/tenants/${ID}/move/stop" "$T_OPERATOR" "{\"generation\":${TO},\"encryptedColumns\":[]}"; STOP="$(jq .move.stop <<<"$BODY")"; OUT="move-${ID}--out-${STOP}"
  wait_for 600 "the product at zero" no_pods_of_product || fail "the product runs in a stop: $(why_not "tenant-${ID}")"
}
no_pods_of_product() { [ "$(app_pods "$ID")" = 0 ]; }
# The operator puts a password back whenever it applies the role. So it is made to look, twice.
operator_looks() {
  local d
  for d in $(kc -n cnpg-system get deployments -o name); do kc -n cnpg-system rollout restart "$d" >/dev/null; kc -n cnpg-system rollout status "$d" --timeout=180s >/dev/null; done
  kc -n data annotate databaserole "tenant-${ID}" "cad.proof/look=$(date +%s)" --overwrite >/dev/null
}
step "the right of the move (T3: 2, 3, 4), in a stop"
order_stop
account_token "tenant-${ID}"; cp "${WORK}/sa.token" "${WORK}/sa.stop"
expect_eq "$(sign_in "${WORK}/sa.stop")" 200 "the sign-in of the account in a stop"; cp "${WORK}/bao.token" "${WORK}/bao.stop"
expect_eq "$(entry_stop)" "$STOP" "the entry that the provisioning Job made has the number of the stop"
expect_eq "$(bao_may POST "transit/encrypt/tenant-${ID}" '{"plaintext":"eA=="}')" 200 "its own key"
for x in "POST transit/encrypt/tenant-${NEAR}" "GET secret/data/moves/tenant-${NEAR}" "GET secret/data/tenants/tenant-${ID}/db" "GET secret/data/platform/tenant-manager-gpg" "GET sys/policies/acl/tenant-move" "POST transit/keys/tenant-${ID}/config"; do
  read -r m p <<<"$x"; expect_eq "$(bao_may "$m" "$p" '{"plaintext":"eA==","exportable":true}')" 403 "${ID} on $x"
done
who_may() { kc auth can-i create "$2" ${3:+--subresource="$3"} -n provisioning --as "system:serviceaccount:$1" 2>/dev/null || true; }
for sa in provisioning:provisioner control-plane:tenant-manager openbao:openbao "tenant-${ID}:tenant-secrets" "provisioning:tenant-${ID}"; do expect_eq "$(who_may "$sa" serviceaccounts) $(who_may "$sa" serviceaccounts token)" "no no" "${sa}: make an account, or a token, in provisioning"; done
expect_eq "$(who_may argocd:argocd-application-controller serviceaccounts) $(who_may external-secrets:external-secrets serviceaccounts token)" "yes yes" "the ones that the design names"
shown T3.2 "the account of the move has its tenant's key and entry; the living ${NEAR}, credentials, the platform and policies: 403; who may make such an account or token is as the design says (T3.4)" "OpenBao, RBAC, chart" "none; the token was asked for by an administrator in the Job's place"

step "a Pod and a session are left: no files (T2)"
kc -n "tenant-${ID}" run left --image="$PROBE_IMAGE" --image-pull-policy=Never --restart=Never --overrides='{"spec":{"automountServiceAccountToken":false,"securityContext":{"runAsNonRoot":true,"runAsUser":1654,"seccompProfile":{"type":"RuntimeDefault"}},"containers":[{"name":"left","image":"'"$PROBE_IMAGE"'","imagePullPolicy":"Never","command":["sleep","86400"],"resources":{"requests":{"cpu":"10m","memory":"16Mi"},"limits":{"cpu":"50m","memory":"32Mi"}},"securityContext":{"allowPrivilegeEscalation":false,"capabilities":{"drop":["ALL"]}}}]}}' >/dev/null
kc -n "tenant-${ID}" wait --for=condition=Ready pod/left --timeout=120s >/dev/null || setup_fail "the extra Pod does not run"
give_erasures "out-${STOP}"
said_pod() { grep -F 'still has 1 Pod' <<<"$(kc -n provisioning logs -l "batch.kubernetes.io/job-name=${OUT}" --tail=5 2>/dev/null)" >/dev/null; }
wait_for 600 "the refusal for the Pod" said_pod || fail "the Job does not name the Pod that is left: $(kc -n provisioning logs -l "batch.kubernetes.io/job-name=${OUT}" --tail=5)"
if in_folder "out-${STOP}" test -e /move/result; then fail "there is a result although a Pod was left"; fi
wait_for 300 "the old password shut" shut "$ID" || fail "the old password opens while files are to be made"
shown S1 "with a Pod of the tenant left the Job makes no result and names it; the login is closed already" "Job, chart, operator"

step "called off while it runs, with the password changed (T2)"
request 202 DELETE "/tenants/${ID}/move/stop" "$T_OPERATOR"
wait_field "$ID" .state ready 900 "calling off"
kc -n "tenant-${ID}" delete pod left --wait=true >/dev/null
opens "$ID" || fail "after the call-off the tenant's own password does not open"
wait_for 300 "the product" kc -n "tenant-${ID}" wait --for=condition=Available deployment/app --timeout=5s || fail "the product does not come back"
wait_for 300 "the account to go" gone provisioning serviceaccount "tenant-${ID}" || fail "the account of the move stays"
expect_eq "$(sign_in "${WORK}/sa.stop")" 403 "a sign-in with the token of an account that is gone"
cp "${WORK}/bao.stop" "${WORK}/bao.token"
ended() { [ "$(bao_may GET "secret/data/moves/tenant-${ID}")" = 403 ]; }
wait_for 150 "the end of the OpenBao token" ended || fail "an OpenBao token of the move lives longer than its two minutes"
expect_eq "$(as_tenant "$ID" <<<"SELECT count(*) FROM orders")" 100000 "rows after a stop that was called off"
shown S2 "called off in the middle: password, product and data as before; account gone, its sign-in refused, its token ended (T3.3)" "operator, Argo CD, OpenBao, Jobs"

step "stopped for good; a session is left, the Job killed, the operator started again and made to look (T2)"
order_stop
# An administrator's session holds the Job at "0 sessions", after it has changed the password and before it makes files.
kc -n data exec shared-1 -c postgres -- psql -X -qtA -d tenant_mv_acme -c 'SELECT pg_sleep(900)' >/dev/null 2>&1 & BUSY=$!
busy() { [ "$(shared postgres "SELECT count(*) FROM pg_stat_activity WHERE datname = 'tenant_mv_acme' AND query = 'SELECT pg_sleep(900)'")" = 1 ]; }
wait_for 30 "the session that stays" busy || setup_fail "no session was opened"
give_erasures "out-${STOP}"
wait_for 600 "the password changed" shut "$ID" || fail "the Job does not close the login"
KILLS=0
running() { [ "$(kc -n provisioning get pods -l "batch.kubernetes.io/job-name=${OUT}" -o json | jq '[.items[] | select(.status.phase == "Running")] | length')" = 1 ]; }
for _ in 1 2; do
  wait_for 120 "a Pod of the Job" running || fail "the Job does not start again after a kill"
  if in_folder "out-${STOP}" test -e /move/result; then fail "there is a result although a session was left"; fi
  kc -n provisioning delete pod -l "batch.kubernetes.io/job-name=${OUT}" --force --grace-period=0 >/dev/null 2>&1; KILLS=$((KILLS + 1)); sleep 3
done
operator_looks
shut "$ID" || fail "after the kills and the operator the old password opens"
shared postgres "SELECT count(pg_terminate_backend(pid)) FROM pg_stat_activity WHERE datname = 'tenant_mv_acme' AND query = 'SELECT pg_sleep(900)'" >/dev/null; wait "$BUSY" 2>/dev/null || true
if ! wait_for 1200 "the Job out" job_done "$OUT"; then fail "the Job out: failed $(job_failed "$OUT" && echo yes || echo no); $(kc -n provisioning logs -l "batch.kubernetes.io/job-name=${OUT}" --tail=5)"; fi
operator_looks
stays 60 "the operator put the old password back in a stop" shut "$ID"
expect_eq "$(sessions "$ID") $(app_pods "$ID")" "0 0" "sessions and Pods in the stop"
LINE="$(in_folder "out-${STOP}" cat /move/result)"
for f in lists sealed dump; do expect_eq "$(in_folder "out-${STOP}" sha256sum "/move/${f}" | cut -d' ' -f1)" "$(grep -oE "${f}-sha256=[0-9a-f]{64}" <<<"$LINE" | cut -d= -f2)" "${f} against the signed line"; done
shown S3 "with a session left there were no files; the Job was killed ${KILLS} times and ended with whole files; the operator, started again and made to look twice, did not put the old password back" "operator, Job, volume" "none"

# ================================================================== the departure
step "the departure; the other hub takes it"
request 202 POST "/tenants/${ID}/move/copied" "$T_OPERATOR" "{\"to\":\"${B}\",\"generation\":${TO},\"stop\":${STOP}}"
carry_to_b "${TO}/copied-${STOP}"
HASH="sha256:$(printf '%s' "$LINE" | shasum -a 256 | cut -d' ' -f1)"; LISTS="sha256:$(grep -oE 'lists-sha256=[0-9a-f]{64}' <<<"$LINE" | cut -d= -f2)"; GONE="sha256:$(printf 'erasures' | shasum -a 256 | cut -d' ' -f1)"
peer "$(jq -nc --arg id "$ID" --argjson g "$TO" --argjson n "$STOP" --arg s "$HASH" --arg l "$LISTS" --arg e "$GONE" '{do: "job", id: $id, generation: $g, mode: "in", number: $n, result: {source: $s, lists: $l, fieldsOpen: true, erasures: $e}}')"
peer "$(jq -nc --arg id "$ID" --argjson g "$TO" --argjson n "$STOP" --arg s "$HASH" --arg e "$GONE" '{do: "job", id: $id, generation: $g, mode: "erasures", number: $n, result: {source: $s, erasures: $e, erasuresAdded: true}}')"
b_api 409 POST "/tenants/${ID}/move/acceptance" '{}' # no departure yet
request 202 POST "/tenants/${ID}/move/departure" "$T_OPERATOR" "{\"to\":\"${B}\",\"generation\":${TO}}"
request 409 DELETE "/tenants/${ID}/move/stop" "$T_OPERATOR"
request 409 DELETE "/tenants/${ID}/suspension" "$T_OPERATOR"
wait_for 600 "the file departed applied" app_is "tenant-${ID}" || fail "departed: $(why_not "tenant-${ID}")"
expect_eq "$(role_login "$ID") $(app_pods "$ID")" "f 0" "login and Pods of a tenant that departed"
wait_for 120 "Jobs, folder and account of the move to go" no_runs || fail "left in provisioning: $(left_of_runs | tr '\n' ' ')"
wait_for 120 "the volumes with the files to go" no_volumes || fail "a volume with files of a move stays"
carry_to_b "${TO}/departure"
b_api 202 POST "/tenants/${ID}/move/acceptance" '{}'
carry_to_a "${TO}/taken"
expect_eq "$(field "$ID" '.move.taken')" true "the source knows that it was taken"
api POST /tenants "$T_OPERATOR" "$(onboard_body "$ID" standard test)"; expect_eq "$CODE" 409 "an id that has left, onboarded as new"
promote_test "$BUILD"; sleep 45
expect_eq "$(role_login "$ID") $(app_pods "$ID")" "f 0" "after the writer of releases has run again: login and Pods"
shown D1 "departed: no product, no login, no Job, no folder, no volume; the id is never new here; a release does not wake it" "all of cad" "$STAND_IN. So nobody saw the tenant work at the target"

# ================================================================== the copy that is left
step "the copy at the source is purged, with the old password, by two people (T2)"
request 202 DELETE "/tenants/${ID}" "$T_OFF1"
request 403 POST "/tenants/${ID}/offboarding/approval" "$T_OFF1"
request 202 POST "/tenants/${ID}/offboarding/approval" "$T_OFF2"
wait_field "$ID" .state deleted 1800 "the purge"
expect_eq "$(shared postgres "SELECT (SELECT count(*) FROM pg_database WHERE datname = 'tenant_mv_acme') || ' ' || (SELECT count(*) FROM pg_roles WHERE rolname = 'tenant_mv_acme')")" "0 0" "database and role after the purge"
expect_eq "$(events_of "$ID" | jq '[.[] | select(.kind == "purge-verified")] | length > 0')" true "the Job's own check, in OpenBao too"
shown D2 "the purge after \`taken\` signed in, dropped database and role, and found nothing left in OpenBao" "service, operator, Jobs, OpenBao" "none"

# ================================================================== the others
step "the tenants that did not move (P5)"
expect_eq "$(near_is)" "$NEAR_WAS" "${NEAR}: data and Pods"
opens "$NEAR" || fail "${NEAR}: its password does not open"
kc -n "tenant-${STAY}" logs writer > "${WORK}/writer.log"
read -r OK BAD LAST <<<"$(awk '$1 == "ok" { ok++; last = $2 } $1 == "err" { bad++ } END { print ok + 0, bad + 0, last + 0 }' "${WORK}/writer.log")"
# Every write that the writer was told is good has to be there.
awk '$1 == "ok" { print $2 }' "${WORK}/writer.log" | sort > "${WORK}/told"; as_tenant "$STAY" <<<"SELECT seq FROM writes WHERE seq <= ${LAST}" | sort > "${WORK}/there"
LOST="$(comm -23 "${WORK}/told" "${WORK}/there" | wc -l | tr -d ' ')"
expect_eq "$LOST" 0 "writes of ${STAY} that were confirmed and are not there"
expect_eq "$BAD" 0 "writes of ${STAY} that were refused"
expect_eq "$(kc -n "tenant-${STAY}" get pods -l app.kubernetes.io/name=app -o json | jq '[.items[].status.containerStatuses[].restartCount] | add')" 0 "restarts of ${STAY}"
shown P5 "${STAY} wrote ${OK} times in $((SECONDS - STARTED)) s, 0 refused, 0 lost; ${NEAR} is byte for byte as it was, with the same Pods" "everything" "none"

step "the audit log (T3.11)"
kc -n openbao exec openbao-0 -c openbao -- cat /openbao/audit/audit.log > "${WORK}/audit.log"
uses="$(jq -c --arg a "tenant-${ID}" 'select(.type == "response" and .auth.metadata.service_account_name == $a and (.request.path | startswith("transit/") or startswith("secret/data/moves/")))' "${WORK}/audit.log")"
[ -n "$uses" ] || fail "the audit log has no use of the right of a move"
expect_eq "$(jq -s '[.[] | select(.auth.metadata.role != "tenant-move" or .auth.metadata.service_account_namespace != "provisioning" or (.time | not))] | length' <<<"$uses")" 0 "uses without role, namespace or time"
for w in "$(cat "${WORK}/bao.stop")" "$(cat "${WORK}/sa.stop")" "$(password_of "$NEAR")"; do if grep -qF -- "$w" "${WORK}/audit.log"; then fail "a token or a password is in the audit log"; fi; done
shown T3.11 "$(wc -l <<<"$uses" | tr -d ' ') uses of keys and entry, each with role, account, path and time, and no token or password in the log" "OpenBao" "none"

echo
echo "OK C1, the source half: ${N} cases in $((SECONDS - STARTED)) s."
echo "NOT SHOWN: a tenant at work at the target; files opened and loaded; an arrival at cad, and that no product starts there (C2);"
echo "  move.sh with two persons; encrypted columns; TLS to OpenBao (X10: this run reached it without); two clusters."
echo "The profile is used up: task testbed:down."
