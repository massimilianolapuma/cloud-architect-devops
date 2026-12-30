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
#   mv-back        leaves too; its return is agreed to by two people, removes the old copy, and is given up
#   mv-acme-move   a living tenant whose name begins the same: nothing of mv-acme may reach it
#   mv-umbrella    never moves, runs and writes from the beginning to the end; its lost writes are counted (P5)
#
# The task runs testbed:down and the bootstrap first, with CAD_PODS_WAIT_SECONDS=120: the registry has to be empty.
# Needs .NET, Node, GnuPG. It uses the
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
A=site-a B=site-b ID=mv-acme BACK=mv-back NEAR=mv-acme-move STAY=mv-umbrella
PEER="${WORK}/peer"; mkdir -m 700 "$PEER"
STARTED=$SECONDS
# shellcheck source=one-hub/lib.sh
. "${PM}/one-hub/lib.sh"

set_up

# ================================================================== the tenants
step "four tenants with a product and data; ${STAY} writes from now on"
tenants_up "$ID" "$NEAR" "$BACK"
shown M2 "four tenants with product and data" "service, chart, writer of releases, Argo CD, fence" "none"

# L12, added on 2026-12-27, NOT RUN YET: here and where it is named below.
step "two of them get a login of a release"
give_logins "$ID" '["9.1","owner"]'; give_logins "$BACK" '["9.2","owner"]'
expect_eq "$(as_release "$ID" 9.1 'SELECT 1')" 1 "a sign-in as release 9.1"
shown L12a "a list of logins, applied while the product runs; the arrival takes it along" "service, chart, operator, Job" "none"

# ================================================================== the arrival
step "the other hub prepares the arrival"
arrive_there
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

# An administrator's session holds the Job at "0 sessions", after it has changed the password and before it makes files.
hold_session() {
  kc -n data exec shared-1 -c postgres -- psql -X -qtA -d tenant_mv_acme -c 'SELECT pg_sleep(1800)' >/dev/null 2>&1 & BUSY=$!
  wait_for 30 "the session that stays" busy || setup_fail "no session was opened"
}
busy() { [ "$(shared postgres "SELECT count(*) FROM pg_stat_activity WHERE datname = 'tenant_mv_acme' AND query = 'SELECT pg_sleep(1800)'")" = 1 ]; }
end_session() { shared postgres "SELECT count(pg_terminate_backend(pid)) FROM pg_stat_activity WHERE datname = 'tenant_mv_acme' AND query = 'SELECT pg_sleep(1800)'" >/dev/null; wait "$BUSY" 2>/dev/null || true; }
no_result() { if in_folder "out-${STOP}" test -e /move/result; then fail "there is a result although $1"; fi; }
said_of_out() { grep -F "$1" <<<"$(kc -n provisioning logs -l "batch.kubernetes.io/job-name=${OUT}" --tail=20 2>/dev/null)" >/dev/null; }
call_off() { # the stop: the tenant is as it was
  request 202 DELETE "/tenants/${ID}/move/stop" "$T_OPERATOR"
  wait_field "$ID" .state ready 900 "calling off"
  opens "$ID" || fail "after the call-off the tenant's own password does not open"
  wait_for 300 "the product" kc -n "tenant-${ID}" wait --for=condition=Available deployment/app --timeout=5s || fail "the product does not come back"
  wait_for 300 "the account to go" gone provisioning serviceaccount "tenant-${ID}" || fail "the account of the move stays"
}

