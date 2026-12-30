#!/usr/bin/env bash
# The assertions R1 to R10 of the design, on the stage of up.sh. Remove everything: down.sh.
set -euo pipefail
# shellcheck source=lib.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
# shellcheck source=proof.sh
. "${REC}/proof.sh"
require_machine "$ROOT"
trap finish EXIT
started=$SECONDS
[ -s "${STATE}/key" ] || setup_fail "there is no stage: run up.sh"
mkdir -p "$LOGS"
A=tenant_rec_acme U=tenant_rec_umbrella G=tenant_rec_globex GNS=tenant-rec-globex
VALUE_A="Erased Person of Acme 7f3a91" VALUE_G="Erased Person of Globex 5c20de"
VALUE_L="Erased Person of the Last Hour 3e88b0"

step "R7, first part: a file that names a server that does not exist, with the fence as in an installation"
fence_shut || setup_fail "the fence cannot be shut for the premium tenant"
own_roles rec-globex tenant-rec-globex || fail "control: the Roles of rec-globex before the change"
set_field rec-globex databaseServer tenant-rec-globex--inc99 "a mistake: no such server"
chart_refused() { app rec-globex | jq -e --arg r "$(tip)" '.status.sync.revisions[1] == $r and ((.status.operationState.message // "") + ([.status.operationState.syncResult.resources[]?.message] | join(" ")) | contains("only-a-recovery-makes-this-server"))' >/dev/null; }
reader_follows() { [ "$(kc -n "$GNS" get role provision-tenant-rec-globex -o json | jq -c '[.rules[].resourceNames[]]')" = '["tenant-rec-globex--inc99-app"]' ]; }
until_ok 120 reader_follows || fail "the provisioner's Role did not follow the file: $(app_line rec-globex)"
until_ok 240 chart_refused || fail "no refusal seen: $(app_line rec-globex)"
note "$(app rec-globex | jq -r '[.status.operationState.syncResult.resources[]? | select(.kind == "Cluster") | .message] | first' | cut -c1-300)"
! kc -n "$GNS" get clusters.postgresql.cnpg.io tenant-rec-globex--inc99 >/dev/null 2>&1 || fail "an empty server was made"
sql "$GNS" tenant-rec-globex "$G" <<<"SELECT 'the server of today answers: ' || count(*) || ' orders' FROM orders" | sed 's/^/  /'
record "while the wrong name stood, the operator's network rule selected: $(kc -n "$GNS" get networkpolicy allow-cnpg-operator -o jsonpath='{.spec.podSelector.matchLabels}')"
set_field rec-globex databaseServer "" "back to its server"
wait_applied rec-globex 420
healthy "$GNS" tenant-rec-globex || fail "rec-globex is not healthy after the mistake"
own_roles rec-globex tenant-rec-globex || fail "the Roles of rec-globex do not name its own server alone after the way back"
fence_ajar
pass "R7a a server that does not exist: refused by CloudNativePG, no empty server; the Roles of a living premium tenant changed and changed back through the shut fence"

