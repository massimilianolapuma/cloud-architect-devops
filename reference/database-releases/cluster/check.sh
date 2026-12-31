#!/usr/bin/env bash
# Releases of a product on the platform, PostgreSQL, through tenant-manager and Argo CD, with the image of DR_STACK (python,
# dotnet). Nobody here writes a tenant file, a release file, a login or the mark of the owner: the service, the release writer,
# the operator, the provisioning Job and the migrator do. PASS: asserted. RECORDED: observed.
#   check.sh releases  L8  a new tenant: forward, a suspension during a backfill, refused and returned, back, purge (K1 to K3)
#   check.sh owner     L9  a tenant whose product worked as the owner of the database, changed over line by line
#   check.sh failures  L10 how long a returned file waits when nobody ends the sync of the refused build
case "$-" in *x*) echo "refused: a trace (bash -x) would print passwords and tokens" >&2; exit 2 ;; esac
set -euo pipefail
PART="${1:-}"
case "$PART" in releases | owner | failures) ;; *) echo "usage: check.sh releases|owner|failures" >&2; exit 2 ;; esac
# shellcheck source=lib.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
started=$SECONDS
tm_forward; note "the image: ${DR_IMAGE}"; image_there "$DR_IMAGE" || setup_fail "the image is not there: run up.sh"

step "preflight, and the builds with their charts and records"
for id in $(living); do has "$OURS" "$id" || setup_fail "the hub has the living tenant ${id}, which a promotion here could reach: run task testbed:down and task controlplane:up"; done
release_setup
case "$PART" in owner) builds="1.3.1 1.3.2 1.4.1 1.5.1 1.6.1" ;; *) builds="1.5.1 1.6.1 1.6.2 1.7.0 1.7.1 1.8.1" ;; esac
# shellcheck disable=SC2086 # a list of builds
node "${DRC}/builds.mjs" "$RELEASE" "$CHARTS_URL" "$PRODUCT_IMAGE_DIGEST" "$DR_IMAGE" $builds
g -C "${RELEASE}/releases" fetch --quiet origin
later="$(g -C "${RELEASE}/releases" show "origin/main:${MAIN_ENV}/waves.yaml" | { grep -oE '"build": ?"[0-9.]+"' || true; } | grep -oE '[0-9]+\.[0-9]+\.[0-9]+' | awk -F. '$1 > 1 || $2 > 6 || ($2 == 6 && $3 > 2)' | paste -sd ' ' - || true)"
[ "$PART" = owner ] || [ -z "$later" ] || setup_fail "the environment ${MAIN_ENV} has had ${later}, which follow would bring: run task testbed:down and task controlplane:up"
onboard() { on "$1" "$2"; request 202 POST /tenants "$T_OPERATOR" "$(onboard_body "$1" standard "$2")"; }
opened() { on "$1" "$2"; wait_field "$1" '"\(.state) \(.product.placeholder)"' "ready true" 900 "the opening of $1"; note "$1 is ready, on the placeholder"; }

