#!/usr/bin/env bash
# P1 to P3 of ADR 0017, on the stage of up.sh: tenants and their backups, then the profile is DELETED, then the
# runbook, step by step, with the refusals that it owes. It takes the whole profile. Remove everything: down.sh.
set -euo pipefail
# shellcheck source=lib.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
require_machine "$ROOT"
trap finish EXIT
started=$SECONDS
E="${STATE}/expect" INC=INC-P2
pass() { echo "PASS $*"; }
expect_eq() { [ "$1" = "$2" ] || fail "$3: expected '$2', got '$1'"; }
[ -d "$STORE_DIR" ] || setup_fail "there is no stage: run up.sh"

bash "${PR}/before.sh"
bash "${PR}/archives.sh"

step "P2 the profile is deleted; the store outside it stays (T3)"
task -d "$ROOT" testbed:down >/dev/null 2>&1
if kc get nodes >/dev/null 2>&1; then fail "the profile still answers"; fi
expect_eq "$(pm ps -a --filter 'name=^cad$' --format '{{.Names}}')" "" "the node's container"
store_answers || fail "the store went with the profile"
expect_eq "$({ s3n root list backup; s3n root list archive; } | shasum)" "$(shasum < "${E}/objects")" "names in the store, before and after"
store_leaves_profile
store_answers || fail "the store does not answer on its own network"
pass "T3 the profile is gone, the store answers with the same $(wc -l < "${E}/objects" | tr -d ' ') objects"

# r <name> <step> [arguments]: a step that has to end well. no <name> <pattern> <step>...: one that has to refuse.
LOG="${STATE}/rebuild.log"
r() { local by="$1" rc=0; shift; REBUILD_BY="$by" bash "${PR}/rebuild.sh" "$INC" "$@" > "$LOG" 2>&1 || rc=$?
  if [ "$rc" != 0 ] || ! tail -n 1 "$LOG" | grep '^OK ' >/dev/null; then tail -n 40 "$LOG" >&2; fail "step $1, by ${by}, ended with ${rc}"; fi
  tail -n 1 "$LOG" | sed 's/^/  /'; }
no() { local by="$1" why="$2" rc=0; shift 2; REBUILD_BY="$by" bash "${PR}/rebuild.sh" "$INC" "$@" > "$LOG" 2>&1 || rc=$?
  [ "$rc" != 0 ] || fail "step $1 was not refused"
  grep -E "$why" "$LOG" >/dev/null || { tail -n 20 "$LOG" >&2; fail "step $1 was refused for another reason"; }
  note "$(grep -E "$why" "$LOG" | tail -n 1 | cut -c1-260)"; }

step "P2 steps 1 and 2"
r Ada 1 "$(cat "${E}/lost")" 0
no Ada "platform-29990102T000000Z.tar.gpg has no good signature by the key on paper" 2
r Cleo archive "$(cat "${E}/archive")" "the newer names are false: signatures, dates and a replay"
r Ada 2
no Ada "cannot be run here: the old hub" 3
no Ada "step 4 has not ended" 6
pass "P2a the newest file in the archive was false and was refused; a person named the right one, with a reason"

step "P2 steps 4, 6, 7: a new cluster, the repositories, Argo CD with nothing to sync"
r Ada 4
r Ada 6
expect_eq "$(kc -n gitops exec deploy/git -- git -C /srv/git/tenants.git rev-parse main </dev/null)" "$(cat "${E}/head")" "head of tenants.git"
r Ada 7
pass "P2b the last commit is the one from before the loss, nobody may write, and nothing syncs"

