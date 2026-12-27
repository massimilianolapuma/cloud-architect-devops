#!/usr/bin/env bash
# C2 of ADR 0018 (trials T2 and T3), the half in which the hub `cad` is the target: a tenant arrives with real files, and
# another arrival is refused. The hub is the real one: chart, Argo CD, fence, CloudNativePG, OpenBao, tenant-manager.
#
# The other hub is the real tenant-manager on this computer (one-hub/peer.mjs) and one side of K2 to K4 in containers:
# the provisioner's real image, a PostgreSQL and a second OpenBao. **Its cluster is a stand-in**: its Jobs run because this
# script says so, not because a chart does.
#
#   mvin           arrives, is rehearsed, loaded and accepted, and works here
#   mvhome         lives here, leaves, and comes back for good
#   mvno           arrives, has a database already, and is refused
#   mvin-move      a living tenant whose name begins as that of mvin
#   mv-umbrella    never moves, runs and writes from the beginning to the end; its lost writes are counted (P5)
#
# The task runs testbed:down and the bootstrap first, with CAD_PODS_WAIT_SECONDS=120: the registry has to be empty.
# Needs .NET, Node, GnuPG, OpenSSL; about
# 1.5 GB of free disk above the floor. At the end the other side is removed for good, and mvin has to work without it. It uses the profile up: only the other hub onboards afterwards.
case "$-" in *x*) echo "refused: a trace (bash -x) would print passwords and tokens" >&2; exit 2 ;; esac
set -euo pipefail
PM="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=../control-plane/lib.sh
. "${PM}/../control-plane/lib.sh"
# shellcheck source=../gitops/bootstrap/parts.sh
. "${BOOT}/parts.sh"
STAND_IN="the cluster of the other hub; its service, its files, its PostgreSQL and its OpenBao are real"
shown() { pass "$1: $2 [real: cad with $3; stand-in: ${4:-$STAND_IN}]"; }
A=site-a B=site-b ID=mvin NO=mvno NEAR=mvin-move STAY=mv-umbrella HOME_ID=mvhome
PEER="${WORK}/peer"; mkdir -m 700 "$PEER"
STARTED=$SECONDS
# shellcheck source=one-hub/lib.sh
. "${PM}/one-hub/lib.sh"

