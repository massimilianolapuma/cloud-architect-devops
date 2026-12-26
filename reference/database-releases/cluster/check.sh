#!/usr/bin/env bash
# K1 to K3 of design.md on PostgreSQL, through Argo CD, with the image of DR_STACK (python, dotnet). The writer's decisions come from ../writer; the
# commits are signed with the test key of the promotion piece. PASS: asserted. RECORDED: observed.
#   check.sh            K1 to K3
#   check.sh failures   up to the returned file of K2, and then how long it waits when nobody ends the sync
set -euo pipefail
# shellcheck source=lib.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
require_machine "$ROOT"
trap finish EXIT
started=$SECONDS
PART="${1:-normal}"
connect
has() { case " $1 " in *" $2 "*) return 0 ;; *) return 1 ;; esac; }

note "the image: ${DR_IMAGE}"
step "K1 a tenant and its first release under the rules"
sync_clone tenants; tenant "$T" prod early active; push_as tenants tenant-manager "tenant(${T}): onboard"
expect 420 "${T} on the placeholder" "$T" on_placeholder "$T"
[ "$(roles)" = "$TDB" ] || fail "K1: roles before the first release: $(roles)"
commit_file advance 1.5.1; released
[ "$(roles)" = "${TDB} $(login_of 1.5)" ] || fail "K1: roles: $(roles)"
[ "$(kc -n "$TNS" get deployment app -o json | jq -r '[.spec.template.spec.containers[0].env[].valueFrom.secretKeyRef.name // empty] | unique | join(" ")')" = db-1-5 ] || fail "K1: the workload has another Secret"
pass "K1 DatabaseRole and External Secrets made the login of 1.5; the application runs with it, the migration Job with the owner's"
open_sessions() { sql postgres "select count(*) filter (where s.ssl) || ' of ' || count(*) from pg_stat_ssl s join pg_stat_activity a using (pid) where a.usename = '$(login_of 1.5)'"; }
n="$(open_sessions)"; [ "${n% of *}" = "${n#* of }" ] && [ "${n% of *}" != 0 ] || fail "K1: sessions of 1.5 with TLS: ${n}"
if [ "$DR_STACK" = python ]; then # the client of these Pods is a line of Python; Npgsql and its CA are E0, in containers
# The workload's own image, environment and login, in a Pod that only connects; what is changed is the CA
# file (that of the other PostgreSQL server of this cluster) or the name of the server.
kc -n "$TNS" create configmap other-ca --from-literal=ca.crt="$(secret_field control-plane registry-ca 'ca\.crt')" >/dev/null
probe_ended() { case "$(kc -n "$TNS" get pod "$1" -o jsonpath='{.status.phase}')" in Succeeded | Failed) ;; *) return 1 ;; esac; }
probe() { # probe <name> <changes of the Pod, jq>: prints what the client said last
  kc -n "$TNS" get deployment app -o json | jq --arg n "$1" --arg code 'import sys; sys.path.insert(0, "/app/python"); import dbrel; dbrel.connect(); print("connected")' '{apiVersion: "v1", kind: "Pod", metadata: {name: $n, labels: {"app.kubernetes.io/name": "tls-probe"}}, spec: .spec.template.spec}
    | .spec.restartPolicy = "Never" | .spec.containers[0] |= (del(.readinessProbe, .args) | .command = ["python", "-c", $code]) | '"$2" | kc -n "$TNS" apply -f - >/dev/null
  until_ok 120 probe_ended "$1" || fail "K1: Pod $1 did not end"
  kc -n "$TNS" logs "$1" | tail -1; kc -n "$TNS" delete pod "$1" --wait=true >/dev/null
}
said="$(probe tls-right .)"; [ "$said" = connected ] || fail "K1: with the CA of the server: ${said}"
said="$(probe tls-other-ca '(.spec.volumes[] | select(.name == "db-ca")) = {name: "db-ca", configMap: {name: "other-ca"}}')"; note "with another CA: ${said}"
case "$said" in *"certificate verify failed"*) ;; *) fail "K1: another CA was not refused: ${said}" ;; esac
address="$(kc -n data get service shared-rw -o jsonpath='{.spec.clusterIP}')"
said="$(probe tls-other-name "(.spec.containers[0].env[] | select(.name == \"DR_HOST\")).value = \"${address}\"")"; note "by address: ${said}"
case "$said" in *"does not match host name"*) ;; *) fail "K1: a name that is not in the certificate was not refused: ${said}" ;; esac
kc -n "$TNS" delete configmap other-ca >/dev/null
pass "K1 the application's sessions use TLS (${n}); the client connects with the CA of the server, and refuses another CA and a name that is not in the certificate"
else
  pass "K1 the application's sessions use TLS (${n})"
  note "not run on this image: another CA and another name of the server, whose probe is written in Python"
