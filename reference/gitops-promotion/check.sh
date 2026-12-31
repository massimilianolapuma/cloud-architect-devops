#!/usr/bin/env bash
# The proof of 02-delivery/packaging-gitops (ADR 0012), assertions G1 to G11 of the design, on the stage
# that up.sh sets. The release writer makes every release. tenant-manager does not run: this script writes
# the tenant files with a stand-in key. PASS: asserted. RECORDED: observed, no expected outcome.
# The order is not that of the numbers: each step starts from where the previous one ended.
#   check.sh           G1 to G11, with the settings that the chapter recommends (retry.refresh on)
#   check.sh failures  the slow cases of G5: how long a commit waits behind a migration or its retries,
#                      with retry.refresh off and on, and the same with a PreSync hook. Mostly RECORDED
# Each starts from a fresh up.sh.
set -euo pipefail
# shellcheck source=lib.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
require_machine "$ROOT"
trap finish EXIT
started=$SECONDS
PART="${1:-normal}"
case "$PART" in normal|failures) ;; *) echo "usage: check.sh [failures]" >&2; exit 2 ;; esac
[ -d "$STATE" ] || setup_fail "run up.sh first"
connect
DEPLOYS=() # "tenant build attempt commit": what the writer released and this script saw running

deployed() { # deployed <id> <build> [attempt]
  to_build "$1" "$2"
  [ "$2" = 1.7.0 ] || DEPLOYS+=("$1 $2 ${3:-1} $(head_of "$(repo_of "$1")")")
}
repo_of() { if [ "$1" = gp-qa ]; then echo releases; else echo releases-prod; fi; }
# The evidence that a build passed TEST is what Argo CD synced there, not what the file asked for.
through_test() {
  promote test "$1" all; deployed gp-qa "$1"
  local seen; seen="$(app gp-qa | jq -r '.status.operationState.syncResult.revisions[1]')"
  jq --arg d "$seen" '.passed.test = {chart: $d, url: "https://ci.example.invalid/test"}' "${STATE}/evidence/$1.json" > "${STATE}/e.json"
  mv "${STATE}/e.json" "${STATE}/evidence/$1.json"
}
unchanged() { # unchanged <what> <snapshot> <id>
  [ "$2" = "$(snap "$3")" ] || { printf 'before:\n%s\nafter:\n%s\n' "$2" "$(snap "$3")" >&2; fail "$3 changed: $1"; }
  note "$3: same chart, objects, Pod and last sync ($1)"
}
manual_sync() { kc -n argocd patch application "tenant-$1" --type merge -p '{"operation": {"initiatedBy": {"username": "proof"}, "sync": {"prune": true}}}' >/dev/null; PUSHED_AT=$SECONDS; }
retries() { app "$1" | jq -r '.status.operationState.retryCount // 0'; }
retried() { [ "$(retries "$1")" -ge "$2" ]; }

FAILED=() # "tenant build attempt" of the migrations that failed
G5_LIMIT=1800
block() { sql "$(db "$1")" "create table proof_blocked ()" >/dev/null; }
unblock() { sql "$(db "$1")" "drop table proof_blocked" >/dev/null; }
slow() { sql "$(db "$1")" "create table proof_slow as select 240 as seconds" >/dev/null; sql "$(db "$1")" "grant select on proof_slow to $(db "$1")" >/dev/null; }
# A Pod that is being ended is left out: after a rollout the old one stays in the list for its grace period, and no longer counts.
beta_pod() { kc -n tenant-gp-beta get pods -l app.kubernetes.io/name=app -o json | jq -r '[.items[] | select(.metadata.deletionTimestamp == null) | .metadata.uid] | join(" ")'; }
g5_failure() { # g5_failure <build> <form>: gp-beta, at step early, from the build it runs now
  local v="$1" form="$2" old pod
  old="$(running gp-beta)"
  pod="$(beta_pod)"
  block gp-beta
  promote prod "$v" early; deployed gp-new "$v"
  expect 420 "the migration of gp-beta failed" gp-beta job_is gp-beta "${v}-1" Failed
  expect 300 "its sync was tried again" gp-beta retried gp-beta 1
  [ "$(beta_pod)" = "$pod" ] && [ "$(running gp-beta)" = "$old" ] || fail "G5: gp-beta no longer runs its old Pod: $(line gp-beta)"
  note "$(line gp-beta)"
  pass "G5 (${form}) a failed migration stops gp-beta only: gp-new runs ${v}, gp-beta still the same Pod of ${old}"
  unblock gp-beta
  promote prod "$v" early --again gp-beta
  expect "$G5_LIMIT" "gp-beta on ${v}" gp-beta on_build gp-beta "$v"
  record "G5 (${form}) with the data repaired and the attempt raised, gp-beta ran ${v} $(since) after the commit; Jobs: attempt 1 $(job gp-beta "${v}-1"), attempt 2 $(job gp-beta "${v}-2")"
  if [ "$form" = Job ]; then
    [ "$(job gp-beta "${v}-2")" = Complete ] || fail "G5: attempt 2 is $(job gp-beta "${v}-2")"
    FAILED+=("gp-beta $v 1"); DEPLOYS+=("gp-beta $v 2 $(head_of releases-prod)")
    pass "G5 attempt 2 completed the release"
  fi
}
# suspend_running <id> <build>-<attempt> <form>: the migration of 240 s has just been asked for.
suspend_running() {
  expect 420 "a migration of 240 s is running" "$1" job_running "$1" "$2"
  lifecycle "$1" suspended
  expect "$G5_LIMIT" "$1 suspended" "$1" suspended "$1"
  record "G5 ($3) a suspension committed at the start of a migration of 240 s was applied $(since) after its commit"
  sql "$(db "$1")" "drop table proof_slow" >/dev/null
}
# suspend_retrying <id> <form>: a migration that will fail has just been asked for.
suspend_retrying() {
  local before
  expect 600 "the migration failed and its sync is being retried" "$1" retried "$1" 3
  before="$(retries "$1")"
  lifecycle "$1" suspended
  expect "$G5_LIMIT" "$1 suspended" "$1" suspended "$1"
  record "G5 ($2) a suspension committed after ${before} retries of a failed sync was applied $(since) after its commit"
  unblock "$1"
}