# ------------------------------------------------------------------ an arrival at cad
LIST='["9.1","owner"]' # L12, added on 2026-12-27, NOT RUN YET: the logins that every arrival brings along
arrive() { # arrive [what a former life left here]: ID is prepared here, its pair is made, `arrival` is in both stores; sets TO and KEY
  local from
  b_api 200 GET "/tenants/${ID}/move/highest-generation"; from="$(jq .highestGeneration <<<"$B_BODY")"
  request 202 POST "/tenants/${ID}/move/arrival" "$T_OPERATOR" "$(jq -n --arg from "$B" --argjson g "$from" --arg c "$CHART" --arg n "Test ${ID}" --argjson l "$LIST" '{logins: $l, from: $from, sourceGeneration: $g, build: $c, displayName: $n, env: "test", tier: "standard", class: "customer", ring: "standard", encryptedColumns: ["public.orders.card"]}')"
  TO="$(jq .generation <<<"$BODY")"
  wait_for 900 "the Job that makes the pair" job_done "move-${ID}--pair-${TO}" || fail "no key pair: $(why_not "tenant-${ID}")"
  expect_eq "$(kc get namespace "tenant-${ID}" -o name --ignore-not-found)$(kc -n data get databases.postgresql.cnpg.io,databaseroles.postgresql.cnpg.io "tenant-${ID}" -o name --ignore-not-found 2>/dev/null)" "${1:-}" "what is there of a tenant that is only prepared"
  asked=0; until api POST "/tenants/${ID}/move/arrival/record" "$T_OPERATOR" '{}'; [ "$CODE" = 202 ]; do asked=$((asked + 1)); [ "$asked" -lt 30 ] || fail "\`arrival\` is not signed: ${CODE} $(jq -r .detail <<<"$BODY")"; sleep 5; done
  carry_to_b "${TO}/arrival"
  KEY="$(sed -n 's/^key: //p' <<<"$BODY")"; [ -n "$KEY" ] || setup_fail "the record \`arrival\` has no key"
  wait_for 600 "the file arriving applied" applied arriving || fail "arriving: $(why_not "tenant-${ID}")"
  expect_eq "$(shared postgres "SELECT rolcanlogin FROM pg_roles WHERE rolname = '$(login_role "$ID" 9.1)'")" f "L12: the login of release 9.1 while ${ID} arrives: made, and closed"
}
db_of() { echo "tenant_$(tr - _ <<<"$1")"; }
no_product_yet() { expect_eq "$(app_pods "$ID") $(kc -n "tenant-${ID}" get secret db-credentials -o name --ignore-not-found)" "0 " "${ID}, $1: Pods and a delivered credential"; }
run_job() { # run_job <mode> <label rehearsal or stop> <number>: the name of the Job
  kc -n provisioning get jobs -l "tenant.cad/id=${ID},tenant.cad/mode=$1,tenant.cad/$2=$3" -o json | jq -r '.items[0].metadata.name // empty'
}
there() { JOB="$(run_job "$@")"; [ -n "$JOB" ]; }
bring() { # bring <run> <folder of files> [folder of the result]: the result last, as move.sh does
  local f
  wait_for 300 "the Pod $(carry_pod "$1")" kc -n provisioning wait --for=condition=Ready "pod/$(carry_pod "$1")" --timeout=5s || fail "no folder for $1: $(why_not "tenant-${ID}")"
  for f in lists sealed dump; do in_folder "$1" sh -c 'cat > "$1.new" && mv "$1.new" "$1"' sh "/move/${f}" < "${2}/${f}"; done
  in_folder "$1" sh -c 'cat > /move/result.new && mv /move/result.new /move/result' < "${3:-$2}/result"
}
logs_of() { kc -n provisioning logs -l "batch.kubernetes.io/job-name=$1" --tail=4 2>&1 | tr '\n' ' ' | cut -c1-600; }
objects_in() { shared "$(db_of "$ID")" "SELECT (SELECT count(*) FROM pg_tables WHERE schemaname = 'public') || ' ' || (SELECT count(*) FROM pg_largeobject_metadata)"; }
mark_of_load() { shared postgres "SELECT coalesce(shobj_description(oid, 'pg_database'), '') FROM pg_database WHERE datname = '$(db_of "$ID")'"; }
# As both servers can say it, whatever their time zone and date style are.
SAME="SELECT (SELECT count(*) || ' ' || md5(string_agg(id || who || body || amount || extract(epoch FROM at), ',' ORDER BY id)) FROM orders WHERE id < 900000) || ' ' || (SELECT last_value || ' ' || is_called FROM invoice_no) || ' ' || md5(lo_get(4242))"
# The archiver may read which keys there are, and no value.
archiver() { # archiver <path>: the HTTP status
  local t
  kc -n control-plane create token platform-archiver --duration=10m > "${WORK}/sa.arch"
  t="$(bao_curl -sS -X POST --data-binary @<(jq -n --rawfile j "${WORK}/sa.arch" '{role: "platform-archiver", jwt: ($j | rtrimstr("\n"))}') "${BAO}/v1/auth/kubernetes/login" | jq -r '.auth.client_token // empty')"
  bao_curl -sS -o /dev/null -w '%{http_code}' -H @<(printf 'X-Vault-Token: %s\n' "$t") "${BAO}/v1/$1"
}