step "P2 step 8: one moment, the gap, a kill and somebody else"
no Ada "name the moment to come back to" 8
r Ada moment "$(cat "${E}/moment")"
no Ada "minutes would be lost, accepted 0" 8
no Ada "has begun step 8 twice without its end: somebody else goes on" 8
r Cleo accept 60
REBUILD_BY=Bea bash "${PR}/rebuild.sh" "$INC" 8 > "$LOG" 2>&1 & JOB=$!
half() { kc -n control-plane get clusters.postgresql.cnpg.io registry >/dev/null 2>&1; }
wait_for 600 "the first of the two databases" half || { tail -n 20 "$LOG" >&2; fail "step 8 did not begin"; }
# The step and everything that it started; its port-forwards end with it.
pkill -KILL -P "$JOB" 2>/dev/null || true; kill -KILL "$JOB" 2>/dev/null || true; wait "$JOB" 2>/dev/null || true
if kc -n openbao get clusters.postgresql.cnpg.io openbao-db >/dev/null 2>&1; then fail "the kill came too late: both databases were begun"; fi
no Cleo "Bea began step 8 .* has not ended" 8
r Cleo dead 8 "killed by this script"
# Cleo's try runs, and somebody gives an order: it is kept, and the step does not end on the file that it began with.
REBUILD_BY=Cleo bash "${PR}/rebuild.sh" "$INC" 8 > "${WORK}/step-8" 2>&1 & JOB=$!
cleo_runs() { incident read | jq -e 'any(.steps[]; .step == 8 and .by == "Cleo" and (.ended or .failed | not))' >/dev/null; }
until_ok 60 cleo_runs || { cat "${WORK}/step-8" >&2; fail "step 8 did not begin"; }
r Dora order pr-initech 1 suspend
rc=0; wait "$JOB" || rc=$?
[ "$rc" != 0 ] || fail "step 8 ended with OK, although an order was given while it ran"
grep "orders changed while step 8 ran" "${WORK}/step-8" >/dev/null || { tail -n 20 "${WORK}/step-8" >&2; fail "step 8 was refused for another reason"; }
note "$(tail -n 1 "${WORK}/step-8")"
expect_eq "$(incident read | jq -r '[.orders[] | "\(.tenant) \(.order) \(.by)"] | join(",")')" "pr-initech suspend Dora" "the order given while step 8 ran"
r Cleo 8
grep "an earlier try made it" "$LOG" >/dev/null || fail "the second try did not take over the first one's server"
expect_eq "$(sql control-plane registry registry <<<"SELECT state FROM tenants WHERE id = 'pr-initech'")" ready "pr-initech in the registry of the moment (older than its suspension)"
expect_eq "$(s3n root list backup | sort | comm -13 <(sort "${E}/objects") - | wc -l | tr -d ' ')" 0 "new files in the backups that were read"
pass "P2c the registry and OpenBao at one moment, after a refusal of the gap, a kill, and a change of hands; an order given while the step ran was kept"

step "P2 step 9: a torn copy of OpenBao is found, the whole one opens"
# Half of the rows as they were before the third tenant: what two halves of a backup from two times would be.
bao_sql() { sql openbao openbao-db "$1"; }
bao_sql postgres <<<"CREATE DATABASE older"
kc -n openbao exec -i openbao-db-1 -c postgres -- sh -c 'tar -xf - -O > /var/lib/postgresql/data/older.dump && pg_restore --no-owner --no-privileges -d older /var/lib/postgresql/data/older.dump && rm /var/lib/postgresql/data/older.dump' \
  < <( (archive_unseal "$(cat "${E}/archive-old")" >/dev/null; archive_unpack; tar -C "${OPENED}/archive/db" -cf - openbao-db.dump) )
