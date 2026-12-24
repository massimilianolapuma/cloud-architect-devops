# shellcheck shell=bash
# shellcheck disable=SC2034
# What check.sh and failures.sh share: they play the tenants, the damage, the people and the accidents.
# Sourced after lib.sh, never run.
LOGS="${STATE}/logs"
pass() { echo "PASS $*"; }
record() { echo "RECORDED $*"; }
run() { # run <incident> <step> <options>: a step that has to end with OK
  local log="${LOGS}/$1-$2.log" rc=0
  bash "${REC}/restore.sh" "$@" > "$log" 2>&1 || rc=$?
  sed 's/^/  | /' "$log"
  { [ "$rc" = 0 ] && [[ "$(tail -1 "$log")" = "OK $2: "* ]]; } || fail "$1 step $2: exit ${rc}"
}
refused() { # refused <exit status> <text in the answer> <incident> <step> <options>
  local want="$1" text="$2" rc=0; shift 2
  bash "${REC}/restore.sh" "$@" > "${LOGS}/refused.log" 2>&1 || rc=$?
  { [ "$rc" = "$want" ] && grep -F -- "$text" "${LOGS}/refused.log" >/dev/null && ! grep '^OK' "${LOGS}/refused.log" >/dev/null; } \
    || { cat "${LOGS}/refused.log" >&2; fail "expected exit ${want} and '${text}' of: $*; exit ${rc}"; }
  note "refused, as it should: $(tail -1 "${LOGS}/refused.log" | cut -c1-230)"
}
# killed <what to wait for: a command> -- <incident> <step> <options>: the step and all its programs are killed
# with -9 as soon as the command says yes.
killed() {
  local cond=() pid; while [ "$1" != -- ]; do cond+=("$1"); shift; done; shift
  set -m; bash "${REC}/restore.sh" "$@" > "${LOGS}/$1-$2-killed.log" 2>&1 & pid=$!; set +m
  local end=$((SECONDS + 120))
  until "${cond[@]}"; do
    kill -0 "$pid" 2>/dev/null || { cat "${LOGS}/$1-$2-killed.log" >&2; fail "$1 step $2 ended before it could be killed"; }
    [ "$SECONDS" -lt "$end" ] || { kill -9 -- "-$pid"; fail "$1 step $2: nothing to kill within 120 s"; }
  done
  kill -9 -- "-$pid"; wait "$pid" 2>/dev/null || true
  ! grep '^OK' "${LOGS}/$1-$2-killed.log" >/dev/null || fail "$1 step $2 had said OK already"
  note "step $2 of $1 killed; the file says: $(incident_get "$1" | jq -r '"step \(.running.step) started by \(.running.by), last done \(.steps | keys | map(tonumber) | max)"')"
}
beat() { sql "$1" "$2" recovery_check <<<"INSERT INTO beat DEFAULT VALUES"; } # one row a minute in an installation
moment() { sql rec-data shared postgres <<<"SELECT to_char(clock_timestamp() AT TIME ZONE 'UTC' + interval '1 hour', 'YYYY-MM-DD\"T\"HH24:MI:SS.MS') || '+01:00'"; }
utc_of() { node -e 'console.log(new Date(process.argv[1]).toISOString())' "$1"; }
archive_now() { # everything written up to now is in the store
  local w; w="$(new_log "$1" "$2")"; until_ok 180 archived "$1" "$2" "$w" || fail "log file ${w} of $1/$2 did not reach the store"
}
# erase <tenant> <namespace> <server> <person's id>: what the product does when a person asks: DELETE, and a line in the list.
erase() {
  [ "$(sql "$2" "$3" "$(db_of "$1")" <<<"WITH d AS (DELETE FROM persons WHERE id = $4 RETURNING 1) SELECT count(*) FROM d")" = 1 ] || fail "nobody to erase in $1"
  listed "$1" "$4"
}
listed() { # listed <tenant> <person's id>: the line in the list alone
  erasures "$1" | jq --arg at "$(now)" --arg v "$2" '.lines += [{at: $at, table: "persons", column: "id", value: $v}]' > "${WORK}/list.json"
  s3 incidents put evidence "lists/erasures/$1.json" < "${WORK}/list.json"
}
lent_keys() { kc -n "$1" get secret "recovery--$2--s3" -o json | jq -c '.data | {ak: (.ak | @base64d), sk: (.sk | @base64d)}'; } # what a recovery reads the store with
as() { # as <role> <Secret, or the password's file> <database> <SQL>: over TCP with a password; the answer, errors too
  { case "$2" in /*) cat "$2" ;; *) secret_field rec-data "$2" password ;; esac; echo; } \
    | kc -n rec-data exec -i shared-1 -c postgres -- sh -c 'read -r PGPASSWORD; export PGPASSWORD; exec psql "host=127.0.0.1 sslmode=require connect_timeout=5 user=$1 dbname=$2" -XqAtc "$3" 2>&1' _ "$1" "$3" "$4" 2>/dev/null || true
}
probe_pod() { # a Pod of the tenant rec-umbrella
  kc apply -f - >/dev/null <<EOF_POD
apiVersion: v1
kind: Pod
metadata: {name: probe, namespace: tenant-rec-umbrella}
spec:
  automountServiceAccountToken: false
  terminationGracePeriodSeconds: 1
  securityContext: {runAsNonRoot: true, runAsUser: 26, seccompProfile: {type: RuntimeDefault}}
  containers:
    - name: probe
      image: ${PG_IMAGE}
      command: [sleep, "7200"]
      resources: {requests: {cpu: 10m, memory: 16Mi}, limits: {cpu: 100m, memory: 32Mi}}
      securityContext: {allowPrivilegeEscalation: false, capabilities: {drop: [ALL]}}
EOF_POD
  kc -n tenant-rec-umbrella wait --for=condition=Ready pod/probe --timeout=120s >/dev/null
}
from_tenant() { kc -n tenant-rec-umbrella exec probe -- timeout 5 bash -c "exec 3<>/dev/tcp/$1/5432" >/dev/null 2>&1; }
from_store() { kc -n rec-store exec s3 -- python3 -c "import socket, sys; socket.create_connection((sys.argv[1], 5432), 5)" "$1" >/dev/null 2>&1; }
on_itself() { kc -n "$1" exec "$2-1" -c postgres -- timeout 5 bash -c "exec 3<>/dev/tcp/$3/5432" >/dev/null 2>&1; }
pod_ip() { kc -n "$1" get pod "$2-1" -o jsonpath='{.status.podIP}'; }
# The tenant's release login, 1.5: the migrator makes it and gives it its rights (ADR 0014). Here, by hand.
RELEASE_LOGIN=tenant_rec_acme__r_1_5
migrator() {
  [ -s "${STATE}/release.pw" ] || (umask 077; gen_secret > "${STATE}/release.pw")
  { printf "SELECT format('CREATE ROLE %%I', '%s') WHERE NOT EXISTS (SELECT FROM pg_roles WHERE rolname = '%s') \\\\gexec\n" "$RELEASE_LOGIN" "$RELEASE_LOGIN"
    printf "ALTER ROLE \"%s\" LOGIN PASSWORD '%s';\nGRANT CONNECT ON DATABASE tenant_rec_acme TO \"%s\";\n" "$RELEASE_LOGIN" "$(cat "${STATE}/release.pw")" "$RELEASE_LOGIN"
  } | sql rec-data shared postgres
  sql rec-data shared tenant_rec_acme <<<"SET ROLE tenant_rec_acme; GRANT SELECT, INSERT, UPDATE, DELETE ON orders, persons TO \"${RELEASE_LOGIN}\""
}
decided() { echo "$1" > "${WORK}/decision.txt"; echo "${WORK}/decision.txt"; }
scan() { # scan <folder in the store> <since> <value>
  printf '%s' "$3" | s3 root scan "$1" "$2"; }
# restore_copy <incident> <tenant> <moment> <question's file>: all 14 steps of a copy, nothing killed.
restore_copy() {
  run "$1" 1 --by anna --tenant "$2" --question-file "$4"
  run "$1" 2 --by anna --moment "$3" --confirm "$(utc_of "$3")"
  run "$1" 3 --by anna
  run "$1" 4 --by anna --owner olga
  run "$1" 5 --by anna
  run "$1" 6 --by anna --signed tenant:tara --signed release:remo
  run "$1" 7 --by anna
  run "$1" 8 --by anna
  run "$1" 9 --by anna
  run "$1" 10 --by anna --decided-by tara --decision-file "$(decided "no objects in this proof")"
  run "$1" 11 --by anna --decided-by tara --decision-file "$(decided "no receivers in this proof")"
  run "$1" 12 --by anna
  run "$1" 13 --by anna --accepted-by tara
  run "$1" 14 --by anna
}
