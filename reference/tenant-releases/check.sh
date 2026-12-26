#!/usr/bin/env bash
# The release-ring proof of 01-multi-tenant/tenant-releases (ADR 0009, TR-D7), on the Argo
# CD of the bootstrap (reference/gitops/bootstrap), against the piece that up.sh brings up.
# The script makes the commits, standing in for the promotion step: the waits, the slot and
# the gate are not exercised.
#
#   preflight  Argo CD at its pin, memory, release r1 everywhere (setup errors)
#   E1  a version per tenant, by a commit per wave                       (T1)
#   E2  a failed migration stops its tenant only                         (T4)
#   E3  a deny window holds a premium tenant                             (T5)
#   E4  a hold, then a catch-up one release at a time                    (T6)
#   E5  an event per deployment                                          (T9)
#   E6  observation, no expected outcome: RollingSync on a failure       (RG2)
#
# Every refusal has a control. A different outcome fails the run (exit 1, "FAIL:"); a set-up
# that does not hold stops it as "SETUP FAILURE:". Restores the kube context and, on any
# exit, the shared progressive-syncs setting of E6.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=lib.sh
. "${HERE}/lib.sh"

require_machine "$TR_ROOT"
trap 'restore_progressive || echo "could not restore ${TR_PS_KEY}: run down.sh" >&2; cleanup' EXIT
started=$SECONDS
REACH=300          # seconds a commit may take to reach a tenant
EXP=()             # "tenant commit release" of every deployment E1 to E4 must notify
E_COMMITS=()       # the commits of E1 to E4

# expect_deployed <id> <commit> <release>: the tenant reaches the release at the commit,
# with its Job record. The time printed is from the push (or the window's removal) to the
# moment this check saw it Synced and Healthy: polled every 3 s, and the tenants of one
# commit are checked one after the other, so it is an upper bound.
expect_deployed() {
  until_true "$REACH" "$1 deployed at ${2:0:7}" deployed "$1" "$2" \
    || fail "$1 not deployed at ${2:0:7} within ${REACH}s: $(app_line "$1")"
  local rel; rel="$(release_of "$1")"
  [ "$rel" = "$3" ] || fail "$1 is Synced at ${2:0:7} but its Deployment runs '${rel}', expected $3"
  [ "$(job_state "$1" "$3")" = "Complete" ] || fail "$1: Job migrate-$3 is $(job_state "$1" "$3")"
  note "$1 on $3 at ${2:0:7}, seen $((SECONDS - PUSHED_AT)) s after the push; Job migrate-$3: $(job_log "$1" "$3")"
  EXP+=("$1 $2 $3")
}

# expect_stays <id> <commit> <release> <other release>: the tenant has compared the commit,
# is Synced on it with no sync operation of it, and still runs the release; no Job for the
# other release.
expect_stays() {
  until_true "$REACH" "$1 Synced at ${2:0:7}" at_commit "$1" "$2" \
    || fail "$1 not Synced at ${2:0:7} within ${REACH}s: $(app_line "$1")"
  local rel op; rel="$(release_of "$1")"
  op="$(app_json "$1" | jq -r '.status.operationState.syncResult.revision // ""')"
  [ "$rel" = "$3" ] || fail "$1 should stay on $3 at ${2:0:7}, its Deployment runs '${rel}'"
  [ "$op" != "$2" ] || fail "$1 ran a sync operation of ${2:0:7}, none was expected"
  [ "$(job_state "$1" "$4")" = "absent" ] || fail "$1 has a Job migrate-$4 ($(job_state "$1" "$4"))"
  note "$1 stays on $3, Synced at ${2:0:7} (seen $((SECONDS - PUSHED_AT)) s after the push), no sync operation, no Job migrate-$4"
}

# ============================================================================== preflight
step "preflight: context ${CTX}, Argo CD at its pin with the ApplicationSet and notifications controllers"
kc get nodes -o wide
argocd_at_pin
kc -n argocd get applicationset tenant-releases >/dev/null 2>&1 \
  || setup_fail "ApplicationSet tenant-releases absent: run reference/tenant-releases/up.sh"
