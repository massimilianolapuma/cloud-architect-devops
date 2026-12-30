# shellcheck shell=bash
# shellcheck disable=SC2034
# Helpers of up.sh, check.sh and down.sh. Sourced, never run. The proof runs on the platform as the bootstrap makes it: its
# tenant-manager, tenant chart, projects, fence and repositories. What it needs of them is in reference/control-plane/lib.sh.
DRC="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
DR="$(cd "${DRC}/.." && pwd)"
# The stack whose image runs in the Jobs and in the application: python or dotnet.
DR_STACK="${DR_STACK:-python}"
image_of() { case "$1" in python) echo localhost/cad/dbrel:0.1.0 ;; dotnet) echo localhost/cad/dbrel-dotnet:0.1.0 ;; *) echo "FAIL: DR_STACK is '$1': python or dotnet" >&2; return 1 ;; esac; }
DR_IMAGE="$(image_of "$DR_STACK")"
# The tenant that moves, and its neighbour, whose id is what the login of its 1.5 would be called without the "--r-". Each in an
# environment of its own: a promotion goes to everybody in one. The stacks change places, so that `follow` meets no later build
# of the run before. The third one worked as the owner before (L9).
case "$DR_STACK" in python) MAIN=dr-py; MAIN_ENV="test"; SIDE_ENV=preprod ;; dotnet) MAIN=dr-net; MAIN_ENV=preprod; SIDE_ENV="test" ;; esac
SIDE="${MAIN}-1-5"; OLD="${MAIN}-old"; OLD_ENV=dev
OURS="dr-py dr-py-1-5 dr-py-old dr-net dr-net-1-5 dr-net-old"

# shellcheck source=../../control-plane/lib.sh
. "${DRC}/../../control-plane/lib.sh"
# In bash 3.2 an unset variable under `set -u` ends a script with status 0 when a trap is set: a script that did not reach its
# last line fails.
FINISHED=no
trap 'rc=$?; finish; if [ "$FINISHED" != yes ] && [ "$rc" = 0 ]; then echo "FAIL: the script stopped before its end" >&2; rc=1; fi; exit "$rc"' EXIT
image_there() { grep -qF "${1#localhost/}" <<<"$(mk image ls 2>/dev/null)"; } # <image>
record() { echo "RECORDED $*"; }
q() { shared "$TDB" "$1"; } # a statement in the tenant's database, as administrator
# on <id> <environment>: the functions below speak of this tenant.
on() { T="$1"; TENV="$2"; TNS="tenant-$1"; TDB="tenant_$(tr - _ <<<"$1")"; }
login_of() { echo "${TDB}__r_$(tr . _ <<<"$1")"; } # the login of a release
secret_of() { echo "${TNS}--r-$(tr . - <<<"$1")-db"; } # its Secret, beside the database
has() { case " $1 " in *" $2 "*) return 0 ;; *) return 1 ;; esac; }
request() { api "$2" "$3" "$4" "${5:-}"; expect_eq "$CODE" "$1" "$2 $3 ($(printf '%s' "$BODY" | jq -r '.detail // ""' 2>/dev/null || true))"; }
living() { api GET /tenants "$T_READER"; expect_eq "$CODE" 200 "GET /tenants"; printf '%s' "$BODY" | jq -r '[.[] | select(.state != "deleted") | .id] | join(" ")'; }

# ------------------------------------------------------------------ time
AT=$SECONDS
begin() { AT=$SECONDS; }
since() { echo "$((SECONDS - AT)) s"; }
until_ok() { # until_ok <seconds> <what> <command...>
  local end=$((SECONDS + $1)) what="$2"; shift 2
  until "$@" 2>/dev/null; do guard; [ "$SECONDS" -lt "$end" ] || { why; fail "not in time: ${what}"; }; sleep 3; done
  note "${what}, after $(since)"
}
why() { # what a person would look at first
  kc -n argocd get application "$TNS" "${TNS}--product" -o json 2>/dev/null | jq -c '.items[] | [.metadata.name, .status.sync.status, .status.health.status, .status.operationState.phase, (.status.operationState.message // "" | .[:300]), [.status.conditions[]? | .message[:300]]]' >&2 || true
  kc -n "$TNS" get pods >&2 || true
}