if [ "$PART" = normal ]; then
# ============================================================================================ G2, G1
step "G2 the digest that ran in TEST is the one that starts in PROD"
through_test 1.6.1
for s in internal early standard-1 standard-2; do promote prod 1.6.1 "$s"
  case "$s" in internal) deployed gp-acme 1.6.1 ;; early) deployed gp-beta 1.6.1 ;; standard-1) deployed gp-full 1.6.1 ;; esac
done
d_test="$(app gp-qa | jq -r '.status.operationState.syncResult.revisions[1]')"
d_prod="$(app gp-acme | jq -r '.status.operationState.syncResult.revisions[1]')"
[ "$d_test" = "$d_prod" ] || fail "G2: TEST ran ${d_test}, PROD runs ${d_prod}"
i_test="$(kc -n tenant-gp-qa get deployment app -o jsonpath='{.spec.template.spec.containers[0].image}')"
[ "$i_test" = "$(kc -n tenant-gp-acme get deployment app -o jsonpath='{.spec.template.spec.containers[0].image}')" ] || fail "G2: the images differ"
pass "G2 chart ${d_prod} in both, with the same image digest"

step "G1 a chart per tenant"
sync_clone tenants; tenant gp-new prod early active; push_as tenants tenant-manager "tenant(gp-new): onboard"
expect 420 "gp-new, without a release file, on the placeholder" gp-new on_placeholder gp-new
through_test 1.6.2
B="$(snap gp-beta)"; N="$(snap gp-new)"
promote prod 1.6.2 internal; deployed gp-acme 1.6.2
h="$(head_of releases-prod)"
expect 180 "gp-beta has compared the new commit" gp-beta seen_releases gp-beta "$h"; sleep 30
unchanged "another tenant moved" "$B" gp-beta; unchanged "another tenant moved" "$N" gp-new
pass "G1 one signed commit moved gp-acme from 1.6.1 to 1.6.2; gp-beta stays on 1.6.1, gp-new on the placeholder"

step "G1 controls (c) and (d): a release file without its tenant; one of another generation"
sync_clone releases-prod
sed 's/^id:.*/id: "gp-ghost"/' "${STATE}/releases-prod/prod/releases/local/gp-beta.yaml" > "${STATE}/releases-prod/prod/releases/local/gp-ghost.yaml"
push_as releases-prod writer-prod "a release file for a tenant that does not exist"
expect 180 "gp-beta has compared the commit" gp-beta seen_releases gp-beta "$(head_of releases-prod)"; sleep 45
if app_exists gp-ghost; then fail "G1c: an Application exists for gp-ghost"; fi
pass "G1c a signed release file without its tenant creates no Application"
A="$(snap gp-acme)"
sync_clone releases-prod
rm "${STATE}/releases-prod/prod/releases/local/gp-ghost.yaml"
sed -i.bak 's/^generation:.*/generation: 9/' "${STATE}/releases-prod/prod/releases/local/gp-beta.yaml"; rm "${STATE}/releases-prod/prod/releases/local/gp-beta.yaml.bak"
push_as releases-prod writer-prod "gp-beta for generation 9, past the writer's checks"
expect 420 "gp-beta fell to the placeholder and its workload is gone" gp-beta on_placeholder gp-beta
unchanged "gp-beta fell" "$A" gp-acme
pass "G1d a signed file of another generation removes the product of a running tenant: the harm that F9 prevents"
writer follow prod
expect 420 "gp-beta back on 1.6.1" gp-beta on_build gp-beta 1.6.1
expect 420 "gp-new on 1.6.1, its first file" gp-new on_build gp-new 1.6.1
pass "G1d repair: follow wrote the file of gp-beta again and the first file of gp-new"