fi
# Stands for the provisioning Job of the real tenant chart, which writes the mark after the change of password.
q "update release.state set owner_mark = true" >/dev/null

step "K1 a second tenant, ${T2}: its id is the first one's with the number of a release"
sync_clone tenants; tenant "$T2" prod early active; push_as tenants tenant-manager "tenant(${T2}): onboard"
expect 420 "${T2} on the placeholder" "$T2" on_placeholder "$T2"
on "$T2"; commit_file advance 1.5.1; released
[ "$(roles)" = "${TDB} $(login_of 1.5)" ] || fail "K1: roles of ${T2}: $(roles)"
neighbour() { # neighbour: the password of its login, the session of its application, the claims of its Role
  printf '%s %s %s\n' "$(secret_field data "$(secret_of 1.5)" password | openssl dgst -sha256 -r | cut -c1-12)" "$(kc -n "$TNS" get pods -l app.kubernetes.io/name=app -o jsonpath='{.items[*].metadata.uid}')" "$(rights)"
}
second="$(neighbour)"
on gp-dr
[ "$(roles)" = "${TDB} $(login_of 1.5)" ] && [ "$(rights)" = "$(login_of 1.5)" ] || fail "K1: ${T} has changed: $(roles), rights $(rights)"
may() { kc auth can-i get "secret/$2" -n data --as "system:serviceaccount:tenant-$1:tenant-secrets" 2>/dev/null || true; }
on "$T2"; theirs="$(secret_of 1.5)"; on gp-dr; ours="$(secret_of 1.5)"
[ "$(may gp-dr "$ours") $(may "$T2" "$theirs") $(may gp-dr "$theirs") $(may "$T2" "$ours") $(may gp-dr "tenant-${T2}-db") $(may gp-dr shared-ca)" = "yes yes no no no no" ] || fail "K1: a tenant may read a Secret of the other, or not its own"
pass "K1 ${T} and ${T2} side by side: each has its own roles and rights, and may read its own Secrets and none of the other"

step "K1, K3 to 1.6.1 with a backfill; a suspension while it runs"
q "insert into app.item (id, label, code) select i, 'seed', i::text from generate_series(100000, 209999) i" >/dev/null
[ "$(q "select count(*) from app.item where id >= 100000")" -ge 110000 ] || fail "the seed is missing"
commit_file advance 1.6.1; released
moving() { [ "$(q "select position > 0 and status = 'open' from release.backfill")" = t ]; }
expect 180 "the backfill has begun" "$T" moving
at="$(q "select position from release.backfill")"; lifecycle "$T" suspended; rel lifecycle suspended
expect 420 "${T} suspended" "$T" suspended "$T"
record "K3 a suspension during a backfill was applied $(since) after its commit; position ${at} at the commit, $(q "select position from release.backfill") after, backfill $(backfill)"
[ "$(backfill)" != complete ] || fail "K3: the backfill had ended before the suspension: seed more rows"
[ "$(sql postgres "select count(*) from pg_roles where $(own_roles) and rolcanlogin")" = 0 ] || fail "K3: a login is still on"
[ "$(kc -n "$TNS" get cronjob -o name | wc -l | tr -d ' ')" = 0 ] || fail "K3: the CronJob is still there"
if rel "${STATE}/releases-prod" "${STATE}/digests" advance 1.7.1 2>"${STATE}/refusal"; then fail "K3: the writer advanced a suspended tenant"; fi
note "the writer: $(cat "${STATE}/refusal")"
pass "K3 suspended: every login is off, the backfill is gone, and the writer commits nothing"
lifecycle "$T" active; rel lifecycle active
expect 420 "${T} back on 1.6.1" "$T" on_build "$T" 1.6.1
expect 600 "the backfill is complete" "$T" backfill_is "$T" complete
[ "$(q "select count(*) from app.item where number is distinct from code::bigint")" = 0 ] || fail "K3: a value is missing"
[ "$(rights)" = "$(login_of 1.6)" ] || fail "K1: rights after the final pass: $(rights)"
pass "K3 after the resume the backfill went on and is complete; 1.5 is shut out"

