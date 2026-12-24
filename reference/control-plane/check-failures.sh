#!/usr/bin/env bash
# The slow and the failure cases of the tenant control plane with the layout of ADR 0012, on the
# bootstrap of reference/gitops/bootstrap/ (task ref:control-plane-failures; about 80 minutes: C1 to C4 took 52,
# more than half of them C1, and C4 to C6 took 28; the six never ran in one go). Not part of `task e2e`.
#
#   C1  a tenant that waits for a closed window is held past the 30 minutes, not failed; it becomes ready
#       once the window opens; a ready tenant without a product is reported after 30 minutes
#   C2  in a closed window the service starts the sync of a suspension, and of nothing else: a resume waits
#   C3  no purge before the suspension is applied, and none by a sync that the window does not let pass
#   C4  a statement that outlives its Pod does not block the purge: the tenant's role ends it
#   C5  a tier change of a tenant whose product keeps its sessions on the source database ends
#   C6  a change of the placement settings moves no tenant and rewrites no file
#
# It works beside the tenants of task ref:control-plane, with ids that begin with `cpf-`, and offboards
# them at the end. It changes two shared things and puts both back, also when it fails: the sync windows
# of the AppProject `tenants`, and the placement settings of tenant-manager.
# `check-failures.sh C4` starts at C4: C1 to C3 take most of an hour, and C4 to C6 do not need them.
# Every wait has a limit and looks every few seconds. FAIL and SETUP FAILURE as in check.sh.
set -euo pipefail
# shellcheck source=lib.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"

FROM="${1:-C1}"
case "$FROM" in C1 | C4) ;; *) echo "usage: check-failures.sh [C4]" >&2; exit 2 ;; esac
RUN_START=$SECONDS
DEADLINE=$((30 * 60))
PLACED=""
windows() { # windows <JSON list>: replaces the sync windows of the project
  kc -n argocd patch appproject tenants --type merge -p "{\"spec\":{\"syncWindows\":$1}}" >/dev/null
}
closed() { # closed <id> <manualSync>: a window that is closed all day for one tenant
  jq -cn --arg a "tenant-$1" --argjson m "$2" '[{kind: "deny", schedule: "0 0 * * *", duration: "24h", applications: [$a], manualSync: $m, timeZone: "UTC"}]'
}
restore() {
  local rc=$?
  windows null || true
  if [ -n "$PLACED" ]; then kc -n control-plane set env deployment/tenant-manager "Placement__StandardCluster=${PLACED}" "Placement__PremiumCluster=${PLACED}" >/dev/null || true; fi
  finish
  exit "$rc"
}
trap restore EXIT

onboard() { # onboard <id> <tier> <environment>
  api POST /tenants "$T_OPERATOR" "$(onboard_body "$1" "$2" "$3")"
  expect_eq "$CODE" 202 "POST /tenants $1"
}
offboard() { # offboard <id>: request and approval, by two people
  api DELETE "/tenants/$1" "$T_OFF1"; expect_eq "$CODE" 202 "DELETE /tenants/$1"
  api POST "/tenants/$1/offboarding/approval" "$T_OFF2"; expect_eq "$CODE" 202 "approval of $1"
}
count_events() { events_of "$1" | jq --arg k "$2" '[.[] | select(.kind == $k)] | length'; }
db_exists() { [ "$(shared postgres "SELECT count(*) FROM pg_database WHERE datname = 'tenant_$(echo "$1" | tr - _)'")" = 1 ]; }
file_lifecycle() { fresh_clone; sed -n 's/^lifecycle: "\(.*\)"$/\1/p' "${WORK}/tenants/tenants/$1.yaml" 2>/dev/null || echo none; }

tm_forward
step "preflight"
api GET /tenants "$T_READER"; expect_eq "$CODE" 200 "GET /tenants"
left="$(printf '%s' "$BODY" | jq -r '[.[] | select((.id | startswith("cpf-")) and .state != "deleted") | .id] | join(" ")')"
[ -z "$left" ] || setup_fail "tenants of an earlier run are left: ${left}. Offboard them, or run task testbed:down and task controlplane:up"
[ "$(kc -n argocd get appproject tenants -o json | jq '.spec.syncWindows // [] | length')" = 0 ] || setup_fail "the AppProject tenants has sync windows already"
guard

