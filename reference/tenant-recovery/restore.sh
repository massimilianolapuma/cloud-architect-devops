#!/usr/bin/env bash
# One step of the restore of a tenant (RUNBOOK.md, ADR 0016).
#   restore.sh <incident> <step> --by <name> [options]
#    1  --tenant <id> --question-file <file>      one SQL expression: false on the damaged data, true on good data
#    2  --moment 2026-12-24T14:30:00+01:00 [--confirm <the moment in UTC, as the first run says it>]
#    4  --owner <name>                            the product's owner, who says "this is our data"
#    6  --signed tenant:<name> --signed release:<name>   or   --refused-by <name>
#    9  [--back]                                  the way back, for a copy, until step 10 is started
#   10, 11  --decided-by <name> --decision-file <file>
#   13  --accepted-by <name>
# The last line begins with OK. If it does not, run the step again. Everything a second person needs is in the
# incident file. Exit 3: refused, the live database is as it was, but steps 3 and 8 may have made or dropped
# something (RUNBOOK.md); 2: waits for a confirmation.
set -euo pipefail
# shellcheck source=lib.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
usage() { sed -n '2,13p' "$0" >&2; exit 64; }
[ $# -ge 2 ] || usage
INC="$1" STEP="$2"; shift 2
case "$STEP" in [1-9] | 1[0-4]) ;; *) usage ;; esac
BY="" TENANT="" QUESTION="" MOMENT="" CONFIRM="" OWNER="" SIGNED='[]' REFUSED="" BACK=no DECIDED="" DECISION="" ACCEPTED=""
while [ $# -gt 0 ]; do
  case "$1" in --back) BACK=yes; shift; continue ;; esac
  [ $# -ge 2 ] || usage
  case "$1" in
    --by) BY="$2" ;; --tenant) TENANT="$2" ;; --question-file) QUESTION="$(cat "$2")" ;; --moment) MOMENT="$2" ;; --confirm) CONFIRM="$2" ;;
    --owner) OWNER="$2" ;; --signed) SIGNED="$(jq -c --arg s "$2" '. + [$s]' <<<"$SIGNED")" ;; --refused-by) REFUSED="$2" ;;
    --decided-by) DECIDED="$2" ;; --decision-file) DECISION="$(cat "$2")" ;; --accepted-by) ACCEPTED="$2" ;; *) usage ;;
  esac
  shift 2
done
require_machine "$ROOT" >/dev/null
trap finish EXIT
[ -d "$STATE" ] || setup_fail "no ${STATE}: run up.sh"
rules names "$(j "$INC")" '"any"' >/dev/null # the incident's id, before it is part of a path

RESULT="" SET='{}'
f() { jq -r "$1 // empty" <<<"$FILE"; }
save() { incident_put "$INC" <<<"$FILE"; }
set_() { SET="$(jq -c --arg k "$1" --argjson v "$2" '. + {($k): $v}' <<<"$SET")"; }
person() { rules sign '{}' "$(jq -n --arg p "$1" '{refusedBy: $p}')" >/dev/null; } # refuses what is not a name
ask() { # ask <namespace> <server> <database>: the question, read only, with the tenant's own rights
  printf 'BEGIN READ ONLY;\nSELECT (%s)::boolean::text;\nROLLBACK;\n' "$(f .question)" | tsql "$1" "$2" "$DB" "$3"
}
load_file() { # what the steps before have written
  ID="$(f .tenant)" ACT="$(f .act)" AT="$(f .momentUtc)" DB="$(f .names.db)" RESTORED="$(f .names.restored)" DAMAGED="$(f .names.damaged)"
  SRC_NS="$(f .copy.ns)" SRC="$(f .copy.server)" LIVE_NS="$(f .live.ns)" LIVE_SERVER="$(f .live.server)"
}

step_1() {
  local answer
  sync_clone tenants
  [ -f "$(file_of "$ID")" ] || refuse "tenant ${ID} has no file: a purged tenant is not restored by this runbook"
  live "$ID"
  answer="$(ask "$LIVE_NS" "$LIVE_SERVER" "$DB")"
  [ "$answer" = false ] || refuse "the question has to be false on the damaged data; there it is '${answer:-null}'"
  RESULT="${INC} is open for ${ID}; the question is false on the damaged data; earlier incidents: $(f '.earlier | join(" ")' | grep . || echo none). The hold is asked of the custodian by voice: not built"
}