# ============================================================================================ G1b, G3
step "G1 control (b) and G3: an unsigned commit among the production releases"
for id in gp-acme gp-beta gp-new gp-full; do printf -v "S_${id#gp-}" '%s' "$(snap "$id")"; done
sync_clone releases-prod
sed -i.bak "s/1\.6\.1/1.6.2/; s/chart: .*/chart: \"$(digest 1.6.2)\"/; s/commit: \"1*\"/commit: \"$(printf '2%.0s' $(seq 40))\"/" "${STATE}/releases-prod/prod/releases/local/gp-beta.yaml"; rm "${STATE}/releases-prod/prod/releases/local/gp-beta.yaml.bak"
push_as releases-prod none "gp-beta to 1.6.2, unsigned"
# Longer than the 180 s for which Argo CD keeps an Application's last state after a repository error.
sleep 240
for id in gp-acme gp-beta gp-new gp-full; do v="S_${id#gp-}"; unchanged "unsigned head, 240 s" "${!v}" "$id"; done
note "ApplicationSet: $(kc -n argocd get applicationset gp-prod -o json | jq -r '[.status.conditions[] | select(.type == "ErrorOccurred" and .status == "True") | .message][0] // "no error reported"' | cut -c1-240)"
note "gp-beta: $(app gp-beta | jq -r '[.status.conditions[]?.message][0] // "no condition"' | cut -c1-240)"
pass "G1b an unsigned commit with a new digest moves nobody, and nobody falls to the placeholder"

lifecycle gp-beta suspended; asked=$SECONDS
sleep 100
[ "$(running gp-beta)" = 1.6.1 ] && [ "$(kc -n data get databaserole tenant-gp-beta -o jsonpath='{.spec.login}')" = true ] || fail "G3: the suspension of gp-beta was applied while the head was unsigned"
pass "G3 a signed suspension waits while a release commit is unsigned (100 s observed)"
kc -n tenant-gp-beta scale deployment app --replicas=0 >/dev/null
seen=""; for _ in $(seq 30); do r="$(replicas gp-beta)"; [ "$r" = 0 ] || { seen="$r"; break; }; sleep 4; done
if [ -z "$seen" ]; then record "G3 a manual scale to zero was not reverted in 120 s while the source was refused"; else record "G3 a manual scale to zero WAS reverted while the source was refused"; fi

sync_clone releases-prod
trusted="$(g releases-prod rev-parse HEAD~1)"
g releases-prod read-tree --reset -u "$trusted"
push_as releases-prod stranger "$(printf 'seal\n\nArgocd-gpg-seal: by a key that the project does not trust')"
sleep 240
[ "$(kc -n data get databaserole tenant-gp-beta -o jsonpath='{.spec.login}')" = true ] || fail "G3: a seal by an untrusted key let the suspension through"
if promote prod 1.6.2 early 2> "${STATE}/refusal"; then fail "G3: the writer went on from an untrusted head"; fi
note "$(cat "${STATE}/refusal")"
pass "G3 a seal signed by another key changes nothing in 240 s, and the writer refuses to go on"
note "before the seal: $(line gp-beta)"
writer seal prod --second piero --reason "unsigned commit removed"
expect 1300 "the suspension of gp-beta applied after the seal" gp-beta suspended gp-beta
record "G3 the suspension applied $(since) after the seal, $((SECONDS - asked)) s after it was committed"
if promote prod 1.6.2 early 2> "${STATE}/refusal"; then fail "G3: the writer went on without adopt"; fi
note "$(cat "${STATE}/refusal")"
jq -n --arg h "$(head_of releases-prod)" '{action: "adopt", env: "prod", head: $h, startedBy: "sara", approvedBy: "piero", url: "https://ci.example.invalid/approval"}' > "${STATE}/adopt.json"
writer adopt prod --approval "${STATE}/adopt.json"
promote prod 1.6.2 early; deployed gp-new 1.6.2
expect 180 "gp-beta has compared the commit" gp-beta seen_releases gp-beta "$(head_of releases-prod)"
suspended gp-beta && chart_is gp-beta 1.6.1 || fail "G3: gp-beta, suspended, was not passed over: $(line gp-beta)"
[ "$(job gp-beta 1.6.2-1)" = absent ] || fail "a migration ran for a suspended tenant"
pass "G3 after adopt the writer made its next promotion, and passed over the suspended gp-beta"
lifecycle gp-beta active; to_build gp-beta 1.6.1
writer follow prod --state "local=$(hub_state)"; to_build gp-beta 1.6.2
pass "G3 once gp-beta was open, follow brought it to the build of its step"

# ============================================================================================ G4, G6 slow
step "G4 suspension of a tenant whose workload fills the 20 connections of its role and reconnects"
twenty() { [ "$(sessions gp-full)" = 20 ]; }
until_ok 120 twenty || fail "G4: $(sessions gp-full) sessions, 20 expected"
note "20 sessions; one more login: $(login gp-full)"
lifecycle gp-full suspended
expect 420 "gp-full Synced and suspended" gp-full suspended gp-full
record "G4 when the sync was over: $(pods gp-full) Pod(s) still ending, $(sessions gp-full) sessions (the Pod takes 60 s to end)"
no_pod() { [ "$(pods gp-full)" = 0 ] && [ "$(sessions gp-full)" = 0 ]; }
expect 180 "no Pod, no session" gp-full no_pod
answer="$(login gp-full)"; note "a new login: ${answer}"
case "$answer" in *"not permitted to log in"*) ;; *) fail "G4: a login of a suspended tenant was answered: ${answer}" ;; esac
sleep 45; no_pod || fail "G4: something came back"
pass "G4 no Pod, no session, a new login refused; the same after 45 s (sessions idle between short statements)"
lifecycle gp-full active; to_build gp-full 1.6.1; until_ok 120 twenty || fail "G4: the sessions did not come back"
pass "G4 resuming brings the same build back, with its 20 sessions"