step "K2 a build that is refused"
commit_file advance 1.6.2 || true
r="$(run_id)"; [ "${r%-*}" = 1.6.2 ] || fail "the writer went to ${r}"; released
pod() { kc -n "$TNS" get pods -l app.kubernetes.io/name=app -o jsonpath='{.items[*].metadata.uid}'; }
before="$(pod)"; list="$(q "select string_agg(id, ' ' order by id) from release.applied")"; pair="$(q "select newest, previous from release.state")"
commit_file advance 1.7.0; r="$(run_id)"
expect 300 "Job ${r} has ended" "$T" ended "$r"
code="$(exit_code "$r")"; [ "$code" = 11 ] || fail "K2: exit ${code}, 11 expected"
[ "$(kc -n "$TNS" get pods -l "batch.kubernetes.io/job-name=$(job_name "$r")" -o name | wc -l | tr -d ' ')" = 1 ] || fail "K2: a refused run was tried again"
note "$(kc -n "$TNS" logs "job/$(job_name "$r")" | tail -1)"
[ "$(pod)" = "$before" ] && [ "$(running "$T")" = 1.6.2 ] || fail "K2: the Pod of 1.6.2 has changed"
[ "$list|$pair" = "$(q "select string_agg(id, ' ' order by id) from release.applied")|$(q "select newest, previous from release.state")" ] || fail "K2: the database has changed"
kc -n "$TNS" delete pod -l app.kubernetes.io/name=app --wait=true >/dev/null
again() { [ "$(running "$1")" = 1.6.2 ] && [ "$(pod)" != "$before" ]; }
expect 120 "after a restart the Pod is of 1.6.2 again" "$T" again "$T"
pass "K2 exit 11 at once, in one Pod; the running Pod stayed, and came back on 1.6.2 after a restart; list and pair as before"
starts_of() { q "select count(*) from release.started where login = '$(login_of 1.6)'"; }
sleep 5; starts="$(starts_of)"
rel result 11 false; commit_file put-back; back_at=$PUSHED_AT
wanted() { [ "$(app "$1" | jq -r '.spec.sources[1].targetRevision')" = "$(digest 1.6.2)" ]; }
expect 180 "the Application asks for 1.6.2 again" "$T" wanted "$T"
if [ "$PART" = failures ]; then
  G5_LIMIT=1800; r="$(run_id)"; expect "$G5_LIMIT" "Job ${r} has ended" "$T" ended "$r"
  [ "$(running "$T")" = 1.6.2 ] || fail "K2: the Pod of 1.6.2 did not stay"
  record "K2 with nobody ending the sync of the refused build, the returned file was applied $((SECONDS - back_at)) s after its commit"
  FINISHED=yes; exit 0
fi
# The sync of the refused build is still being tried again. It keeps that build's chart and reads the newest
# files, which name another chart: it can only fail. What `argocd app terminate-op` does:
sleep 20; note "before: $(line "$T")"
kc -n argocd patch application "tenant-${T}" --type merge -p '{"status": {"operationState": {"phase": "Terminating"}}}' >/dev/null
released
record "K2 with the sync of the refused build ended by hand, the returned file left the Application in sync $((SECONDS - back_at)) s after its commit"
[ "$starts" = "$(starts_of)" ] || fail "K2: 1.6 started again after the returned file"