step_2() {
  local m before today act path first need have
  [ -n "$MOMENT" ] || usage
  m="$(rules parseMoment "$(j "$MOMENT")" "$(j "$(now)")")"
  AT="$(jq -r .utc <<<"$m")"
  sync_clone tenants
  before="$(tenant_at "$ID" "$AT")"; today="$(tenant_json "$ID")"
  act="$(rules decideAct "$before" "$today")"
  live "$ID"
  if [ "$(jq -r .tier <<<"$before")" = premium ]; then path="$(jq -r '.databaseServer // "tenant-\(.id)"' <<<"$before")"; else path="$(archive_path rec-data shared)"; fi
  first="$(s3n reader backups "$path" | jq -sr '.[0].end // empty')"
  [ -n "$first" ] || refuse "the store has no complete base backup of ${path}"
  jq -en --arg a "$first" --arg b "$AT" '$a[0:19] < $b[0:19]' >/dev/null || refuse "the oldest base backup of ${path} ends at ${first}, after the moment"
  need="$(size_kb "$LIVE_NS" "$LIVE_SERVER" "$DB")"; need=$((need * 2)); have="$(free_kb "$LIVE_NS" "$LIVE_SERVER")"
  [ "$have" -gt "$need" ] || refuse "space: ${LIVE_NS}/${LIVE_SERVER} has ${have} KB free, twice the database is ${need} KB"
  echo "The moment: ${AT} in UTC, $(jq -r .given <<<"$m") as given, $(jq -r .ago <<<"$m")."
  echo "The act: ${act}. From the backups of ${path}, into $([ "$act" = switch ] && echo "a new server beside ${LIVE_SERVER}" || echo "${LIVE_NS}/${LIVE_SERVER}"). Space: enough."
  if [ "$CONFIRM" != "$AT" ]; then
    echo "Not confirmed yet. Read it aloud; if it is right, run the step again with --confirm ${AT}"; FINISHED=yes; exit 2
  fi
  # Another moment than the one before: its copy goes now, because the new act may put its own somewhere else.
  if [ -n "$SRC" ] && [ "$(f .momentUtc)" != "$AT" ]; then note "the copy of $(f .momentUtc), if there is one, is removed"; remove_copy; remove_access; fi
  set_ momentUtc "$(j "$AT")"; set_ momentGiven "$(j "$(jq -r .given <<<"$m")")"; set_ act "$(j "$act")"
  set_ live "$(jq -n --arg n "$LIVE_NS" --arg s "$LIVE_SERVER" '{ns: $n, server: $s}')"
  set_ backups "$(j "$path")"
  if [ "$act" = switch ]; then set_ copy "$(jq -n --arg n "tenant-${ID}" --arg s "$(f .names.server)" '{ns: $n, server: $s}')"
  else set_ copy "$(jq -n --arg s "$(f .names.copy)" '{ns: "rec-copy", server: $s}')"; fi
  RESULT="${AT}, act ${act}, space enough"
}

no_pods() { [ -z "$(kc -n "$1" get pods -l "cnpg.io/cluster=$2" -o name)" ]; }
remove_copy() { # the recovered server and its volume
  local pv
  kc -n "$SRC_NS" delete clusters.postgresql.cnpg.io "$SRC" --ignore-not-found --wait=true --timeout=180s >/dev/null
  until_ok 120 no_pods "$SRC_NS" "$SRC" || fail "Pods of ${SRC_NS}/${SRC} are still there"
  # The class of a premium volume keeps it (Retain): only then is one still Released here.
  for pv in $(kc get pv -o json | jq -r --arg n "$SRC_NS" --arg s "$SRC" '.items[] | select(.spec.claimRef.namespace == $n and .spec.claimRef.name == ($s + "-1") and .status.phase == "Released") | .metadata.name'); do
    kc patch pv "$pv" --type merge -p '{"spec":{"persistentVolumeReclaimPolicy":"Delete"}}' >/dev/null
  done
}

remove_access() { # what let the recovered server reach the store
  kc -n "$SRC_NS" delete networkpolicy "allow-cnpg-operator--${INC}" "allow-cnpg-apiserver-egress--${INC}" "allow-backup-store-egress--${INC}" --ignore-not-found >/dev/null
  kc -n "$SRC_NS" delete objectstores.barmancloud.cnpg.io "recovery--${INC}" --ignore-not-found >/dev/null
  kc -n "$SRC_NS" delete secret "recovery--${INC}--s3" "recovery--${INC}--ca" --ignore-not-found >/dev/null
  take_back "recovery--${INC}"
}