step "G4 a statement that is still running when its Pod ends (gp-beta)"
for name in long long-checked; do
  opt=""; [ "$name" = long ] || opt="-c client_connection_check_interval=5000"
  kc -n tenant-gp-beta exec deploy/app -- env "PGAPPNAME=${name}" "PGOPTIONS=${opt}" psql -XqAtc "select pg_sleep(1800)" >/dev/null 2>&1 &
  disown $! 2>/dev/null || true
done
statements() { sql postgres "select coalesce(string_agg(application_name, ' ' order by application_name), 'none') from pg_stat_activity where usename = 'tenant_gp_beta' and query like '%pg_sleep(1800)%'"; }
both() { [ "$(statements)" = "long long-checked" ]; }
until_ok 60 both || fail "G4: the two statements did not start: $(statements)"
lifecycle gp-beta suspended; expect 420 "gp-beta Synced and suspended" gp-beta suspended gp-beta
beta_gone() { [ "$(pods gp-beta)" = 0 ]; }
expect 120 "its Pod has ended" gp-beta beta_gone; sleep 60
record "G4 60 s after the Pod had ended, these statements of the suspended tenant were still running: $(statements). long: server defaults; long-checked: client_connection_check_interval = 5 s"
sql postgres "select pg_terminate_backend(pid) from pg_stat_activity where usename = 'tenant_gp_beta'" >/dev/null
[ "$(sessions gp-beta)" = 0 ] || fail "G4: sessions of gp-beta left after an administrator ended them"
lifecycle gp-beta active; to_build gp-beta 1.6.2