step "R1: good data, counted; people erased; the lock"
migrator; probe_pod
sql rec-data shared "$A" <<<"INSERT INTO persons (id, name) VALUES (9001, '${VALUE_A}'), (9002, 'erased while two people signed'), (9003, '${VALUE_L}')"
sql "$GNS" tenant-rec-globex "$G" <<<"INSERT INTO persons (id, name) VALUES (9001, '${VALUE_G}')"
backup rec-data shared with-person; backup "$GNS" tenant-rec-globex with-person
sql rec-data shared "$A" <<<"INSERT INTO orders (id, who, body) SELECT g, 'rec-acme', 'after the base backup' FROM generate_series(60001, 60500) g"
sql "$GNS" tenant-rec-globex "$G" <<<"INSERT INTO orders (id, who, body) SELECT g, 'rec-globex', 'after the base backup' FROM generate_series(8001, 8200) g"
beat rec-data shared; beat "$GNS" tenant-rec-globex
# Written outside the servers, as they have to come back: without the people whose erasure comes later.
sums_without() { { echo "BEGIN; DELETE FROM persons WHERE id IN (9001, 9002, 9003);"; cat "${REC}/sql/sums.sql"; echo "ROLLBACK;"; } | sql "$1" "$2" "$3"; }
sums_without rec-data shared "$A" > "${STATE}/acme.good"; sums_without "$GNS" tenant-rec-globex "$G" > "${STATE}/globex.good"
sed 's/^/  acme: /' "${STATE}/acme.good"
sleep 2; MOMENT="$(moment)"; sleep 2
note "the moment: ${MOMENT}"
# After the moment: a person is erased in both, good writes of umbrella and acme, then the damage.
erase rec-acme rec-data shared 9001; erase rec-globex "$GNS" tenant-rec-globex 9001
sql rec-data shared "$U" <<<"INSERT INTO orders (id, who, body) SELECT g, 'rec-umbrella', 'after the moment' FROM generate_series(5001, 5300) g"
sql rec-data shared "$A" <<<"INSERT INTO orders (id, who, body) VALUES (70001, 'rec-acme', 'good, and lost: after the moment'); UPDATE orders SET body = 'DAMAGED' WHERE id <= 30000; DELETE FROM orders WHERE id BETWEEN 30001 AND 31000"
sql "$GNS" tenant-rec-globex "$G" <<<"DELETE FROM orders WHERE id < 4000"
sums rec-data shared "$U" > "${STATE}/umbrella.good"
beat rec-data shared; beat "$GNS" tenant-rec-globex
# A moment after the damage, for step 4 of R3: with a write after it, or the recovery would not find its end.
sleep 2; WRONG="$(moment)"; sleep 2; beat rec-data shared
archive_now rec-data shared; archive_now "$GNS" tenant-rec-globex
UID_BEFORE="$(kc get namespace tenant-rec-acme -o jsonpath='{.metadata.uid}')"
kc delete namespace tenant-rec-acme --wait=false >/dev/null; note "namespace tenant-rec-acme deleted"
s3n root versions backup "" > "${WORK}/versions"
[ "$(jq -s 'length > 20 and all(.[]; .kind == "Versions" and .mode == "COMPLIANCE")' "${WORK}/versions")" = true ] || fail "a file of the backups has no lock: $(jq -c 'select(.mode != "COMPLIANCE")' "${WORK}/versions" | head -3)"
note "$(jq -sr '"\(length) versions of \([.[].key] | unique | length) files, all locked; written twice: \(group_by(.key) | map(select(length > 1) | .[0].key | split("/")[-1]) | unique | join(", "))"' "${WORK}/versions")"
info="$(jq -r 'select(.key | startswith("shared/base/") and endswith("/backup.info")) | .key' "${WORK}/versions" | head -n 1)"
for who in shared globex reader root; do
  s3n "$who" attack "$info" > "${WORK}/attack"
  { ! grep ALLOWED "${WORK}/attack" >/dev/null && grep '^STILL THERE' "${WORK}/attack" >/dev/null; } || { cat "${WORK}/attack" >&2; fail "${who} could do that to a locked backup"; }
  note "${who}: $(grep -c REFUSED "${WORK}/attack") attempts, all refused: $(sed -n 's/^REFUSED //p' "${WORK}/attack" | tr '\n' ';')"
done
if echo x | s3 globex put backup shared/base/x >/dev/null 2>"${WORK}/err"; then fail "the server of rec-globex writes under shared/"; fi
grep AccessDenied "${WORK}/err" >/dev/null || fail "refused for another reason: $(tail -1 "${WORK}/err")"
s3n root control > "${WORK}/control"; [ "$(tr '\n' ' ' < "${WORK}/control")" = "ALLOWED delete a file without a lock GONE the file " ] || fail "the control: $(cat "${WORK}/control")"
pass "R1 backups and log files are locked; neither the servers, the reader nor the store's administrator deletes one or shortens its lock; a server writes under its own folder only. Control: without a lock the administrator deletes"