load_right() { # load_right <folder of files>: of the stop STOP at the other hub, already said by `copied`; sets OF_SOURCE
  wait_for 300 "the Job" there in stop "$STOP" || fail "no Job in: $(why_not "tenant-${ID}")"
  bring "in-${STOP}" "$1"
  wait_for 1800 "the Job ${JOB}" job_done "$JOB" || fail "the load: $(logs_of "$JOB")"
  peer "$(jq -nc --arg id "$ID" --arg q "$SAME" '{do: "sql", id: $id, sql: $q}')"
  OF_SOURCE="$(jq -r .out <<<"$PEER_SAID")"
  expect_eq "$(shared "$(db_of "$ID")" "$SAME")" "$OF_SOURCE" "rows, sequence and large object at both sides"
  peer "$(jq -nc --arg id "$ID" '{do: "sql", id: $id, sql: "SELECT card FROM orders WHERE id = 7"}')"
  [ "$(shared "$(db_of "$ID")" "SELECT card FROM orders WHERE id = 7")" != "$(jq -r .out <<<"$PEER_SAID")" ] || fail "an encrypted field is still the source's"
  expect_eq "$(shared "$(db_of "$ID")" "SELECT count(*) || ' ' || count(DISTINCT card) FROM orders WHERE card LIKE 'vault:v1:%'")" "1001 1001" "encrypted fields"
  # The erasures of the source, joined to this hub's list by a person.
  in_folder "in-${STOP}" cat /move/erasures-of-the-source.json | jq -c '{since: .list.since, lines: (.list.lines + [{at: "2026-03-01T00:00:00Z", table: "persons", column: "id", value: "erased-at-the-target"}])}' \
    | in_folder "in-${STOP}" sh -c 'cat > /move/erasures.json.new && mv /move/erasures.json.new /move/erasures.json'
  wait_for 300 "the run erasures" there erasures stop "$STOP" || fail "no Job erasures"
  wait_for 600 "the Job ${JOB}" job_done "$JOB" || fail "the erasures: $(logs_of "$JOB")"
  no_product_yet "loaded and not accepted"
  # What step 8 of move.sh asks: here it finds the end of the load and the server, and no backup, for this profile has no store for one.
  ASKED="$(node --input-type=module -e 'const { Hub } = await import(process.argv[1]); const [, , id, generation, stop] = process.argv;
    const hub = new Hub("site-a", { api: "http://unused", kubectl: ["kubectl", "--context", "cad"], exec: "nobody", erasures: {} });
    await hub.backupAfterLoad(id, Number(generation), Number(stop)).then((b) => console.log(JSON.stringify(b)), (e) => console.log(e.message));' "${PM}/hub.mjs" "$ID" "$TO" "$STOP")"
  case "$ASKED" in *"no completed base backup of data/shared was begun after the load, which ended at 20"*) ;; *) fail "the question about the first backup: ${ASKED}" ;; esac
  expect_eq "$(shared postgres "SELECT rolsuper::text || ' ' || rolcreaterole FROM pg_roles WHERE rolname = '$(db_of "$ID")'")" "false false" "the rights of the tenant's role"
}
accept_here() { # from the departure at the other hub to a tenant at work here
  request 409 POST "/tenants/${ID}/move/acceptance" "$T_OPERATOR" '{}' # nobody has departed
  b_api 202 POST "/tenants/${ID}/move/departure" "{\"to\":\"${A}\",\"generation\":${TO}}"
  carry_to_a "${TO}/departure"
  no_product_yet "with a departure and without an acceptance"
  ACCEPTED="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
  request 202 POST "/tenants/${ID}/move/acceptance" "$T_OPERATOR" '{}'
  carry_to_b "${TO}/taken"
  watch_acceptance
  # With two Applications the product is let go by a commit of its own, after the platform's part was seen applied.
  if [ "$(apps_of "tenant-${ID}" | wc -l | tr -d ' ')" = 2 ]; then
    expect_eq "$(events_of "$ID" | jq --argjson g "$TO" '[.[] | select(.generation == $g and .kind == "product-opened")] | length')" 1 "commits that let the product go"
  fi
  # L12: opened with the opening file, so nothing is waited for besides, and the sign-in works.
  expect_eq "$(logins_of "$ID") $(field "$ID" .loginsWait)" "${LIST} false" "L12: the logins of ${ID}"
  expect_eq "$(as_release "$ID" 9.1 'SELECT 1')" 1 "L12: a sign-in as release 9.1"
  note "L12: ready $(node -e 'console.log(Math.round((Date.now() - Date.parse(process.argv[1])) / 1000))' "$ACCEPTED") s after the acceptance was asked for, with a list"
  promote_test "$BUILD"
  wait_field "$ID" .product.chart "$CHART" 900 "the product at the target"
  wait_for 300 "a Pod of the product" kc -n "tenant-${ID}" wait --for=condition=Available deployment/app --timeout=5s || fail "no product at the target: $(why_not "tenant-${ID}")"
  expect_eq "$(kc -n "tenant-${ID}" get pods -l app.kubernetes.io/name=app -o json | jq --arg t "$ACCEPTED" '[.items[] | select(.metadata.creationTimestamp < $t)] | length')" 0 "Pods from before the acceptance"
  expect_eq "$(mark_of_load) $(archiver "transit/keys/tenant-${ID}--move-${TO}")" " 404" "mark and pair after the acceptance"
  not_accepting() { fresh_clone; ! grep -q '^accepting' "${WORK}/tenants/tenants/${ID}.yaml"; }
  wait_for 300 "the end of accepting" not_accepting || fail "the file still says accepting"
  wait_for 600 "account, Jobs and folder to go" no_runs || fail "left in provisioning: $(left_of_runs | tr '\n' ' ')"
  wait_for 120 "the volumes with the files to go" no_volumes || fail "a volume with files of a move stays"
  as_tenant "$ID" <<<"INSERT INTO orders (id, who, body, amount, at) VALUES (900001, 'x', 'after the move', 1, now())"
  expect_eq "$(as_tenant "$ID" <<<"SELECT count(*) FROM orders") $(field "$ID" .generation)" "100001 ${TO}" "rows and generation of the tenant at work"
  b_api 409 DELETE "/tenants/${ID}/suspension"
}