step "G6 a purge committed as soon as the suspension is applied, while the Pod is still ending"
lifecycle gp-full suspended; expect 420 "gp-full suspended" gp-full suspended gp-full
note "$(pods gp-full) Pod(s), $(sessions gp-full) sessions when the purge is committed"
lifecycle gp-full purge
dropped() { ! db_exists "$1"; }
for _ in $(seq 60); do
  db_exists gp-full || break
  cur="$(sessions gp-full) sessions; Database: $(kc -n data get databases.postgresql.cnpg.io tenant-gp-full -o json | jq -r '"ensure \(.spec.ensure), applied \(.status.applied), \(.status.message // "")"')"
  [ "$cur" = "${last:-}" ] || note "$(since): ${cur}"; last="$cur"; sleep 3
done
expect 420 "the database of gp-full dropped" gp-full dropped gp-full
record "G6 with a Pod still ending, the database was dropped $(since) after the purge commit"
expect 420 "gp-full settled at purge" gp-full settled gp-full
sync_clone tenants; rm "${STATE}/tenants/tenants/gp-full.yaml"; push_as tenants tenant-manager "tenant(gp-full): offboard"
expect 420 "the Application of gp-full gone" gp-full gone gp-full
writer follow prod
[ ! -e "${STATE}/releases-prod/prod/releases/local/gp-full.yaml" ] || fail "follow left the release file of gp-full"

# ============================================================================================ G1a
step "G1 control (a): the digest fixed in the template"
# gp-acme, gp-beta and gp-new run 1.6.2. Files are changed past the writer.
to_file() { # to_file <id> <build>
  local c; c="$(jq -r .commit "${STATE}/evidence/$2.json")"
  sed -i.bak "s/build: .*/build: \"$2\"/; s/chart: .*/chart: \"$(digest "$2")\"/; s/^  commit: .*/  commit: \"${c}\"/" "${STATE}/releases-prod/prod/releases/local/$1.yaml"; rm "${STATE}/releases-prod/prod/releases/local/$1.yaml.bak"
}
bash "${GP}/appset.sh" gp-prod "$(digest 1.6.2)"; sleep 45
A="$(snap gp-acme)"; B="$(snap gp-beta)"
sync_clone releases-prod; to_file gp-acme 1.6.1; push_as releases-prod writer-prod "gp-acme to 1.6.1; the template says 1.6.2"
refused() { app gp-acme | jq -e '[.status.conditions[]?.message] | any(contains("names another chart"))' >/dev/null; }
expect 300 "the chart refuses the file of gp-acme" gp-acme refused
expect 300 "gp-beta has compared the commit" gp-beta seen_releases gp-beta "$(head_of releases-prod)"
unchanged "digest fixed" "$A" gp-acme; unchanged "digest fixed" "$B" gp-beta
sync_clone releases-prod; to_file gp-beta 1.6.1; push_as releases-prod writer-prod "gp-beta to 1.6.1 too"
bash "${GP}/appset.sh" gp-prod "$(digest 1.6.1)"
to_build gp-acme 1.6.1; to_build gp-beta 1.6.1
pass "G1a with a fixed digest the file moves nobody and the chart refuses it; one edit of the template moves both"
bash "${GP}/appset.sh" gp-prod
sync_clone releases-prod; to_file gp-acme 1.6.2; to_file gp-beta 1.6.2; push_as releases-prod writer-prod "back to 1.6.2"
to_build gp-acme 1.6.2; to_build gp-beta 1.6.2; to_build gp-new 1.6.2
promote prod 1.6.2 standard-1; promote prod 1.6.2 standard-2

# ============================================================================================ G8
step "G8 a deny window on gp-acme"
through_test 1.6.3
kc -n argocd patch appproject gitops-promotion --type merge -p '{"spec": {"syncWindows": [{"kind": "deny", "schedule": "* * * * *", "duration": "24h", "applications": ["tenant-gp-acme"], "manualSync": true}]}}' >/dev/null
promote prod 1.6.3 internal
lifecycle gp-acme suspended
expect 300 "gp-acme has compared the suspension" gp-acme seen_tenants gp-acme "$(head_of tenants)"
expect 300 "gp-acme has compared the release" gp-acme seen_releases gp-acme "$(head_of releases-prod)"
sleep 90
[ "$(running gp-acme)" = 1.6.2 ] && [ "$(app gp-acme | jq -r .status.sync.status)" = OutOfSync ] || fail "G8: the window did not hold gp-acme: $(line gp-acme)"
note "$(line gp-acme)"
pass "G8 the window holds a release and a suspension (90 s observed)"
manual_sync gp-acme
expect 300 "a manual sync applied the suspension" gp-acme suspended gp-acme
[ "$(chart_of gp-acme)" = 1.6.3 ] && [ "$(marks gp-acme)" = 1.6.3 ] || fail "G8: the manual sync did not apply the waiting release"
[ "$(job gp-acme 1.6.3-1)" = absent ] || fail "G8: a migration ran in the closed window"
pass "G8 a manual sync applies both: chart 1.6.3, no workload, no migration"
lifecycle gp-acme active
expect 300 "gp-acme has compared the resume" gp-acme seen_tenants gp-acme "$(head_of tenants)"; sleep 60
[ "$(replicas gp-acme)" = 0 ] || fail "G8: the window did not hold the resume"
manual_sync gp-acme; deployed gp-acme 1.6.3
[ "$(job gp-acme 1.6.3-1)" = Complete ] || fail "G8: no migration of 1.6.3"
pass "G8 after resuming, a manual sync in the closed window runs the waiting release with its migration: the reason for the limit of PG-D11"
kc -n argocd patch appproject gitops-promotion --type merge -p '{"spec": {"syncWindows": null}}' >/dev/null

# ============================================================================================ G5
step "G5 a failed migration, as a plain Job"
A="$(snap gp-acme)"
g5_failure 1.6.3 Job
unchanged "all of G5" "$A" gp-acme

# ============================================================================================ G7
step "G7 a lost tenant file"
runs() { sql "$(db "$1")" "select runs from builds where build = '$2'"; }
r0="$(runs gp-acme 1.6.3)"
sync_clone tenants; cp "${STATE}/tenants/tenants/gp-acme.yaml" "${STATE}/acme.yaml"; rm "${STATE}/tenants/tenants/gp-acme.yaml"
push_as tenants tenant-manager "tenant(gp-acme): the file is lost"
expect 420 "the Application of gp-acme is gone" gp-acme gone gp-acme
left="$(kc -n tenant-gp-acme get deployment,job,networkpolicy,resourcequota,secret,externalsecret -o name 2>/dev/null | tr '\n' ' ')"
[ -z "$left" ] || fail "G7: left in the namespace: ${left}"
db_exists gp-acme || fail "G7: the database is gone"
h="$(head_of releases-prod)"; writer follow prod
[ "$h" = "$(head_of releases-prod)" ] || fail "G7: follow wrote something for a lost tenant file"
pass "G7 workload, guardrails and credential are gone, the database stays, and follow changes nothing"
sync_clone tenants; cp "${STATE}/acme.yaml" "${STATE}/tenants/tenants/gp-acme.yaml"; push_as tenants tenant-manager "tenant(gp-acme): the file is back"
to_build gp-acme 1.6.3
[ "$(runs gp-acme 1.6.3)" = $((r0 + 1)) ] || fail "G7: runs of the migration: ${r0}, then $(runs gp-acme 1.6.3)"
[ "$(login gp-acme)" = 1 ] || fail "G7: the tenant's credential does not open the database"
pass "G7 after the restore the same build runs on the same database; its migration ran once more"

# ============================================================================================ G6
step "G6 purge after a suspension; the id returns"
lifecycle gp-new suspended; expect 420 "gp-new suspended" gp-new suspended gp-new
db_exists gp-new || fail "G6: the suspension removed the database"
lifecycle gp-new purge
expect 420 "the database of gp-new dropped" gp-new dropped gp-new
expect 420 "gp-new settled at purge" gp-new settled gp-new
sync_clone tenants; rm "${STATE}/tenants/tenants/gp-new.yaml"; push_as tenants tenant-manager "tenant(gp-new): offboard"
expect 420 "the Application of gp-new gone" gp-new gone gp-new
no_role() { [ "$(sql postgres "select count(*) from pg_roles where rolname = 'tenant_gp_new'")" = 0 ] && ! kc get namespace tenant-gp-new >/dev/null 2>&1; }
expect 180 "its role and namespace gone" gp-new no_role
pass "G6 after a suspension the purge drops the database; the offboard commit removes role and namespace"
sync_clone tenants; tenant gp-new prod early active 2; push_as tenants tenant-manager "tenant(gp-new): onboard, generation 2"
sync_clone releases-prod; grep -q '^generation: 1$' "${STATE}/releases-prod/prod/releases/local/gp-new.yaml" || fail "G6: the old release file is not there"
expect 420 "gp-new, generation 2, on the placeholder" gp-new on_placeholder gp-new; sleep 45
on_placeholder gp-new || fail "G6: the old build came back"
pass "G6 the id returns with its old release file still there: placeholder, not the old build"
writer follow prod; to_build gp-new 1.6.3

# ============================================================================================ G10
step "G10 drift, and a cluster that the project does not allow"
kc -n tenant-gp-beta scale deployment app --replicas=3 >/dev/null; PUSHED_AT=$SECONDS
one() { [ "$(replicas gp-beta)" = 1 ]; }
expect 180 "3 replicas set by hand are 1 again" gp-beta one
pass "G10 a manual change to a workload is reverted"
kc apply -f - >/dev/null <<'EOF_CLUSTER'
apiVersion: v1
kind: Secret
metadata: {name: gp-forbidden, namespace: argocd, labels: {argocd.argoproj.io/secret-type: cluster, cad.piece: gitops-promotion}}
stringData: {name: gp-forbidden, server: "https://gp-forbidden.invalid", config: "{}"}
EOF_CLUSTER
sync_clone tenants; tenant gp-far prod early active 1 gp-forbidden; push_as tenants tenant-manager "tenant(gp-far): on a cluster outside the project"
not_permitted() { app gp-far | jq -e '[.status.conditions[]? | select(.type == "InvalidSpecError") | .message] | any(test("not permitted|do not match"))' >/dev/null; }
expect 300 "the project refuses the destination of gp-far" gp-far not_permitted
note "$(app gp-far | jq -r '.status.conditions[0].message' | cut -c1-240)"
if kc get namespace tenant-gp-far >/dev/null 2>&1 || [ "$(app gp-far | jq -r '.status.operationState.phase // "none"')" != none ]; then fail "G10: gp-far was deployed"; fi
pass "G10 a tenant with a cluster outside the project is not deployed"
sync_clone tenants; rm "${STATE}/tenants/tenants/gp-far.yaml"; push_as tenants tenant-manager "tenant(gp-far): never deployed"
until_ok 60 gone gp-far || { kc -n argocd patch application tenant-gp-far --type merge -p '{"metadata":{"finalizers":null}}' >/dev/null; record "G10 Argo CD had not deleted the Application of gp-far after 60 s: its finalizer was removed by hand"; }

# ============================================================================================ G11
step "G11 what the release repositories accept"
try() { # try <repository> <key> <path>
  local before after; before="$(head_of "$1")"
  sync_clone "$1"; mkdir -p "$(dirname "${STATE}/$1/$3")"; echo 'x: 1' > "${STATE}/$1/$3"
  if (push_as "$1" "$2" "adds $3") > "${STATE}/refusal" 2>&1; then fail "G11: $1 accepted $3"; fi
  after="$(head_of "$1")"; [ "$before" = "$after" ] || fail "G11: the head of $1 moved"
  note "$1, signed, $3: $(sed -n 's/.*\(refused: .*[^ ]\) *$/\1/p' "${STATE}/refusal" | sed -n 1p)"
  sync_clone "$1"
}
for f in .argocd-source.yaml .argocd-source-tenant-gp-acme.yaml prod/releases/local/.argocd-source.yaml prod/notes.md test/waves.yaml; do try releases-prod writer-prod "$f"; done
for f in .argocd-source.yaml prod/waves.yaml; do try releases writer "$f"; done
pass "G11 the Git server refuses every other file, also when it is signed with the writer's key"
image="$(kc -n tenant-gp-beta get deployment app -o jsonpath='{.spec.template.spec.containers[0].image}')"
own='product:\n  replicas: 3\n  image:\n    digest: "sha256:%064d"\n'
sync_clone tenants; cp "${STATE}/tenants/tenants/gp-beta.yaml" "${STATE}/beta-tenant.yaml"
printf 'platform:\n  database: {namespace: argocd, cluster: other}\n' >> "${STATE}/tenants/tenants/gp-beta.yaml"; push_as tenants tenant-manager "gp-beta with a key of the tenant chart's own values"
outside() { app gp-beta | jq -e '[.status.conditions[]?.message] | any(contains("additional properties"))' >/dev/null; }
expect 420 "the product chart refuses a tenant file with a key outside its schema" gp-beta outside
[ "$(running gp-beta)" = 1.6.3 ] || fail "G11: the refused file changed what gp-beta runs"
sync_clone tenants; cp "${STATE}/beta-tenant.yaml" "${STATE}/tenants/tenants/gp-beta.yaml"
# shellcheck disable=SC2059 # the format is the text above
printf "$own" 0 >> "${STATE}/tenants/tenants/gp-beta.yaml"; push_as tenants tenant-manager "gp-beta with keys of the product chart's own values"
sync_clone releases-prod; cp "${STATE}/releases-prod/prod/releases/local/gp-beta.yaml" "${STATE}/beta-release.yaml"
sed -i.bak 's/"message":"prod"/"message":"read"/' "${STATE}/releases-prod/prod/releases/local/gp-beta.yaml"; rm "${STATE}/releases-prod/prod/releases/local/gp-beta.yaml.bak"
# shellcheck disable=SC2059
printf "$own" 0 >> "${STATE}/releases-prod/prod/releases/local/gp-beta.yaml"; push_as releases-prod writer-prod "gp-beta with keys of the chart's own values, and another message"
message() { [ "$(kc -n tenant-gp-beta get configmap only-in-1.6.3 -o jsonpath='{.data.message}')" = read ] && on_build gp-beta 1.6.3; }
expect 420 "the files were read: the message changed" gp-beta message
seen_tenants gp-beta "$(head_of tenants)" || fail "G11: gp-beta has not compared the tenant file"
[ "$(replicas gp-beta)" = 1 ] && [ "$(kc -n tenant-gp-beta get deployment app -o jsonpath='{.spec.template.spec.containers[0].image}')" = "$image" ] || fail "G11: a file changed the chart's own values"
pass "G11 a tenant file and a release file with keys of the product chart's own values do not change them, for a chart taken by digest"
sync_clone tenants; cp "${STATE}/beta-tenant.yaml" "${STATE}/tenants/tenants/gp-beta.yaml"; push_as tenants tenant-manager "gp-beta as before"
sync_clone releases-prod; cp "${STATE}/beta-release.yaml" "${STATE}/releases-prod/prod/releases/local/gp-beta.yaml"; push_as releases-prod writer-prod "gp-beta as before"
promote prod 1.6.3 standard-1; promote prod 1.6.3 standard-2

fi

if [ "$PART" = failures ]; then
# ============================================================================================ the slow cases of G5
step "the state they start from: every tenant on 1.6.1, gp-acme on 1.6.3"
through_test 1.6.1
for s in internal early standard-1 standard-2; do promote prod 1.6.1 "$s"
  case "$s" in internal) deployed gp-acme 1.6.1 ;; early) deployed gp-beta 1.6.1 ;; standard-1) deployed gp-full 1.6.1 ;; esac