step "K1 to 1.7.1 with an open session of 1.5"
kc -n "$TNS" get deployment app >/dev/null
session() { # session <release>: a transaction that has written and stays open
  secret_field data "$(secret_of "$1")" password | kc -n data exec -i shared-1 -c postgres -- sh -c "read -r PGPASSWORD; export PGPASSWORD; psql -X -h 127.0.0.1 -U $(login_of "$1") -d ${TDB} -c \"set idle_in_transaction_session_timeout = 0; begin; $2 select pg_sleep(900)\" 2>&1" > "${STATE}/session-$1" || true
}
session 1.5 "" & s5=$!
sleep 3; [ "$(sql postgres "select count(*) from pg_stat_activity where usename = '$(login_of 1.5)'")" = 1 ] || fail "K1: the session of 1.5 is not open: $(cat "${STATE}/session-1.5")"
commit_file advance 1.7.1; released
record "K1 a move forward, from the commit to a healthy tenant: $(since)"
wait "$s5" || true; note "the session of 1.5: $(grep -m1 -iE 'terminat|closed' "${STATE}/session-1.5" || tail -1 "${STATE}/session-1.5")"
[ "$(sql postgres "select count(*) from pg_stat_activity where usename = '$(login_of 1.5)'")" = 0 ] || fail "K1: a session of 1.5 is alive"
[ "$(rights)" = "$(login_of 1.6) $(login_of 1.7)" ] || fail "K1: rights: $(rights)"
has "$(roles)" "$(login_of 1.5)" || fail "K1: the login of 1.5 left before a healthy move forward"
note "starts of 1.6, the same before and after the returned file: ${starts}"
pass "K1 on 1.7.1 the rights are of 1.7 and 1.6, the open session of 1.5 was ended"
pass "K2 after the returned file the next release was accepted without a new start"
commit_file clean-up
without() { ! has "$(roles)" "$(login_of 1.5)"; }
expect 300 "the login of 1.5 is gone from the server" "$T" without
[ "$(running "$T")" = 1.7.1 ] || fail "K1: the application moved"
[ "$(kc -n "$TNS" get job -o json | jq '[.items[] | select(.metadata.name | startswith("migrate-1.7.1"))] | length')" = 1 ] || fail "K1: taking a login out ran a migration again"
pass "K1 taken out of the file, the login of 1.5 leaves the server, with no new run of the migrator"

step "K1 back to 1.6 and forward again"
commit_file back 1.6.2; released; record "K1 one release back, from the commit to a healthy tenant: $(since)"
[ "$(q "select newest, previous from release.state")" = "1.7|1.6" ] || fail "K1: the pair moved on the way back"
kc -n "$TNS" logs "job/$(job_name "$(run_id)")" | grep 'tool is not called' || fail "K1: the way back called the tool"
commit_file advance 1.7.1; released; record "K1 forward again: $(since)"
[ "$(rights)" = "$(login_of 1.6) $(login_of 1.7)" ] || fail "K1: rights: $(rights)"
pass "K1 back to 1.6 and forward to 1.7.1, the same two releases with rights"

step "K3 a purge"
lifecycle "$T" purge
no_database() { [ "$(sql postgres "select count(*) from pg_database where datname ~ '(^|_)${TDB}\$'")" = 0 ]; }
expect 420 "no database of ${T}" "$T" no_database
[ "$(replicas "$T")" = 0 ] || fail "K3: the workload runs at purge"
note "with the database gone, before the tenant's file goes: $(roles)"
# As tenant-manager does at the end of a purge: with the file go the objects, and with them the roles.
sync_clone tenants; rm "${STATE}/tenants/tenants/${T}.yaml"; push_as tenants tenant-manager "tenant(${T}): purged"
objects() { kc -n data get databaserole,externalsecret,secret,passwords.generators.external-secrets.io -o name | grep -E "/${TNS}(-db|--.*)?\$" || true; }
nothing_left() { gone "$T" && [ -z "$(objects)" ] && [ "$(sql postgres "select count(*) from pg_roles where $(own_roles)")" = 0 ]; }
until_ok 420 nothing_left || fail "K3: left: $(roles) $(objects)"
note "gone $(since) after the tenant's file"
pass "K3 the purge left no database, no login and no Secret of a login"
on "$T2"
[ "$(neighbour)" = "$second" ] && [ "$(running "$T2")" = 1.5.1 ] && [ "$(roles)" = "${TDB} $(login_of 1.5)" ] || fail "K3: ${T2} has changed: $(neighbour), roles $(roles)"
pass "K3 after every move and the purge of the first tenant, ${T2} has the same Pod, password, roles and rights"
FINISHED=yes
echo; echo "K1 to K3 done with the ${DR_STACK} image in $((SECONDS - started)) s"