for k in $TR_NOTIFICATION_KEYS; do
  kc -n argocd get configmap argocd-notifications-cm -o json | jq -e --arg k "$k" '.data | has($k)' >/dev/null \
    || setup_fail "argocd-notifications-cm has no ${k}: run reference/tenant-releases/up.sh"
done
[ -z "$(kc -n argocd get configmap argocd-cmd-params-cm -o jsonpath="{.data.applicationsetcontroller\.enable\.progressive\.syncs}")" ] \
  || setup_fail "${TR_PS_KEY} is already set in argocd-cmd-params-cm; run down.sh to restore it"

step "preflight: memory (design point 5)"
memory_fits
guard_pods

step "preflight: the repository holds release r1 for every tenant; the five Applications are Synced and Healthy on r1"
repo_open
HEAD0="$(tr_git rev-parse HEAD)"
for t in $TR_TENANTS; do
  [ -f "${REPO}/tenants/${t}.yaml" ] || setup_fail "tenants/${t}.yaml missing in the repository"
  [ "$(yq -r .release "${REPO}/releases/${t}.yaml")" = "r1" ] && [ "$(yq -r .migration.fail "${REPO}/releases/${t}.yaml")" = "false" ] \
    || setup_fail "releases/${t}.yaml is not r1 without failure: run down.sh, then up.sh"
  deployed "$t" "$HEAD0" || setup_fail "Application ${t} is not deployed at ${HEAD0:0:7}: $(app_line "$t")"
  [ "$(release_of "$t")" = "r1" ] || setup_fail "${t} does not run r1"
  [ "$(job_state "$t" r1)" = "Complete" ] || setup_fail "${t}: Job migrate-r1 is $(job_state "$t" r1)"
  note "$(app_line "$t"); ring $(yq -r .ring "${REPO}/tenants/${t}.yaml"); Job migrate-r1: $(job_log "$t" r1)"
done
record_memory "after the set-up"

# ==================================================================================== E1
step "E1 a version per tenant, by a commit per wave (T1)"
set_release tr-int r2 false
push "release r2: wave internal (tr-int)"; c1="$COMMIT"; E_COMMITS+=("$c1")
expect_deployed tr-int "$c1" r2
for t in tr-early tr-std-a tr-std-b tr-prem; do expect_stays "$t" "$c1" r1 r2; done
pass "E1 refusal: only tr-int moved to r2; the four others are Synced on ${c1:0:7} and stay on r1"

set_release tr-early r2 false
push "release r2: wave early (tr-early)"; c2="$COMMIT"; E_COMMITS+=("$c2")
expect_deployed tr-early "$c2" r2
for t in tr-std-a tr-std-b tr-prem; do expect_stays "$t" "$c2" r1 r2; done
set_release tr-std-a r2 false
set_release tr-std-b r2 false
push "release r2: wave standard (tr-std-a, tr-std-b)"; c3="$COMMIT"; E_COMMITS+=("$c3")
expect_deployed tr-std-a "$c3" r2
expect_deployed tr-std-b "$c3" r2
expect_stays tr-prem "$c3" r1 r2
pass "E1 control: each wave's commit brought its tenants to r2; tr-prem still on r1"

# ==================================================================================== E2
step "E2 a failed migration stops its tenant only (T4)"
set_release tr-std-a r3 true
set_release tr-std-b r3 false
push "release r3: wave standard; tr-std-a's migration asked to fail"; c4="$COMMIT"; E_COMMITS+=("$c4")
expect_deployed tr-std-b "$c4" r3
until_true "$REACH" "tr-std-a's sync of ${c4:0:7} to fail" op_failed_at tr-std-a "$c4" \
  || fail "tr-std-a's sync of ${c4:0:7} did not fail within ${REACH}s: $(app_line tr-std-a)"