# ------------------------------------------------------------------ what runs
digest() { jq -r .chart "${RELEASE}/evidence/$1.json"; }
file_now() { g -C "${RELEASE}/releases" fetch --quiet origin; g -C "${RELEASE}/releases" show "origin/main:${TENV}/releases/local/${T}.yaml" | yq "$1"; } # of its release file
releases_head() { g -C "${RELEASE}/releases" ls-remote origin refs/heads/main | cut -f1; }
run_id() { file_now '.release | .build + "-" + .attempt'; } # <build>-<attempt>
job_name() { case "$1" in 1.3.*) echo "migrate-$1" ;; *) echo "migrate-$1-standard-none" ;; esac; }
job_end() { kc -n "$TNS" get job "$(job_name "$1")" -o json 2>/dev/null | jq -r '[.status.conditions[]? | select(.status == "True" and (.type == "Complete" or .type == "Failed")) | .type][0] // empty'; }
ended() { [ -n "$(job_end "$1")" ]; }
exit_code() { kc -n "$TNS" get pods -l "batch.kubernetes.io/job-name=$(job_name "$1")" -o json | jq -r '[.items[].status.containerStatuses[0].state.terminated.exitCode // empty] | last // empty'; }
# A Pod that is being ended is left out: after a rollout the old one stays in the list for its grace period, and no longer counts.
pod() { kc -n "$TNS" get pods -l app.kubernetes.io/name=app -o json | jq -r '[.items[] | select(.metadata.deletionTimestamp == null) | .metadata.uid] | join(" ")'; }
running() { # the build of the ready Pod, only when the rollout is over
  kc -n "$TNS" get deployment app -o json 2>/dev/null | jq -r 'if .status.observedGeneration == .metadata.generation and .spec.replicas > 0
    and .status.updatedReplicas == .spec.replicas and .status.availableReplicas == .spec.replicas and .status.replicas == .spec.replicas
    then .spec.template.metadata.labels["shop.example/build"] else "" end'
}
runs() { [ "$(running)" = "$1" ]; }
applied() { [ "$(field "$T" '"\(.product.applied) \(.product.chart)"')" = "true $(digest "$1")" ]; } # as the service shows it, which the writer asks for
roles() { shared postgres "SELECT coalesce(string_agg(rolname, ' ' ORDER BY rolname), '') FROM pg_roles WHERE rolname ~ '^${TDB}(__r_[0-9]+_[0-9]+)?\$'"; }
rights() { q "SELECT coalesce(string_agg(DISTINCT r.rolname, ' '), '') FROM pg_class t, aclexplode(t.relacl) a JOIN pg_roles r ON r.oid = a.grantee WHERE t.oid = 'app.item'::regclass AND r.rolname <> '${TDB}'"; }
pair() { q "SELECT newest, previous FROM release.state"; }
mark() { q "SELECT owner_mark FROM release.state"; }
backfill() { q "SELECT status FROM release.backfill"; }
# EF Core keeps the list of migrations in a table of its own shape.
migrated() { local c=id; [ "$DR_STACK" = python ] || c='"MigrationId"'; q "SELECT string_agg(${c}, ' ' ORDER BY ${c}) FROM release.applied"; }
client() { printf '%s\n' "$2" | kc -n data exec -i shared-1 -c postgres -- sh -c "read -r PGPASSWORD; export PGPASSWORD; psql -X -qtA -h 127.0.0.1 -U $1 -d ${TDB} -c \"$3\" 2>&1" || true; }
sign_in() { client "$1" "$2" "SELECT 'in'" | tail -1; } # sign_in <role> <password>: what the server says to it
# open_session <role> <password> <name>: one that stays open, in the background; what it says at its end is in ${WORK}/session-<name>
open_session() {
  client "$1" "$2" "SET idle_in_transaction_session_timeout = 0; BEGIN; SELECT pg_sleep(1800)" > "${WORK}/session-$3" 2>&1 &
  until_ok 30 "a session of $1 is open" has_session "$1" 1
}
has_session() { [ "$(shared postgres "SELECT count(*) FROM pg_stat_activity WHERE usename = '$1' AND query LIKE '%pg_sleep(1800)%'")" = "$2" ]; }