step_3() {
  local spec t0=$SECONDS policy others until
  until="$(utc_in "$WINDOW_COPY_HOURS")"
  if [ "$ACT" = switch ]; then
    # The tenant's network rules select the server of its file. Until the file names the new one, it has its own.
    policy="$(kc -n "$SRC_NS" get networkpolicy allow-cnpg-operator allow-cnpg-apiserver-egress allow-backup-store-egress -o json)"
    jq --arg s "$SRC" --arg i "$INC" '{apiVersion: "v1", kind: "List", items: [.items[] | {apiVersion, kind,
      metadata: {name: (.metadata.name + "--" + $i), namespace: .metadata.namespace, labels: {"cad.piece": "tenant-recovery"}},
      spec: (.spec | .podSelector.matchLabels["cnpg.io/cluster"] = $s)}]}' <<<"$policy" | kc apply -f - >/dev/null
  fi
  # Reads the folder of this server only, and with the custodian's copy of the key. Made once: another secret under a
  # recovery that runs would stop it.
  kc -n "$SRC_NS" get objectstores.barmancloud.cnpg.io "recovery--${INC}" >/dev/null 2>&1 \
    || object_store "$SRC_NS" "recovery--${INC}" "lent:$(f .backups)" custodian-keys "$(f .backups | sed 's/--.*//')"
  if kc -n "$SRC_NS" get clusters.postgresql.cnpg.io "$SRC" >/dev/null 2>&1; then
    if [ "$(kc -n "$SRC_NS" get clusters.postgresql.cnpg.io "$SRC" -o json | jq -r '.metadata.annotations["cad.recovery/moment"]')" != "$AT" ]; then
      note "a copy of another moment is there: removed"; remove_copy
    fi
  fi
  if ! kc -n "$SRC_NS" get clusters.postgresql.cnpg.io "$SRC" >/dev/null 2>&1; then
    disk "the recovery"
    spec="$(kc -n "$LIVE_NS" get clusters.postgresql.cnpg.io "$LIVE_SERVER" -o json)"
    recovered_server "$spec" "$SRC_NS" "$SRC" "$(f .backups)" "recovery--${INC}" "$AT" "$([ "$ACT" != switch ] || echo "$DB")" \
      | jq --arg u "$until" '.metadata.annotations["cad.recovery/delete-after"] = $u' | kc create -f - >/dev/null # dated from the start: this step can still fail
  fi
  until_ok 600 healthy "$SRC_NS" "$SRC" || fail "${SRC_NS}/${SRC} is not healthy after 600 s: $(kc -n "$SRC_NS" get clusters.postgresql.cnpg.io "$SRC" -o jsonpath='{.status.phase}'). Read the log of its recovery Pod; \"no target backup found\" can mean the wrong key"
  if [ "$ACT" = switch ]; then
    others="$(tenant_dbs "$SRC_NS" "$SRC" | tr '\n' ' ')"
    [ "$others" = "${DB} " ] || refuse "a switch is for a server with this tenant alone; ${SRC} holds: ${others}"
  fi
  kc -n "$SRC_NS" annotate clusters.postgresql.cnpg.io "$SRC" "cad.recovery/delete-after=${until}" --overwrite >/dev/null
  set_ copyDeleteAfter "$(j "$until")"
  RESULT="1 of 1 ready: ${SRC_NS}/${SRC}, after $((SECONDS - t0)) s; to be deleted by ${until}"
}

step_4() {
  local gap answer
  person "$OWNER"
  gap="$(sql "$SRC_NS" "$SRC" recovery_check <<<"SELECT round(extract(epoch FROM timestamptz '${AT}' - max(at))) FROM beat")"
  { [ -n "$gap" ] && [ "$gap" -ge 0 ] && [ "$gap" -lt 120 ]; } || fail "the last row of recovery_check is ${gap:-?} s before the moment, not less than 120"
  kc -n "$SRC_NS" exec "${SRC}-1" -c postgres -- pg_amcheck -d "$DB" --install-missing </dev/null || fail "pg_amcheck found damage"
  # Or it enters the dump, and the load as the tenant's role fails.
  admin "$SRC_NS" "$SRC" "$DB" <<<'SET client_min_messages = warning; DROP EXTENSION IF EXISTS amcheck'
  answer="$(ask "$SRC_NS" "$SRC" "$DB")"
  [ "$answer" = true ] || fail "the question is '${answer:-null}' on the copy: choose another moment (step 2 again)"
  set_ dataOwner "$(j "$OWNER")"
  RESULT="last row ${gap} s before the moment, no damage found, the question is true, ${OWNER} says it is their data"
}