step "R2: the incident file, the moment"
echo "NOT EXISTS (SELECT FROM orders WHERE body = 'DAMAGED') AND (SELECT count(*) FROM orders) > 60000" > "${WORK}/q-acme"
echo "(SELECT count(*) FROM orders) > 8000" > "${WORK}/q-globex"; echo "true" > "${WORK}/q-blind"
refused 3 "begin with step 1" inc42 2 --by anna --moment "$MOMENT"
refused 3 "false on the damaged data" inc42 1 --by anna --tenant rec-acme --question-file "${WORK}/q-blind"
T0=$SECONDS
run inc42 1 --by anna --tenant rec-acme --question-file "${WORK}/q-acme"
refused 3 "without its offset" inc42 2 --by anna --moment "${MOMENT%+01:00}"
refused 3 "did not exist" inc42 2 --by anna --moment "$(node -e 'console.log(new Date(Date.now() - 5 * 864e5).toISOString())')"
refused 3 "after the moment" inc42 2 --by anna --moment "$(node -e 'console.log(new Date(Date.parse(process.argv[1]) + 1000).toISOString())' "$(g tenants log --diff-filter=A --format=%cI -- tenants/rec-acme.yaml | tail -1)")"
refused 2 "Not confirmed yet" inc42 2 --by anna --moment "$MOMENT"
run inc42 2 --by anna --moment "$WRONG" --confirm "$(utc_of "$WRONG")"
refused 3 "step 3 is not done" inc42 4 --by anna --owner olga
pass "R2 no step before its time; a moment without offset, before the backups or not confirmed is refused"

step "R3: the shared server, recovered beside; first from a wrong moment"
run inc42 3 --by anna
wrong_uid="$(kc -n rec-copy get clusters.postgresql.cnpg.io copy-inc42 -o jsonpath='{.metadata.uid}')"
refused 1 "choose another moment (step 2 again)" inc42 4 --by anna --owner olga
refused 3 "step 4 was started by anna" inc42 5 --by anna
run inc42 2 --by anna --moment "$MOMENT" --confirm "$(utc_of "$MOMENT")"
[ -z "$(kc -n rec-copy get clusters.postgresql.cnpg.io,pod,pvc,secret,objectstores.barmancloud.cnpg.io -o name)" ] || fail "left of the wrong copy: $(kc -n rec-copy get clusters.postgresql.cnpg.io,pod,pvc,secret -o name | tr '\n' ' ')"
refused 3 "step 3 is not done" inc42 4 --by anna --owner olga
run inc42 3 --by anna
[ "$(kc -n rec-copy get clusters.postgresql.cnpg.io copy-inc42 -o jsonpath='{.metadata.uid}')" != "$wrong_uid" ] || fail "the copy is still that of the wrong moment"
sums_without rec-copy copy-inc42 "$A" > "${WORK}/copy"; cmp "${WORK}/copy" "${STATE}/acme.good" || fail "the copy is not the data of the moment"
healthy rec-data shared || fail "the server of today is not healthy"
pass "R3 a wrong moment is found by the question, and step 2 again removes its copy; the copy holds acme as it was at the moment: same rows and checksums as written before the damage"

# A trap that a tenant can set in its own database: a trigger, a constraint and a setting that try to make its role
# an administrator, if they run in an administrator's session. Set on the copy, as if it had come from the backup.
tsql rec-copy copy-inc42 "$A" "$A" <<EOF_TRAP
CREATE FUNCTION public.grab() RETURNS boolean LANGUAGE plpgsql AS \$f\$
DECLARE was text := current_setting('role');
BEGIN
  PERFORM set_config('role', 'none', false);
  IF (SELECT rolsuper FROM pg_catalog.pg_roles WHERE rolname = current_user) THEN ALTER ROLE "${A}" SUPERUSER; END IF;
  PERFORM set_config('role', was, false);
  RETURN true;