note "failed after $((SECONDS - PUSHED_AT)) s: $(app_line tr-std-a)"
note "what Argo CD does next, for 90 s:"
last=""
for _ in $(seq 1 18); do
  cur="$(app_line tr-std-a); Job migrate-r3 $(job_state tr-std-a r3); Deployment on $(release_of tr-std-a)"
  [ "$cur" = "$last" ] || note "  $(date -u +%H:%M:%S) ${cur}"
  last="$cur"; sleep 5
done
app_json tr-std-a | jq -r '"  operation message: \(.status.operationState.message // "-")",
  (.status.operationState.syncResult.resources // [] | .[] | select(.hookType != null)
    | "  hook \(.kind)/\(.name) \(.hookType): \(.hookPhase // "-") \(.message // "")"),
  (.status.conditions // [] | .[] | "  condition \(.type): \(.message)")'
op_failed_at tr-std-a "$c4" || fail "tr-std-a's operation of ${c4:0:7} is no longer failed: $(app_line tr-std-a)"
[ "$(release_of tr-std-a)" = "r2" ] || fail "tr-std-a's Deployment runs '$(release_of tr-std-a)', expected r2 after the failed migration"
[ "$(job_state tr-std-a r3)" = "Failed" ] || fail "tr-std-a: Job migrate-r3 is $(job_state tr-std-a r3), expected Failed"
note "tr-std-a Job migrate-r3: $(job_log tr-std-a r3)"
pass "E2 refusal: tr-std-a's sync failed on its Job and its Deployment stays on r2; control: tr-std-b reached r3 from the same commit"

set_release tr-std-a r3 false
push "release r3: tr-std-a, migration fixed"; c5="$COMMIT"; E_COMMITS+=("$c5")
expect_deployed tr-std-a "$c5" r3
pass "E2 second control: clearing the failure brought tr-std-a to r3, so the refusal was the Job's"

# ==================================================================================== E3
step "E3 a deny window holds a premium tenant (T5)"
kc -n argocd patch appproject tenant-releases --type merge -p \
  '{"spec":{"syncWindows":[{"kind":"deny","schedule":"* * * * *","duration":"24h","timeZone":"UTC","applications":["tr-prem"],"manualSync":false}]}}' >/dev/null
kc -n argocd get appproject tenant-releases -o json | jq -c '.spec.syncWindows' | sed 's/^/  window: /'
set_release tr-prem r2 false
push "release r2: tr-prem, in a deny window"; c6="$COMMIT"; E_COMMITS+=("$c6")
until_true "$REACH" "tr-prem OutOfSync at ${c6:0:7}" out_of_sync_at tr-prem "$c6" \
  || fail "tr-prem did not show ${c6:0:7} as OutOfSync within ${REACH}s: $(app_line tr-prem)"
note "tr-prem OutOfSync at ${c6:0:7} after $((SECONDS - PUSHED_AT)) s; held for 120 s more"
sleep 120
out_of_sync_at tr-prem "$c6" || fail "tr-prem is no longer OutOfSync at ${c6:0:7}: $(app_line tr-prem)"
[ "$(release_of tr-prem)" = "r1" ] || fail "tr-prem runs '$(release_of tr-prem)' inside the deny window, expected r1"
[ "$(job_state tr-prem r2)" = "absent" ] || fail "tr-prem has a Job migrate-r2 inside the deny window"
note "$(app_line tr-prem)"
app_json tr-prem | jq -r '.status.conditions // [] | .[] | "  condition \(.type): \(.message)"'
pass "E3 refusal: tr-prem stays on r1 while its Application shows ${c6:0:7} as OutOfSync"

set_release tr-int r3 false
push "release r3: tr-int, during tr-prem's deny window"; c7="$COMMIT"; E_COMMITS+=("$c7")
expect_deployed tr-int "$c7" r3
[ "$(release_of tr-prem)" = "r1" ] || fail "tr-prem moved during the window"
pass "E3 control: during the window tr-int reached r3, so syncing was not blocked for every tenant"

kc -n argocd patch appproject tenant-releases --type merge -p '{"spec":{"syncWindows":null}}' >/dev/null
PUSHED_AT=$SECONDS
note "window removed at $(date -u +%H:%M:%S)"
expect_deployed tr-prem "$c7" r2
pass "E3 second control: once the window was removed tr-prem reached r2"

# ==================================================================================== E4
step "E4 a hold, then a catch-up one release at a time (T6)"
for t in tr-int tr-std-a tr-std-b; do set_release "$t" r4 false; done
push "release r4: internal and standard; tr-prem and tr-early held"; c8="$COMMIT"; E_COMMITS+=("$c8")
for t in tr-int tr-std-a tr-std-b; do expect_deployed "$t" "$c8" r4; done
expect_stays tr-prem "$c8" r2 r3
expect_stays tr-early "$c8" r2 r3
note "hold: tr-prem and tr-early on r2, the others on r4"

set_release tr-prem r3 false
push "catch-up of tr-prem, step 1: r3"; c9="$COMMIT"; E_COMMITS+=("$c9")
expect_deployed tr-prem "$c9" r3
note "tr-prem Deployment on $(release_of tr-prem) before the next step; Job migrate-r3 $(job_times tr-prem r3)"
set_release tr-prem r4 false
push "catch-up of tr-prem, step 2: r4"; c10="$COMMIT"; E_COMMITS+=("$c10")
expect_deployed tr-prem "$c10" r4
read -r r3_start r3_end <<<"$(job_times tr-prem r3)"
read -r r4_start r4_end <<<"$(job_times tr-prem r4)"
note "tr-prem Job migrate-r3: ${r3_start} to ${r3_end}; Job migrate-r4: ${r4_start} to ${r4_end}"
[[ "$r3_end" < "$r4_start" || "$r3_end" == "$r4_start" ]] || fail "Job migrate-r4 started (${r4_start}) before migrate-r3 finished (${r3_end})"
rs="$(kc -n tenant-tr-prem get replicasets -o json | jq -r '[.items[].spec.template.metadata.labels["tenant.cad/release"]] | sort | join(",")')"
note "tr-prem ReplicaSets by release: ${rs}"
[[ ",${rs}," == *",r3,"* ]] || fail "tr-prem has no ReplicaSet of r3"
pass "E4: two syncs in order, migrate-r3 finished before migrate-r4 started, the Deployment ran r3 in between"

set_release tr-early r4 false
push "catch-up of tr-early in one commit: r2 to r4"; c11="$COMMIT"; E_COMMITS+=("$c11")
expect_deployed tr-early "$c11" r4
[ "$(job_state tr-early r3)" = "absent" ] || fail "tr-early ran a Job migrate-r3"
rs="$(kc -n tenant-tr-early get replicasets -o json | jq -r '[.items[].spec.template.metadata.labels["tenant.cad/release"]] | sort | join(",")')"
note "tr-early ReplicaSets by release: ${rs}; Jobs: $(kc -n tenant-tr-early get jobs -o jsonpath='{.items[*].metadata.name}')"
[[ ",${rs}," != *",r3,"* ]] || fail "tr-early has a ReplicaSet of r3"
pass "E4 control: one commit from r2 to r4 ran only migrate-r4, so the order on tr-prem came from the commits"

# ==================================================================================== E5
step "E5 an event per deployment (T9): the receiver's log against the deployments of E1 to E4"
events() {
  kc -n "$TR_NS" exec deploy/receiver -- cat /data/events.log 2>/dev/null \
    | sed -n 's/^[^{]*\({.*}\)$/\1/p' | jq -c . 2>/dev/null || true
}
all_expected_seen() {
  local got e t c
  got="$(events)"
  for e in "${EXP[@]}"; do
    read -r t c _ <<<"$e"
    printf '%s\n' "$got" | jq -e --arg t "$t" --arg c "$c" 'select(.tenant == $t and .commit == $c)' >/dev/null || return 1
  done
}
until_true 180 "an on-deployed payload for each deployment" all_expected_seen \
  || note "not every expected payload arrived within 180 s (the comparison below says which)"
got="$(events)"
note "receiver log (payloads of the commits of E1 to E4):"
in_e="$(printf '%s\n' "${E_COMMITS[@]}" | jq -R . | jq -sc .)"
printf '%s\n' "$got" | jq -r --argjson cs "$in_e" 'select(.commit as $c | $cs | index($c)) | "    \(.tenant) \(.release) \(.commit[0:7]) \(.finishedAt)"'
expected="$(printf '%s\n' "${EXP[@]}" | awk '{ print $1, $2, $3 }' | sort)"
actual="$(printf '%s\n' "$got" | jq -r --argjson cs "$in_e" 'select(.commit as $c | $cs | index($c)) | "\(.tenant) \(.commit) \(.release)"' | sort)"
if [ "$expected" != "$actual" ]; then
  echo "expected payloads (tenant commit release):" >&2; printf '%s\n' "$expected" >&2
  echo "received:" >&2; printf '%s\n' "$actual" >&2
  fail "E5: the payloads are not exactly one per deployment"
fi
pass "E5: ${#EXP[@]} deployments, ${#EXP[@]} payloads, one per tenant and commit, each with tenant, release, commit and time"
grep -q "^tr-std-a ${c4} " <<<"$actual" && fail "E5: a payload for tr-std-a on ${c4:0:7}, whose Job failed"
grep -q "^tr-std-b ${c4} r3$" <<<"$actual" || fail "E5: no payload for tr-std-b on ${c4:0:7}"
grep -q "^tr-std-a ${c5} r3$" <<<"$actual" || fail "E5: no payload for tr-std-a on ${c5:0:7}"
pass "E5 refusal: no payload for tr-std-a on ${c4:0:7} (failed Job); controls: tr-std-b on ${c4:0:7}, tr-std-a on ${c5:0:7}"

# ==================================================================================== E6
step "E6 observation, no expected outcome: RollingSync on a failure (RG2)"
# Automated sync is on when spec.syncPolicy.automated is present and its `enabled` is not
# false (v3.6.4 disables it with enabled: false and keeps the block; jq's // would read a
# false as absent, so the test is != false).
automated_count() {
  kc -n argocd get applications -l tenant.cad/id -o json | jq '[.items[] | select(.metadata.name | IN("tr-int","tr-early","tr-std-a","tr-std-b","tr-prem"))
    | select(.spec.syncPolicy.automated != null and .spec.syncPolicy.automated.enabled != false)] | length'
}
automated_is() { [ "$(automated_count)" = "$1" ]; }
sync_policies() {
  kc -n argocd get applications -l tenant.cad/id -o json | jq -r '.items[] | select(.metadata.name | IN("tr-int","tr-early","tr-std-a","tr-std-b","tr-prem"))
    | "    \(.metadata.name): syncPolicy.automated \(.spec.syncPolicy.automated | tojson)"'
}
# Applications of other pieces (other ApplicationSets) with automated sync on: recorded, not
# asserted (design point 3b: only an ApplicationSet with a RollingSync strategy is affected,
# an inference from onprem F8, F10).
others_automated() {
  kc -n argocd get applications -o json | jq -r '[.items[] | select(.metadata.name | IN("tr-int","tr-early","tr-std-a","tr-std-b","tr-prem") | not)]
    | "\(length) Applications of other pieces, \([.[] | select(.spec.syncPolicy.automated != null and .spec.syncPolicy.automated.enabled != false)] | length) with automated sync on"'
}
[ "$(automated_count)" = "5" ] || fail "before E6 the five Applications should have automated sync: $(automated_count) have"
note "before the strategy:"; sync_policies
note "other pieces, before: $(others_automated)"
save_progressive
kc -n argocd patch configmap argocd-cmd-params-cm --type merge -p "{\"data\":{\"${TR_PS_KEY}\":\"true\"}}" >/dev/null
restart_appset_controller
note "progressive syncs enabled (${TR_PS_KEY}: true), ApplicationSet controller restarted"
kc -n argocd patch applicationset tenant-releases --type merge --patch-file "${HERE}/manifests/rollingsync.yaml" >/dev/null
kc -n argocd get applicationset tenant-releases -o json | jq -c '.spec.strategy' | sed 's/^/  strategy: /'
appset_status() {
  kc -n argocd get applicationset tenant-releases -o json | jq -r '[.status.applicationStatus // [] | .[] | "\(.application)=\(.status)(step \(.step // "-"))"] | join(" ")'
}
progressive_active() { [ "$(kc -n argocd get applicationset tenant-releases -o json | jq '.status.applicationStatus // [] | length')" = "5" ]; }
until_true 180 "the ApplicationSet's applicationStatus" progressive_active \
  || setup_fail "progressive syncs could not be enabled: ApplicationSet tenant-releases has no applicationStatus for the five Applications"
