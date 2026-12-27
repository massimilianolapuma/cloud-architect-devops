# shellcheck shell=bash
# shellcheck disable=SC2034 # variables used by the scripts that source this file
# Helpers of up.sh, check.sh and down.sh. Sourced, never run. Built on the bootstrap's lib.sh: every
# kubectl call names context cad, every minikube call profile cad.
GP="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "${GP}/../.." && pwd)"
# shellcheck source=../gitops/bootstrap/versions.sh
. "${ROOT}/reference/gitops/bootstrap/versions.sh"
# shellcheck source=../gitops/bootstrap/lib.sh
. "${ROOT}/reference/gitops/bootstrap/lib.sh"
# shellcheck source=versions.sh
. "${GP}/versions.sh"

NS=gitops-promotion
FENCE=tenant-gp- # the piece's Applications, reference/database-releases/cluster included
# Test keys, clones and packaged charts of one run, between up.sh, check.sh and down.sh.
STATE="${TMPDIR:-/tmp}/cad-gitops-promotion"
export GNUPGHOME="${STATE}/gpg"
# Requests of the piece in MiB: Git 16, registry 32, receiver 8, five tenants with one Pod of 16 each
# and, during a rolling update, one more Pod or a Job for each.
GP_REQUESTS_MIB=$((16 + 32 + 8 + 5 * 16 * 2))

# Exit trap. In bash 3.2 an unset variable under `set -u` ends the script with status 0 when a trap is
# set (seen in this piece): a script that did not reach its last line fails.
FINISHED=no
finish() {
  local rc="${1:-$?}"
  cleanup
  if [ "$FINISHED" != yes ] && [ "$rc" = 0 ]; then echo "FAIL: the script stopped before its end" >&2; rc=1; fi
  exit "$rc"
}

pass() { echo "PASS $*"; }
note() { echo "  $*"; }
record() { echo "RECORDED $*"; }

fpr() { cat "${STATE}/keys/$1"; }

# --- Git and registry, through port-forwards that are opened again if they drop ---------------------
connect() {
  local pw_w pw_p r port
  pf_start "$NS" svc/git 8080; port="$PF_PORT"
  pw_w="$(secret_field "$NS" git-users users | sed -n 's/^release-writer://p')"
  pw_p="$(secret_field "$NS" git-users users | sed -n 's/^platform://p')"
  for r in platform tenants releases releases-prod; do
    [ -d "${STATE}/${r}/.git" ] || git init --quiet -b main "${STATE}/${r}"
    case "$r" in releases*) set -- release-writer "$pw_w" ;; *) set -- platform "$pw_p" ;; esac
    # In the clone's own configuration (folder of mode 700, removed by down.sh), never an argument.
    printf '[core]\n\trepositoryformatversion = 0\n[remote "origin"]\n\turl = http://127.0.0.1:%s/git/%s.git\n\tfetch = +refs/heads/*:refs/remotes/origin/*\n[http]\n\textraHeader = Authorization: Basic %s\n' \
      "$port" "$r" "$(printf '%s:%s' "$1" "$2" | base64 | tr -d '\n')" > "${STATE}/${r}/.git/config"
  done
  pf_start "$NS" svc/registry 5000
  CHARTS_URL="http://127.0.0.1:${PF_PORT}/charts/product"
  GIT_PORT="$port"
}
connected() {
  if ! curl -fsS -o /dev/null --max-time 5 "http://127.0.0.1:${GIT_PORT}/git/tenants.git/info/refs?service=git-upload-pack" 2>/dev/null \
    || ! curl -fsS -o /dev/null --max-time 5 "${CHARTS_URL%/charts/product}/v2/" 2>/dev/null; then connect; fi
}
g() { # g <repository> <git arguments>
  local r="$1"; shift
  GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1 git -C "${STATE}/${r}" -c gpg.format=openpgp -c commit.gpgsign=false \
    -c user.name=proof -c user.email=proof@example.invalid "$@"
}
sync_clone() { connected; g "$1" fetch --quiet origin; g "$1" checkout --quiet --force --detach origin/main; }
# push_as <repository> <key name or none> <message>: commits the clone's files as they are, outside the
# writer. This is how the proof writes tenant files, and how it plays a mistake or an attacker.
push_as() {
  local sign=(--no-gpg-sign)
  [ "$2" = none ] || sign=("--gpg-sign=$(fpr "$2")")
  g "$1" add -A
  g "$1" commit --quiet --allow-empty "${sign[@]}" -m "$3"
  g "$1" push --quiet origin HEAD:refs/heads/main || return 1
  PUSHED_AT=$SECONDS
  note "$1 $(g "$1" rev-parse --short HEAD) signed by $2: $(g "$1" log -1 --format=%s)"
}
head_of() { g "$1" ls-remote origin refs/heads/main | cut -f1; }