done
sync_clone tenants; tenant gp-new prod early active; push_as tenants tenant-manager "tenant(gp-new): onboard"
expect 420 "gp-new on the placeholder" gp-new on_placeholder gp-new
writer follow prod; to_build gp-new 1.6.1
through_test 1.6.3
promote prod 1.6.3 internal; deployed gp-acme 1.6.3
RETRY_REFRESH=false bash "${GP}/appset.sh" gp-prod

# ============================================================================================ G5
step "G5 migration as a plain Job, retry.refresh off"
A="$(snap gp-acme)"
g5_failure 1.6.3 Job
slow gp-beta; promote prod 1.6.3 early --again gp-beta; suspend_running gp-beta 1.6.3-3 Job
lifecycle gp-beta active; to_build gp-beta 1.6.3
block gp-beta; promote prod 1.6.3 early --again gp-beta; suspend_retrying gp-beta Job
lifecycle gp-beta active; to_build gp-beta 1.6.3
unchanged "all of G5" "$A" gp-acme

step "G5 a suspension during the retries of a failed sync, with retry.refresh on"
RETRY_REFRESH=true bash "${GP}/appset.sh" gp-prod
block gp-beta; promote prod 1.6.3 early --again gp-beta; suspend_retrying gp-beta "Job, retry.refresh"
RETRY_REFRESH=false bash "${GP}/appset.sh" gp-prod
lifecycle gp-beta active; to_build gp-beta 1.6.3
promote prod 1.6.3 standard-1; promote prod 1.6.3 standard-2