set_up containers

step "three tenants at cad, then the right to onboard goes to the other hub"
tenants_up "$NEAR" "$HOME_ID"
request 202 POST /id-lists "$T_OPERATOR" "{\"to\":\"${B}\"}"
request 200 GET /id-lists/1 "$T_READER"; b_api 202 POST /id-lists/received "$(record_in "${WORK}/api.out")"
api POST /tenants "$T_OPERATOR" "$(onboard_body mv-late standard test)"; expect_eq "$CODE" 409 "a new tenant at cad after its list of ids"
peer "{\"do\":\"build\",\"digest\":\"${CHART}\"}"
for id in "$ID" "$NO"; do peer "{\"do\":\"onboard\",\"id\":\"${id}\"}" 120; done
peer "{\"do\":\"tenant\",\"id\":\"${ID}\"}" 600
shown M4 "after the signed list of ids only the other hub onboards" "service and record store"

# ================================================================== a refused arrival (D5d)
step "an arrival that has a database already is refused"
ID="$NO"; arrive
expect_eq "$(shared postgres "SELECT count(*) FROM pg_database WHERE datname = '$(db_of "$ID")'") $(archiver "transit/keys/tenant-${ID}--move-${TO}")" "1 200" "database and pair of an arrival"
no_product_yet "arriving"

# ------------------------------------------------------------------ a move that lasts too long (added on 2026-12-27, NOT RUN YET)
step "a move that nobody ends is reported once, also after a restart"
LATE_WAS="$(kc -n control-plane get deployment tenant-manager -o json | jq -er '.spec.template.spec.containers[0].env[] | select(.name == "Observer__MoveLateMinutes") | .value')" || setup_fail "this tenant-manager does not know Observer__MoveLateMinutes: run task controlplane:up from this branch"
late_after() { kc -n control-plane set env deployment/tenant-manager "Observer__MoveLateMinutes=$1" >/dev/null; kc -n control-plane rollout status deployment/tenant-manager --timeout=300s >/dev/null; tm_forward; }
move_of() { api GET "/tenants/${ID}" "$T_READER"; jq -r '"\(.state) \(.move.late)"' <<<"$BODY"; }
late_events() { events_of "$ID" | jq -r '[.[] | select(.kind == "move-late") | "\(.detail.generation) \(.detail.countedFrom)"] | join(",")'; }
expect_eq "$(move_of) [$(late_events)]" "arriving false []" "a move of some minutes, with the limit of a day"
late_after 1
is_late() { [ "$(move_of)" = "arriving true" ]; }
wait_for 240 "the report" is_late || fail "L1: the move is not shown as late: ${BODY}"
kc -n control-plane logs deploy/tenant-manager --since=10m | grep -F "ALERT: the move of ${ID}" >/dev/null || fail "L1: no alert in the log"
kc -n control-plane rollout restart deployment/tenant-manager >/dev/null; kc -n control-plane rollout status deployment/tenant-manager --timeout=300s >/dev/null; tm_forward
wait_for 120 "the service after its restart" is_late || fail "L1: after a restart the time begins again: ${BODY}"
sleep 30 # three rounds of the observer
expect_eq "$(late_events)" "${TO} ${ID}/${TO}/arrival" "the event, once, counted from the signed arrival"
late_after "$LATE_WAS"
shown L1 "a move under way for longer than the limit: one event and one alert, counted from the signature of \`arrival\`, still one after a restart; the arrival goes on" "service, record store, signature"

SAID=""; end=$((SECONDS + 1200))
until api POST "/tenants/${ID}/move/refusal" "$T_OPERATOR" '{}'; [ "$CODE" = 202 ]; do
  expect_eq "$CODE" 409 "a refusal that is not at its end ($(jq -r '.detail // ""' <<<"$BODY"))"; SAID="$(jq -r .detail <<<"$BODY")"
  [ "$SECONDS" -lt "$end" ] || fail "the refusal does not end: ${SAID}; $(why_not "tenant-${ID}")"; sleep 10