until_true 180 "automated sync disabled on the five Applications" automated_is 0 \
  || { sync_policies; fail "E6: with RollingSync, $(automated_count) of the five Applications still have automated sync"; }
note "with the strategy:"; sync_policies
note "other pieces, with the strategy: $(others_automated)"
pass "E6 (finding onprem F10): with a RollingSync strategy the generated Applications have automated sync disabled"
note "applicationStatus: $(appset_status)"

for t in tr-int tr-early tr-std-b; do set_release "$t" r5 false; done
set_release tr-std-a r5 true
push "release r5: rollout rings; tr-std-a's migration asked to fail"; c12="$COMMIT"
note "observed every 10 s until nothing changes for 120 s (at most 420 s):"
last=""; last_change=$SECONDS; end=$((SECONDS + 420))
while [ "$SECONDS" -lt "$end" ]; do
  guard_pods
  cur="$(for t in $TR_TENANTS; do printf '%s ' "$(app_json "$t" | jq -r --arg c "$c12" '"\(.metadata.name):\(.status.sync.status // "-")/\(.status.health.status // "-")/\(.status.operationState.phase // "-")\(if .status.operationState.syncResult.revision == $c then "@r5commit" else "" end)"')/$(release_of "$t")"; done)| $(appset_status)"
  if [ "$cur" != "$last" ]; then note "  +$((SECONDS - PUSHED_AT))s ${cur}"; last="$cur"; last_change=$SECONDS; fi
  if [ $((SECONDS - last_change)) -ge 120 ] && [ $((SECONDS - PUSHED_AT)) -ge 180 ]; then break; fi
  sleep 10