# ------------------------------------------------------------------ the pipeline: the platform's release writer and its request
T_RELEASER="$(SIGNING_KEY="$(secret_field control-plane tenant-manager-auth signing-key)"; mint releaser release-pipeline)"
# Every command below first calls ready, in this shell: a way to the service, to Git or to the registry that was cut in the
# meantime is opened again here, where its end is known.
ready() {
  local k
  hub_state
  if ! curl -fsS -o /dev/null --max-time 5 "${CHARTS_URL%/charts/product}/v2/" 2>/dev/null; then pf_start gitops svc/registry 5000; CHARTS_URL="http://127.0.0.1:${PF_PORT}/charts/product"; fi
  if ! releases_head >/dev/null 2>&1; then
    pf_start gitops svc/git 8080
    for k in releases tenants; do g -C "${RELEASE}/${k}" config remote.origin.url "http://127.0.0.1:${PF_PORT}/git/${k}.git"; done
  fi
}
hub_state() { api GET /tenants "$T_READER"; [ "$CODE" = 200 ] || setup_fail "GET /tenants answered ${CODE}"; printf '%s' "$BODY" > "${WORK}/hub.json"; }
tool() { # tool <release-writer|logins> <arguments...>
  local script="$1"; shift
  GNUPGHOME="$GNUPG_DIR" node "${PROMOTION}/writer/${script}.mjs" "$@" --env "$TENV" --releases "${RELEASE}/releases" --key "$WRITER_FPR" --emergency-key "$EMERGENCY_FPR" \
    --tenants "local=${RELEASE}/tenants" --tenants-key "local=${FPR}" --environments "${RELEASE}/environments" --evidence "${RELEASE}/evidence" --charts "$CHARTS_URL" --state "local=${WORK}/hub.json"
}
writer() { local cmd="$1"; shift; tool release-writer "$cmd" --actor sara "$@"; }
# promote <build>: approved, to everybody in the tenant's environment. propose: the same, with what it says and its exit code
promote() { ready; propose "$1" | sed 's/^/  /'; begin; }
propose() { jq -n --arg e "$TENV" --arg b "$1" '{action: "promote", env: $e, build: $b, step: "all", startedBy: "sara", approvedBy: "piero", url: "https://ci.example.invalid/approval"}' > "${RELEASE}/approval.json"; writer promote --build "$1" --step all --approval "${RELEASE}/approval.json"; }
one_back() { ready; writer promote --build "$1" --step all --emergency --reason "one release back" | sed 's/^/  /'; begin; }
# refused <text> <command...>: it has to fail, to say so, and to write nothing
refused() {
  local text="$1" head out; shift; ready; head="$(releases_head)"
  if out="$("$@" 2>&1)"; then fail "not refused: $*: ${out}"; fi
  grep -qE "$text" <<<"$out" || fail "refused for another reason than '${text}': ${out}"
  expect_eq "$(releases_head)" "$head" "the release repository after a refusal"
  note "refused: $(grep -oE "[^:]*(${text}).*" <<<"$out" | head -n 1 | cut -c1-220)"
}
ask() { # ask <build> | ask --owner-leaves: the pipeline asks the service for the logins
  local role=releaser what=(--build "$1")
  if [ "$1" = --owner-leaves ]; then role=operator; what=("$1"); fi
  (umask 077; if [ "$role" = operator ]; then printf '%s' "$T_OPERATOR"; else printf '%s' "$T_RELEASER"; fi > "${WORK}/token")
  tool logins logins "${what[@]}" --tenant "$T" --api "local=http://127.0.0.1:${TM_PORT}/" --token "local=${WORK}/token"
}
# settled <list as JSON>: the service has seen both files applied, the Job of the list among them
settled() {
  wait_field "$T" '"\(.loginsWait) \(.logins | tojson)"' "false $1" 900 "the logins of ${T}"
  expect_eq "$(field "$T" .state)" ready "${T} while its logins change"; note "${T} has $1, settled after $(since)"
}
logins() { ready; ask "$1" | sed 's/^/  /'; begin; settled "$2"; } # logins <build or --owner-leaves> <list as JSON>
# released <build>: the run of the file has ended well, the build runs, and the service shows it
released() {
  local r; r="$(run_id)"; expect_eq "${r%-*}" "$1" "the build in the file of ${T}"
  until_ok 600 "Job ${r} has ended" ended "$r"
  [ "$(job_end "$r")" = Complete ] || { kc -n "$TNS" logs "job/$(job_name "$r")" --tail=5 >&2 || true; fail "Job ${r}: $(job_end "$r"), exit $(exit_code "$r")"; }
  until_ok 300 "${T} runs $1" runs "$1"
  until_ok 180 "the service shows it" applied "$1"
}
offboard() { request 202 DELETE "/tenants/$1" "$T_OFF1"; request 202 POST "/tenants/$1/offboarding/approval" "$T_OFF2"; }