if [ "$FROM" = C1 ]; then
# ================================================================== C1
step "C1 a tenant that waits for a closed window: held, not failed"
windows "$(closed cpf-held true)"
onboard cpf-idle standard test
onboard cpf-held standard test
C1=$SECONDS
wait_field cpf-held '.held.reason // "" | test("sync window")' true 300 "C1"
note "held after $((SECONDS - C1)) s: $(field cpf-held .held.reason)"
wait_field cpf-idle .state ready 900 "C1, control: a tenant without a window"
IDLE=$SECONDS
note "waiting until 32 minutes after the request, past the deadline"
still_held() { [ "$(field cpf-held '"\(.state) \(.held != null)"')" = "provisioning true" ]; }
stays $((DEADLINE + 120 - (SECONDS - C1))) "C1: cpf-held is no longer held while its window is closed" still_held
expect_eq "$(count_events cpf-held failed) $(count_events cpf-held held) $(count_events cpf-held sync-started)" "0 1 0" "events of cpf-held: failed, held, sync-started"
expect_eq "$(kc get namespace tenant-cpf-held -o name 2>/dev/null || true)" "" "namespace of cpf-held, whose first sync the window holds"
[ $((SECONDS - IDLE)) -ge $((DEADLINE + 30)) ] || stays $((DEADLINE + 30 - (SECONDS - IDLE))) "C1: cpf-idle is not ready" test 1 = 1
expect_eq "$(field cpf-idle '"\(.state) \(.product.placeholder) \(.product.overdue)"')" "ready true true" "cpf-idle: ready for more than 30 minutes without a product"
windows null
C1O=$SECONDS
wait_field cpf-held .state ready 900 "C1, once the window is open"
measure "C1 window open to ready: $((SECONDS - C1O)) s"
expect_eq "$(field cpf-held .held)" null "cpf-held after the window opened"
pass "C1: held for $((C1O - C1)) s with no failure and no sync started; ready once the window opened; a ready tenant without a product reported after 30 minutes"