erasures_now() { local l; l="$(erasures "$ID")" || return 1; openssl dgst -sha256 -r <<<"$l" | cut -d' ' -f1; } # the list, as one word
# clean_copy: sets rows, purged and list. The list is read first: a line that comes meanwhile counts as new.
clean_copy() {
  local r2 p2
  list="$(erasures_now)"
  rows="$(clean "$SRC_NS" "$SRC" "$DB" "$ID" "$AT")"; purged="$(drop_purged "$SRC_NS" "$SRC" "$AT")"
  r2="$(clean "$SRC_NS" "$SRC" "$DB" "$ID" "$AT")"; p2="$(drop_purged "$SRC_NS" "$SRC" "$AT")"
  [ "${r2} ${p2}" = "0 0" ] || fail "a second run still found ${r2} rows and ${p2} databases"
}
step_5() {
  local rows purged list how
  clean_copy
  if [ "$ACT" = switch ]; then how="$(rewrite "$SRC_NS" "$SRC" "$DB" "$ID")"; how="tables rewritten, log file ${how} closed"
  else how="tables not rewritten: only a dump leaves this server"; fi
  set_ cleaned "$(jq -n --argjson r "$rows" --argjson p "$purged" '{rows: $r, databases: $p}')"
  set_ cleanedList "$(j "$list")"
  RESULT="${rows} rows erased, ${purged} databases of purged tenants dropped; a second run says 0 and 0; ${how}"
}

step_6() {
  FILE="$(rules sign "$FILE" "$(jq -n --argjson s "$SIGNED" --arg r "$REFUSED" '{signatures: $s} + (if $r == "" then {} else {refusedBy: $r} end)')")"
  if [ -n "$REFUSED" ]; then RESULT="refused by ${REFUSED}: go to step 14"
  else RESULT="signed by $(f '[.approvals[] | "\(.by) (\(.role))"] | join(" and ")') under ${AT} and the loss of what came after. Written down, not verified"; fi
}

sessions() { sql "$1" "$2" postgres <<<"SELECT count(*) FROM pg_stat_activity WHERE datname = '${DB}'"; }
no_login() { [ "$(sql "$LIVE_NS" "$LIVE_SERVER" postgres <<<"SELECT count(*) FROM pg_roles WHERE rolname ~ '^${DB}(__r_[0-9_]+)?\$' AND rolcanlogin")" = 0 ]; }
no_sessions() { [ "$(sessions "$LIVE_NS" "$LIVE_SERVER")" = 0 ]; }
asleep() { kc -n "$1" get clusters.postgresql.cnpg.io "$2" -o json | jq -e '[.status.conditions[]? | select(.type == "cnpg.io/hibernation")][0].status == "True"' >/dev/null && no_pods "$1" "$2"; }
step_7() {
  set_field "$ID" lifecycle suspended suspend
  wait_applied "$ID" 780
  if [ "$LIVE_NS" = rec-data ]; then
    # A release's logins: the tenant chart closes those that the tenant file names (ADR 0014). This piece makes its own by hand.
    sql "$LIVE_NS" "$LIVE_SERVER" postgres <<<"SELECT format('ALTER ROLE %I NOLOGIN', rolname) FROM pg_roles WHERE rolname ~ '^${DB}__r_[0-9_]+\$' \\gexec"
    until_ok 60 no_login || fail "a login of ${DB} is still open"
    sql "$LIVE_NS" "$LIVE_SERVER" postgres <<<"SELECT count(pg_terminate_backend(pid)) FROM pg_stat_activity WHERE datname = '${DB}'" >/dev/null
    until_ok 30 no_sessions || fail "$(sessions "$LIVE_NS" "$LIVE_SERVER") sessions are still open"
  else until_ok 300 asleep "$LIVE_NS" "$LIVE_SERVER" || fail "${LIVE_NS}/${LIVE_SERVER} is not asleep"; fi
  RESULT="suspended, 0 sessions$([ "$LIVE_NS" = rec-data ] || echo ': the server sleeps')"
}