# ============================================================================================ G5, hook
step "G5 the same with a PreSync hook (build 1.7.0), to check the reason of PG-D10"
through_test 1.7.0
promote prod 1.7.0 internal; deployed gp-acme 1.7.0
g5_failure 1.7.0 hook
promote prod 1.7.0 early --again gp-beta
expect 300 "gp-beta has compared attempt 3" gp-beta seen_releases gp-beta "$(head_of releases-prod)"; sleep 120
record "G5 (hook) an attempt raised on a tenant that is in sync: Job of attempt 3 $(job gp-beta 1.7.0-3), Application $(app gp-beta | jq -r .status.sync.status). A hook is not part of the comparison"
# A change that the comparison sees, with the next attempt: past the writer, because a change of
# configuration for a build in rollout is not designed.
nudge() {
  sync_clone releases-prod
  sed -i.bak "s/\"message\":\"prod\"/\"message\":\"changed\"/; s/attempt: .*/attempt: $2/" "${STATE}/releases-prod/prod/releases/local/$1.yaml"; rm "${STATE}/releases-prod/prod/releases/local/$1.yaml.bak"
  push_as releases-prod writer-prod "$1: another message, attempt $2"
}
slow gp-beta; nudge gp-beta 4; suspend_running gp-beta 1.7.0-4 hook
lifecycle gp-beta active
if until_ok 420 on_build gp-beta 1.7.0; then record "G5 (hook) after the suspension gp-beta was resumed $(since) after the push"
else
  record "G5 (hook) 420 s after the resume gp-beta does not run: $(line gp-beta)"
  says() { kc -n tenant-gp-beta logs job/migrate-1.7.0-4 2>/dev/null | grep -o 'FATAL.*' | tail -n 1 | grep .; }
  until_ok 180 says >/dev/null || true
  note "the role may log in: $(kc -n data get databaserole tenant-gp-beta -o jsonpath='{.spec.login}'); the hook says: $(says || echo nothing)"
