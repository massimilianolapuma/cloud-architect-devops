# shellcheck shell=bash
# shellcheck disable=SC2034
# On top of the promotion piece: its Git server, registry, keys, AppProject and ApplicationSets.
DRC="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=../../gitops-promotion/lib.sh
. "${DRC}/../../gitops-promotion/lib.sh"
DR="$(cd "${DRC}/.." && pwd)"
T=gp-dr; TDB=tenant_gp_dr; TNS=tenant-gp-dr
DR_IMAGE=localhost/cad/dbrel:0.1.0
DR_STATE="${STATE}/dbrel.json"
q() { sql "$TDB" "$1"; }
job_name() { echo "migrate-$1-standard-none"; } # <build>-<attempt>
job_end() { kc -n "$TNS" get job "$(job_name "$1")" -o json 2>/dev/null | jq -r '[.status.conditions[]? | select(.status == "True" and (.type == "Complete" or .type == "Failed")) | .type][0] // empty'; }
ended() { [ -n "$(job_end "$1")" ]; }
exit_code() { kc -n "$TNS" get pods -l "batch.kubernetes.io/job-name=$(job_name "$1")" -o json | jq -r '[.items[].status.containerStatuses[0].state.terminated.exitCode // empty] | last // empty'; }
rel() { node "${DRC}/release.mjs" "$DR_STATE" "$@"; }
# commit_file <what> [argument] [withdrawn]: the writer's next file, signed with the writer's key.
commit_file() {
  local m; sync_clone releases-prod
  m="$(rel "${STATE}/releases-prod" "${STATE}/digests" "$@")" || fail "the writer: ${m}"
  push_as releases-prod writer-prod "$m"
}
run_id() { jq -r '.runs[-1].file | "\(.build)-\(.attempt)"' "$DR_STATE"; }
# released: waits for the run of the last file and for the application, and tells the writer.
released() {
  local r; r="$(run_id)"
  expect 420 "Job ${r} has ended" "$T" ended "$r"
  [ "$(job_end "$r")" = Complete ] || fail "Job ${r}: $(job_end "$r"), exit $(exit_code "$r")"
  expect 300 "${T} runs ${r%-*}" "$T" on_build "$T" "${r%-*}"
  rel result 0 true
}
roles() { sql postgres "select string_agg(rolname, ' ' order by rolname) from pg_roles where rolname like '${TDB}%'"; }
rights() { q "select coalesce(string_agg(distinct r.rolname, ' '), '') from pg_class t, aclexplode(t.relacl) a join pg_roles r on r.oid = a.grantee where t.oid = 'app.item'::regclass and r.rolname <> '${TDB}'"; }
backfill() { q "select status from release.backfill"; }
backfill_is() { [ "$(backfill)" = "$2" ]; } # <id> <status>