not_owned() { admin "$1" "$2" "$3" <<<"SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname <> 'information_schema' AND n.nspname !~ '^pg_' AND pg_get_userbyid(c.relowner) <> '${DB}'"; }
LISTS='^(search_path|temp_tablespaces|[a-z_]*preload_libraries)'
step_8() {
  local mark dump keyfile settings byhand need rows purged list late how
  # Until step 7 the tenant was open: people were erased, and tenants purged, while others looked and signed.
  clean_copy
  set_ cleanedList "$(j "$list")"; late="${rows} rows erased since step 5"
  if [ "$ACT" = switch ]; then
    if [ "$list" != "$(f .cleanedList)" ]; then how="$(rewrite "$SRC_NS" "$SRC" "$DB" "$ID")"; note "the erasure list has changed: tables rewritten, log file ${how} closed"; fi
    [ "$(not_owned "$SRC_NS" "$SRC" "$DB")" = 0 ] || fail "objects of another owner in ${SRC}"
    RESULT="nothing to load: the tenant moves to ${SRC}; all owned by the tenant; ${late}"; return
  fi
  tsql "$SRC_NS" "$SRC" "$DB" "$DB" < "${REC}/sql/sums.sql" > "${WORK}/copy.sums"
  mark="$(mark_of "$LIVE_NS" "$LIVE_SERVER" "$RESTORED")"
  if [ "$mark" = "${INC} restored" ]; then
    tsql "$LIVE_NS" "$LIVE_SERVER" "$DB" "$RESTORED" < "${REC}/sql/sums.sql" > "${WORK}/loaded.sums"
    cmp -s "${WORK}/copy.sums" "${WORK}/loaded.sums" || mark="${INC} loaded before the last erasures"
  fi
  if [ "$mark" != "${INC} restored" ]; then
    # Only a load of this incident has this name, and it did not end: the mark `restored` comes after the comparison.
    if [ -n "$mark" ]; then note "an unfinished load is there (${mark}): dropped"; sql "$LIVE_NS" "$LIVE_SERVER" postgres <<<"DROP DATABASE \"${RESTORED}\" WITH (FORCE)"; fi
    need="$(size_kb "$SRC_NS" "$SRC" "$DB")"
    [ "$(free_kb "$LIVE_NS" "$LIVE_SERVER")" -gt $((need * 2)) ] || refuse "space: ${LIVE_NS}/${LIVE_SERVER} has less than twice the database free"
    dump="${STATE:?}/${INC:?}.dump.enc" keyfile="${STATE:?}/${INC:?}.key"
    [ -s "$keyfile" ] || (umask 077; openssl rand -hex 32 > "$keyfile")
    kc -n "$SRC_NS" exec "${SRC}-1" -c postgres -- pg_dump -Fc --no-owner --no-acl -d "$DB" </dev/null | openssl enc -aes-256-ctr -pbkdf2 -pass "file:${keyfile}" -out "$dump"
    note "dump: $(wc -c < "$dump" | tr -d ' ') bytes, encrypted"
    # Closed to everybody before there is anything in it.
    sql "$LIVE_NS" "$LIVE_SERVER" postgres <<EOF_SQL
CREATE DATABASE "${RESTORED}" OWNER "${DB}" TEMPLATE template0;
COMMENT ON DATABASE "${RESTORED}" IS '${INC} loading';
REVOKE ALL ON DATABASE "${RESTORED}" FROM PUBLIC;
EOF_SQL
    openssl enc -d -aes-256-ctr -pbkdf2 -pass "file:${keyfile}" -in "$dump" \
      | as_tenant "$LIVE_NS" "$LIVE_SERVER" "$DB" "$RESTORED" timeout 900 pg_restore --no-owner --no-acl "--role=${DB}" --exit-on-error -d "$RESTORED"
    # A database's own settings are not in its dump. Settings that are lists are for a person.
    # The tenant chooses their values, line feeds included: they travel as data, and the statements are made on the server.
    settings="$(sql "$SRC_NS" "$SRC" postgres <<<"SELECT coalesce(json_agg(json_build_object('k', split_part(c, '=', 1), 'v', substr(c, strpos(c, '=') + 1))), '[]') FROM pg_db_role_setting s JOIN pg_database d ON d.oid = s.setdatabase, unnest(s.setconfig) c WHERE d.datname = '${DB}' AND s.setrole = 0")"
    byhand="$(jq -r --arg re "$LISTS" '[.[].k | select(test($re))] | join(" ")' <<<"$settings")"
    [ -z "$byhand" ] || note "SET BY HAND on ${RESTORED}: ${byhand}"
    settings="$(jq -c --arg re "$LISTS" 'map(select(.k | test($re) | not))' <<<"$settings" | base64 | tr -d '\n')"
    sql "$LIVE_NS" "$LIVE_SERVER" postgres <<<"SELECT format('ALTER DATABASE %I SET %I TO %L', '${RESTORED}', k, v) FROM json_to_recordset(convert_from(decode('${settings}', 'base64'), 'UTF8')::json) AS s(k text, v text) \\gexec"
    admin "$LIVE_NS" "$LIVE_SERVER" "$RESTORED" <<<'ANALYZE'
  fi
  tsql "$LIVE_NS" "$LIVE_SERVER" "$DB" "$RESTORED" < "${REC}/sql/sums.sql" > "${WORK}/loaded.sums"
  cmp -s "${WORK}/copy.sums" "${WORK}/loaded.sums" || { diff "${WORK}/copy.sums" "${WORK}/loaded.sums" >&2 || true; fail "the loaded data are not those of the copy"; }
  [ "$(not_owned "$LIVE_NS" "$LIVE_SERVER" "$RESTORED")" = 0 ] || fail "objects of another owner in ${RESTORED}"
  sql "$LIVE_NS" "$LIVE_SERVER" postgres <<<"COMMENT ON DATABASE \"${RESTORED}\" IS '${INC} restored'"
  RESULT="all tables equal, rows and checksums ($(grep -c . "${WORK}/loaded.sums") lines); all owned by the tenant; ${late}"
}