# ================================================================== L9
if [ "$PART" = owner ]; then
  step "L9 line 0: a product that works as the owner"
  onboard "$OLD" "$OLD_ENV"; opened "$OLD" "$OLD_ENV"
  promote 1.3.1; released 1.3.1
  expect_eq "$(roles)" "$TDB" "the roles of a tenant without a list"
  refused "1\.3\.1 does not accept a tenant file with logins" ask 1.4.1
  step "L9 line 1: a patch whose chart accepts the fields; line 2: the login of 1.4 is asked for"
  promote 1.3.2; released 1.3.2
  before="$(pod)"; logins 1.4.1 '["1.4","owner"]'
  expect_eq "$(roles)" "${TDB} $(login_of 1.4)" "the roles after the first list"
  expect_eq "$(pod) $(running)" "${before} 1.3.2" "the product while its first login is made"
  step "L9 line 3: 1.4.1, the first release under the rules, with a login of its own"
  # What the migrator asks of a person, once: the database has tables and no record. The mark keeps its default, false.
  { echo "SET ROLE ${TDB};"; if [ "$DR_STACK" = python ]; then cat "${DR}/contract/postgres.sql"; else grep -v 'release\.applied' "${DR}/contract/postgres.sql"; fi
    echo "INSERT INTO release.state (one, newest, previous, newest_build) VALUES (1, '1.3', NULL, '1.3.2');
      INSERT INTO release.log (release, build, attempt, direction, result) VALUES ('1.3', '1.3.2', 1, 'forward', 0);
      INSERT INTO release.started (login, build) VALUES ('$(login_of 1.3)', '1.3.2');"; } | kc -n data exec -i shared-1 -c postgres -- psql -X -q -v ON_ERROR_STOP=1 -d "$TDB" >/dev/null
  promote 1.4.1; released 1.4.1
  expect_eq "$(rights) $(pair) $(mark)" "$(login_of 1.4) 1.4|1.3 f" "rights, pair and mark on 1.4"
  refused "1\.3\.2 works as the owner" ask --owner-leaves
  one_back 1.3.2; released 1.3.2; record "L9 one release back to the build that works as the owner, line 3: $(since)"
  promote 1.4.1; released 1.4.1
  pass "L9 lines 0 to 3: a list only once the chart accepts it; 1.4 works with its own login; one release back runs as the owner, without a request; the owner may not leave yet"
  step "L9 lines 4 and 5: 1.5"
  logins 1.5.1 '["1.5","1.4","owner"]'; promote 1.5.1; released 1.5.1
  one_back 1.4.1; released 1.4.1; promote 1.5.1; released 1.5.1
  expect_eq "$(mark)" f "the mark while the owner is in the list"
  pass "L9 lines 4 and 5: 1.5, one release back to 1.4 and forward again, without a request"
  step "L9 line 6: the owner leaves"
  owner_secret() { kc -n data get databaserole "$TNS" -o jsonpath='{.spec.passwordSecret.name}'; }
  old_name="$(owner_secret)"; old="$(secret_field data "$old_name" password)"
  expect_eq "$(sign_in "$TDB" "$old")" in "the owner's old password, before (control)"
  open_session "$TDB" "$old" owner
  logins --owner-leaves '["1.5","1.4"]'; record "L9 the owner leaves, from the request to both files applied: $(since)"
  expect_eq "$(mark)" t "the mark after the owner has left"
  has_session "$TDB" 0 || fail "L9: the open session of the owner is alive"
  case "$(sign_in "$TDB" "$old")" in *"password authentication failed"*) ;; *) fail "L9: the old password is not refused" ;; esac
  expect_eq "$(kc -n data get "secret/${old_name}" --ignore-not-found -o name)" "" "the Secret with the old password"
  [ "$(owner_secret)" != "$old_name" ] || fail "L9: the owner's role still takes its password from ${old_name}"
  expect_eq "$(running)" 1.5.1 "the product while the owner leaves"
  pass "L9 line 6: the old process is out (its open session ended, its password refused, the Secret gone), the mark is written, the product ran on"
  one_back 1.4.1; released 1.4.1 # its Job signs in as the owner, right after the change
  expect_eq "$(sign_in "$TDB" "$(kc -n "$TNS" get secret db-credentials -o jsonpath='{.data.password}' | base64 -d)")" in "the owner's new password, as the product gets it"
  refused "works as the owner of the database, which has left" writer promote --build 1.3.2 --step all --emergency --reason "back to the owner"
  pass "L9 a migration right after line 6 had the new password; an emergency does not bring 1.3.2 back"
  step "L9 lines 7 and 8: 1.6, the first release with a backfill"
  promote 1.5.1; released 1.5.1; logins 1.6.1 '["1.6","1.5","1.4"]'
  one_back 1.4.1; released 1.4.1; promote 1.5.1; released 1.5.1; promote 1.6.1; released 1.6.1
  expect_eq "$(rights) $(pair)" "$(login_of 1.5) $(login_of 1.6) 1.6|1.5" "rights and pair on 1.6"
  has "open final complete" "$(backfill)" || fail "L9: no backfill: $(backfill)"
  pass "L9 lines 7 and 8: one release back and forward after the owner has left, then the first release that asks for the mark"
  FINISHED=yes; echo; echo "L9 done with the ${DR_STACK} image in $((SECONDS - started)) s"; exit 0
fi