mkdir "${WORK}/older"; cp "${OPENED}"/archive/{transit,known-list}.json "${WORK}/older/"
no Ada "not the one that INC-P2 recorded" 9 # the archive that is open here now is the old one
r Bea 2 # the recorded one again
bao_sql openbao <<<"CREATE TABLE whole AS TABLE openbao_kv_store"
bao_sql openbao <<<"DELETE FROM openbao_kv_store WHERE abs(hashtext(path || key)) % 2 = 0"
bao_sql older <<<"COPY (SELECT * FROM openbao_kv_store WHERE abs(hashtext(path || key)) % 2 = 0) TO STDOUT" | kc -n openbao exec -i openbao-db-1 -c postgres -- psql -X -v ON_ERROR_STOP=1 -q -d openbao -c "COPY openbao_kv_store FROM STDIN"
no Ada "this copy of OpenBao is not whole, and was stopped" 9
expect_eq "$(kc -n openbao get pods -l app.kubernetes.io/name=openbao -o name)" "" "Pods of the torn OpenBao"
bao_sql openbao <<<"TRUNCATE openbao_kv_store; INSERT INTO openbao_kv_store SELECT * FROM whole; DROP TABLE whole"
bao_sql postgres <<<"DROP DATABASE older WITH (FORCE)"
# First beside what the older archive kept outside: it has the key of gone-pr, purged since, and none of pr-globex.
mkdir "${WORK}/right"; cp "${OPENED}"/archive/{transit,known-list}.json "${WORK}/right/"; cp "${WORK}"/older/* "${OPENED}/archive/"
r Bea 9
tail -n 1 "$LOG" | grep "3 living tenants with both parts: 0 wrong; 1 purged since the archive" >/dev/null || fail "step 9 did not count gone-pr as purged since the archive"
cp "${WORK}"/right/* "${OPENED}/archive/"
# P2f, added on 2026-12-27, NOT RUN YET: a hub that one tenant has left, and to which another one is moving. OpenBao is
# open now, with its roles: it gets the pair of a move, made as the move's own Job makes it. The two rows are written by
# hand, as tenant-manager writes them: this proof has no second hub. Step 9 then reads both as in a real rebuild.
bao_as() { # bao_as <service account> <role> <method> <path> [body]: the status, signed in from provisioning
  local t; t="$(kc -n provisioning create token "$1" --duration=10m)" || fail "no token for $1"
  t="$(printf '{"role":"%s","jwt":"%s"}' "$2" "$t" | bao_curl -fsS -X POST --data-binary @- "${BAO}/v1/auth/kubernetes/login" | jq -er .auth.client_token)" || fail "OpenBao does not take the sign-in of $1"
  printf '%s' "${5:-}" | bao_curl -sS -o /dev/null -w '%{http_code}' -X "$3" -H @<(printf 'X-Vault-Token: %s\n' "$t") --data-binary @- "${BAO}/v1/$4"
}
PAIR=transit/keys/tenant-pr-come--move-2
registry_sql() { sql control-plane registry registry; }
bao_connect; kc -n provisioning create serviceaccount tenant-pr-come >/dev/null
expect_eq "$(bao_as tenant-pr-come tenant-move POST "$PAIR" '{"type":"rsa-4096"}')" 200 "the pair of a move"
no Cleo "pr-come: in OpenBao and not in the registry" 9 # control: nobody knows its tenant
registry_sql <<'ROWS'
INSERT INTO tenants (id, display_name, env, tier, cluster, class, ring, state, generation, updated_at, hub_move)
  VALUES ('pr-come', 'Arrives', 'test', 'standard', 'in-cluster', 'customer', 'standard', 'arriving', 2, now(),
    '{"Hub":"site-b","HubGeneration":1,"Build":"sha256:0","Stored":false,"Accepted":false,"Rehearsing":false,"HasDeparted":false,"Taken":false}');
UPDATE tenants SET state = 'departed', hub_move = jsonb_build_object('Stop', 1, 'Hub', 'site-b', 'HubGeneration', 2, 'Paper', E'x\nkind: departure\nx',
    'Stored', true, 'HasDeparted', true, 'Taken', true, 'Accepted', false, 'Rehearsing', false) WHERE id = 'pr-acme';
ROWS
r Dora 9
tail -n 1 "$LOG" | grep "3 living tenants with both parts: 0 wrong" >/dev/null || fail "step 9 with a departed tenant and a move under way"
# As it was: the rows, the pair and its account.
registry_sql <<<"DELETE FROM tenants WHERE id = 'pr-come'; UPDATE tenants SET state = 'ready', hub_move = NULL WHERE id = 'pr-acme'"
bao_connect
expect_eq "$(bao_as provisioner provisioner POST "${PAIR}/config" '{"deletion_allowed":true}' | cut -c1)$(bao_as provisioner provisioner DELETE "$PAIR")" 2204 "the pair, deleted as at the end of a move"
kc -n provisioning delete serviceaccount tenant-pr-come >/dev/null
pass "P2f step 9 opens the OpenBao of a hub that a tenant has left and to which another one is moving; the pair of a tenant that nobody knows is refused"

bea_takes() { # Bea's step 9 runs, and OpenBao has its mark
  REBUILD_BY=Bea bash "${PR}/rebuild.sh" "$INC" 9 > "${WORK}/step-9" 2>&1 & JOB=$!
  has_taken() { local id; id="$(incident read | jq -er '[.steps[] | select(.step == 9 and .by == "Bea" and (.ended or .failed | not)) | .id][0] // empty')" && [ -n "$id" ] && [ "$(bao_mark "$(bao_sts)")" = "$id" ]; }
  until_ok 120 has_taken || { cat "${WORK}/step-9" >&2; fail "step 9 did not take OpenBao"; }
}
bea_ends() { # bea_ends <pattern>...: without OK, and she says why
  local rc=0 p; wait "$JOB" || rc=$?
  [ "$rc" != 0 ] || fail "a try that OpenBao does not belong to any more ended with OK"
  for p in "$@"; do grep "$p" "${WORK}/step-9" >/dev/null || { tail -n 20 "${WORK}/step-9" >&2; fail "step 9 does not say: ${p}"; }; done
}
replicas() { kc -n openbao get statefulset openbao -o jsonpath='{.spec.replicas}'; }
# Another try's mark appears while she runs: she stops, and OpenBao does not.
bea_takes
kc -n openbao annotate statefulset openbao cad.recovery/try=another --overwrite >/dev/null
bea_ends "another try has taken OpenBao" "it is left alone"
expect_eq "$(replicas)" 1 "OpenBao of another try"
# She is called dead, and nobody has gone on: she stops what she had opened, and closes her envelopes.
bea_takes
r Dora dead 9 "she does not answer"
bea_ends "called dead by Dora" "OpenBao was stopped"
expect_eq "$(replicas)" 0 "OpenBao that nobody else has"
[ ! -e "$OPENED" ] || fail "the try that was called dead left its envelopes open"
note "called dead: with another try's mark OpenBao went on, without a successor it was stopped"
r Cleo 2
r Cleo 9
tail -n 1 "$LOG" | grep "0 purged since the archive" >/dev/null || fail "step 9 beside the right archive counts a purge"
pass "P2d a tenant purged between the archive and the loss does not make a whole copy refused; the torn copy opened, and was refused by what the checks read; the whole one passed, old tokens and the root token are gone; a try left another one's OpenBao alone, and stopped its own when it was called dead"

step "P2 steps 10 to 12: the list, a head that moved, the list again"
r Bea 10
LIST=""
compare() { r Bea 11 --move-records none:Bea in-cluster=lost; LIST="$(sed -n 's/^OK step 11: list \([^,]*\),.*/\1/p' "$LOG")"; }
sign() { local w; for w in rita sara; do GNUPGHOME="${STATE}/people/${w}" gpg --batch --quiet --yes --armor --local-user "${w}@cad.local" --output "${LIST}.${w}.asc" --detach-sign "$LIST"; done; }
verdicts() { awk '/^pr-/ { v = v (v ? " " : "") $1 ":" $4 "/" $3 } END { print v }' "$LIST"; }
WANT="pr-acme:SUSPENDED/1 pr-globex:SUSPENDED/1 pr-initech:SUSPENDED/1"
compare; expect_eq "$(verdicts)" "$WANT" "the list"
sed 's/^/  | /' "$LIST"
expect_eq "$(awk '/^pr-/ { at = $1 } /^  data / { print at, $2 }' "$LIST" | paste -sd ' ' -)" "pr-acme gone, pr-globex gone, pr-initech gone," "what the list says of the data"
grep -A3 '^pr-initech' "$LIST" | grep 'suspended/1' >/dev/null || fail "the list does not show the copy that knew of the suspension of pr-initech"
sign
# A commit of the old service, on its way since before the loss, arrives after the signature.
(
  umask 077; H="${WORK}/late-home"; mkdir "$H"
  secret_field control-plane tenant-manager-gpg private-key | GNUPGHOME="$H" gpg --batch --quiet --import 2>/dev/null
  git clone --quiet "${OPENED}/archive/git/tenants.bundle" "${WORK}/late" -b main
  GNUPGHOME="$H" git -C "${WORK}/late" -c user.name=tenant-manager -c user.email=tenant-manager@cad.local commit --quiet --allow-empty "-S$(secret_field control-plane tenant-manager-gpg fingerprint)" -m "tenant(pr-acme): update"
  gpgconf --homedir "$H" --kill all >/dev/null 2>&1 || true
  git -C "${WORK}/late" bundle create --quiet "${WORK}/late.bundle" main
)
tar -C "$WORK" -cf - late.bundle | kc -n gitops exec -i deploy/git -- sh -c 'tar -C /tmp -xf - && git -C /srv/git/tenants.git fetch --quiet /tmp/late.bundle main:main && rm /tmp/late.bundle'
no Bea "moved since the list was made" 12 "$LIST" "${LIST}.rita.asc" "${LIST}.sara.asc"
expect_eq "$(sql control-plane registry registry <<<"SELECT string_agg(state, ' ') FROM tenants WHERE id <> 'gone-pr'")" "ready ready ready" "rows after the refusal"
OLD="$LIST"; compare; expect_eq "$(verdicts)" "$WANT" "the second list"
no Bea "$(basename "$OLD").rita.asc: no good signature of this list" 12 "$LIST" "${OLD}.rita.asc" "${OLD}.sara.asc"
sign
r Cleo 12 "$LIST" "${LIST}.rita.asc" "${LIST}.sara.asc"
expect_eq "$(sql control-plane registry registry <<<"SELECT string_agg(DISTINCT state || ' ' || data_gone, ',') FROM tenants WHERE id <> 'gone-pr'")" "suspended gone" "rows after the list was written"
pass "P2e exactly the expected list; refused on a head that moved and with the signatures of another list; then written"