fi
block gp-new; nudge gp-new 2; suspend_retrying gp-new hook

sync_clone tenants; cp "${STATE}/tenants/tenants/gp-acme.yaml" "${STATE}/acme.yaml"; rm "${STATE}/tenants/tenants/gp-acme.yaml"
push_as tenants tenant-manager "tenant(gp-acme): the file is lost"
if until_ok 300 gone gp-acme; then note "the Application of gp-acme is gone, $(since) after the push"
else
  record "G5 (hook) after 300 s the Application of gp-acme is still being deleted: $(app gp-acme | jq -c '[.metadata.deletionTimestamp, .status.conditions]')"
  kc -n argocd patch application tenant-gp-acme --type merge -p '{"metadata":{"finalizers":null}}' >/dev/null
fi
sync_clone tenants; cp "${STATE}/acme.yaml" "${STATE}/tenants/tenants/gp-acme.yaml"; push_as tenants tenant-manager "tenant(gp-acme): the file is back"
if until_ok 420 on_build gp-acme 1.7.0; then record "G5 (hook) the tenant whose file came back runs 1.7.0 again, $(since) after the push"
else
  record "G5 (hook) 420 s after its file came back gp-acme does not run: $(line gp-acme)"
  kc -n tenant-gp-acme get pods -o json | jq -r '.items[] | "    \(.metadata.name): \(.status.phase), \([.status.containerStatuses[]?.state.waiting | select(. != null) | "\(.reason): \(.message)"] | join("; "))"'
  note "credential in the namespace: $(kc -n tenant-gp-acme get secret db-credentials -o name 2>/dev/null || echo none)"
fi

fi

# ============================================================================================ G9
step "G9 one event per deployment"
events() { kc -n "$NS" exec deploy/receiver -- cat /data/events.log | jq -c . ; }
sleep 30; events > "${STATE}/events"
sed 's/^/  /' "${STATE}/events"
# Argo CD keeps what it has sent on the Application, so an Application that is made again sends again:
# gp-acme after its lost file, gp-new as generation 2. Build 1.7.0, the hook, is listed and not asserted.
again="$(jq -r 'select(.build != "1.7.0") | [.tenant, .build, .attempt] | join(" ")' "${STATE}/events" | sort | uniq -d | tr '\n' ',')"
expected="gp-acme 1.6.3 1,gp-new 1.6.3 1,"; [ "$PART" = normal ] || expected=""
[ "$again" = "$expected" ] || fail "G9: sent more than once: ${again}"
for d in "${DEPLOYS[@]}"; do
  read -r id build attempt commit <<<"$d"
  n="$(jq -s --arg i "$id" --arg b "$build" --arg a "$attempt" --arg c "$commit" --arg d "$(digest "$build")" '[.[] | select(.tenant == $i and .build == $b and .attempt == $a and .commit == $c and .chart == $d)] | length' "${STATE}/events")"
  [ "$n" = 1 ] || fail "G9: ${n} events for ${id} ${build} attempt ${attempt} at ${commit:0:7}"
done
for d in "${FAILED[@]}"; do
  read -r id build attempt <<<"$d"
  [ "$(jq -s --arg i "$id" --arg b "$build" --arg a "$attempt" '[.[] | select(.tenant == $i and .build == $b and .attempt == $a)] | length' "${STATE}/events")" = 0 ] || fail "G9: an event for the failed ${id} ${build}"
done
pass "G9 ${#DEPLOYS[@]} deployments by the writer, one event each, with build, chart digest and release commit; none for the ${#FAILED[@]} failed ones"

guard
note "requests of the piece now: $(kc get pods -A -o json | jq '[.items[] | select(.metadata.namespace | startswith("tenant-gp-") or . == "gitops-promotion") | select(.status.phase == "Running") | .spec.containers[].resources.requests.memory | rtrimstr("Mi") | tonumber] | add') MiB; node container: $(podman --connection "$MACHINE" stats --no-stream --format '{{.MemUsage}}' "$PROFILE")"
FINISHED=yes
if [ "$PART" = normal ]; then what="G1 to G11 passed"; else what="the slow cases of G5 are recorded"; fi
echo; echo "gitops-promotion: ${what}, in $((SECONDS - started)) s"