# ================================================================== L8
step "L8 K1 two new tenants, ${MAIN} and ${SIDE}, whose id is the first one's with the number of a release"
onboard "$MAIN" "$MAIN_ENV"; if [ "$PART" = releases ]; then onboard "$SIDE" "$SIDE_ENV"; fi
opened "$MAIN" "$MAIN_ENV"; expect_eq "$(roles)" "$TDB" "roles before the first release"
refused "nobody at step all can take 1\.5\.1" propose 1.5.1
logins 1.5.1 '["1.5"]'; promote 1.5.1; released 1.5.1
expect_eq "$(roles)" "${TDB} $(login_of 1.5)" "roles"
expect_eq "$(kc -n "$TNS" get deployment app -o json | jq -r '[.spec.template.spec.containers[0].env[].valueFrom.secretKeyRef.name // empty] | unique | join(" ")')" db-1-5 "the Secret of the workload"
# The first list came before the database had a table, and no Job has run since: this is the migrator's own.
expect_eq "$(mark)" t "the mark of the owner on a new tenant"
pass "L8 K1 no login, no release; then the login of 1.5 is made on request, the application runs with it, the migration Job with the owner's; the migrator has written the mark"
if [ "$PART" = releases ]; then
  open_sessions() { shared postgres "SELECT count(*) FILTER (WHERE s.ssl) || ' of ' || count(*) FROM pg_stat_ssl s JOIN pg_stat_activity a USING (pid) WHERE a.usename = '$(login_of 1.5)'"; }
  n="$(open_sessions)"; [ "${n% of *}" = "${n#* of }" ] && [ "${n% of *}" != 0 ] || fail "K1: sessions of 1.5 with TLS: ${n}"
  if [ "$DR_STACK" = python ]; then # the client of these Pods is a line of Python; Npgsql and its CA are E0, in containers
    # The workload's own image, environment and login, in a Pod that only connects; what is changed is the CA
    # file (that of the other PostgreSQL server of this cluster) or the name of the server.
    kc -n "$TNS" create configmap other-ca --from-literal=ca.crt="$(secret_field control-plane registry-ca 'ca\.crt')" >/dev/null
    probe_ended() { case "$(kc -n "$TNS" get pod "$1" -o jsonpath='{.status.phase}')" in Succeeded | Failed) ;; *) return 1 ;; esac; }
    probe_tls() { # probe_tls <name> <changes of the Pod, jq>: prints what the client said last
      kc -n "$TNS" get deployment app -o json | jq --arg n "$1" --arg code 'import sys; sys.path.insert(0, "/app/python"); import dbrel; dbrel.connect(); print("connected")' '{apiVersion: "v1", kind: "Pod", metadata: {name: $n, labels: {"app.kubernetes.io/name": "tls-probe"}}, spec: .spec.template.spec}
        | .spec.restartPolicy = "Never" | .spec.containers[0] |= (del(.readinessProbe, .args) | .command = ["python", "-c", $code]) | '"$2" | kc -n "$TNS" apply -f - >/dev/null
      wait_for 120 "the end of Pod $1" probe_ended "$1" || fail "K1: Pod $1 did not end"
      kc -n "$TNS" logs "$1" | tail -1; kc -n "$TNS" delete pod "$1" --wait=true >/dev/null
    }
    expect_eq "$(probe_tls tls-right .)" connected "the client with the CA of the server"
    said="$(probe_tls tls-other-ca '(.spec.volumes[] | select(.name == "db-ca")) = {name: "db-ca", configMap: {name: "other-ca"}}')"; note "with another CA: ${said}"
    case "$said" in *"certificate verify failed"*) ;; *) fail "K1: another CA was not refused: ${said}" ;; esac
    address="$(kc -n data get service shared-rw -o jsonpath='{.spec.clusterIP}')"
    said="$(probe_tls tls-other-name "(.spec.containers[0].env[] | select(.name == \"DR_HOST\")).value = \"${address}\"")"; note "by address: ${said}"
    case "$said" in *"does not match host name"*) ;; *) fail "K1: a name that is not in the certificate was not refused: ${said}" ;; esac
    kc -n "$TNS" delete configmap other-ca >/dev/null
    pass "L8 K1 the application's sessions use TLS (${n}); the client connects with the CA that the platform delivers, and refuses another CA and a name that is not in the certificate"
  else
    pass "L8 K1 the application's sessions use TLS (${n})"
    note "not run on this image: another CA and another name of the server, whose probe is written in Python"
  fi
  opened "$SIDE" "$SIDE_ENV"; logins 1.5.1 '["1.5"]'; promote 1.5.1; released 1.5.1
  neighbour() { printf '%s %s %s %s\n' "$(secret_field data "$(secret_of 1.5)" password | openssl dgst -sha256 -r | cut -c1-12)" "$(pod)" "$(rights)" "$(roles)"; }
  second="$(neighbour)"; expect_eq "$(roles)" "${TDB} $(login_of 1.5)" "roles of ${SIDE}"
  on "$MAIN" "$MAIN_ENV"; expect_eq "$(roles) $(rights)" "${TDB} $(login_of 1.5) $(login_of 1.5)" "roles and rights of ${MAIN}, beside ${SIDE}"
  pass "L8 K1 ${MAIN} and ${SIDE} side by side: each has its own roles and rights"