# tenant <id> <env> <ring> <lifecycle> [generation] [cluster]: writes the file, not committed.
tenant() {
  printf 'id: "%s"\nenv: "%s"\ngeneration: %s\ntier: "standard"\nclass: "customer"\ncluster: "%s"\nring: "%s"\nlifecycle: "%s"\n' \
    "$1" "$2" "${5:-1}" "${6:-in-cluster}" "$3" "$4" > "${STATE}/tenants/tenants/$1.yaml"
}
# lifecycle <id> <lifecycle>: a signed commit by the stand-in for tenant-manager.
lifecycle() {
  sync_clone tenants
  sed -i.bak "s/^lifecycle:.*/lifecycle: \"$2\"/" "${STATE}/tenants/tenants/$1.yaml" && rm "${STATE}/tenants/tenants/$1.yaml.bak"
  push_as tenants tenant-manager "tenant($1): $2"
}

# --- the release writer --------------------------------------------------------------------------
writer() { # writer <command> <env> <arguments>
  local cmd="$1" env="$2" repo=releases key=writer; shift 2
  if [ "$env" = prod ]; then repo=releases-prod; key=writer-prod; fi
  connected
  node "${GP}/writer/release-writer.mjs" "$cmd" --env "$env" --releases "${STATE}/${repo}" --key "$(fpr "$key")" --emergency-key "$(fpr emergency)" \
    --tenants "local=${STATE}/tenants" --tenants-key "local=$(fpr tenant-manager)" --environments "${STATE}/environments" \
    --evidence "${STATE}/evidence" --charts "$CHARTS_URL" --rules "${GP}/proof-rules.json" --actor sara "$@" || return 1
  PUSHED_AT=$SECONDS
}
# hub_state: what tenant-manager's GET /tenants would say of the tenants here, made from their Applications; prints the file.
# No tenant-manager runs in this piece: every tenant counts as ready, and none has logins (its builds work as the owner).
hub_state() {
  kc -n argocd get applications.argoproj.io -l cad.piece=gitops-promotion -o json | jq --arg placeholder "$(digest placeholder)" '[.items[] | . as $a
    | (.spec.sources[1].helm.parameters | map({key: .name, value: .value}) | from_entries) as $p
    | ([.status.sync.comparedTo.sources[1]?.targetRevision][0]) as $compared
    | (if .status.sync.status == "Synced" then $compared else (.status.history // [] | last | .revisions[1]?) end) as $chart
    | {id: $p.expectedId, env: $p.expectedEnv, generation: ($p.expectedGeneration | tonumber), state: "ready", logins: null, loginsWait: false, product: {
        chart: $chart, placeholder: ($chart == $placeholder),
        applied: (.status.sync.status == "Synced" and .status.health.status == "Healthy" and $a.operation == null and .status.operationState.phase == "Succeeded"
          and ([.status.conditions[]? | select(.type | test("Error$"))] | length) == 0 and $compared == .spec.sources[1].targetRevision)}}]' > "${STATE}/hub-state.json"
  echo "${STATE}/hub-state.json"
}
# promote <env> <build> <step> [--again <id>]: the approval record stands for what a forge would hand over.
promote() {
  local env="$1" build="$2" s="$3"; shift 3
  jq -n --arg e "$env" --arg b "$build" --arg s "$s" '{action: "promote", env: $e, build: $b, step: $s, startedBy: "sara", approvedBy: "piero", url: "https://ci.example.invalid/approval"}' > "${STATE}/approval.json"
  writer promote "$env" --build "$build" --step "$s" --approval "${STATE}/approval.json" --state "local=$(hub_state)" "$@"
}

# --- charts ------------------------------------------------------------------------------------------
digest() { cat "${STATE}/digests/$1"; }
build_of() { # the build behind a chart digest
  local f; [ -n "$1" ] || { echo none; return; }
  for f in "${STATE}"/digests/*; do [ "$(cat "$f")" = "$1" ] && { basename "$f"; return; }; done; echo "$1"
}

# --- what the cluster runs ---------------------------------------------------------------------------
app() { kc -n argocd get application "tenant-$1" -o json 2>/dev/null; }
app_exists() { kc -n argocd get application "tenant-$1" >/dev/null 2>&1; }
gone() { ! app_exists "$1"; }
chart_of() { build_of "$(app "$1" | jq -r '.status.operationState.syncResult.revisions[1] // ""')"; }
chart_is() { [ "$(chart_of "$1")" = "$2" ]; }
marks() { kc -n "tenant-$1" get configmap -o name 2>/dev/null | sed -n 's|.*/only-in-||p' | tr '\n' ' ' | sed 's/ $//'; }
# The build of the ready Pod, only when the rollout is over; empty with no Deployment or no replica.
running() {
  kc -n "tenant-$1" get deployment app -o json 2>/dev/null | jq -r 'if .status.observedGeneration == .metadata.generation and .spec.replicas > 0
    and .status.updatedReplicas == .spec.replicas and .status.availableReplicas == .spec.replicas and .status.replicas == .spec.replicas
    then .spec.template.metadata.labels["shop.example/build"] else "" end'
}
replicas() { kc -n "tenant-$1" get deployment app -o jsonpath='{.spec.replicas}' 2>/dev/null; }
pods() { kc -n "tenant-$1" get pods -l app.kubernetes.io/name=app -o name 2>/dev/null | wc -l | tr -d ' '; }
job() { # job <id> <build>-<attempt>
  kc -n "tenant-$1" get job "migrate-$2" -o json 2>/dev/null | jq -r '[.status.conditions[]? | select(.status == "True" and (.type == "Complete" or .type == "Failed")) | .type][0] // "Running"' | grep . || echo absent
}
job_is() { [ "$(job "$1" "$2")" = "$3" ]; }
job_running() { kc -n "tenant-$1" get pods -l "batch.kubernetes.io/job-name=migrate-$2" -o json | jq -e '.items[0].status.phase == "Running"' >/dev/null; }
line() {
  echo "$1: $(app "$1" | jq -r '"\(.status.sync.status)/\(.status.health.status), operation \(.status.operationState.phase // "-"), retries \(.status.operationState.retryCount // 0)"' || echo 'no Application'), chart $(chart_of "$1"), object only in [$(marks "$1")], Pod on [$(running "$1")], replicas $(replicas "$1")"
}
settled() { app "$1" | jq -e '.status.sync.status == "Synced" and .status.health.status == "Healthy" and .status.operationState.phase == "Succeeded"' >/dev/null; }
# Has compared the tip of the repositories: tenants (2) and releases (3).
seen_tenants() { [ "$(app "$1" | jq -r '.status.sync.revisions[2] // ""')" = "$2" ]; }
seen_releases() { [ "$(app "$1" | jq -r '.status.sync.revisions[3] // ""')" = "$2" ]; }
on_build() { settled "$1" && [ "$(chart_of "$1")" = "$2" ] && [ "$(marks "$1")" = "$2" ] && [ "$(running "$1")" = "$2" ]; }
on_placeholder() { settled "$1" && [ "$(chart_of "$1")" = placeholder ] && [ -z "$(marks "$1")" ] && [ -z "$(replicas "$1")" ]; }
suspended() { settled "$1" && [ "$(replicas "$1")" = 0 ] && [ "$(kc -n data get databaserole "tenant-$1" -o jsonpath='{.spec.login}')" = false ]; }
# Everything that must not change when another tenant moves.
snap() {
  app "$1" | jq -c '[.metadata.uid, .spec.sources[1].targetRevision, .status.operationState.finishedAt, .status.operationState.syncResult.revisions[1]]'
  kc -n "tenant-$1" get configmap,job,deployment,pod -o json 2>/dev/null | jq -c '[.items[] | select(.metadata.name != "kube-root-ca.crt") | "\(.kind)/\(.metadata.name)/\(.metadata.uid)/\(.metadata.generation // 0)"] | sort'
}

guard() { # a Pod that does not fit, or a container out of memory, is a setup error
  local bad
  bad="$(kc get pods -A -o json | jq -r '.items[] | select(.metadata.namespace | startswith("tenant-gp-") or . == "gitops-promotion" or . == "argocd") | .metadata.namespace as $n | .metadata.name as $p
    | ((.status.conditions // [])[] | select(.type == "PodScheduled" and .reason == "Unschedulable") | "\($n)/\($p) Pending: \(.message)"),
      ((.status.containerStatuses // [])[] | select((.state.terminated.reason // .lastState.terminated.reason) == "OOMKilled") | "\($n)/\($p) OOMKilled")')"
  [ -z "$bad" ] || setup_fail "resources: ${bad}"
}
until_ok() { # until_ok <seconds> <command>: 1 on timeout
  local end=$((SECONDS + $1)); shift
  until "$@" 2>/dev/null; do guard; [ "$SECONDS" -lt "$end" ] || return 1; sleep 3; done
}
since() { echo "$((SECONDS - PUSHED_AT)) s"; }
expect() { # expect <seconds> <what> <id> <command on the id...>
  local s="$1" what="$2" id="$3"; shift 3
  if ! until_ok "$s" "$@"; then
    line "$id" >&2; app "$id" | jq -c '.status.conditions, .status.operationState.message' >&2
    fail "${what}: not within ${s} s"
  fi
  note "$what, seen $(since) after the push"
}
to_build() { expect 420 "$1 runs $2" "$1" on_build "$1" "$2"; }

# --- the shared database ------------------------------------------------------------------------------
db() { echo "tenant_$(echo "$1" | tr - _)"; }
sql() { kc -n data exec shared-1 -c postgres -- psql -U postgres -d "$1" -XqAtc "$2"; } # sql <database> <statement>, as administrator
sessions() { sql postgres "select count(*) from pg_stat_activity where usename = '$(db "$1")'"; }
db_exists() { [ "$(sql postgres "select count(*) from pg_database where datname = '$(db "$1")'")" = 1 ]; }
login() { # a login with the tenant's own password; the answer on standard output
  secret_field data "tenant-$1-db" password | kc -n data exec -i shared-1 -c postgres -- \
    sh -c "read -r PGPASSWORD; export PGPASSWORD; psql -h 127.0.0.1 -U $(db "$1") -d $(db "$1") -XqAtc 'select 1' 2>&1" | tail -1 || true
}
