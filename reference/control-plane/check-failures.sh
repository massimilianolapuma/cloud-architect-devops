#!/usr/bin/env bash
# The slow and the failure cases of the tenant control plane with two Applications for each tenant (ADR 0012), on the
# bootstrap of reference/gitops/bootstrap/ (task ref:control-plane-failures). Not part of `task e2e`. C1 and C7 take
# half an hour each; the whole took 2 h 35 min on 2026-12-26, without C12, which has not run yet.
#
#   C1  a tenant that waits for a closed window is held past the 30 minutes, not failed; it becomes ready
#       once the window opens; a ready tenant without a product is reported after 30 minutes
#   C2  in a closed window the service starts the syncs of a suspension, one for each Application, and of nothing else: a
#       resume waits
#   C3  no purge before the suspension is applied, and none by a sync that the window does not let pass
#   C4  a statement that outlives its Pod does not block the purge: the tenant's role ends it
#   C5  a tier change with a product is refused (a), or called off when the first release was in Git already (b, also with a
#       build that does not know `productWaits`): nothing is frozen; without a product it ends although a Pod keeps
#       connecting to the source (c)
#   C6  a change of the placement settings moves no tenant and rewrites no file
#   C7  a resume whose provisioning Job is held for longer than a migration may take: no migration meanwhile, and the
#       release writer passes over the tenant; then the migration runs
#   C8  a suspension during a migration: the login closed and the credential gone at once, applied only once the product's
#       part is
#   C9  a window on the project of the products alone: held, reported, not applied, no purge
#   C11 a Pod that does not end: no purge, an event and the names in the API; it ends, and the purge begins by itself
#   C12 a list of logins and a suspension (ADR 0014): (a) a login that has a right is asked to leave, the Job refuses, and a
#       suspension closes every login all the same; an operator corrects the list. (b) the suspension comes while the Job of
#       the list runs: it waits for that. (c) it comes right after the second file. (d) a list whose Job fails after it gave a
#       new login its CONNECT is taken back to the one before, whose Job has run and is still there: a Job of its own takes the
#       CONNECT again. (e) the other way round: the failed Job took the CONNECT and the entry in OpenBao of a login that leaves,
#       and the list taken back gives both again. Control: the same requests without the right, without the hold, without the
#       suspension; in (d) and (e) what the failed Job had left
#
# It works beside the tenants of task ref:control-plane, with ids that begin with `cpf-`, and offboards
# them at the end. It changes shared things and puts them back, also when it fails: the sync windows of both
# AppProjects, a quota in `provisioning`, the ApplicationSet controller, and settings of tenant-manager.
# `check-failures.sh C4` starts at C4, `C7` at C7, `C12` at C12: C1 to C3 take most of an hour, and the later ones do not need them.
# Every wait has a limit and looks every few seconds. FAIL and SETUP FAILURE as in check.sh.
set -euo pipefail
# shellcheck source=lib.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"