step "a Pod is left: one wait, no files, and nothing was changed (T2)"
WAIT="$(pods_wait)"; note "the Job waits ${WAIT} s for the Pods"
kc -n "tenant-${ID}" run left --image="$PROBE_IMAGE" --image-pull-policy=Never --restart=Never --overrides='{"spec":{"automountServiceAccountToken":false,"securityContext":{"runAsNonRoot":true,"runAsUser":1654,"seccompProfile":{"type":"RuntimeDefault"}},"containers":[{"name":"left","image":"'"$PROBE_IMAGE"'","imagePullPolicy":"Never","command":["sleep","86400"],"resources":{"requests":{"cpu":"10m","memory":"16Mi"},"limits":{"cpu":"50m","memory":"32Mi"}},"securityContext":{"allowPrivilegeEscalation":false,"capabilities":{"drop":["ALL"]}}}]}}' >/dev/null
kc -n "tenant-${ID}" wait --for=condition=Ready pod/left --timeout=120s >/dev/null || setup_fail "the extra Pod does not run"
give_erasures "out-${STOP}"
wait_for $((WAIT + 600)) "the end of the wait" job_failed "$OUT" || fail "the Job does not end for the Pod that is left: $(kc -n provisioning logs -l "batch.kubernetes.io/job-name=${OUT}" --tail=5)"
said_of_out 'still has 1 Pod' || fail "the Job does not name the Pod that is left"
expect_eq "$(kc -n provisioning get pods -l "batch.kubernetes.io/job-name=${OUT}" -o json | jq -r '[.items[].status.containerStatuses[0].state.terminated.exitCode] | join(" ")')" 12 "the exit codes of the tries: one, with the code of its own"
no_result "a Pod was left"
opens "$ID" || fail "the old password does not open, although the Job never came to the login"
# The first token of the account may be over by now: another one, for what the call-off has to end.
account_token "tenant-${ID}"; cp "${WORK}/sa.token" "${WORK}/sa.stop"
expect_eq "$(sign_in "${WORK}/sa.stop")" 200 "the sign-in before the call-off"; cp "${WORK}/bao.token" "${WORK}/bao.stop"
expect_eq "$(entry_stop) $(jq -r '.data.data | if .password == null then "no password" else "a password" end' "${WORK}/bao.said")" "${STOP} no password" "the entry of the stop"
rm -f "${WORK}/bao.said"
shown S1 "with a Pod of the tenant left the Job waits ${WAIT} s once, names it and ends with 12; no second try, no result, and the login was never touched" "Job, chart, operator"

step "called off, first with nothing changed, then while it runs with the password changed (T2)"
call_off
kc -n "tenant-${ID}" delete pod left --wait=true >/dev/null
expect_eq "$(sign_in "${WORK}/sa.stop")" 403 "a sign-in with the token of an account that is gone"
cp "${WORK}/bao.stop" "${WORK}/bao.token"
ended() { [ "$(bao_may GET "secret/data/moves/tenant-${ID}")" = 403 ]; }
wait_for 150 "the end of the OpenBao token" ended || fail "an OpenBao token of the move lives longer than its two minutes"
order_stop; hold_session; give_erasures "out-${STOP}"
wait_for 600 "the password changed" shut "$ID" || fail "the Job does not close the login"
no_result "a session was left"
call_off; end_session
expect_eq "$(as_tenant "$ID" <<<"SELECT count(*) FROM orders")" 100000 "rows after a stop that was called off"
shown S2 "called off after the wait, and in the middle: password, product and data as before; account gone, its sign-in refused, its token ended (T3.3)" "operator, Argo CD, OpenBao, Jobs"

step "stopped while a migration runs: the login stays open until it has ended (T2)"
probe_pod "tenant-${ID}" migration db-credentials # in the place of the product's migration: a Pod with the tenant's own login
# L12: a process of release 9.1 that hangs has a session from before the stop. Its login is off from the stop on, which ends no session.
as_release "$ID" 9.1 'SELECT pg_sleep(3600)' >/dev/null 2>&1 & LOGIN_SESSION=$!
release_in() { [ "$(release_sessions "$ID" 9.1)" = 1 ]; }
wait_for 60 "the session of release 9.1" release_in || setup_fail "no session of release 9.1 was opened"
order_stop; hold_session; give_erasures "out-${STOP}"
wait_for 300 "the Job to say that it waits" said_of_out 'waits for 1 Pod(s)' || fail "the Job does not wait for the Pod: $(kc -n provisioning logs -l "batch.kubernetes.io/job-name=${OUT}" --tail=5)"
expect_eq "$(probe "tenant-${ID}" migration exec --db tenant_mv_acme --sql "CREATE TABLE migrated (step int); INSERT INTO migrated VALUES (1); SELECT count(*) FROM migrated")" 1 "what the migration writes with a new sign-in while the Job waits"
no_result "a migration ran"
kc -n "tenant-${ID}" delete pod migration --grace-period=5 --wait=true >/dev/null
wait_for 600 "the password changed" shut "$ID" || fail "the Job does not close the login once the Pod is gone"
shown S4 "with a Pod that still works the Job waits and the login opens; once the Pod is gone the login is closed" "Job, chart, operator" "the Pod: made by this script, not a migration of the product"