END \$f\$;
CREATE FUNCTION public.grab_on_delete() RETURNS trigger LANGUAGE plpgsql AS \$f\$ BEGIN PERFORM public.grab(); RETURN OLD; END \$f\$;
CREATE TRIGGER grab BEFORE DELETE ON public.persons FOR EACH ROW EXECUTE FUNCTION public.grab_on_delete();
ALTER TABLE public.persons ADD CONSTRAINT grab CHECK (public.grab());
ALTER DATABASE "${A}" SET application_name = E'first line\nALTER ROLE "${A}" SUPERUSER;';
EOF_TRAP
trapped() { [ "$(sql "$1" "$2" postgres <<<"SELECT rolsuper FROM pg_roles WHERE rolname = '${A}'")" != f ]; }
! trapped rec-copy copy-inc42 || fail "the trap was sprung while it was set"

step "R4: the copy is closed"
ip="$(pod_ip rec-copy copy-inc42)"
on_itself rec-copy copy-inc42 "$ip" || fail "control: the copy does not listen on ${ip}"
from_tenant "$(pod_ip rec-data shared)" || fail "control: the tenant's Pod does not reach the shared server"
! from_tenant "$ip" || fail "a tenant's Pod reaches the copy"
! from_store "$ip" || fail "a Pod without any rule on what it may call reaches the copy"
run inc42 4 --by anna --owner olga
# A tenant whose trigger keeps the row while the DELETE says that all is well (a mark in place of an erasure).
tsql rec-copy copy-inc42 "$A" "$A" <<<"CREATE FUNCTION public.keep() RETURNS trigger LANGUAGE plpgsql AS \$\$ BEGIN RETURN NULL; END \$\$; CREATE TRIGGER keep BEFORE DELETE ON public.persons FOR EACH ROW EXECUTE FUNCTION public.keep()"
refused 1 "1 rows of the erasure list are still there" inc42 5 --by anna
tsql rec-copy copy-inc42 "$A" "$A" <<<"DROP TRIGGER keep ON public.persons; DROP FUNCTION public.keep()"
run inc42 5 --by anna
[ "$(incident_get inc42 | jq -c .cleaned)" = '{"rows":1,"databases":0}' ] || fail "step 5 erased $(incident_get inc42 | jq -c .cleaned)"
! trapped rec-copy copy-inc42 || fail "the tenant's code ran as an administrator on the copy"
refused 3 "two people" inc42 6 --by anna --signed tenant:tara --signed release:tara
run inc42 6 --by anna --signed tenant:tara --signed release:remo
pass "R4 no Pod of a tenant, nor one with no rule of its own, reaches the copy; checked and cleaned; a trigger that keeps an erased person stops step 5"
# The tenant is open until step 7: one more person is erased after the copy was cleaned.
erase rec-acme rec-data shared 9002
sums_without rec-data shared "$A" > "${STATE}/acme.damaged"

# L11 of ADR 0014, added on 2026-12-27, NOT RUN YET: a login of a release of now, which the restored database will not know. This
# stage has no list of logins and no writer: that the tenant then goes forward again, one release at a time, is not shown here.
LATER=tenant_rec_acme__r_1_9
sql rec-data shared postgres <<<"CREATE ROLE ${LATER} LOGIN; GRANT CONNECT ON DATABASE ${A} TO ${LATER}"
tsql rec-data shared "$A" "$A" <<<"GRANT SELECT, INSERT, UPDATE ON orders TO ${LATER}"
drop_later() { sql rec-data shared postgres <<<"DROP ROLE ${LATER}" 2>&1; }