done
expect_eq "$(shared postgres "SELECT (SELECT count(*) FROM pg_database WHERE datname = '$(db_of "$ID")') || ' ' || (SELECT count(*) FROM pg_roles WHERE rolname = '$(db_of "$ID")')")" "0 0" "database and role of the refused arrival"
expect_eq "$(archiver "transit/keys/tenant-${ID}--move-${TO}") $(archiver "transit/keys/tenant-${ID}")" "404 200" "its pair, and its own key, which stays"
# Its name comes through the role that lists names only; that a comparison calls it nobody's: t2.sh, K1. Added on 2026-12-27, NOT RUN YET.
"${PM}/../platform-recovery/read-transit-keys.sh" "$CTX" > "${WORK}/key-names.json" || fail "the names of the keys were not read"
expect_eq "$(jq -r --arg k "tenant-${ID}" '[.keys[] | select(startswith($k))] | join(" ")' "${WORK}/key-names.json")" "tenant-${ID}" "the names of its keys in the list for a comparison"
wait_for 300 "account and Jobs to go" no_runs || fail "left in provisioning: $(left_of_runs | tr '\n' ' ')"
fresh_clone; expect_eq "$(sed -n '/^move:/,$p' "${WORK}/tenants/tenants/${ID}.yaml")" 'move: "refused"' "the end of its tenant file"
carry_to_b "${TO}/refused"
shown D5 "database, credential and pair of a refused arrival are gone before \`refused\` is signed; the tenant's own key and an empty namespace stay" "service, chart, operator, Jobs, OpenBao"

# ================================================================== the arrival
step "an arrival, prepared beside others"
ID=mvin; arrive
no_product_yet "arriving"
promote_test "$BUILD"; sleep 45; no_product_yet "after the writer of releases has run"
expect_eq "$(objects_in)" "0 0" "objects in the new database"
shown A1 "prepared: only an account and the Job that makes the pair; arriving: an empty database, no credential, and no product although releases were written (T2)" "service, chart, fence, writer of releases, Argo CD, operator"

step "a rehearsal is loaded, compared and emptied"
b_api 202 POST "/tenants/${ID}/move/rehearsal" "{\"generation\":${TO},\"encryptedColumns\":[\"public.orders.card\"]}"; RUN="$(jq .move.rehearsal <<<"$B_BODY")"
FROM="$(b_api 200 GET "/tenants/${ID}" >/dev/null; jq .generation <<<"$B_BODY")"
peer "$(jq -nc --arg id "$ID" --argjson f "$FROM" --argjson t "$TO" --argjson n "$RUN" --arg k "$KEY" '{do: "rehearse", id: $id, generation: $f, to: $t, number: $n, publicKey: $k, name: "rehearsal"}')" 900
b_api 202 POST "/tenants/${ID}/move/copied" "{\"to\":\"${A}\",\"generation\":${TO},\"rehearsal\":${RUN}}"
carry_to_a "${TO}/copied-rehearsal-${RUN}"
bring "rehearsal-in-${RUN}" "${PEER}/files/rehearsal"
wait_for 120 "the Job" there in rehearsal "$RUN" || there rehearsal-in rehearsal "$RUN" || fail "no Job for the rehearsal: $(why_not "tenant-${ID}")"
wait_for 1800 "the Job ${JOB}" job_done "$JOB" || fail "the rehearsal: $(logs_of "$JOB")"
expect_eq "$(objects_in)" "0 0" "objects after the rehearsal"
case "$(mark_of_load)" in "loading:rehearsal:${RUN}:"*) ;; *) fail "the mark after a rehearsal: '$(mark_of_load)'" ;; esac
request 409 POST "/tenants/${ID}/move/acceptance" "$T_OPERATOR" '{}'
b_api 202 DELETE "/tenants/${ID}/move/rehearsal"
no_product_yet "after the rehearsal"
shown A2 "real files, sealed for the pair of cad: opened, loaded, every field under the key of cad, lists equal, and emptied again; it is not accepted (T3.1, T3.7)" "service, Job, volume, OpenBao, operator"

