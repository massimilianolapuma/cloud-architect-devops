#!/usr/bin/env bash
# On request, on the stage of up.sh: the shared server lost and rebuilt with a purged tenant that must not come
# back (F1), a second restore of one tenant (F2), a false backup over a good one (F3), an object that outlives its
# first copy (F4). F1 has no steps in restore.sh: this script plays the sequence of the runbook for a lost server.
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
A=tenant_rec_acme U=tenant_rec_umbrella GONE=tenant_rec_gone
VALUE_A="Erased Person of Acme 7f3a91" VALUE_X="Row of the purged tenant 9d11c4"

step "F1: the shared server is lost"
probe_pod; migrator
sql rec-data shared postgres <<<"CREATE ROLE ${GONE} LOGIN; CREATE DATABASE ${GONE} OWNER ${GONE}"
sql rec-data shared "$GONE" <<<"CREATE TABLE t AS SELECT '${VALUE_X}'::text AS x"
sql rec-data shared "$A" <<<"INSERT INTO persons (id, name) VALUES (9001, '${VALUE_A}')"
backup rec-data shared before-loss
archive_now rec-data shared
# Both go after the last log file that will be found: only the lists know of it. The erasure is made as if the
# archive had stopped, so the recovery cannot see it: that is the case the lists are for.
LAST="$(now)"; sleep 2
sums rec-data shared "$U" > "${STATE}/umbrella.f1"
spec="$(kc -n rec-data get clusters.postgresql.cnpg.io shared -o json)"
erasures rec-acme | jq --arg at "$(now)" '.lines += [{at: $at, table: "persons", column: "id", value: "9001"}]' > "${WORK}/l"; s3 incidents put evidence lists/erasures/rec-acme.json < "${WORK}/l"
purges | jq --arg at "$(now)" '.lines += [{at: $at, id: "rec-gone"}]' > "${WORK}/l"; s3 incidents put evidence lists/purges.json < "${WORK}/l"
T0=$SECONDS
kc -n rec-data delete clusters.postgresql.cnpg.io shared --wait=true --timeout=180s
kc -n rec-data delete networkpolicy tenants
no_volume() { ! kc -n rec-data get pvc shared-1 >/dev/null 2>&1; }
until_ok 120 no_volume || fail "the old volume is still there"
object_store rec-data recovery--server lent:shared custodian-keys shared
recovered_server "$spec" rec-data shared shared recovery--server latest | kc create -f -
until_ok 600 healthy rec-data shared || fail "the rebuilt server is not healthy"
shared_ca
ip="$(pod_ip rec-data shared)"
on_itself rec-data shared "$ip" || fail "control: the server does not listen"
! from_tenant "$ip" || fail "a tenant reaches the server before it is clean"
[ "$(sql rec-data shared "$GONE" <<<'SELECT x FROM t')" = "$VALUE_X" ] || fail "control: the purged tenant is not in the recovered server, so its removal proves nothing"
[ "$(sql rec-data shared "$A" <<<'SELECT count(*) FROM persons WHERE id = 9001')" = 1 ] || fail "control: the erased person is not in the recovered server"
record "gap: last row of recovery_check $(sql rec-data shared recovery_check <<<"SELECT round(extract(epoch FROM timestamptz '${LAST}' - max(at))) FROM beat") s before the last known good time (no row a minute in this proof)"
gone="$(drop_purged rec-data shared "$LAST")"; [ "$gone" = 1 ] || fail "${gone} databases of purged tenants dropped, not 1"
[ "$(clean rec-data shared "$A" rec-acme "$LAST")" = 1 ] || fail "the erasure was not applied"
clean rec-data shared "$U" rec-umbrella "$LAST" >/dev/null
for x in "rec-acme $A" "rec-umbrella $U"; do read -r id db <<<"$x"; note "${id}: rewritten, log file $(rewrite rec-data shared "$db" "$id") closed"; done
stand_alone rec-data shared app; take_back recovery--server
# Only now an archive, in a folder of its own, then a base backup, then the tenants.
kc -n rec-data patch clusters.postgresql.cnpg.io shared --type merge -p "$(jq -n --arg p "$PLUGIN" '{spec: {plugins: [{name: $p, isWALArchiver: true, parameters: {barmanObjectName: "backup", serverName: "shared--r1"}}]}}')" >/dev/null
with_archive() { healthy rec-data shared && [ "$(kc -n rec-data get pod shared-1 -o json | jq '[.spec.initContainers[]?, .spec.containers[] | select(.name | contains("barman"))] | length')" != 0 ]; }
until_ok 420 with_archive || fail "the server did not come back with its archive"
backup rec-data shared rebuilt; archive_now rec-data shared
yq 'select(.kind == "NetworkPolicy" and .metadata.name == "tenants")' "${STATE}/base.yaml" | kc apply -f -
tenant_in() { from_tenant "$(pod_ip rec-data shared)"; }
until_ok 60 tenant_in || fail "the tenants do not reach the rebuilt server"
[ "$(tenant_dbs rec-data shared | tr '\n' ' ')" = "${A} ${U} " ] || fail "databases: $(tenant_dbs rec-data shared | tr '\n' ' ')"
[ "$(sql rec-data shared postgres <<<"SELECT count(*) FROM pg_roles WHERE rolname LIKE '${GONE}%'")" = 0 ] || fail "the purged tenant's role is back"
sums rec-data shared "$U" | cmp - "${STATE}/umbrella.f1" || fail "umbrella is not as it was"
[ "$(as "$U" tenant-rec-umbrella-db "$U" 'select 1')" = 1 ] || fail "umbrella's credential does not open its database"
for v in "$VALUE_A" "$VALUE_X"; do
  scan shared--r1 2026-01-01T00:00:00Z "$v" > "${WORK}/scan"; ! grep HOLDS "${WORK}/scan" >/dev/null || { cat "${WORK}/scan" >&2; fail "'${v}' is in the new archive"; }
  scan shared 2026-01-01T00:00:00Z "$v" | grep HOLDS >/dev/null || fail "control: '${v}' is not in the old archive"