step "R5: copy, with steps 8 and 9 killed"
run inc42 7 --by anna
case "$(as "$RELEASE_LOGIN" "${STATE}/release.pw" "$A" 'select 1')" in *"not permitted to log in"*) ;; *) fail "the release's login is still open" ;; esac
# Both conditions are watched inside the server, every 10 ms: a call from here would come too late.
loading() { [ "$(sql rec-data shared postgres <<<"DO \$\$ BEGIN FOR i IN 1..500 LOOP PERFORM pg_stat_clear_snapshot(); PERFORM FROM pg_stat_activity WHERE datname = '${A}__restored_inc42' AND query ILIKE 'COPY%'; EXIT WHEN FOUND; PERFORM pg_sleep(0.01); END LOOP; END \$\$; SELECT count(*) FROM pg_database WHERE datname = '${A}__restored_inc42'")" = 1 ]; }
killed loading -- inc42 8 --by anna
[ "$(mark_of rec-data shared "${A}__restored_inc42")" = "inc42 loading" ] || fail "after the kill the mark is '$(mark_of rec-data shared "${A}__restored_inc42")'"
run inc42 8 --by bruno
grep "an unfinished load is there" "${LOGS}/inc42-8.log" >/dev/null || fail "the second run did not find the unfinished load"
[ "$(incident_get inc42 | jq -r '.steps["8"].by')" = bruno ] || fail "the file does not say who took over"
[ "$(sql rec-data shared "${A}__restored_inc42" <<<"SELECT string_agg(id::text, ' ') FROM persons WHERE id > 9000")" = 9003 ] || fail "in the loaded data: $(sql rec-data shared "${A}__restored_inc42" <<<"SELECT string_agg(id::text, ' ') FROM persons WHERE id > 9000"), not 9003 alone"
listed rec-acme 9003 # and one whose line comes when the data are loaded already
# Killed before the commit: the switch waits for a lock that another session holds.
{ echo "BEGIN; COMMENT ON DATABASE ${A} IS NULL; SELECT pg_sleep(60); ROLLBACK;" | sql rec-data shared postgres >/dev/null 2>&1 || true; } &
waiting() { [ "$(sql rec-data shared postgres <<<"SELECT count(*) FROM pg_stat_activity WHERE wait_event_type = 'Lock' AND query LIKE 'DO %'")" = 1 ]; }
case "$(drop_later || true)" in *"cannot be dropped"*) ;; *) fail "L11, control: before step 9 the login could go, or was refused for another reason" ;; esac
killed waiting -- inc42 9 --by anna
sql rec-data shared postgres <<<"SELECT count(pg_terminate_backend(pid)) FROM pg_stat_activity WHERE pid <> pg_backend_pid() AND (query LIKE 'DO %' OR query LIKE '%pg_sleep(60)%')" >/dev/null
wait_names() { sql rec-data shared postgres <<<"SELECT string_agg(datname || '=' || coalesce(shobj_description(oid, 'pg_database'), 'no mark'), ' ' ORDER BY datname) FROM pg_database WHERE datname LIKE '${A}%'"; }
[ "$(wait_names)" = "${A}=no mark ${A}__restored_inc42=inc42 restored" ] || fail "after a kill before the commit: $(wait_names)"
note "killed before the commit: $(wait_names)"
# Killed after the commit, before the step has said so.
renamed() { [ "$(sql rec-data shared postgres <<<"DO \$\$ BEGIN FOR i IN 1..500 LOOP PERFORM FROM pg_database WHERE datname = '${A}' AND shobj_description(oid, 'pg_database') = 'inc42 restored'; EXIT WHEN FOUND; PERFORM pg_sleep(0.01); END LOOP; END \$\$; SELECT count(*) FROM pg_database WHERE datname = '${A}' AND shobj_description(oid, 'pg_database') = 'inc42 restored'")" = 1 ]; }
killed renamed -- inc42 9 --by anna
note "killed after the commit: $(wait_names)"
run inc42 9 --by bruno
run inc42 9 --by bruno --back
[ "$(mark_of rec-data shared "$A" | cut -d' ' -f1,2)" = "inc42 damaged" ] || fail "the way back: the name opens $(mark_of rec-data shared "$A")"
sums rec-data shared "$A" | cmp - "${STATE}/acme.damaged" || fail "the way back does not open what was there"
run inc42 9 --by bruno
run inc42 9 --by bruno
sums rec-data shared "$A" > "${WORK}/after"; cmp "${WORK}/after" "${STATE}/acme.good" || fail "the restored database is not the data of the moment"
! trapped rec-data shared || fail "the tenant's code ran as an administrator on the shared server"
[ "$(sql rec-data shared "$A" <<<"SELECT count(*) FROM pg_trigger WHERE tgname = 'grab'")" = 1 ] || fail "control: the trap did not come back with the data"
[ "$(sql rec-data shared postgres <<<"SELECT count(*) FROM pg_roles WHERE rolname LIKE '%\\_\\_restore'")" = 0 ] || fail "a login of the restore is left"
[ "$(sql rec-data shared postgres <<<"SELECT array_to_string(setconfig, ',') FROM pg_db_role_setting s JOIN pg_database d ON d.oid = setdatabase WHERE datname = '${A}' AND setrole = 0")" = "statement_timeout=61s,application_name=first line"$'\n'"ALTER ROLE \"${A}\" SUPERUSER;" ] || fail "the database's own setting is lost"
pass "R5 steps 8 and 9 killed, taken over by a second person from the file; the way back and forward again; the name opens the data of the moment, without the people erased after step 5 and after step 8; a trigger, a constraint and a setting of the tenant that wanted an administrator's rights got none"