# ================================================================== C2
step "C2 a suspension passes a closed window by a sync of the service; a resume waits"
windows "$(closed cpf-held true)"
api POST /tenants/cpf-held/suspension "$T_OPERATOR"; expect_eq "$CODE" 202 "suspension of cpf-held"
C2=$SECONDS
wait_field cpf-held .suspension applied 900 "C2"
measure "C2 suspension asked to applied, in a closed window: $((SECONDS - C2)) s"
expect_eq "$(events_of cpf-held | jq -r '[.[] | select(.kind == "sync-started") | .detail.reason] | join(",")')" suspension "syncs started by the service"
expect_eq "$(kc -n argocd get application tenant-cpf-held -o json | jq -r '.status.operationState.operation.initiatedBy | "\(.username) \(.automated // false)"')" "tenant-manager false" "who started the last sync"
expect_eq "$(role_login cpf-held)" f "the role of cpf-held may log in"
api DELETE /tenants/cpf-held/suspension "$T_OPERATOR"; expect_eq "$CODE" 202 "resume of cpf-held"
wait_field cpf-held '.held != null' true 300 "C2, the resume"
not_resumed() { [ "$(role_login cpf-held)" = f ] && [ "$(count_events cpf-held sync-started)" = 1 ]; }
stays 180 "C2: the resume passed the closed window" not_resumed
windows null
wait_field cpf-held .state ready 900 "C2, the resume once the window is open"
pass "C2: one sync started by the service, for the suspension; the resume was held for 180 s and applied once the window opened"

# ================================================================== C3
step "C3 no purge before an applied suspension: the window lets no manual sync pass"
windows "$(closed cpf-held false)"
offboard cpf-held
wait_field cpf-held '.held != null' true 300 "C3"
not_purged() { [ "$(field cpf-held '"\(.state) \(.suspension)"')" = "suspended asked" ] && db_exists cpf-held && [ "$(count_events cpf-held purge-started)" = 0 ]; }
stays 180 "C3: the purge went on without an applied suspension" not_purged
expect_eq "$(file_lifecycle cpf-held)" suspended "lifecycle in the file of cpf-held"
expect_eq "$(count_events cpf-held sync-started)" 1 "syncs started by the service (one, from C2)"
windows null
wait_field cpf-held .state deleted 1800 "C3, once the window is open"
purge_order cpf-held 1
if db_exists cpf-held; then fail "C3: the database of cpf-held is still there"; fi
pass "C3: with a grace period of 0 and the approval given, 180 s without a purge; after the window opened suspension, purge and deletion in this order"
else
  onboard cpf-idle standard test
fi

# ================================================================== C4
step "C4 a statement that outlives its Pod does not block the purge"
release_setup
BUILD="$(next_build)"
CHART="$(publish_build "$BUILD")"
onboard cpf-busy standard test
wait_field cpf-busy .state ready 1200 "C4"
promote_test "$BUILD"
wait_field cpf-busy .product.chart "$CHART" 600 "C4, its product"
wait_field cpf-busy .state ready 60 "C4, its product"
kc -n tenant-cpf-busy exec deploy/app -- sh -c 'PGAPPNAME=c4 nohup psql -X -c "select pg_sleep(3600)" >/dev/null 2>&1 &'
statement() { shared postgres "SELECT count(*) FROM pg_stat_activity WHERE usename = 'tenant_cpf_busy' AND application_name = 'c4' AND state = 'active'"; }
wait_for 60 "the statement" sh -c "[ \"\$(kubectl --context ${CTX} -n data exec shared-1 -c postgres -- psql -XtA -d postgres -c \"SELECT count(*) FROM pg_stat_activity WHERE application_name = 'c4'\")\" = 1 ]" \
  || setup_fail "the statement did not start"
api POST /tenants/cpf-busy/suspension "$T_OPERATOR"; expect_eq "$CODE" 202 "suspension of cpf-busy"
wait_field cpf-busy .suspension applied 900 "C4"
for _ in $(seq 1 24); do [ "$(app_pods cpf-busy)" = 0 ] && break; sleep 5; done
expect_eq "$(app_pods cpf-busy) $(role_login cpf-busy) $(statement)" "0 f 1" "cpf-busy suspended: Pods, login, statements still running"
note "the suspension is applied, no Pod is left, and the statement still runs: what the API calls applied does not end it"
offboard cpf-busy
C4=$SECONDS
wait_field cpf-busy .state deleted 1800 "C4"
measure "C4 approval to deleted, with a statement running: $((SECONDS - C4)) s"
purge_order cpf-busy 1
if db_exists cpf-busy; then fail "C4: the database of cpf-busy is still there"; fi
expect_eq "$(sessions cpf-busy)" 0 "sessions of cpf-busy"
pass "C4: the statement ran on after the suspension and was ended before the drop, by the tenant's own role; nobody else ended it"

# ================================================================== C5
step "C5 a tier change ends although the product keeps connecting to the source"
onboard cpf-move standard test
wait_field cpf-move .state ready 1200 "C5"
expect_eq "$(field cpf-move .ring)" standard "ring of cpf-move"
BUILD="$(next_build)"
CHART="$(publish_build "$BUILD")"
promote_test "$BUILD"
wait_field cpf-move .product.chart "$CHART" 600 "C5, its product"
[ "$(sessions cpf-move)" -ge 1 ] || setup_fail "the product of cpf-move holds no session"
api PUT /tenants/cpf-move/tier "$T_OPERATOR" '{"tier":"premium"}'; expect_eq "$CODE" 202 "tier change of cpf-move"
expect_eq "$(printf '%s' "$BODY" | jq -r .ring)" premium "ring after the tier change"
C5=$SECONDS
wait_field cpf-move .state ready 1800 "C5, the tier change"
measure "C5 tier change with a connected product, PUT to ready: $((SECONDS - C5)) s"
if db_exists cpf-move; then fail "C5: the source database of cpf-move is still there"; fi
note "the product itself: replicas $(replicas cpf-move); the sample still names the shared server, so it has no database now (reference/control-plane/README.md, known gaps)"
offboard cpf-move
wait_field cpf-move .state deleting 1200 "C5, the end"
end=$((SECONDS + 900))
while kc get namespace tenant-cpf-move >/dev/null 2>&1; do guard; [ "$SECONDS" -lt "$end" ] || fail "C5: namespace tenant-cpf-move still there"; sleep 5; done
bash "${CP}/purge-volumes.sh" cpf-move
wait_field cpf-move .state deleted 600 "C5, the end"
pass "C5: the sessions of the product on the source were ended and the source dropped; premium and ready, in ring premium"

# ================================================================== C6
step "C6 another placement setting moves no tenant"
PERIOD="$(kc -n control-plane get deployment tenant-manager -o json | jq -r '.spec.template.spec.containers[0].env[] | select(.name == "Reconciler__PeriodSeconds") | .value')"
PLACED="$(kc -n control-plane get deployment tenant-manager -o json | jq -r '.spec.template.spec.containers[0].env[] | select(.name == "Placement__StandardCluster") | .value')"
head_before="$(head_sha)"
kc -n control-plane set env deployment/tenant-manager Placement__StandardCluster=pool-b Placement__PremiumCluster=pool-b >/dev/null
kc -n control-plane rollout status deployment/tenant-manager --timeout=300s >/dev/null
tm_forward
same_head() { [ "$(head_sha)" = "$head_before" ]; }
stays $((3 * PERIOD)) "C6: a file was rewritten" same_head
api GET /reconciliation "$T_READER"; expect_eq "$CODE" 200 "GET /reconciliation"
expect_eq "$(printf '%s' "$BODY" | jq -r '.differing | length')" 0 "files that differ from the registry"
expect_eq "$(field cpf-idle .cluster)" "$PLACED" "cluster of cpf-idle"
api PUT /tenants/cpf-idle/tier "$T_OPERATOR" '{"tier":"premium"}'; expect_eq "$CODE" 409 "tier change to a tier that is placed elsewhere"
note "refused: $(printf '%s' "$BODY" | jq -r .detail)"
kc -n control-plane set env deployment/tenant-manager "Placement__StandardCluster=${PLACED}" "Placement__PremiumCluster=${PLACED}" >/dev/null
kc -n control-plane rollout status deployment/tenant-manager --timeout=300s >/dev/null
PLACED=""
tm_forward
pass "C6: in $((3 * PERIOD)) s, three rounds of the reconciler, no file changed; a tier change that would need the other cluster was refused"

# ================================================================== end
step "clean up"
offboard cpf-idle
wait_field cpf-idle .state deleted 1800 "clean up"
echo
echo "Measured:"
printf '  %s\n' "${MEASURE[@]}"
echo
echo "All ${N} assertions of the slow and failure cases passed, from ${FROM} on, in $((SECONDS - RUN_START)) s."