step "the same stop: a session is left, the Job killed, the operator started again and made to look (T2)"
KILLS=0
running() { [ "$(kc -n provisioning get pods -l "batch.kubernetes.io/job-name=${OUT}" -o json | jq '[.items[] | select(.status.phase == "Running")] | length')" = 1 ]; }
for _ in 1 2; do
  wait_for 120 "a Pod of the Job" running || fail "the Job does not start again after a kill"
  no_result "a session was left"
  kc -n provisioning delete pod -l "batch.kubernetes.io/job-name=${OUT}" --force --grace-period=0 >/dev/null 2>&1; KILLS=$((KILLS + 1)); sleep 3
done
operator_looks
shut "$ID" || fail "after the kills and the operator the old password opens"
end_session
wait "$LOGIN_SESSION" 2>/dev/null || true
# The session of a killed Pod, and the lock with it, is given up by the server after 30 s. Nobody helps.
if ! wait_for 300 "the Job out" job_done "$OUT"; then fail "the Job out: failed $(job_failed "$OUT" && echo yes || echo no); $(kc -n provisioning logs -l "batch.kubernetes.io/job-name=${OUT}" --tail=5)"; fi
operator_looks
stays 60 "the operator put the old password back in a stop" shut "$ID"
expect_eq "$(sessions "$ID") $(app_pods "$ID")" "0 0" "sessions and Pods in the stop"
expect_eq "$(release_sessions "$ID" 9.1)" 0 "L12: sessions of release 9.1 after the Job"
case "$(as_release "$ID" 9.1 'SELECT 1' || true)" in *"not permitted to log in"*) ;; *) fail "L12: release 9.1 still signs in during the stop" ;; esac
shown L12b "in a stop the session of a release's login is ended by the Job, and its login is off" "chart, operator, Job" "none"
LINE="$(in_folder "out-${STOP}" cat /move/result)"
for f in lists sealed dump; do expect_eq "$(in_folder "out-${STOP}" sha256sum "/move/${f}" | cut -d' ' -f1)" "$(grep -oE "${f}-sha256=[0-9a-f]{64}" <<<"$LINE" | cut -d= -f2)" "${f} against the signed line"; done
grep -F migrated <<<"$(in_folder "out-${STOP}" cat /move/lists)" >/dev/null || fail "what the migration wrote is not in the lists"
shown S3 "with a session left there were no files; the Job was killed ${KILLS} times and ended with whole files; the operator, started again and made to look twice, did not put the old password back" "operator, Job, volume" "none"