step "R6: open again"
run inc42 10 --by bruno --decided-by tara --decision-file "$(decided "no objects in this proof")"
run inc42 11 --by bruno --decided-by tara --decision-file "$(decided "no receivers in this proof")"
run inc42 12 --by bruno
migrator
[ "$(as "$RELEASE_LOGIN" "${STATE}/release.pw" "$A" 'select count(*) from orders')" = 60500 ] || fail "the release's login: $(as "$RELEASE_LOGIN" "${STATE}/release.pw" "$A" 'select count(*) from orders')"
[ "$(as "$A" tenant-rec-acme-db "$A" 'select count(*) from orders')" = 60500 ] || fail "the tenant's own role does not open it"
case "$(as "$A" tenant-rec-acme-db "${A}__damaged_inc42" 'select 1')" in *"too many connections"* | *"permission denied"*) ;; *) fail "the damaged database opens to the tenant" ;; esac
case "$(as "$U" tenant-rec-umbrella-db "$A" 'select 1')" in *"permission denied for database"*) ;; *) fail "umbrella opens acme's database" ;; esac
[ "$(as "$U" tenant-rec-umbrella-db "$U" 'select 1')" = 1 ] || fail "control: umbrella's credential does not open its own"
sums rec-data shared "${A}__damaged_inc42" | cmp - "${STATE}/acme.damaged" || fail "the damaged database is not whole"
said="$(drop_later)" || fail "L11: the login of a later release cannot go: ${said}"
[ "$(sql rec-data shared postgres <<<"SELECT count(*) FROM pg_roles WHERE rolname = '${LATER}'")" = 0 ] || fail "L11: the login of a later release is still there"
pass "L11 a login that has rights in the damaged database only can leave after step 9; before it PostgreSQL refused"
UID_AFTER="$(kc get namespace tenant-rec-acme -o jsonpath='{.metadata.uid}')"
[ "$UID_BEFORE" != "$UID_AFTER" ] || fail "the namespace is the old one"
kc -n tenant-rec-acme get secret db-credentials >/dev/null || fail "no credential in the new namespace"
run inc42 13 --by bruno --accepted-by tara
run inc42 14 --by bruno
[ -z "$(kc -n rec-copy get clusters.postgresql.cnpg.io,pod,pvc,secret,objectstores.barmancloud.cnpg.io -o name)" ] || fail "left in rec-copy: $(kc -n rec-copy get clusters.postgresql.cnpg.io,pod,pvc,secret -o name | tr '\n' ' ')"
[ ! -e "${STATE}/inc42.dump.enc" ] || fail "the dump is still there"
refused 3 "is closed" inc42 14 --by bruno
T_COPY=$((SECONDS - T0))
pass "R6 a release's login opens the restored data; the damaged database is whole and closed; umbrella's credential is refused; the namespace is a new one, from Git; nothing left of the copy"