fi

step "L8 K1, K3 to 1.6.1 with a backfill; a suspension while it runs"
logins 1.6.1 '["1.6","1.5"]'
if [ "$PART" = releases ]; then
  q "INSERT INTO app.item (id, label, code) SELECT i, 'seed', i::text FROM generate_series(100000, 209999) i" >/dev/null
  promote 1.6.1; released 1.6.1
  moving() { [ "$(q "SELECT position > 0 AND status = 'open' FROM release.backfill")" = t ]; }
  until_ok 180 "the backfill has begun" moving
  at="$(q "SELECT position FROM release.backfill")"; begin; request 202 POST "/tenants/${T}/suspension" "$T_OPERATOR"
  wait_field "$T" .suspension applied 900 "K3"
  record "L8 K3 a suspension during a backfill was applied $(since) after the request; position ${at} then, $(q "SELECT position FROM release.backfill") now, backfill $(backfill)"
  [ "$(backfill)" != complete ] || fail "K3: the backfill had ended before the suspension: seed more rows"
  expect_eq "$(shared postgres "SELECT count(*) FROM pg_roles WHERE rolname ~ '^${TDB}(__r_[0-9]+_[0-9]+)?\$' AND rolcanlogin")" 0 "logins that are on"
  expect_eq "$(kc -n "$TNS" get cronjob -o name)" "" "the CronJob"
  refused "passed over: it is suspended" ask 1.7.0
  pass "L8 K3 suspended: every login is off, the backfill is gone, and no login is asked for"
  begin; request 202 DELETE "/tenants/${T}/suspension" "$T_OPERATOR"; wait_field "$T" .state ready 1800 "the resume"
  until_ok 300 "${T} is back on 1.6.1" runs 1.6.1
else promote 1.6.1; released 1.6.1; fi
complete() { [ "$(backfill)" = complete ]; }
until_ok 900 "the backfill is complete" complete
expect_eq "$(q "SELECT count(*) FROM app.item WHERE number IS DISTINCT FROM code::bigint")" 0 "values that are missing"
expect_eq "$(rights)" "$(login_of 1.6)" "rights after the final pass"
pass "L8 K3 the backfill is complete, no value is missing, and 1.5 is shut out"

step "L8 K2 a build that is refused"
promote 1.6.2; released 1.6.2
logins 1.7.0 '["1.7","1.6","1.5"]'
expect_eq "$(roles)" "${TDB} $(login_of 1.5) $(login_of 1.6) $(login_of 1.7)" "roles with 1.5 without a right and still the way back"
before="$(pod)"; list="$(migrated)"; now="$(pair)"
promote 1.7.0; r="$(run_id)"
until_ok 300 "Job ${r} has ended" ended "$r"
expect_eq "$(exit_code "$r")" 11 "the exit code of ${r}"
expect_eq "$(kc -n "$TNS" get pods -l "batch.kubernetes.io/job-name=$(job_name "$r")" -o name | wc -l | tr -d ' ')" 1 "Pods of the refused run"
note "$(kc -n "$TNS" logs "job/$(job_name "$r")" | tail -1)"
expect_eq "$(pod) $(running)" "${before} 1.6.2" "the running Pod"
expect_eq "$(migrated) $(pair)" "${list} ${now}" "list and pair"
kc -n "$TNS" delete pod -l app.kubernetes.io/name=app --wait=true >/dev/null
again() { runs 1.6.2 && [ "$(pod)" != "$before" ]; }
begin; until_ok 120 "after a restart the Pod is of 1.6.2 again" again
pass "L8 K2 exit 11 at once, in one Pod; the running Pod stayed, and came back on 1.6.2 after a restart; list and pair as before"
starts_of() { q "SELECT count(*) FROM release.started WHERE login = '$(login_of 1.6)'"; }
sleep 5; starts="$(starts_of)"
ready; writer return --tenant "$T" | sed 's/^/  /'; begin
wanted() { [ "$(kc -n argocd get application "${TNS}--product" -o json | jq -r '.spec.sources[] | select(.helm.releaseName == "product") | .targetRevision')" = "$(digest 1.6.2)" ]; }
until_ok 180 "the Application asks for 1.6.2 again" wanted
if [ "$PART" = failures ]; then
  r="$(run_id)"; until_ok 1800 "Job ${r} has ended" ended "$r"; released 1.6.2
  record "L10 with nobody ending the sync of the refused build, the returned file was applied $(since) after its commit (retries: $(kc -n argocd get application "${TNS}--product" -o jsonpath='{.spec.syncPolicy.retry.limit}'))"
  FINISHED=yes; echo; echo "L10 done with the ${DR_STACK} image in $((SECONDS - started)) s"; exit 0