# ================================================================== the stop
step "the files of a stop; first others in their place"
b_api 202 POST "/tenants/${ID}/move/stop" "{\"generation\":${TO},\"encryptedColumns\":[\"public.orders.card\"]}"; STOP="$(jq .move.stop <<<"$B_BODY")"
peer "$(jq -nc --arg id "$ID" --argjson f "$FROM" --argjson t "$TO" --argjson n "$STOP" --arg k "$KEY" '{do: "out", id: $id, generation: $f, to: $t, number: $n, publicKey: $k, name: "out"}')" 900
b_api 202 POST "/tenants/${ID}/move/copied" "{\"to\":\"${A}\",\"generation\":${TO},\"stop\":${STOP}}"
carry_to_a "${TO}/copied-${STOP}"
# The files of the rehearsal: well made, with the public half that everybody may know, and not what was signed.
bring "in-${STOP}" "${PEER}/files/rehearsal" "${PEER}/files/out"
wait_for 300 "the Job" there in stop "$STOP" || fail "no Job in: $(why_not "tenant-${ID}")"
said_no() { grep -E 'is not the one|are not those|not the signed' <<<"$(logs_of "$JOB")" >/dev/null; }
wait_for 900 "a refusal" said_no || fail "files that were not signed: $(logs_of "$JOB")"
expect_eq "$(objects_in)" "0 0" "objects after files that were not signed"
request 409 POST "/tenants/${ID}/move/acceptance" "$T_OPERATOR" '{}'
in_folder "in-${STOP}" rm -f /move/result # before the Job is there again: it waits for this file
kc -n provisioning delete job "$JOB" --wait=true >/dev/null # a person, as the runbook says; Argo CD makes it again
shown A3 "files of a rehearsal in the place of a stop are refused by the Job before anything is loaded (T3.7)" "Job, service"

step "the right files, loaded beside living tenants"
load_right "${PEER}/files/out"
shown A4 "loaded beside others: rows, sequence, large object equal at both servers, which have other time zones; 1,001 fields under the key of cad; still no product (T2, T3.1)" "Jobs, volume, OpenBao, operator, chart"

# ================================================================== the acceptance
step "the departure and the acceptance"
accept_here
SAME_AS="$OF_SOURCE"
shown A5 "accepted: the product starts only then, with the data; account, Jobs and the Pod carry are gone before the tenant is ready, the folder goes after it; mark, pair and volume are gone (T3.6), and the source stays closed" "all of cad"

# ================================================================== a return that is accepted
step "${HOME_ID} leaves cad, and comes back for good"
ID="$HOME_ID"
CHART="$(field "$ID" .product.chart)"
give_logins "$ID" '["9.2","owner"]' # L12: the copy that it leaves here has a login that the arrival back does not name
arrive_there; order_stop; give_erasures "out-${STOP}"
wait_for 900 "the Job out" job_done "$OUT" || fail "the Job out of ${ID}: $(logs_of "$OUT")"
LINE="$(in_folder "out-${STOP}" cat /move/result)"; depart
peer "{\"do\":\"ready\",\"id\":\"${ID}\"}" 120
peer "{\"do\":\"tenant\",\"id\":\"${ID}\"}" 600 # its data there are made new: nothing was loaded from what left cad
FROM="$TO"
for who in "$T_OFF1" "$T_OFF2"; do request 202 POST "/tenants/${ID}/move/arrival/agreement" "$who" "{\"from\":\"${B}\",\"sourceGeneration\":${FROM}}"; done
arrive "namespace/tenant-${ID}"
expect_eq "$(objects_in)" "0 0" "objects in the new database: nothing of the old copy"
expect_eq "$(left_of_login "$ID" 9.2)" "0 0" "L12: the login of the old copy, and its objects"
b_api 202 POST "/tenants/${ID}/move/stop" "{\"generation\":${TO},\"encryptedColumns\":[\"public.orders.card\"]}"; STOP="$(jq .move.stop <<<"$B_BODY")"
peer "$(jq -nc --arg id "$ID" --argjson f "$FROM" --argjson t "$TO" --argjson n "$STOP" --arg k "$KEY" '{do: "out", id: $id, generation: $f, to: $t, number: $n, publicKey: $k, name: "home"}')" 900
b_api 202 POST "/tenants/${ID}/move/copied" "{\"to\":\"${A}\",\"generation\":${TO},\"stop\":${STOP}}"
carry_to_a "${TO}/copied-${STOP}"
load_right "${PEER}/files/home"
accept_here
shown A6 "a tenant that had left cad comes back, generation ${TO}: its old copy goes first, then it is loaded and accepted like any other" "all of cad"
ID=mvin

others_are_well
step "the audit log (T3.11)"
audit_is_clean "$(cat "${WORK}/sa.arch")"