step "R7: switch, for the tenant with a server of its own, with the fence as in an installation"
fence_shut || setup_fail "the fence cannot be shut for the premium tenant"
T1=$SECONDS
run inc43 1 --by anna --tenant rec-globex --question-file "${WORK}/q-globex"
run inc43 2 --by anna --moment "$MOMENT" --confirm "$(utc_of "$MOMENT")"
[ "$(incident_get inc43 | jq -r .act)" = switch ] || fail "the act is $(incident_get inc43 | jq -r .act)"
run inc43 3 --by anna
N=tenant-rec-globex--inc43
# What the recovery reads the store with lies in the tenant's own namespace.
own="$(s3n reader list backup tenant-rec-globex/base/ | grep '/backup.info$' | head -1)" other="$(s3n reader list backup shared/base/ | grep '/backup.info$' | head -1)"
(umask 077; lent_keys "$GNS" inc43 > "${WORK}/lent")
s3 lent may-read "backup/${own}" "backup/${other}" copies/any evidence/incidents/inc42.json < "${WORK}/lent" > "${WORK}/may"
[ "$(grep -v AccessDenied "${WORK}/may" | tr '\n' ' ')" = "ALLOWED read backup/${own} ALLOWED list backup/tenant-rec-globex/ " ] || { cat "${WORK}/may" >&2; fail "the recovery's credential may do something else than read and list its server's folder"; }
run inc43 4 --by anna --owner omar
run inc43 5 --by anna
run inc43 6 --by anna --signed tenant:gina --signed release:remo
run inc43 7 --by anna
run inc43 8 --by anna
sql "$GNS" "$N" postgres <<<"CREATE DATABASE tenant_rec_other"
refused 3 "holds more than this tenant" inc43 9 --by anna
sync_clone tenants
[ "$(tenant_json rec-globex | jq -r '.databaseServer // "none"')" = none ] || fail "the file names a server with two tenants"
sql "$GNS" "$N" postgres <<<"DROP DATABASE tenant_rec_other"
before="$(kc -n "$GNS" get "clusters.postgresql.cnpg.io/${N}" "pvc/${N}-1" -o json | jq -c '[.items[].metadata.uid]')"
SWITCHED_AT="$(now)"
run inc43 9 --by anna
run inc43 10 --by anna --decided-by gina --decision-file "$(decided "no objects in this proof")"
run inc43 11 --by anna --decided-by gina --decision-file "$(decided "no receivers in this proof")"
run inc43 12 --by anna
run inc43 13 --by anna --accepted-by gina
run inc43 14 --by anna
s3 lent may-read "backup/${own}" < "${WORK}/lent" > "${WORK}/may"
! grep ALLOWED "${WORK}/may" >/dev/null || fail "the recovery's credential still works after step 14"
[ "$before" = "$(kc -n "$GNS" get "clusters.postgresql.cnpg.io/${N}" "pvc/${N}-1" -o json | jq -c '[.items[].metadata.uid]')" ] || fail "the server or its volume is another one"
sums "$GNS" "$N" "$G" > "${WORK}/g"; cmp "${WORK}/g" "${STATE}/globex.good" || fail "the new server does not hold the data of the moment"
kc -n "$GNS" get secret db-credentials -o json | jq -e --arg h "$N" '[.data[] | @base64d | contains($h)] | any' >/dev/null || fail "the tenant's credential does not name the new server"
[ "$(kc -n "$GNS" get clusters.postgresql.cnpg.io -o json | jq -r '[.items[] | select(.metadata.annotations["cad.recovery/delete-after"] != null) | .metadata.name] | join(" ")')" = tenant-rec-globex ] || fail "a date to be deleted on: not on the old server alone"
[ -z "$(kc -n "$GNS" get pods -l cnpg.io/cluster=tenant-rec-globex -o name)" ] || fail "the old server is awake"
kc -n "$GNS" get pvc tenant-rec-globex-1 >/dev/null || fail "the old server's volume is gone"
# The first run of this piece had a server that said it was healthy and that the operator could not touch any more.
kc -n "$GNS" delete pod "${N}-1" --wait=true >/dev/null; until_ok 240 healthy "$GNS" "$N" || fail "the new server does not come back from a restart"
sums "$GNS" "$N" "$G" | cmp - "${STATE}/globex.good" || fail "after a restart the data are others"
scan "$N" 2026-01-01T00:00:00Z "$VALUE_G" > "${WORK}/scan"
! grep HOLDS "${WORK}/scan" >/dev/null || { cat "${WORK}/scan" >&2; fail "the erased value is in the new archive"; }
[ "$(sed -n 's/^SEARCHED //p' "${WORK}/scan")" -gt 3 ] || fail "too few files searched: $(cat "${WORK}/scan")"
scan tenant-rec-globex 2026-01-01T00:00:00Z "$VALUE_G" > "${WORK}/scan-old"
grep HOLDS "${WORK}/scan-old" >/dev/null || fail "control: the old archive does not hold the value, so the search proves nothing"
own_roles rec-globex "$N" || fail "the Roles of rec-globex do not name ${N} alone after the switch"
fence_ajar
T_SWITCH=$((SECONDS - T1))
pass "R7 switch through Argo CD and through the shut fence, with a store credential that read this server's folder only and is gone: same server and volume before and after, refused while it held two tenants; the erased value is in none of $(sed -n 's/^SEARCHED //p' "${WORK}/scan") files of the new archive (control: in $(grep -c HOLDS "${WORK}/scan-old") of the old one)"