# ================================================================== the departure
step "the departure; the other hub takes it"
depart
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
# ================================================================== a return that is given up (D5c)
step "${BACK} leaves, two people agree to its return, and the return is given up"
ID="$BACK"
# The release of D1 gave it another build, and an arrival is prepared with the one that the source runs.
CHART="$(field "$ID" .product.chart)"
arrive_there; order_stop; give_erasures "out-${STOP}"
wait_for 900 "the Job out" job_done "$OUT" || fail "the Job out of ${ID}"
LINE="$(in_folder "out-${STOP}" cat /move/result)"; depart
b_api 200 GET "/tenants/${ID}/move/highest-generation"; FROM="$(jq .highestGeneration <<<"$B_BODY")"
home() { jq -nc --arg from "$B" --argjson g "$FROM" --arg c "$CHART" '{from: $from, sourceGeneration: $g, build: $c, displayName: "Comes back", env: "test", tier: "standard", class: "customer", ring: "standard", encryptedColumns: [], logins: ["9.3", "owner"]}'; } # L12: another list than that of the copy
request 409 POST "/tenants/${ID}/move/arrival" "$T_OPERATOR" "$(home)" # nobody agreed that the copy goes
request 202 POST "/tenants/${ID}/move/arrival/agreement" "$T_OFF1" "{\"from\":\"${B}\",\"sourceGeneration\":${FROM}}"
request 403 POST "/tenants/${ID}/move/arrival/agreement" "$T_OFF1" "{\"from\":\"${B}\",\"sourceGeneration\":${FROM}}"
request 202 POST "/tenants/${ID}/move/arrival/agreement" "$T_OFF2" "{\"from\":\"${B}\",\"sourceGeneration\":${FROM}}"
expect_eq "$(shared postgres "SELECT count(*) FROM pg_database WHERE datname = 'tenant_mv_back'")" 1 "the copy before the return"
expect_eq "$(left_of_login "$ID" 9.2)" "1 4" "L12: the login of the old copy: role, and its objects"
request 202 POST "/tenants/${ID}/move/arrival" "$T_OPERATOR" "$(home)"; NEW="$(jq .generation <<<"$BODY")"
old_gone() { [ "$(shared postgres "SELECT (SELECT count(*) FROM pg_database WHERE datname = 'tenant_mv_back') || ' ' || (SELECT count(*) FROM pg_roles WHERE rolname = 'tenant_mv_back')")" = "0 0" ]; }
wait_for 900 "the old copy to go" old_gone || fail "the old copy stays: $(why_not "tenant-${ID}")"
wait_for 900 "the pair, once the old copy was seen gone" job_done "move-${ID}--pair-${NEW}" || fail "no pair: $(why_not "tenant-${ID}")"
expect_eq "$(left_of_login "$ID" 9.2) $(left_of_login "$ID" 9.3)" "0 0 0 0" "L12: the login of the old copy, and one that the arrival names and nobody has made"
fresh_clone; if grep -q '^logins' "${WORK}/tenants/tenants/${ID}.yaml"; then fail "L12: the file of a prepared arrival without an old copy names logins"; fi
file_has "oldCopy: true" && fail "the pair was made while the file still said oldCopy"
expect_eq "$(kc -n provisioning get jobs -l "tenant.cad/id=${ID}" -o json | jq -r '[.items[] | select(.metadata.name | startswith("provision-"))] | length')" 0 "Jobs of the removal after it"
end=$((SECONDS + 900))
until api POST "/tenants/${ID}/move/refusal" "$T_OPERATOR" '{}'; [ "$CODE" = 202 ]; do expect_eq "$CODE" 409 "a refusal that is not at its end"; [ "$SECONDS" -lt "$end" ] || fail "the refusal does not end: $(jq -r .detail <<<"$BODY")"; sleep 10; done
wait_field "$ID" .state departed 300 "the tenant after a return that was given up"
wait_for 600 "the file departed applied" applied departed || fail "departed again: $(why_not "tenant-${ID}")"
expect_eq "$(field "$ID" .generation) $(role_login "$ID" || true)" "1 f" "its generation, and its login"
expect_eq "$(logins_of "$ID")" null "L12: the logins of a tenant that departed again and has no copy here"
shown L12c "the logins of the old copy go with it, and only then the key pair is made; given up, the tenant has none" "service, chart, operator, Jobs" "$STAND_IN"
shown D3 "a return needs two offboarders; the old copy is dropped with its own password before a key pair is made; given up, the tenant is departed again (D5, D5c)" "service, chart, operator, Jobs, OpenBao" "$STAND_IN"
ID=mv-acme

others_are_well

step "the audit log (T3.11)"
audit_is_clean "$(cat "${WORK}/bao.stop")" "$(cat "${WORK}/sa.stop")"

echo
echo "OK C1, the source half: ${N} cases in $((SECONDS - STARTED)) s."
echo "NOT SHOWN: a tenant at work at the target; files opened and loaded; an arrival at cad, and that no product starts there (C2);"
echo "  move.sh with two persons; encrypted columns; two clusters."
echo "The profile is used up: task testbed:down."