# ================================================================== the source is gone (P9, as far as it goes with a stand-in)
step "the other side is switched off for good, and the tenant works on"
peer "{\"do\":\"traces\",\"id\":\"${ID}\"}"
peer_down || fail "the other side is not gone"
expect_eq "$(podman --connection "$MACHINE" ps -a --filter label=cad.piece=provider-migration --format '{{.Names}}')" "" "containers of the other side"
if curl -sS -o /dev/null --max-time 5 "$B_URL" 2>/dev/null; then fail "the service of the other side still answers"; fi
# Server and product start again without it.
uid_of() { kc -n "$1" get pods -l "$2" -o json | jq -r '[.items[].metadata.uid] | sort | join(",")'; }
SERVER_WAS="$(uid_of data cnpg.io/cluster=shared)"; APP_WAS="$(uid_of "tenant-${ID}" app.kubernetes.io/name=app)"
kc -n data delete pod shared-1 --wait=true >/dev/null
server_back() { [ "$(uid_of data cnpg.io/cluster=shared)" != "$SERVER_WAS" ] && kc -n data wait --for=condition=Ready pod/shared-1 --timeout=5s >/dev/null 2>&1 && shared postgres "SELECT 1" >/dev/null 2>&1; }
wait_for 300 "the database server" server_back || fail "the database server does not come back"
kc -n "tenant-${ID}" delete pods -l app.kubernetes.io/name=app --wait=true >/dev/null
app_back() { [ "$(uid_of "tenant-${ID}" app.kubernetes.io/name=app)" != "$APP_WAS" ] && kc -n "tenant-${ID}" wait --for=condition=Available deployment/app --timeout=5s >/dev/null 2>&1; }
wait_for 300 "the product" app_back || fail "the product does not start again: $(why_not "tenant-${ID}")"
as_tenant "$ID" <<<"INSERT INTO orders (id, who, body, amount, at) VALUES (900002, 'x', 'without the source', 1, now())"
expect_eq "$(as_tenant "$ID" <<<"SELECT count(*) FROM orders")" 100002 "rows of the tenant at work"
expect_eq "$(shared "$(db_of "$ID")" "$SAME")" "$SAME_AS" "the rows, the sequence and the large object that came from the source"
# Every encrypted field is opened with the key of cad. Nobody may do that now, so an administrator makes the account of a move for this look.
kc -n provisioning create serviceaccount "tenant-${ID}" >/dev/null; account_token "tenant-${ID}"
expect_eq "$(sign_in "${WORK}/sa.token")" 200 "the sign-in for the look"
for part in 0 1 2 3 4; do # OpenBao takes about a thousand strings in one request
  shared "$(db_of "$ID")" "SELECT json_build_object('batch_input', json_agg(json_build_object('ciphertext', card) ORDER BY id)) FROM orders WHERE card IS NOT NULL AND id > $((part * 250)) AND id <= $((part * 250 + 250))" > "${WORK}/fields.json"
  expect_eq "$(bao_may POST "transit/decrypt/tenant-${ID}" "@${WORK}/fields.json")" 200 "opening the fields: $(jq -c .errors "${WORK}/bao.said")"
  jq -r '.data.batch_results[].plaintext | @base64d' "${WORK}/bao.said"