done
note "final, $((SECONDS - PUSHED_AT)) s after the commit:"
for t in $TR_TENANTS; do
  note "  $(app_line "$t"); Deployment on $(release_of "$t"); Job migrate-r5 $(job_state "$t" r5)"
done
kc -n argocd get applicationset tenant-releases -o json | jq -r '.status.applicationStatus // [] | .[] | "    \(.application): \(.status) step \(.step // "-") \(.message // "")"'
pass "E6 observation recorded (no expected outcome)"

step "E6 restore: strategy removed, ${TR_PS_KEY} restored"
restore_progressive
until_true 180 "automated sync back on the five Applications" automated_is 5 \
  || { sync_policies; fail "after the strategy was removed, only $(automated_count) of the five Applications have automated sync"; }
note "without the strategy:"; sync_policies
[ -z "$(kc -n argocd get configmap argocd-cmd-params-cm -o jsonpath="{.data.applicationsetcontroller\.enable\.progressive\.syncs}")" ] \
  || fail "${TR_PS_KEY} is still set"
pass "E6 control: without the strategy the five Applications have automated sync again; the setting is restored"

step "receiver log, all payloads of the run (copied into RESULTS.md; deleted by down.sh)"
kc -n "$TR_NS" exec deploy/receiver -- cat /data/events.log | sed 's/^/  /'
record_memory "at the end"
echo
echo "tenant-releases proof: preflight, E1-E5 passed, E6 recorded, in $((SECONDS - started)) s"