step "P3 step 14: the shared server, then the tenants"
no Cleo "no living tenant of the registry has tenant_pr_stray \(database, role\)" 14
apps="$(kc -n argocd get applications -o name)"; expect_eq "$apps" "" "Applications after the refusal"
r Dora extra tenant_pr_stray remove "nobody knows it, and it is empty"
r Cleo 14
expect_eq "$(sql data shared postgres <<<"SELECT (SELECT count(*) FROM pg_database WHERE datname = 'tenant_pr_stray') + (SELECT count(*) FROM pg_roles WHERE rolname = 'tenant_pr_stray')")" 0 "tenant_pr_stray after the order"
pass "P3 a database that no tenant has stopped step 14 before the first sync, until a named person ordered its removal"
bash "${PR}/after.sh"

step "P3 step 15: backups again, and what the whole took"
# Killed when the first server archives and has no base backup yet: the second try may not pass over that server.
REBUILD_BY=Cleo bash "${PR}/rebuild.sh" "$INC" 15 > "$LOG" 2>&1 & JOB=$!
archiving() { kc -n control-plane get clusters.postgresql.cnpg.io registry -o json | jq -e '.spec.plugins | length > 0' >/dev/null; }
wait_for 300 "the registry to get its plugin" archiving || { tail -n 20 "$LOG" >&2; fail "step 15 did not begin"; }
pkill -KILL -P "$JOB" 2>/dev/null || true; kill -KILL "$JOB" 2>/dev/null || true; wait "$JOB" 2>/dev/null || true
phase="$(backup_phase control-plane registry-inc-p2)"; [ "$phase" != completed ] || fail "the kill came too late: the registry has its base backup"
r Dora dead 15 "killed by this script"
r Cleo 15
for s in $SERVERS; do of_server "$s"; expect_eq "$(backup_phase "$NS" "${SRV}-inc-p2")" completed "the base backup of ${SRV}"; done
[ ! -e "$OPENED" ] || fail "the opened envelopes are still on this computer after step 15"
expect_eq "$(s3n root list backup | grep -c '/inc-p2/base/.*/backup.info$')" 3 "base backups of the rebuilt servers, in folders of their own"
s3n root list backup | sort > "${WORK}/now"
expect_eq "$(grep '/' "${E}/objects" | sort | comm -23 - "${WORK}/now" | wc -l | tr -d ' ')" 0 "files of the old backups that are gone"
REBUILD_BY=Cleo bash "${PR}/rebuild.sh" "$INC" show | sed -n '/^step /p' | sed 's/^/  /'
bash "${BOOT}/check.sh" > "${STATE}/bootstrap-check.log" 2>&1 || { tail -n 20 "${STATE}/bootstrap-check.log" >&2; fail "the assertions of the bootstrap do not hold on the rebuilt platform"; }
tail -n 1 "${STATE}/bootstrap-check.log" | sed 's/^/  /'
pass "P3d after a step 15 that was killed the second one ended it; nothing of the envelopes is open; the three servers archive into new folders, the old ones are whole; the bootstrap's own assertions hold on the rebuilt platform"
disk "the end" 2048
FINISHED=yes
echo; echo "OK P1 to P3 passed in $((SECONDS - started)) s"