done > "${WORK}/opened"
expect_eq "$(shasum -a 256 < "${WORK}/opened")" "$(for i in $(seq 1 1001); do echo "card ${i} é"; done | shasum -a 256)" "the 1,001 fields, opened"
expect_eq "$(bao_may POST "transit/decrypt/tenant-${ID}" "$(jq -c '{ciphertext: .field}' "${PEER}/traces.json")")" 400 "a field as the source had it, under the key of cad"
rm -f "${WORK}/bao.said" "${WORK}/fields.json" "${WORK}/opened"; kc -n provisioning delete serviceaccount "tenant-${ID}" >/dev/null
# What cad holds of the tenant: its file, all that is in its namespace, its objects elsewhere, OpenBao, the settings in the server.
fresh_clone
{ cat "${WORK}/tenants/tenants/${ID}.yaml"
  kc -n "tenant-${ID}" get secrets,configmaps,externalsecrets.external-secrets.io,secretstores.external-secrets.io,networkpolicies,deployments,jobs,pods -o yaml
  for ns in data provisioning; do kc -n "$ns" get secrets,jobs,externalsecrets.external-secrets.io -l "tenant.cad/id=${ID}" -o yaml; done
  kc -n data get databases.postgresql.cnpg.io,databaseroles.postgresql.cnpg.io,secrets "tenant-${ID}" "$(owner_secret "$ID")" --ignore-not-found -o yaml
  { kc -n "tenant-${ID}" get secrets -o json; kc -n data get secrets "$(owner_secret "$ID")" -o json; } | jq -r '(.items // [.])[] | .data // {} | .[] | @base64d'
  shared postgres "SELECT array_to_string(setconfig, ' ') FROM pg_db_role_setting s LEFT JOIN pg_database d ON d.oid = setdatabase LEFT JOIN pg_roles r ON r.oid = setrole WHERE '$(db_of "$ID")' IN (d.datname, r.rolname)"
  shared "$(db_of "$ID")" "SELECT srvname || ' ' || coalesce(array_to_string(srvoptions, ' '), '') FROM pg_foreign_server UNION ALL SELECT array_to_string(umoptions, ' ') FROM pg_user_mapping"
} > "${WORK}/holds"
[ "$(wc -c < "${WORK}/holds")" -gt 5000 ] || fail "what cad holds of ${ID} was not read"
grep -qF -- "$(password_of "$ID")" "${WORK}/holds" || fail "the look does not find even the password of cad, which is there"
for what in url address fingerprint password root ca field; do
  WORD="$(jq -r --arg w "$what" '.[$w]' "${PEER}/traces.json")"; [ "${#WORD}" -gt 8 ] || fail "no ${what} of the source to look for"
  if grep -qF -- "$WORD" "${WORK}/holds"; then fail "the ${what} of the source is in what cad holds of ${ID}"; fi
done
expect_eq "$(shared "$(db_of "$ID")" "SELECT (SELECT count(*) FROM pg_foreign_server) || ' ' || (SELECT count(*) FROM pg_subscription) || ' ' || (SELECT count(*) FROM orders WHERE card = '$(jq -r .field "${PEER}/traces.json")')")" "0 0 0" "foreign servers, subscriptions, and fields still as the source had them"
kc -n control-plane create token platform-archiver --duration=10m > "${WORK}/sa.arch"
KEYS="$(bao_curl -sS -X LIST -H @<(printf 'X-Vault-Token: %s\n' "$(bao_curl -sS -X POST --data-binary @<(jq -n --rawfile j "${WORK}/sa.arch" '{role: "platform-archiver", jwt: ($j | rtrimstr("\n"))}') "${BAO}/v1/auth/kubernetes/login" | jq -r .auth.client_token)") "${BAO}/v1/transit/keys" | jq -r --arg k "tenant-${ID}" '[.data.keys[] | select(. == $k or startswith($k + "--"))] | join(" ")')"
expect_eq "$KEYS" "tenant-${ID}" "the keys of the tenant in OpenBao"
kc -n provisioning create token provisioner --duration=10m > "${WORK}/sa.prov"
bao_curl -sS -X POST --data-binary @<(jq -n --rawfile j "${WORK}/sa.prov" '{role: "provisioner", jwt: ($j | rtrimstr("\n"))}') "${BAO}/v1/auth/kubernetes/login" | jq -r .auth.client_token > "${WORK}/bao.token"
expect_eq "$(bao_may GET "secret/metadata/moves/tenant-${ID}")" 404 "an entry of a stop in OpenBao"
expect_eq "$(bao_may GET "secret/data/tenants/tenant-${ID}/db")" 200 "its credential in OpenBao"
expect_eq "$(jq -j .data.data.password "${WORK}/bao.said" | shasum -a 256)" "$(password_of "$ID" | tr -d '\n' | shasum -a 256)" "the credential in OpenBao is the one that cad made"
rm -f "${WORK}/bao.said" "${WORK}/bao.token" "${WORK}/holds"
shown P9 "the other side stopped and removed, server and product started again: the tenant writes, its rows are the source's, 1,001 fields open; no address, key or credential of the source in its file, namespace, Secrets, OpenBao or database" "all of cad" "the source: a service, a record store and containers on the same machine, not a cluster. The signed records and the registry keep its name and hashes"

echo
echo "OK C2, cad as the target: ${N} cases in $((SECONDS - STARTED)) s."
echo "NOT SHOWN: a chart, Argo CD and a fence at the source; a late out or in on a cluster, and what the server's log says"
echo "  (T3.5, T3.8, T3.9: K3 and K4 show them on containers); move.sh with two persons;"
echo "  a first backup at the target (no store for backups here: step 8 found none, as it should); two clusters."
echo "The profile is used up: task testbed:down."