# The server that a tenant file may name: it exists, is healthy, and holds this tenant and no other.
fit_for_switch() {
  local dbs
  healthy "$1" "$2" || refuse "${1}/${2} does not exist or is not healthy: the chart would find no server"
  dbs="$(tenant_dbs "$1" "$2" | tr '\n' ' ')"
  [ "$dbs" = "${DB} " ] || refuse "${2} holds more than this tenant: ${dbs}"
}
managed() { kc -n "$1" get clusters.postgresql.cnpg.io "$2" -o json | jq -e '.metadata.annotations["argocd.argoproj.io/tracking-id"] != null' >/dev/null; }
name_opens() { # name_opens restored|damaged
  local out
  out="$(kc -n "$LIVE_NS" exec -i "${LIVE_SERVER}-1" -c postgres -- psql -X -qtA -v "live=${DB}" -v "inc=${INC}" -v "want=$1" -d postgres < "${REC}/sql/name.sql")"
  [[ "$out" = "the name opens: ${INC} $1"* ]] || fail "after the switch: '${out}'"
}
# late_erasures <namespace> <server> <database>: lines that came to the list after step 8.
late_erasures() {
  local rows how
  list="$(erasures_now)"
  [ "$list" != "$(f .cleanedList)" ] || return 0
  rows="$(clean "$1" "$2" "$3" "$ID" "$AT")"; how="$(rewrite "$1" "$2" "$3" "$ID")"
  note "the erasure list has changed since step 8: ${rows} rows erased, tables rewritten, log file ${how} closed"
  set_ cleanedList "$(j "$list")"
}
# take_release_rights <namespace> <server>: the damaged databases stay for 30 days, and so would the rights of the releases' logins in
# them. PostgreSQL drops no role with a right in any database, and the provisioning Job refuses to let such a login leave. DROP OWNED takes
# CONNECT on the living database too: the Job gives it again at the resume, and the migrator the rest.
take_release_rights() {
  local d names logins="rolname ~ '^${DB}__r_[0-9]+_[0-9]+\$'"
  names="$(sql "$1" "$2" postgres <<<"SELECT datname FROM pg_database WHERE datname ~ '^${DB}__damaged_inc[0-9]+\$' ORDER BY datname")" || fail "the damaged databases cannot be listed"
  grep -qxF -- "$DAMAGED" <<<"$names" || fail "${DAMAGED} is not among the damaged databases that the server names: their rights were not looked at"
  for d in $names; do
    [ "$(admin "$1" "$2" "$d" <<<"SELECT count(*) FROM pg_shdepend s JOIN pg_roles r ON r.oid = s.refobjid WHERE s.refclassid = 'pg_authid'::regclass AND s.deptype = 'o' AND s.dbid = (SELECT oid FROM pg_database WHERE datname = current_database()) AND ${logins}")" = 0 ] \
      || fail "a release's login owns something in ${d}: DROP OWNED would delete it. A person gives it to another owner first"
    admin "$1" "$2" "$d" <<<"SELECT format('DROP OWNED BY %I', rolname) FROM pg_roles WHERE ${logins} \\gexec"
  done
}
step_9() {
  local until old list; until="$(utc_in $((DAMAGED_DAYS * 24)))"
  if [ "$ACT" = switch ]; then
    [ "$BACK" = no ] || refuse "the way back of a switch is not built: it is a commit that names the old server"
    sync_clone tenants
    if [ "$(tenant_json "$ID" | jq -r '.databaseServer // ""')" != "$SRC" ]; then
      fit_for_switch "$SRC_NS" "$SRC"
      # After this the server is the tenant's, and an erasure is the product's work there.
      late_erasures "$SRC_NS" "$SRC" "$DB"
    fi
    # From here on it is the tenant's server, not a copy with a date to be deleted on.
    kc -n "$SRC_NS" annotate clusters.postgresql.cnpg.io "$SRC" cad.recovery/delete-after- --overwrite >/dev/null
    stand_alone "$SRC_NS" "$SRC" "$DB"
    set_field "$ID" databaseServer "$SRC" "move to ${SRC}"
    until_ok 420 managed "$SRC_NS" "$SRC" || fail "Argo CD did not take ${SRC}: $(app_line "$ID")"
    # The old server is no longer the tenant's: Argo CD lets go of it, and it stays asleep and out of the network rules.
    kc -n "$LIVE_NS" annotate clusters.postgresql.cnpg.io "$LIVE_SERVER" argocd.argoproj.io/tracking-id- "cad.recovery/damaged=${INC}" "cad.recovery/delete-after=${until}" --overwrite >/dev/null
    wait_applied "$ID" 420
    RESULT="the file names ${SRC}, and Argo CD runs it; ${LIVE_SERVER} sleeps until ${until}"; return
  fi
  no_sessions || refuse "$(sessions "$LIVE_NS" "$LIVE_SERVER") sessions are open on ${DB}: is the tenant suspended?"
  if [ "$BACK" = yes ]; then
    sql "$LIVE_NS" "$LIVE_SERVER" postgres <<<"SELECT format(a, '${DAMAGED}', '${DB}') FROM pg_database, unnest(ARRAY['ALTER DATABASE %1\$I CONNECTION LIMIT -1', 'ALTER DATABASE %1\$I OWNER TO %2\$I']) a WHERE datname = '${DAMAGED}' \\gexec"
    name_opens damaged; RESULT="the name opens: damaged. Run step 9 without --back to go forward again"; return
  fi
  name_opens restored
  # Not the tenant's any more, or its role could open it again; the administrator still can.
  sql "$LIVE_NS" "$LIVE_SERVER" postgres <<EOF_SQL
ALTER DATABASE "${DAMAGED}" OWNER TO postgres;
REVOKE ALL ON DATABASE "${DAMAGED}" FROM PUBLIC;
-- For the erasures below only: the tenant is suspended, so no login of its own can use it.
GRANT CONNECT ON DATABASE "${DAMAGED}" TO "${DB}";
ALTER DATABASE "${DAMAGED}" CONNECTION LIMIT 5;
COMMENT ON DATABASE "${DAMAGED}" IS '${INC} damaged until ${until}';
EOF_SQL
  # Those of earlier incidents stay as long: the lost time may be in any of them (step 11).
  sql "$LIVE_NS" "$LIVE_SERVER" postgres <<<"SELECT format('COMMENT ON DATABASE %I IS %L', datname, split_part(shobj_description(oid, 'pg_database'), ' ', 1) || ' damaged until ${until}') FROM pg_database WHERE datname ~ '^${DB}__damaged_inc[0-9]+\$' AND datname <> '${DAMAGED}' \\gexec"
  late_erasures "$LIVE_NS" "$LIVE_SERVER" "$DB"
  # What people had erased must not stay in it either, nor go to the store from it.
  clean "$LIVE_NS" "$LIVE_SERVER" "$DAMAGED" "$ID" "$AT" >/dev/null
  sql "$LIVE_NS" "$LIVE_SERVER" postgres <<<"REVOKE ALL ON DATABASE \"${DAMAGED}\" FROM \"${DB}\"; ALTER DATABASE \"${DAMAGED}\" CONNECTION LIMIT 0"
  take_release_rights "$LIVE_NS" "$LIVE_SERVER"
  old="$(rewrite "$LIVE_NS" "$LIVE_SERVER" "$DAMAGED" "$ID")"
  until_ok 180 archived "$LIVE_NS" "$LIVE_SERVER" "$old" || fail "log file ${old} did not reach the store within 180 s"
  sleep 2 # what the store takes from here on is later than this step, by the second
  note "the damaged database is rewritten; its old rows are in log files up to ${old}"
  [ "$(mark_of "$LIVE_NS" "$LIVE_SERVER" "$DB")" = "${INC} restored" ] || fail "read back: ${DB} is '$(mark_of "$LIVE_NS" "$LIVE_SERVER" "$DB")'"
  set_ rewrittenUpTo "$(j "$old")"
  RESULT="the name opens: restored; ${DAMAGED} refuses the tenant until ${until}"
}