done
kc -n rec-data delete objectstores.barmancloud.cnpg.io recovery--server >/dev/null; kc -n rec-data delete secret recovery--server--s3 recovery--server--ca >/dev/null
pass "F1 the shared server rebuilt in $((SECONDS - T0)) s, closed to its tenants until it was clean: the purged tenant and the erased person came back with the server and are gone, also from the $(sed -n 's/^SEARCHED //p' "${WORK}/scan") files of the new archive"

step "F2: two restores of one tenant"
echo "NOT EXISTS (SELECT FROM orders WHERE body = 'DAMAGED')" > "${WORK}/q"
damage() { sql rec-data shared "$A" <<<"UPDATE orders SET body = 'DAMAGED' WHERE id <= 500"; archive_now rec-data shared; }
good() { beat rec-data shared; sums rec-data shared "$A" > "${STATE}/good"; sleep 2; M="$(moment)"; sleep 2; }
good; damage
restore_copy inc51 rec-acme "$M" "${WORK}/q"
sums rec-data shared "$A" | cmp - "${STATE}/good" || fail "first restore: not the data of the moment"
sql rec-data shared "$A" <<<"INSERT INTO orders (id, who, body) VALUES (80001, 'rec-acme', 'between the two restores')"
UNTIL1="$(mark_of rec-data shared "${A}__damaged_inc51")"
good; damage
restore_copy inc52 rec-acme "$M" "${WORK}/q"
sums rec-data shared "$A" | cmp - "${STATE}/good" || fail "second restore: not the data of the moment"
[ "$(sql rec-data shared "$A" <<<'SELECT count(*) FROM orders WHERE id = 80001')" = 1 ] || fail "what was written between the two restores is lost"
[ "$(incident_get inc52 | jq -c .earlier)" = '["inc51"]' ] || fail "the second incident does not name the first"
[ "$(tenant_dbs rec-data shared | tr '\n' ' ')" = "${A} ${A}__damaged_inc51 ${A}__damaged_inc52 ${U} " ] || fail "databases: $(tenant_dbs rec-data shared | tr '\n' ' ')"
UNTIL2="$(mark_of rec-data shared "${A}__damaged_inc51")"
[[ "$UNTIL2" > "$UNTIL1" ]] || fail "the first damaged database is not kept longer: '${UNTIL1}', '${UNTIL2}'"
pass "F2 a second restore after the first: what was written between them is there, both damaged databases are kept, the first one longer than before"

step "F3: a false backup under a good name"
BEFORE="$(node -e 'console.log(new Date().toISOString())')"; sleep 2
info="$(s3n reader list backup "shared--r1/base/" | grep '/backup.info$' | tail -1)"
echo "false" | s3 shared put backup "$info"
seen="$(s3n reader backups shared--r1 2>/dev/null | jq -sr --arg i "$(cut -d/ -f3 <<<"$info")" 'map(select(.id == $i)) | length' || true)"
[ "${seen:-0}" = 0 ] || fail "control: the reader still sees the good file"
s3n root versions backup "$info" | jq -s -e 'length >= 2 and all(.[]; .mode == "COMPLIANCE")' >/dev/null || fail "the good version is not underneath"
s3n root rescue shared--r1 "$BEFORE" | sed 's/^/  /'
object_store rec-copy recovery--clean lent:shared--r1 custodian-keys shared clean
recovered_server "$(kc -n rec-data get clusters.postgresql.cnpg.io shared -o json)" rec-copy clean shared--r1 recovery--clean "$(utc_of "$M")" | kc create -f -
until_ok 600 healthy rec-copy clean || fail "no recovery from the clean bucket: $(kc -n rec-copy get clusters.postgresql.cnpg.io clean -o jsonpath='{.status.phase}')"
sums rec-copy clean "$A" | cmp - "${STATE}/good" || fail "the recovery from the clean bucket is not the data of the moment"
kc -n rec-copy delete clusters.postgresql.cnpg.io clean --wait=true --timeout=180s >/dev/null; take_back recovery--clean
pass "F3 the server's credential covers a good file with a false one; the locked version is underneath, and a recovery from the clean bucket gives the data of the moment"

step "F4: an object older than its first copy"
echo "contract of 2026" | s3 product put objects acme/contract-1
s3n copier copy-objects 2026-w01 | sed 's/^/  first week: /'
sleep 2; SINCE="$(now)"; echo "a later file" | s3 product put objects acme/file-2
s3n copier copy-objects 2026-w01-mon "$SINCE" | sed 's/^/  a day: /'
s3n copier copy-objects 2026-w02 | sed 's/^/  second week: /'
s3n root forget copies 2026-w01/ | sed 's/^/  the first copy has expired (removed by hand): /'
! s3n reader list copies "" | grep '^2026-w01/' >/dev/null || fail "the first copy is still there"
! s3n reader list copies 2026-w01-mon/ | grep contract-1 >/dev/null || fail "control: the daily copy holds the old object, so the weekly one proves nothing"
[ "$(s3n reader get copies 2026-w02/acme/contract-1)" = "contract of 2026" ] || fail "the old object has no copy any more"
pass "F4 an object uploaded before the first complete copy is in the second one; the daily copies alone would have lost it"
FINISHED=yes
echo; echo "tenant-recovery failures: F1 to F4 passed in $((SECONDS - started)) s"