fi
# The sync of the refused build is still being tried again, with that build's chart and the newest files, which name another
# chart: it can only fail. What `argocd app terminate-op` does; how long it takes without that is L10.
sleep 20
if [ "$(kc -n argocd get application "${TNS}--product" -o jsonpath='{.status.operationState.phase}')" = Running ]; then
  kc -n argocd patch application "${TNS}--product" --type merge -p '{"status": {"operationState": {"phase": "Terminating"}}}' >/dev/null
fi
released 1.6.2
record "L8 K2 with the sync of the refused build ended by hand, the returned file was applied $(since) after its commit"
expect_eq "$(starts_of)" "$starts" "starts of 1.6 after the returned file"
head="$(releases_head)"; ready; writer follow | sed 's/^/  /'; expect_eq "$(releases_head)" "$head" "the release repository after follow"
pass "L8 K2 the returned file needs no emergency and no new start; follow leaves the tenant alone"

step "L8 K1 to 1.7.1 with an open session of 1.5; the login of 1.5 leaves with the request for 1.8"
open_session "$(login_of 1.5)" "$(secret_field data "$(secret_of 1.5)" password)" five
promote 1.7.1; released 1.7.1; record "L8 K1 a move forward, from the commit to what the service shows: $(since)"
has_session "$(login_of 1.5)" 0 || fail "K1: a session of 1.5 is alive"
expect_eq "$(rights)" "$(login_of 1.6) $(login_of 1.7)" "rights"
pass "L8 K1 on 1.7.1 the rights are of 1.7 and 1.6, and the open session of 1.5 was ended"
before="$(pod)"; logins 1.8.1 '["1.8","1.7","1.6"]'; record "L8 K1 a list with a login that leaves, from the request to both files applied: $(since)"
expect_eq "$(roles)" "${TDB} $(login_of 1.6) $(login_of 1.7) $(login_of 1.8)" "roles after 1.5 has left"
expect_eq "$(kc -n data get "databaserole/${TNS}--r-1-5" "secret/$(secret_of 1.5)" --ignore-not-found -o name)" "" "objects of 1.5"
expect_eq "$(pod) $(running)" "${before} 1.7.1" "the product while the list changes"
expect_eq "$(kc -n "$TNS" get job -o json | jq '[.items[] | select(.metadata.name | startswith("migrate-1.7.1"))] | length')" 1 "runs of the migration of 1.7.1"
pass "L8 K1 the login of 1.5, which the ${DR_STACK} migrator had shut out, was cleared by the Job and dropped by the operator, with no new run of the migrator"

step "L8 K1 back to 1.6 and forward again"
one_back 1.6.2; released 1.6.2; record "L8 K1 one release back, from the commit to what the service shows: $(since)"
expect_eq "$(pair)" "1.7|1.6" "the pair after the way back"
kc -n "$TNS" logs "job/$(job_name "$(run_id)")" | grep 'tool is not called' || fail "K1: the way back called the tool"
promote 1.7.1; released 1.7.1; record "L8 K1 forward again: $(since)"
expect_eq "$(rights)" "$(login_of 1.6) $(login_of 1.7)" "rights"
pass "L8 K1 back to 1.6 and forward to 1.7.1, the same two releases with rights, and no request for a login"

step "L8 K3 a purge"
begin; offboard "$T"; wait_field "$T" .state deleted 1800 "the purge"
expect_eq "$(roles)" "" "roles of ${T}"
expect_eq "$(shared postgres "SELECT count(*) FROM pg_database WHERE datname = '${TDB}'")" 0 "databases of ${T}"
left="$(kc -n data get databaserole,externalsecret,secret,passwords.generators.external-secrets.io,databases.postgresql.cnpg.io -o name | grep -E "/${TNS}(-db|--r-.*|--owner-db)?\$" || true)"
expect_eq "$left" "" "objects of ${T} in data"; record "L8 K3 a purge, from the approval to \"deleted\": $(since)"
on "$SIDE" "$SIDE_ENV"; expect_eq "$(neighbour) $(running)" "${second} 1.5.1" "${SIDE} after every move and the purge of ${MAIN}"
pass "L8 K3 the purge left no database, no login and no Secret; ${SIDE} has the same Pod, password, roles and rights"
FINISHED=yes; echo; echo "L8 done with the ${DR_STACK} image in $((SECONDS - started)) s"