decision() { # decision <what>: what a person decided, in the file
  person "$DECIDED"; [ -n "$DECISION" ] || usage
  set_ "decision_${STEP}" "$(jq -n --arg b "$DECIDED" --arg t "$DECISION" '{by: $b, text: $t}')"
  RESULT="$1: decided by ${DECIDED}. Written down; no tool compares them yet"
}
step_10() { decision "objects against the database"; }
step_11() { decision "the list for each receiver of events"; }

credential_names() { [[ "$(secret_field "tenant-${ID}" db-credentials host)" = "${LIVE_SERVER}-rw.${LIVE_NS}."* ]]; }
step_12() {
  set_field "$ID" lifecycle active resume
  wait_applied "$ID" 780
  live "$ID"
  if [ "$LIVE_NS" != rec-data ]; then until_ok 300 healthy "$LIVE_NS" "$LIVE_SERVER" || fail "${LIVE_SERVER} is not healthy"; fi
  # External Secrets brings the credential within a minute: until then the product would call the server of before.
  until_ok 150 credential_names || fail "the credential in tenant-${ID} does not name ${LIVE_SERVER}"
  RESULT="ready: ${LIVE_NS}/${LIVE_SERVER}, provisioning Job done, credential delivered. The release is for the control plane: not part of this script"
}