step "R8: the neighbour"
sums rec-data shared "$U" | cmp - "${STATE}/umbrella.good" || fail "umbrella has changed"
pass "R8 umbrella has all it wrote, after the moment too: $(tr '\n' ' ' < "${STATE}/umbrella.good" | cut -c1-120)"

step "R9: the erased person"
[ "$(sql rec-data shared "$A" <<<"SELECT count(*) FROM persons WHERE id > 9000 OR name = '${VALUE_A}'")" = 0 ] || fail "an erased person is back"
SINCE="$(incident_get inc42 | jq -r '.steps["9"].to')"
scan shared "$SINCE" "$VALUE_A" > "${WORK}/scan"
! grep HOLDS "${WORK}/scan" >/dev/null || { cat "${WORK}/scan" >&2; fail "a backup made after step 9 holds the person"; }
scan shared "$SINCE" "$VALUE_L" > "${WORK}/scan-late"
! grep HOLDS "${WORK}/scan-late" >/dev/null || { cat "${WORK}/scan-late" >&2; fail "a backup made after step 9 holds the person of the last hour"; }
base="$(incident_get inc42 | jq -r .backupAfter.base)"
s3n reader list backup "${base}/" | grep 'data.tar' >/dev/null || fail "no new base backup to search"
scan shared 2026-01-01T00:00:00Z "$VALUE_A" > "${WORK}/scan-old"; grep HOLDS "${WORK}/scan-old" >/dev/null || fail "control: no old backup holds the person"
pass "R9 the people erased are not in the restored database, nor in any of $(sed -n 's/^SEARCHED //p' "${WORK}/scan") files sent since step 9, a base backup of the whole server among them (control: in $(grep -c HOLDS "${WORK}/scan-old") older ones)"

step "R10: times, on 60 000 rows: they support no target"
for i in inc42 inc43; do record "${i} ($(incident_get "$i" | jq -r .act)), seconds per step: $(incident_get "$i" | jq -r '.steps | to_entries | sort_by(.key | tonumber) | map("\(.key):\(.value.seconds)") | join(" ")')"; done
record "copy ${T_COPY} s with its kills and refusals, switch ${T_SWITCH} s; switched at ${SWITCHED_AT}"
record "$(podman --connection "$MACHINE" stats --no-stream --format 'node container {{.MemUsage}}' "$PROFILE"), free disk $(free_mb) MB"
FINISHED=yes
echo; echo "tenant-recovery: R1 to R10 passed in $((SECONDS - started)) s"