FROM="${1:-C1}"
case "$FROM" in C1 | C4 | C7 | C12) ;; *) echo "usage: check-failures.sh [C4|C7|C12]" >&2; exit 2 ;; esac
RUN_START=$SECONDS
DEADLINE=$((30 * 60))
PLACED="" LATE_SET="" QUOTA="" GENERATOR="" HELD_JOB=""
windows_of() { kc -n argocd patch appproject "$1" --type merge -p "{\"spec\":{\"syncWindows\":$2}}" >/dev/null; } # windows_of <project> <JSON list>
windows() { # windows <JSON list>: replaces the sync windows of both projects, which have to be the same
  local p rc=0
  for p in tenants products; do windows_of "$p" "$1" || rc=1; done
  return "$rc"
}
closed() { # closed <id> <manualSync>: a window that is closed all day for both Applications of one tenant
  jq -cn --arg a "tenant-$1" --argjson m "$2" '[{kind: "deny", schedule: "0 0 * * *", duration: "24h", applications: [$a, $a + "--product"], manualSync: $m, timeZone: "UTC"}]'
}
generator() { # generator <0|1>: the ApplicationSet controller. At 0 a release that is in Git is not taken up
  kc -n argocd scale deployment/argocd-applicationset-controller --replicas="$1" >/dev/null
  if [ "$1" = 1 ]; then kc -n argocd rollout status deployment/argocd-applicationset-controller --timeout=180s >/dev/null; GENERATOR=""; return; fi
  GENERATOR=stopped
  kc -n argocd wait --for=delete pod -l app.kubernetes.io/name=argocd-applicationset-controller --timeout=120s >/dev/null || setup_fail "the ApplicationSet controller does not stop"
}
service_env() { # service_env <NAME=value>...: a setting of tenant-manager, until the script puts it back
  kc -n control-plane set env deployment/tenant-manager "$@" >/dev/null
  kc -n control-plane rollout status deployment/tenant-manager --timeout=300s >/dev/null
  tm_forward
}
restore() {
  local rc=$?
  windows null || true
  if [ -n "$PLACED" ]; then kc -n control-plane set env deployment/tenant-manager "Placement__StandardCluster=${PLACED}" "Placement__PremiumCluster=${PLACED}" >/dev/null || true; fi
  if [ -n "$LATE_SET" ]; then kc -n control-plane set env deployment/tenant-manager "Observer__PurgePodsLateMinutes=${LATE_SET}" >/dev/null || true; fi
  if [ -n "$HELD_JOB" ]; then kc -n provisioning patch job "$HELD_JOB" --type merge -p '{"spec":{"suspend":false}}' >/dev/null || true; fi
  if [ -n "$QUOTA" ]; then kc -n provisioning delete resourcequota "$QUOTA" --ignore-not-found >/dev/null || true; fi
  if [ -n "$GENERATOR" ]; then kc -n argocd scale deployment/argocd-applicationset-controller --replicas=1 >/dev/null || true; fi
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
suspend() { api POST "/tenants/$1/suspension" "$T_OPERATOR"; expect_eq "$CODE" 202 "suspension of $1"; }
resume() { api DELETE "/tenants/$1/suspension" "$T_OPERATOR"; expect_eq "$CODE" 202 "resume of $1"; }
change_tier() { api PUT "/tenants/$1/tier" "$T_OPERATOR" '{"tier":"premium"}'; expect_eq "$CODE" "$2" "tier change of $1 ($(printf '%s' "$BODY" | jq -r '.detail // ""'))"; } # change_tier <id> <expected status>
runs() { [ "$(replicas "$1")" = 1/1 ]; }
wait_runs() { wait_for 300 "the product of $1 to run" runs "$1" || fail "$2: the product of $1 does not run"; } # wait_runs <id> <case>
pod_uids() { kc -n "tenant-$1" get pods -l app.kubernetes.io/name=app -o json | jq -r '[.items[].metadata.uid] | sort | join(",")'; }
file_waits() { fresh_clone; grep -c '^productWaits: true$' "${WORK}/tenants/tenants/$1.yaml" || true; } # 1 or 0
build_in_git() { g -C "${RELEASE}/releases" fetch --quiet origin; g -C "${RELEASE}/releases" show "origin/main:test/releases/local/$1.yaml" 2>/dev/null | grep -oE '1\.6\.[0-9]+' | sort -u | paste -sd , -; } # the build that the release file gives a tenant
file_lifecycle() { fresh_clone; sed -n 's/^lifecycle: "\(.*\)"$/\1/p' "${WORK}/tenants/tenants/$1.yaml" 2>/dev/null || echo none; }

tm_forward
step "preflight"
api GET /tenants "$T_READER"; expect_eq "$CODE" 200 "GET /tenants"
left="$(printf '%s' "$BODY" | jq -r '[.[] | select((.id | startswith("cpf-")) and .state != "deleted") | .id] | join(" ")')"
[ -z "$left" ] || setup_fail "tenants of an earlier run are left: ${left}. Offboard them, or run task testbed:down and task controlplane:up"
for p in tenants products; do [ "$(kc -n argocd get appproject "$p" -o json | jq '.spec.syncWindows // [] | length')" = 0 ] || setup_fail "the AppProject ${p} has sync windows already"; done
guard
release_setup

if [ "$FROM" = C1 ]; then
# ================================================================== C1
step "C1 a tenant that waits for a closed window: held, not failed"
windows "$(closed cpf-held true)"
onboard cpf-idle standard prod # no release goes there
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
expect_eq "$(events_of cpf-held | jq -r '[.[].kind | select(. == "product-opened" or . == "ready")] | join(",")')" "product-opened,ready" "order of the events of cpf-held"
pass "C1: held for $((C1O - C1)) s with no failure and no sync started; ready once the window opened; a ready tenant without a product reported after 30 minutes"

# ================================================================== C2
step "C2 a suspension passes a closed window by a sync of the service in each Application; a resume waits"
BUILD="$(next_build)"; CHART="$(publish_build "$BUILD")"; promote_test "$BUILD"
wait_field cpf-held .product.chart "$CHART" 600 "C2, its product"; wait_runs cpf-held C2
windows "$(closed cpf-held true)"
api POST /tenants/cpf-held/suspension "$T_OPERATOR"; expect_eq "$CODE" 202 "suspension of cpf-held"
C2=$SECONDS
wait_field cpf-held .suspension applied 900 "C2"
measure "C2 suspension asked to applied, in a closed window: $((SECONDS - C2)) s"
expect_eq "$(events_of cpf-held | jq -r '[.[] | select(.kind == "sync-started") | .detail | "\(.application) \(.reason)"] | sort | join(",")')" "tenant-cpf-held suspension,tenant-cpf-held--product suspension" "syncs started by the service"
for a in tenant-cpf-held tenant-cpf-held--product; do
  expect_eq "$(app_json "$a" | jq -r '.status.operationState.operation.initiatedBy | "\(.username) \(.automated // false)"')" "tenant-manager false" "who started the last sync of ${a}"
done
expect_eq "$(role_login cpf-held)" f "the role of cpf-held may log in"
api DELETE /tenants/cpf-held/suspension "$T_OPERATOR"; expect_eq "$CODE" 202 "resume of cpf-held"
wait_field cpf-held '.held != null' true 300 "C2, the resume"
not_resumed() { [ "$(role_login cpf-held)" = f ] && [ "$(count_events cpf-held sync-started)" = 2 ]; }
stays 180 "C2: the resume passed the closed window" not_resumed
windows null
wait_field cpf-held .state ready 900 "C2, the resume once the window is open"; wait_runs cpf-held C2
pass "C2: one sync started by the service in each of the two Applications, for the suspension; the resume was held for 180 s and applied once the window opened"

# ================================================================== C3
step "C3 no purge before an applied suspension: the window lets no manual sync pass"
windows "$(closed cpf-held false)"
offboard cpf-held
wait_field cpf-held '.held != null' true 300 "C3"
not_purged() { [ "$(field cpf-held '"\(.state) \(.suspension)"')" = "suspended asked" ] && db_exists cpf-held && [ "$(count_events cpf-held purge-started)" = 0 ]; }
stays 180 "C3: the purge went on without an applied suspension" not_purged
expect_eq "$(file_lifecycle cpf-held)" suspended "lifecycle in the file of cpf-held"
expect_eq "$(count_events cpf-held sync-started)" 2 "syncs started by the service (two, from C2)"
windows null
wait_field cpf-held .state deleted 1800 "C3, once the window is open"
purge_order cpf-held 1
if db_exists cpf-held; then fail "C3: the database of cpf-held is still there"; fi
pass "C3: with a grace period of 0 and the approval given, 180 s without a purge; after the window opened suspension, purge and deletion in this order"
elif [ "$FROM" = C4 ]; then
  onboard cpf-idle standard prod
fi

if [ "$FROM" = C1 ] || [ "$FROM" = C4 ]; then
# ================================================================== C4
step "C4 a statement that outlives its Pod does not block the purge"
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
step "C5a a tier change of a tenant with a product is refused, and nothing of it begins"
onboard cpf-move standard test
wait_field cpf-move .state ready 1200 "C5"
expect_eq "$(field cpf-move .ring)" standard "ring of cpf-move"
BUILD="$(next_build)"; CHART="$(publish_build "$BUILD")"; promote_test "$BUILD"
wait_field cpf-move .product.chart "$CHART" 600 "C5, its product"; wait_runs cpf-move C5
C5_HEAD="$(head_sha)"; C5_PODS="$(pod_uids cpf-move)"
change_tier cpf-move 409
grep -F "has a product" <<<"$(printf '%s' "$BODY" | jq -r .detail)" >/dev/null || fail "C5a: refused for another reason"
sleep 20 # several rounds of the outbox and of the observer
expect_eq "$(head_sha) $(field cpf-move '"\(.state) \(.tier) \(.ring)"')" "${C5_HEAD} ready standard standard" "head, state, tier and ring after the refusal"
expect_eq "$(pod_uids cpf-move)" "$C5_PODS" "Pods of cpf-move"
pass "C5a: 409 with the reason; no commit, the same Pods"

# A build of before the field: its schema refuses a tenant file that has it. The release writer takes no such build any
# more, so its first file is made here by hand, as one that was in Git already.
old_build() { # old_build <version>: prints the digest
  node --input-type=module -e '
import { readFileSync } from "node:fs";
const [piece, out, url, image, version] = process.argv.slice(1);
const { packageProduct } = await import(`${piece}/charts/build.mjs`);
const { packChart, pushChart } = await import(`${piece}/writer/oci.mjs`);
const schema = JSON.parse(readFileSync(`${piece}/charts/product/values.schema.json`, "utf8"));
if (!delete schema.properties.productWaits || schema.additionalProperties !== false) throw new Error("the schema is not closed");
process.stdout.write(await pushChart(url, packChart(packageProduct({ version, commit: "b".repeat(40), imageDigest: image, out: `${out}/tgz`, extra: { "../values.schema.json": JSON.stringify(schema) } }))));' \
    "$PROMOTION" "$RELEASE" "$CHARTS_URL" "$PRODUCT_IMAGE_DIGEST" "$1"
}
first_by_hand() { # first_by_hand <id> <version> <digest>: the first release file of a tenant, signed with the writer's key
  local clone="${RELEASE}/releases" path="test/releases/local/$1.yaml"
  g -C "$clone" fetch --quiet origin; g -C "$clone" checkout --quiet --force -B main origin/main
  mkdir -p "$(dirname "${clone}/${path}")"
  node --input-type=module -e '
import { writeFileSync } from "node:fs";
const [piece, file, id, build, chart] = process.argv.slice(1);
const { renderRelease, numberOf } = await import(`${piece}/writer/format.mjs`);
const commit = "b".repeat(40);
writeFileSync(file, renderRelease({ env: "test", id, generation: 1, release: { number: numberOf(build), build, commit, chart, attempt: 1, config: { commit, values: {} } } }));' "$PROMOTION" "${clone}/${path}" "$1" "$2" "$3"
  g -C "$clone" add "$path"; g -C "$clone" commit --quiet "--gpg-sign=${WRITER_FPR}" -m "$1 to $2, by hand"; g -C "$clone" push --quiet origin HEAD:main
}
for kind in known old; do
  step "C5b the first release is in Git before the tier change is asked for, and nobody has seen it yet (a build that $([ "$kind" = known ] && echo knows || echo "does not know") productWaits)"
  id="cpf-first-${kind}"
  onboard "$id" standard test; wait_field "$id" .state ready 1200 "C5b"
  generator 0
  BUILD="$(next_build)"
  if [ "$kind" = known ]; then CHART="$(publish_build "$BUILD")"; promote_test "$BUILD"
  else BUILD="1.6.$(( ${BUILD##*.} + 500 ))"; CHART="$(old_build "$BUILD")"; first_by_hand "$id" "$BUILD" "$CHART"; fi
  expect_eq "$(field "$id" .product.placeholder)" true "what the service sees of the release"
  change_tier "$id" 202
  expect_eq "$(field "$id" '"\(.state) \(.tier) \(.ring)"')" "migrating standard standard" "${id} after the 202"
  generator 1
  C5=$SECONDS
  wait_field "$id" .state ready 2400 "C5b, after the call-off"
  measure "C5b ${kind}: 202 to ready after the call-off: $((SECONDS - C5)) s"
  expect_eq "$(count_events "$id" tier-change-called-off) $(count_events "$id" move-copied)" "1 0" "events of ${id}: call-off, copy"
  note "called off: $(events_of "$id" | jq -r '[.[] | select(.kind == "tier-change-called-off") | .detail.reason] | last' | cut -c1-240)"
  expect_eq "$(field "$id" '"\(.tier) \(.ring)"')" "standard standard" "tier and ring of ${id}"
  expect_eq "$(commits_of "$id")" "onboard,open-product,close-product,open-product" "commits of ${id}"
  db="tenant_$(tr - _ <<<"$id")"
  expect_eq "$(shared postgres "SELECT count(*) FROM pg_db_role_setting s JOIN pg_database d ON d.oid = s.setdatabase WHERE d.datname = '${db}' AND s.setconfig::text LIKE '%read_only%'")" 0 "is ${db} frozen"
  expect_eq "$(kc -n provisioning get jobs -l "tenant.cad/id=${id},app.kubernetes.io/component=freeze" -o name)$(kc -n "tenant-${id}" get clusters.postgresql.cnpg.io -o name)" "" "a Job that freezes, or a server of its own"
  wait_field "$id" .product.chart "$CHART" 900 "C5b, its product"; wait_runs "$id" C5b
  pass "C5b: 202, then called off, with a build that $([ "$kind" = known ] && echo knows || echo "does not know") the field: never frozen, tier unchanged, the product runs"
done

step "C5c a tier change without a product ends although a Pod keeps connecting to the source"
onboard cpf-tier standard prod
wait_field cpf-tier .state ready 1200 "C5c"
copy_secret tenant-cpf-tier db-credentials c5-credential # it stays that of the source
probe_pod tenant-cpf-tier keeps c5-credential
probe tenant-cpf-tier keeps exec --db tenant_cpf_tier --sql "SELECT pg_sleep(3600)" >/dev/null 2>&1 & HOLD_PID=$!; disown "$HOLD_PID" 2>/dev/null || true; PF_PIDS+=("$HOLD_PID")
( while :; do probe tenant-cpf-tier keeps connect --db tenant_cpf_tier >/dev/null 2>&1 || true; sleep 2; done ) & LOOP_PID=$!; disown "$LOOP_PID" 2>/dev/null || true; PF_PIDS+=("$LOOP_PID")
holds() { [ "$(sessions cpf-tier)" -ge 1 ]; }
wait_for 60 "a session on the source" holds || setup_fail "the Pod holds no session"
change_tier cpf-tier 202
C5=$SECONDS
wait_field cpf-tier .state ready 1800 "C5c, the tier change"
measure "C5c tier change beside a Pod that keeps connecting, PUT to ready: $((SECONDS - C5)) s"
kill "$HOLD_PID" "$LOOP_PID" >/dev/null 2>&1 || true
expect_eq "$(field cpf-tier '"\(.tier) \(.ring)"')" "premium premium" "tier and ring after the change"
if db_exists cpf-tier; then fail "C5c: the source database of cpf-tier is still there"; fi
end_pod cpf-tier keeps
offboard cpf-tier
wait_field cpf-tier .state deleting 1200 "C5c, the end"
end=$((SECONDS + 900))
while kc get namespace tenant-cpf-tier >/dev/null 2>&1; do guard; [ "$SECONDS" -lt "$end" ] || fail "C5c: namespace tenant-cpf-tier still there"; sleep 5; done
bash "${CP}/purge-volumes.sh" cpf-tier
wait_field cpf-tier .state deleted 600 "C5c, the end"
for id in cpf-move cpf-first-known cpf-first-old; do offboard "$id"; done
for id in cpf-move cpf-first-known cpf-first-old; do wait_field "$id" .state deleted 1800 "C5, the end"; done
pass "C5c: the sessions on the source were ended and the source dropped; premium and ready, in ring premium"

# ================================================================== C6
step "C6 another placement setting moves no tenant"
PERIOD="$(kc -n control-plane get deployment tenant-manager -o json | jq -r '.spec.template.spec.containers[0].env[] | select(.name == "Reconciler__PeriodSeconds") | .value')"
PLACED="$(kc -n control-plane get deployment tenant-manager -o json | jq -r '.spec.template.spec.containers[0].env[] | select(.name == "Placement__StandardCluster") | .value')"
head_before="$(head_sha)"
service_env Placement__StandardCluster=pool-b Placement__PremiumCluster=pool-b
same_head() { [ "$(head_sha)" = "$head_before" ]; }
stays $((3 * PERIOD)) "C6: a file was rewritten" same_head
api GET /reconciliation "$T_READER"; expect_eq "$CODE" 200 "GET /reconciliation"
expect_eq "$(printf '%s' "$BODY" | jq -r '.differing | length')" 0 "files that differ from the registry"
expect_eq "$(field cpf-idle .cluster)" "$PLACED" "cluster of cpf-idle"
change_tier cpf-idle 409
note "refused: $(printf '%s' "$BODY" | jq -r .detail)"
if grep -F "has a product" <<<"$BODY" >/dev/null; then fail "C6: refused for its product, which it does not have"; fi
service_env "Placement__StandardCluster=${PLACED}" "Placement__PremiumCluster=${PLACED}"
PLACED=""
pass "C6: in $((3 * PERIOD)) s, three rounds of the reconciler, no file changed; a tier change that would need the other cluster was refused"

offboard cpf-idle
wait_field cpf-idle .state deleted 1800 "C6, the end"
fi

if [ "$FROM" != C12 ]; then
# ================================================================== C7
step "C7 a resume whose provisioning Job is held for longer than a migration may take"
onboard cpf-wait standard test; onboard cpf-side standard test
for id in cpf-wait cpf-side; do wait_field "$id" .state ready 1200 "C7"; done
BUILD="$(next_build)"; CHART="$(publish_build "$BUILD")"; promote_test "$BUILD"
for id in cpf-wait cpf-side; do wait_field "$id" .product.chart "$CHART" 600 "C7, its product"; wait_runs "$id" C7; done
suspend cpf-wait; wait_field cpf-wait .suspension applied 900 "C7"
expect_eq "$(migrations cpf-wait)" "" "migrations of cpf-wait while it is suspended"
# Nothing starts in `provisioning` for a moment, so that its Job can be suspended before it runs. A suspended Job does not
# use up its own deadline.
QUOTA=cpf-hold; kc -n provisioning create quota "$QUOTA" --hard=pods=0 >/dev/null
resume cpf-wait
provision_job() { kc -n provisioning get jobs -l tenant.cad/id=cpf-wait,app.kubernetes.io/component=provision,tenant.cad/lifecycle=active -o json | jq -r '.items[0].metadata.name // empty'; }
job_is_there() { [ -n "$(provision_job)" ]; }
wait_for 420 "the provisioning Job of the resume" job_is_there || fail "C7: no provisioning Job"
JOB="$(provision_job)"
kc -n provisioning patch job "$JOB" --type merge -p '{"spec":{"suspend":true}}' >/dev/null
kc -n provisioning delete resourcequota "$QUOTA" >/dev/null; QUOTA=""
[ "$(kc -n provisioning get job "$JOB" -o json | jq '.status.succeeded // 0')" = 0 ] || setup_fail "the Job had ended before it was held"
LIMIT="$(yq -r .product.migrationDeadlineSeconds "${PROMOTION}/charts/product/values.yaml")"
C7=$SECONDS
# A release meanwhile: the writer passes over the tenant that waits, and serves the one beside it.
NEXT="$(next_build)"; NEXT_CHART="$(publish_build "$NEXT")"; promote_test "$NEXT"
expect_eq "$(build_in_git cpf-wait) $(build_in_git cpf-side)" "${BUILD} ${NEXT}" "builds in the release files of the waiting tenant and of the one beside it"
held_back() { [ -z "$(migrations cpf-wait)" ] && [ "$(app_pods cpf-wait)" = 0 ] && [ "$(field cpf-wait '"\(.state) \(.productWaits)"')" = "provisioning true" ]; }
stays $((LIMIT + 60 - (SECONDS - C7))) "C7: something of the product started before its platform: $(migrations cpf-wait)" held_back
expect_eq "$(file_waits cpf-wait)" 1 "productWaits in the file of cpf-wait"
kc -n provisioning patch job "$JOB" --type merge -p '{"spec":{"suspend":false}}' >/dev/null
wait_field cpf-wait .state ready 900 "C7, once the Job has run"
wait_runs cpf-wait C7
expect_eq "$(migrations cpf-wait)" "migrate-${BUILD}-1 0 1" "the migration of cpf-wait"
expect_eq "$(events_of cpf-wait | jq -r '[.[].kind | select(. == "resumed" or . == "product-opened" or . == "ready")][-3:] | join(",")')" "resumed,product-opened,ready" "order of the last events of cpf-wait"
wait_field cpf-side .product.chart "$NEXT_CHART" 600 "C7, the tenant beside it"; wait_runs cpf-side C7
pass "C7: the provisioning Job held for $((LIMIT + 60)) s, more than the ${LIMIT} s of a migration: no migration, no Pod and no release file meanwhile; then the migration ran once"

# ================================================================== C8
step "C8 a suspension during a migration"
slow_migration cpf-wait 420
BUILD="$(next_build)"; publish_build "$BUILD" >/dev/null; promote_test "$BUILD"
migrating() { [[ ",$(migrations cpf-wait)," == *",migrate-${BUILD}-1 1 0,"* ]]; }
wait_for 420 "the migration" migrating || fail "C8: the migration does not run: $(migrations cpf-wait)"
suspend cpf-wait
C8=$SECONDS
shut_out() { [ "$(role_login cpf-wait)" = f ] && [ -z "$(kc -n tenant-cpf-wait get secret db-credentials --ignore-not-found -o name)" ]; }
wait_for 200 "the login closed and the credential gone" shut_out || fail "C8: the platform's part waits for the migration"
measure "C8 suspension to login closed and credential gone, during a migration: $((SECONDS - C8)) s"
migrating || setup_fail "the migration had ended: nothing was shown"
expect_eq "$(field cpf-wait .suspension)" asked "the suspension while the migration runs"
wait_field cpf-wait .suspension applied 1500 "C8"
if migrating; then fail "C8: applied while the migration still runs"; fi
expect_eq "$(migrations cpf-wait) $(replicas cpf-wait)" " 0/" "migrations and replicas once it is applied"
measure "C8 suspension asked to applied, during a migration: $((SECONDS - C8)) s"
slow_migration cpf-wait 0
pass "C8: login closed and credential gone while the migration ran on; applied only once the product's part was"

# ================================================================== C9
step "C9 one of two Applications hangs: a closed window on the project of the products alone"
windows_of products "$(closed cpf-side false)"
suspend cpf-side
wait_field cpf-side '.held.reason // "" | test("tenant-cpf-side--product")' true 300 "C9"
note "held: $(field cpf-side .held.reason)"
no_login() { [ "$(role_login cpf-side)" = f ]; }
wait_for 300 "the login closed" no_login || fail "C9: the platform's part waits for the product's"
offboard cpf-side
half_applied() { [ "$(field cpf-side '"\(.state) \(.suspension)"')" = "suspended asked" ] && db_exists cpf-side && [ "$(count_events cpf-side purge-started)" = 0 ]; }
stays 180 "C9: a suspension that only one part applied counted as applied" half_applied
kc -n control-plane logs deploy/tenant-manager --since=15m | grep -F "the sync windows of the projects" >/dev/null || fail "C9: nobody says that the windows of the two projects differ"
windows null
wait_field cpf-side .state deleted 1800 "C9, once the window is open"
purge_order cpf-side 1
expect_eq "$(apps_left cpf-side)" "" "Applications of cpf-side"
pass "C9: login closed by the one part, held and reported for the other; no purge for 180 s; both applied and purged once the window opened"

# ================================================================== C11
step "C11 a Pod that does not end holds up the purge, and is reported"
LATE_SET="$(kc -n control-plane get deployment tenant-manager -o json | jq -r '.spec.template.spec.containers[0].env[] | select(.name == "Observer__PurgePodsLateMinutes") | .value')"
service_env Observer__PurgePodsLateMinutes=2
onboard cpf-pods standard prod; wait_field cpf-pods .state ready 1200 "C11"
probe_pod tenant-cpf-pods stays db-credentials
offboard cpf-pods
wait_field cpf-pods .suspension applied 900 "C11"
wait_field cpf-pods '.waitsForPods // [] | join(",")' stays 120 "C11, the names in the API"
no_purge() { [ "$(field cpf-pods .state) $(count_events cpf-pods purge-started)" = "suspended 0" ] && [ "$(file_lifecycle cpf-pods)" = suspended ]; }
stays 180 "C11: the purge began over a living Pod" no_purge
expect_eq "$(events_of cpf-pods | jq -r '[.[] | select(.kind == "purge-waits-for-pods") | .detail.pods | join(" ")] | join(",")')" stays "the event, once, with the name"
kc -n control-plane logs deploy/tenant-manager --since=15m | grep -F "ALERT: the purge of cpf-pods" >/dev/null || fail "C11: no alert in the log"
end_pod cpf-pods stays
wait_field cpf-pods .state deleted 1800 "C11, once the Pod has ended"
purge_order cpf-pods 1
service_env "Observer__PurgePodsLateMinutes=${LATE_SET}"; LATE_SET=""
pass "C11: no purge while the Pod lived, one event and one alert after 2 minutes, the name in the API; the purge began by itself (its control, without a Pod, is C9)"

offboard cpf-wait
wait_field cpf-wait .state deleted 1800 "C11, the end"
fi

# ================================================================== C12
# No product: the logins are the platform's part. In `prod`, where this script promotes nothing.
step "C12 a list of logins, before anything goes wrong"
db_right() { # db_right <give|take> <release>: what a migrator would leave: a right on a schema of the tenant
  local role; role="$(login_role cpf-list "$2")"
  if [ "$1" = give ]; then shared tenant_cpf_list "CREATE SCHEMA IF NOT EXISTS app; GRANT USAGE ON SCHEMA app TO ${role}" >/dev/null
  else shared tenant_cpf_list "REVOKE ALL ON SCHEMA app FROM ${role}" >/dev/null; fi
}
# rights_of <release>: its right on the schema and on the database, as `t t`
rights_of() { shared tenant_cpf_list "SELECT has_schema_privilege('$(login_role cpf-list "$1")', 'app', 'USAGE') || ' ' || has_database_privilege('$(login_role cpf-list "$1")', 'tenant_cpf_list', 'CONNECT')" | sed 's/true/t/g; s/false/f/g'; }
kept() { kc -n data get databaserole "$(login_object cpf-list "$1")" -o json --ignore-not-found | jq -r 'if .metadata.deletionTimestamp then "being deleted" else "there" end'; } # kept <release>: nothing if the object is gone
list_digest() { jq -j 'sort | join(",")' <<<"$1" | shasum -a 256 | cut -c1-8; }
file_request() { fresh_clone; yq -r '.loginsRequest // ""' "${WORK}/tenants/tenants/$1.yaml"; } # the change that the lists in the tenant file are from
# list_job <list as JSON> <change>: the provisioning Job of an open tenant for that change, by its labels. Its name is not computed here.
list_job() { kc -n provisioning get jobs -l "tenant.cad/id=cpf-list,app.kubernetes.io/component=provision,tenant.cad/lifecycle=active,tenant.cad/logins=$(list_digest "$1"),tenant.cad/logins-request=$2" -o json | jq -r '.items[0].metadata.name // empty'; }
# asked_request <change before>: the change of the request that was just accepted, once its file is there
asked_request() { local r; for _ in $(seq 1 60); do r="$(file_request cpf-list)"; if [ -n "$r" ] && [ "$r" != "$1" ]; then echo "$r"; return; fi; sleep 2; done; fail "cpf-list: no new loginsRequest in its file after a request, still '${1}'"; }
list_job_there() { [ -n "$(list_job "$@")" ]; }
roles_are() { [ "$(login_roles cpf-list)" = "$1" ]; }
back_to_ready() { resume cpf-list; wait_field cpf-list .state ready 1200 "$1"; }
O=tenant_cpf_list
onboard cpf-list standard prod; wait_field cpf-list .state ready 1200 "C12"
C12=$SECONDS
put_logins cpf-list "$T_RELEASER" '["1.7","1.6"]' 202
wait_logins cpf-list '["1.7","1.6"]' "C12"
measure "C12 a first list asked for to settled, two files: $((SECONDS - C12)) s"
expect_logins cpf-list in "C12, control" owner 1.7 1.6
C12_SUMS="$(login_sums cpf-list owner 1.7 1.6)"
db_right give 1.6
expect_eq "$(rights_of 1.6) $(rights_of 1.7)" "t t f t" "rights of 1.6 and of 1.7 on the schema and on the database"

step "C12a a login that has a right is asked to leave; its Job refuses; then a suspension"
WAS="$(file_request cpf-list)"
put_logins cpf-list "$T_RELEASER" '["1.7"]' 202
C12=$SECONDS
# The Job tries four times before it has failed: 98 s in the trial, with a Job of five seconds.
wait_field cpf-list '(.loginsLate // "") != ""' true 600 "C12a, the refusal"
measure "C12a list asked for to refused and reported: $((SECONDS - C12)) s"
note "reported: $(field cpf-list .loginsLate | cut -c1-300)"
NOW="$(asked_request "$WAS")"
JOB="$(list_job '["1.7"]' "$NOW")"; [ -n "$JOB" ] || fail "C12a: the Job of the refused list is not there"
expect_eq "$(kc -n provisioning get job "$JOB" -o json | jq -r '[.status.conditions[]? | select(.type == "Failed" and .status == "True")] | length')" 1 "has the Job of the list failed"
grep -F "$(login_role cpf-list 1.6)" <<<"$(kc -n provisioning logs "job/${JOB}" 2>&1 || true)" >/dev/null || fail "C12a: the Job does not name the login that it refuses"
expect_eq "$(field cpf-list '"\(.state) \(.loginsWait) \(.logins | tojson)"') $(count_events cpf-list logins-late)" 'ready true ["1.7"] 1' "state, list, and how often it was reported"
expect_eq "$(rights_of 1.6) $(kept 1.6) $(file_lists cpf-list)" 't t there [["1.7"],["1.6"]]' "1.6 after the refusal: rights, object, lists in the file"
expect_logins cpf-list in "C12a, refused: nobody is shut out" owner 1.7 1.6
suspend cpf-list; C12=$SECONDS
wait_field cpf-list .suspension applied 900 "C12a"
measure "C12a suspension asked to applied, behind a refused list: $((SECONDS - C12)) s"
expect_logins cpf-list closed "C12a, suspended" owner 1.7 1.6
expect_eq "$(rights_of 1.6) $(kept 1.6) $(file_lists cpf-list) $(file_lifecycle cpf-list)" 't t there [["1.7"],["1.6"]] suspended' "1.6 under the suspension: rights, object, lists and lifecycle in the file"
put_logins cpf-list "$T_RELEASER" '["1.7","1.6"]' 403
put_logins cpf-list "$T_OPERATOR" '["1.7","1.6"]' 202
back_to_ready "C12a, the resume"
wait_logins cpf-list '["1.7","1.6"]' "C12a, the corrected list"
expect_logins cpf-list in "C12a, corrected and resumed" owner 1.7 1.6
expect_eq "$(login_sums cpf-list owner 1.7 1.6)" "$C12_SUMS" "passwords of cpf-list, compared by digest"
expect_eq "$(rights_of 1.6)" "t t" "rights of 1.6 at the end"
pass "C12a: refused and reported once, with nothing changed; the suspension was applied and closed the owner, 1.7 and 1.6, which kept its rights; only an operator corrected the list of the closed tenant; afterwards all three sign in with the same passwords"

step "C12b the suspension comes while the Job of the list runs"
db_right take 1.6
expect_eq "$(rights_of 1.6)" "f t" "rights of 1.6, which may go now"
# Held as in C7: nothing starts in `provisioning` until the Job is suspended.
QUOTA=cpf-hold; kc -n provisioning create quota "$QUOTA" --hard=pods=0 >/dev/null
WAS="$(file_request cpf-list)"
put_logins cpf-list "$T_RELEASER" '["1.7"]' 202
NOW="$(asked_request "$WAS")"
wait_for 420 "the Job of the list" list_job_there '["1.7"]' "$NOW" || fail "C12b: no provisioning Job for the list"
JOB="$(list_job '["1.7"]' "$NOW")"
kc -n provisioning patch job "$JOB" --type merge -p '{"spec":{"suspend":true}}' >/dev/null; HELD_JOB="$JOB"
kc -n provisioning delete resourcequota "$QUOTA" >/dev/null; QUOTA=""
[ "$(kc -n provisioning get job "$JOB" -o json | jq '.status.succeeded // 0')" = 0 ] || setup_fail "the Job had ended before it was held"
suspend cpf-list
still_open() { [ "$(field cpf-list .suspension)" = asked ] && [ "$(role_login cpf-list)" = t ]; }
stays 120 "C12b: the suspension did not wait for the Job of the list" still_open
expect_logins cpf-list in "C12b, while the Job is held (what the design says and accepts)" owner 1.7 1.6
expect_eq "$(kept 1.6) $(file_lists cpf-list) $(file_lifecycle cpf-list)" 'there [["1.7"],["1.6"]] suspended' "1.6 meanwhile: object, lists and lifecycle in the file"
kc -n provisioning patch job "$JOB" --type merge -p '{"spec":{"suspend":false}}' >/dev/null; HELD_JOB=""
C12=$SECONDS
wait_field cpf-list .suspension applied 900 "C12b, once the Job runs"
measure "C12b Job let go to suspension applied: $((SECONDS - C12)) s"
# The Job has taken the CONNECT of 1.6 before the closing file closed it: with either it does not get in.
expect_logins cpf-list closed "C12b, suspended" owner 1.7 1.6
expect_eq "$(rights_of 1.6) $(kept 1.6) $(file_lists cpf-list)" 'f f there [["1.7"],["1.6"]]' "1.6, cleared by the Job: rights, object, lists in the file"
back_to_ready "C12b, the resume"
wait_logins cpf-list '["1.7"]' "C12b, the list that waited"
wait_for 60 "1.6 to be gone" roles_are "${O} ${O}__r_1_7" || fail "C12b: roles of cpf-list: $(login_roles cpf-list)"
expect_eq "$(kept 1.6) $(file_lists cpf-list)" ' [["1.7"],null]' "1.6 at the end: object, lists in the file"
expect_logins cpf-list in "C12b, resumed" owner 1.7
pass "C12b: the suspension waited for the held Job, for 120 s, and was applied once that had run; the file named the leaving login throughout; after the resume it left without a hand, as it did not in C12a, where it had a right"

step "C12c the suspension comes right after the second file"
put_logins cpf-list "$T_RELEASER" '["1.8"]' 202
C12=$SECONDS
second_file() { [ "$(file_lists cpf-list)" = '[["1.8"],null]' ]; }
until second_file; do guard; [ $((SECONDS - C12)) -lt 900 ] || fail "C12c: no second file: $(file_lists cpf-list)"; sleep 1; done
SECOND="$(head_sha)"
suspend cpf-list
# Either way is right: Argo CD may take the second file first, or only the closing one (trial 1 f).
note "the second file is $(cut -c1-12 <<<"$SECOND"); Argo CD had compared $(app_json tenant-cpf-list | jq -r '[.status.sync.revisions[]?[0:12]] | join(" ")') when the suspension was asked for; lists of the tenant then: $(field cpf-list '"\(.logins | tojson), waits \(.loginsWait)"')"
wait_field cpf-list .suspension applied 900 "C12c"
wait_for 60 "1.7 to be gone" roles_are "${O} ${O}__r_1_8" || fail "C12c: roles of cpf-list: $(login_roles cpf-list)"
expect_logins cpf-list closed "C12c, suspended" owner 1.8
expect_eq "$(kept 1.7) $(kc -n data get secret "$(login_object cpf-list 1.7)-db" --ignore-not-found -o name) $(file_lists cpf-list)" '  [["1.8"],null]' "1.7: object, Secret, lists in the file"
back_to_ready "C12c, the resume"
wait_logins cpf-list '["1.8"]' "C12c, the list after the resume"
expect_logins cpf-list in "C12c, resumed" owner 1.8
expect_eq "$(count_events cpf-list logins-late)" 1 "lists that were reported as late, in all of C12: the refused one"
pass "C12c: suspended right after the second file: 1.7 was dropped although the tenant was closed, every login that is left is closed, and opens again with the resume"

step "C12d a list fails after its Job gave a new login its CONNECT, and is taken back"
job_word() { kc -n provisioning get job "$1" -o json | jq -r '[.status.conditions[]? | select(.status == "True" and (.type == "Complete" or .type == "Failed")) | .type] | join(" ")'; } # job_word <Job>
# may_connect <release>: t if its role holds CONNECT by name. No error when the role is gone.
may_connect() { shared postgres "SELECT EXISTS (SELECT 1 FROM pg_database d CROSS JOIN LATERAL aclexplode(d.datacl) a JOIN pg_roles r ON r.oid = a.grantee WHERE d.datname = '${O}' AND a.privilege_type = 'CONNECT' AND r.rolname = '$(login_role cpf-list "$1")')"; }
# The migrator's table without its row: the mark of the owner is the last act of a Job without `owner`, and it fails there.
shared "$O" "CREATE SCHEMA release AUTHORIZATION ${O}; CREATE TABLE release.state (one integer PRIMARY KEY, newest text, previous text, owner_mark boolean NOT NULL); ALTER TABLE release.state OWNER TO ${O}" >/dev/null
L1="$(file_request cpf-list)"
put_logins cpf-list "$T_RELEASER" '["1.8","1.9"]' 202
L2="$(asked_request "$L1")"
C12=$SECONDS
wait_field cpf-list '(.loginsLate // "") != ""' true 600 "C12d, the failure"
measure "C12d list asked for to failed and reported: $((SECONDS - C12)) s"
JOB="$(list_job '["1.8","1.9"]' "$L2")"; [ -n "$JOB" ] || fail "C12d: the Job of the failed list is not there"
expect_eq "$(job_word "$JOB")" Failed "the Job of the list with 1.9"
grep -F "release.state has no row" <<<"$(kc -n provisioning logs "job/${JOB}" 2>&1 || true)" >/dev/null || fail "C12d: the Job did not fail at its last act"
# Without these two the case shows nothing.
OLD_JOB="$(list_job '["1.8"]' "$L1")"; [ -n "$OLD_JOB" ] || setup_fail "the Job of the list before is gone: nothing could vouch for the list that is taken back"
expect_eq "$(job_word "$OLD_JOB") $(may_connect 1.9)" "Complete t" "the Job of the list before, and the CONNECT that the failed one gave to 1.9"
shared "$O" "DROP SCHEMA release CASCADE" >/dev/null
put_logins cpf-list "$T_OPERATOR" '["1.8"]' 202
C12=$SECONDS
L3="$(asked_request "$L2")"
[ "$L3" != "$L1" ] || fail "C12d: the list that was taken back has the change of its first time"
until second_file; do guard; [ $((SECONDS - C12)) -lt 900 ] || fail "C12d: no second file: $(file_lists cpf-list)"; sleep 1; done
expect_eq "$(may_connect 1.9)" f "CONNECT of 1.9 when the second file is there"
expect_eq "$(file_request cpf-list)" "$L3" "the change in the second file, which is that of the first"
wait_logins cpf-list '["1.8"]' "C12d, the list that was taken back"
measure "C12d list taken back to settled, two files with one Job: $((SECONDS - C12)) s"
wait_for 60 "1.9 to be gone" roles_are "${O} ${O}__r_1_8" || fail "C12d: roles of cpf-list: $(login_roles cpf-list)"
expect_eq "$(kept 1.9) $(kc -n data get secret "$(login_object cpf-list 1.9)-db" --ignore-not-found -o name) $(file_lists cpf-list)" '  [["1.8"],null]' "1.9: object, Secret, lists in the file"
expect_logins cpf-list in "C12d, taken back" owner 1.8
suspend cpf-list
wait_field cpf-list .suspension applied 900 "C12d"
expect_logins cpf-list closed "C12d, suspended" owner 1.8
back_to_ready "C12d, the resume"
expect_logins cpf-list in "C12d, resumed" owner 1.8
expect_eq "$(count_events cpf-list logins-late)" 2 "lists that were reported as late, in all of C12: the refused one and the failed one"
pass "C12d: the Job of the list before had run and was still there, and did not vouch: a Job took the CONNECT of 1.9 before the second file, its role is gone, and a suspension closed the tenant"

step "C12e a list fails after its Job took the CONNECT of a login that leaves, and is taken back"
# To begin with: 1.8 and 1.6, settled. The Job of that list has run, and nothing in the lists tells it from the one that is needed later.
put_logins cpf-list "$T_RELEASER" '["1.8","1.6"]' 202
wait_logins cpf-list '["1.8","1.6"]' "C12e, the list to go back to"
expect_logins cpf-list in "C12e, control" owner 1.8 1.6
bao_forward svc/openbao
# entry_of: the logins that have a credential in OpenBao, by name alone, read as the provisioner
entry_of() {
  local token; token="$(bao_login provisioning provisioner provisioner)"
  bao_curl -fsS -H @<(printf 'X-Vault-Token: %s\n' "$token") "${BAO}/v1/secret/data/tenants/tenant-cpf-list/logins" | jq -r '.data.data | keys | join(" ")'
}
expect_eq "$(entry_of) $(may_connect 1.6)" "r-1-6 r-1-8 t" "entry in OpenBao, and CONNECT of 1.6"
L1="$(file_request cpf-list)"
shared "$O" "CREATE SCHEMA release AUTHORIZATION ${O}; CREATE TABLE release.state (one integer PRIMARY KEY, newest text, previous text, owner_mark boolean NOT NULL); ALTER TABLE release.state OWNER TO ${O}" >/dev/null
put_logins cpf-list "$T_RELEASER" '["1.8"]' 202
L2="$(asked_request "$L1")"
wait_field cpf-list '(.loginsLate // "") != ""' true 600 "C12e, the failure"
JOB="$(list_job '["1.8"]' "$L2")"; [ -n "$JOB" ] || fail "C12e: the Job of the failed list is not there"
expect_eq "$(job_word "$JOB")" Failed "the Job of the list without 1.6"
OLD_JOB="$(list_job '["1.8","1.6"]' "$L1")"; [ -n "$OLD_JOB" ] || setup_fail "the Job of the list before is gone: nothing could vouch for the list that is taken back"
expect_eq "$(job_word "$OLD_JOB") $(may_connect 1.6) $(entry_of)" "Complete f r-1-8" "the Job of the list before; CONNECT of 1.6 and the entry in OpenBao, as the failed Job left them"
expect_eq "$(login_says cpf-list 1.6)" "no database" "1.6, which the failed list has shut out"
shared "$O" "DROP SCHEMA release CASCADE" >/dev/null
put_logins cpf-list "$T_OPERATOR" '["1.8","1.6"]' 202
L3="$(asked_request "$L2")"
[ "$L3" != "$L1" ] || fail "C12e: the list that was taken back has the change of its first time"
wait_logins cpf-list '["1.8","1.6"]' "C12e, the list that was taken back"
JOB="$(list_job '["1.8","1.6"]' "$L3")"; [ -n "$JOB" ] || fail "C12e: settled without a Job of its own"
expect_eq "$(job_word "$JOB") $(may_connect 1.6) $(entry_of) $(file_lists cpf-list)" 'Complete t r-1-6 r-1-8 [["1.8","1.6"],null]' "its own Job, CONNECT of 1.6, entry in OpenBao, lists in the file, once it is settled"
expect_logins cpf-list in "C12e, taken back" owner 1.8 1.6
expect_eq "$(count_events cpf-list logins-late)" 3 "lists that were reported as late, in all of C12"
pass "C12e: settled only when a Job of its own had given 1.6 its CONNECT and its entry in OpenBao again; the Job of the first time was still there and did not vouch"

# ================================================================== end
step "clean up"
offboard cpf-list
wait_field cpf-list .state deleted 1800 "clean up"
expect_eq "$(login_roles cpf-list) $(login_objects cpf-list)" " " "roles of cpf-list, and its objects in data"
echo
echo "Measured:"
printf '  %s\n' "${MEASURE[@]}"
echo
echo "All ${N} assertions of the slow and failure cases passed, from ${FROM} on, in $((SECONDS - RUN_START)) s."