step_13() {
  local s
  person "$ACCEPTED"
  s="$(node -e 'const [a, b] = process.argv.slice(1).map(Date.parse); console.log(Math.round((b - a) / 1000))' "$(f .opened)" "$(now)")"
  set_ acceptedBy "$(j "$ACCEPTED")"; set_ stopped "$(j "$(now)")"; set_ seconds "$s"
  RESULT="${ACCEPTED} says yes; ${s} s since step 1, of which $(f '.steps["6"].seconds') in step 6"
}

today_in_store() { # today_in_store <folder> <log file>: that file or a later one is there, sent today
  s3n reader newest-log "$1" | jq -e --arg d "$(date -u +%Y-%m-%d)" --arg f "$2" '.at[0:10] == $d and (.key | split("/")[-1][0:24]) >= $f' >/dev/null
}
step_14() {
  local path base log wal
  if [ "$ACT" = copy ] || [ -n "$(f .refusedBy)" ]; then remove_copy; fi
  if [ "$ACT" = switch ] && [ -z "$(f .refusedBy)" ]; then
    [ "$(kc -n "$SRC_NS" get clusters.postgresql.cnpg.io "$SRC" -o json | jq '.spec.externalClusters // [] | length')" = 0 ] || fail "${SRC} still names the store it was recovered from: without it the operator could not touch the server any more"
  fi
  remove_access
  rm -f "${STATE:?}/${INC:?}.dump.enc" "${STATE:?}/${INC:?}.key"
  if [ -n "$(f .refusedBy)" ]; then RESULT="nothing left of the copy; the restore was refused, the live database was not touched"; return; fi
  live "$ID"; path="$(archive_path "$LIVE_NS" "$LIVE_SERVER")"
  backup "$LIVE_NS" "$LIVE_SERVER" "after--${INC}"
  wal="$(new_log "$LIVE_NS" "$LIVE_SERVER")"
  # A server without an archive says ContinuousArchiving=True: only the store tells.
  until_ok 180 today_in_store "$path" "$wal" || fail "the store has no log file ${wal} of ${path}"
  base="$(s3n reader backups "$path" | jq -sc '.[-1]')"; log="$(s3n reader newest-log "$path" | jq -r .key)"
  [ "$(jq -r '.end[0:10]' <<<"$base")" = "$(date -u +%Y-%m-%d)" ] || fail "the newest base backup of ${path} is not of today: ${base}"
  base="${path}/base/$(jq -r .id <<<"$base")"
  set_ backupAfter "$(jq -n --arg b "$base" --arg l "$log" '{base: $b, log: $l}')"
  RESULT="nothing left of the copy or the dump; in the store, of today: ${base} and ${log}"
}

# --- the file first, then the step, then the file -------------------------------------------------------------
rc=0; FILE="$(incident_get "$INC" 2>"${WORK}/get.err")" || rc=$?
if [ "$rc" = 4 ]; then
  [ "$STEP" = 1 ] || refuse "there is no incident ${INC}: begin with step 1"
  earlier='[]'
  for k in $(s3n incidents list evidence incidents/); do
    earlier="$(s3n incidents get evidence "$k" | jq -c --arg t "$TENANT" --argjson e "$earlier" 'if .tenant == $t then $e + [.incident] else $e end')"
  done
  FILE="$(rules open "$(jq -n --arg i "$INC" --arg t "$TENANT" --arg b "$BY" --arg q "$QUESTION" --arg n "$(now)" --argjson e "$earlier" '{incident: $i, tenant: $t, by: $b, question: $q, now: $n, earlier: $e}')")"
elif [ "$rc" != 0 ]; then cat "${WORK}/get.err" >&2; fail "the incident file cannot be read"; fi
[ "$STEP" != 1 ] || [ "$TENANT" = "$(f .tenant)" ] || refuse "${INC} is about $(f .tenant)"
FILE="$(rules start "$FILE" "$(jq -n --argjson s "$STEP" --arg b "$BY" --arg n "$(now)" '{step: $s, by: $b, now: $n}')")"
load_file
# A question that does not see the damage opens no incident.
[ "$STEP" = 1 ] || save
"step_${STEP}"
FILE="$(rules "done" "$FILE" "$(jq -n --argjson s "$STEP" --arg n "$(now)" --arg r "$RESULT" --argjson set "$SET" '{step: $s, now: $n, result: $r, set: $set}')")"
save
FINISHED=yes
echo "OK ${STEP}: ${RESULT}"
