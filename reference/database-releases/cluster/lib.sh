# shellcheck shell=bash
# shellcheck disable=SC2034
# On top of the promotion piece: its Git server, registry, keys, AppProject and ApplicationSets.
DRC="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=../../gitops-promotion/lib.sh
. "${DRC}/../../gitops-promotion/lib.sh"
DR="$(cd "${DRC}/.." && pwd)"
# A second tenant, whose id is what the login of 1.5 of the first would be called without the "--r-".
T2=gp-dr-1-5
# The stack whose image runs in the Jobs and in the application: python or dotnet.
DR_STACK="${DR_STACK:-python}"
image_of() { case "$1" in python) echo localhost/cad/dbrel:0.1.0 ;; dotnet) echo localhost/cad/dbrel-dotnet:0.1.0 ;; *) echo "FAIL: DR_STACK is '$1': python or dotnet" >&2; return 1 ;; esac; }
DR_IMAGE="$(image_of "$DR_STACK")"
image_there() { grep -qF "${1#localhost/}" <<<"$(mk image ls 2>/dev/null)"; } # <image>
# on <id>: the functions below speak of this tenant.
on() { T="$1"; TDB="$(db "$1")"; TNS="tenant-$1"; DR_STATE="${STATE}/dbrel-$1.json"; }
on gp-dr
login_of() { echo "${TDB}__r_$(echo "$1" | tr . _)"; } # the login of a release
secret_of() { echo "${TNS}--r-$(echo "$1" | tr . -)-db"; } # its Secret, beside the database
OWN="rolname ~ '^TDB(__r_[0-9]+_[0-9]+)?\$'" # the roles of this tenant alone, by their whole name
own_roles() { echo "${OWN/TDB/$TDB}"; }
q() { sql "$TDB" "$1"; }
job_name() { echo "migrate-$1-standard-none"; } # <build>-<attempt>
job_end() { kc -n "$TNS" get job "$(job_name "$1")" -o json 2>/dev/null | jq -r '[.status.conditions[]? | select(.status == "True" and (.type == "Complete" or .type == "Failed")) | .type][0] // empty'; }
ended() { [ -n "$(job_end "$1")" ]; }
exit_code() { kc -n "$TNS" get pods -l "batch.kubernetes.io/job-name=$(job_name "$1")" -o json | jq -r '[.items[].status.containerStatuses[0].state.terminated.exitCode // empty] | last // empty'; }
rel() { DR_ID="$T" node "${DRC}/release.mjs" "$DR_STATE" "$@"; }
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
roles() { sql postgres "select string_agg(rolname, ' ' order by rolname) from pg_roles where $(own_roles)"; }
rights() { q "select coalesce(string_agg(distinct r.rolname, ' '), '') from pg_class t, aclexplode(t.relacl) a join pg_roles r on r.oid = a.grantee where t.oid = 'app.item'::regclass and r.rolname <> '${TDB}'"; }
# EF Core keeps the list of migrations in a table of its own shape.
applied() { local c=id; [ "$DR_STACK" = python ] || c='"MigrationId"'; q "select string_agg(${c}, ' ' order by ${c}) from release.applied"; }
backfill() { q "select status from release.backfill"; }
backfill_is() { [ "$(backfill)" = "$2" ]; } # <id> <status>
