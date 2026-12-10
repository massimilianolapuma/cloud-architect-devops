# shellcheck shell=bash
# shellcheck disable=SC2034 # variables used by the scripts that source this file
# Helpers of reference/tenant-releases (up.sh, check.sh, down.sh). Sourced, never run.
# Builds on the bootstrap's lib.sh: every kubectl call names context cad, every helm call
# --kube-context cad, every minikube call profile cad (through CONTAINER_CONNECTION=cad).
# The Git password of the run lives in a shell variable only and reaches git through an
# environment header, never as an argument, and is never printed.

TR_HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
TR_ROOT="$(cd "${TR_HERE}/../.." && pwd)"
# shellcheck source=../gitops/bootstrap/versions.sh
. "${TR_ROOT}/reference/gitops/bootstrap/versions.sh"
# shellcheck source=../gitops/bootstrap/lib.sh
. "${TR_ROOT}/reference/gitops/bootstrap/lib.sh"
# shellcheck source=versions.sh
. "${TR_HERE}/versions.sh"

TR_NS="tenant-releases"
TR_TENANTS="tr-int tr-early tr-std-a tr-std-b tr-prem"
TR_NAMESPACES="tenant-tr-int tenant-tr-early tenant-tr-std-a tenant-tr-std-b tenant-tr-prem"
# Memory requests of the piece: Git server 16 Mi, receiver 8 Mi, five tenant Pods of 8 Mi
# and five PreSync Job Pods of 8 Mi at once (the most a commit of the proof starts).
TR_REQUESTS_MIB=$((16 + 8 + 5 * 8 + 5 * 8))
# The argocd-cmd-params-cm entry of E6 (design point 3b).
TR_PS_KEY="applicationsetcontroller.enable.progressive.syncs"

pass() { echo "PASS: $*"; }
note() { echo "  $*"; }

# --- Argo CD -------------------------------------------------------------------------------
app_json() { kc -n argocd get application "$1" -o json; }

# app_line <id>: one line of the Application's state, for the record.
app_line() {
  app_json "$1" | jq -r '"\(.metadata.name): sync \(.status.sync.status // "-") at \((.status.sync.revision // "-")[0:7]), health \(.status.health.status // "-"), operation \(.status.operationState.phase // "-") at \((.status.operationState.syncResult.revision // "-")[0:7])\(if (.status.operationState.retryCount // 0) > 0 then ", retries \(.status.operationState.retryCount)" else "" end)"'
}

# deployed <id> <commit>: the Application is Synced and Healthy at the commit, by a sync
# operation of that commit that succeeded.
deployed() {
  app_json "$1" | jq -e --arg c "$2" '.status.sync.status == "Synced" and .status.sync.revision == $c
    and .status.health.status == "Healthy" and .status.operationState.phase == "Succeeded"
    and .status.operationState.syncResult.revision == $c' >/dev/null
}

# at_commit <id> <commit>: the Application has compared the commit and is Synced (no sync
# operation needed) and Healthy.
at_commit() {
  app_json "$1" | jq -e --arg c "$2" '.status.sync.status == "Synced" and .status.sync.revision == $c
    and .status.health.status == "Healthy"' >/dev/null
}

# out_of_sync_at <id> <commit>: the Application has compared the commit and is OutOfSync.
out_of_sync_at() {
  app_json "$1" | jq -e --arg c "$2" '.status.sync.status == "OutOfSync" and .status.sync.revision == $c' >/dev/null
}

# op_failed_at <id> <commit>: the last sync operation, of that commit, ended Failed or Error.
op_failed_at() {
  app_json "$1" | jq -e --arg c "$2" '(.status.operationState.phase == "Failed" or .status.operationState.phase == "Error")
    and .status.operationState.syncResult.revision == $c' >/dev/null
}

# --- the tenants' objects --------------------------------------------------------------------
# release_of <id>: the release of the Deployment's Pod template, only once the rollout of
# its current generation is done; empty otherwise.
release_of() {
  kc -n "tenant-$1" get deployment app -o json 2>/dev/null | jq -r '
    if .status.observedGeneration == .metadata.generation and (.status.updatedReplicas // 0) == 1
       and (.status.availableReplicas // 0) == 1 and (.status.replicas // 0) == 1
    then .spec.template.metadata.labels["tenant.cad/release"] else "" end' || true
}

# job_state <id> <release>: Complete, Failed, Running or absent, for Job migrate-<release>.
job_state() {
  kc -n "tenant-$1" get job "migrate-$2" -o json 2>/dev/null | jq -r '
    if ((.status.conditions // []) | map(select(.type == "Complete" and .status == "True")) | length) > 0 then "Complete"
    elif ((.status.conditions // []) | map(select(.type == "Failed" and .status == "True")) | length) > 0 then "Failed"
    else "Running" end' || echo "absent"
}
job_log() { kc -n "tenant-$1" logs "job/migrate-$2" 2>&1 | tr '\n' ' ' | sed 's/  */ /g; s/ $//'; }
job_times() { # job_times <id> <release>: start and completion (or failure) time
  kc -n "tenant-$1" get job "migrate-$2" -o json | jq -r '"\(.status.startTime // "-") \(.status.completionTime // ((.status.conditions // []) | map(select(.type == "Failed"))[0].lastTransitionTime) // "-")"'
}

# guard_pods: a Pod of the piece Pending for resources, or a container OOMKilled, is a setup
# error (design point 5), never a skipped or passed assertion.
guard_pods() {
  local bad
  bad="$(for ns in $TR_NAMESPACES $TR_NS; do kc -n "$ns" get pods -o json 2>/dev/null || echo '{"items":[]}'; done | jq -r '
    .items[] | .metadata.namespace as $ns | .metadata.name as $p
    | ( (.status.conditions // [])[] | select(.type == "PodScheduled" and .status == "False" and .reason == "Unschedulable")
        | "\($ns)/\($p) Pending: \(.message)" ),
      ( ((.status.containerStatuses // []) + (.status.initContainerStatuses // []))[]
        | select((.state.terminated.reason // .lastState.terminated.reason // "") == "OOMKilled")
        | "\($ns)/\($p)/\(.name) OOMKilled" )')"
  [ -z "$bad" ] || setup_fail "resources: ${bad}"
}

# until_true <seconds> <description> <command...>: like wait_for, with guard_pods on each
# round; returns 1 on timeout (the caller decides whether that is a failure).
until_true() {
  local limit="$1" desc="$2"; shift 2
  local end=$((SECONDS + limit))
  until "$@" >/dev/null 2>&1; do
    guard_pods
    if [ "$SECONDS" -ge "$end" ]; then echo "timeout after ${limit}s waiting for ${desc}" >&2; return 1; fi
    sleep 3
  done
}

# --- memory ----------------------------------------------------------------------------------
# mem_requests_mib <jq select expression on a Pod>: sum of the memory requests of the
# running or pending Pods that match, in MiB.
mem_requests_mib() {
  kc get pods -A -o json | jq "[.items[] | select(.status.phase == \"Running\" or .status.phase == \"Pending\") | select($1)
    | .spec.containers[] | .resources.requests.memory // \"0\"] | map(
      if test(\"Gi\$\") then (.[:-2] | tonumber * 1024) elif test(\"Mi\$\") then (.[:-2] | tonumber)
      elif test(\"Ki\$\") then (.[:-2] | tonumber / 1024) elif test(\"M\$\") then (.[:-1] | tonumber * 1000000 / 1048576)
      else (tonumber / 1048576) end) | add // 0 | floor"
}
TR_POD_SELECT='(.metadata.namespace | IN("tenant-releases","tenant-tr-int","tenant-tr-early","tenant-tr-std-a","tenant-tr-std-b","tenant-tr-prem"))'

# node_memory: the node container's usage and limit in MiB, from podman stats on machine cad
# (the Kubernetes node reports the machine's memory, not the 6 GiB limit of the profile).
node_memory() {
  podman --connection "$MACHINE" stats --no-stream --format '{{.MemUsage}}' "$PROFILE" | LC_ALL=C awk '
    function mib(s) { n = s + 0; if (s ~ /GB$/) return n * 1000; if (s ~ /MB$/) return n; if (s ~ /kB$/) return n / 1000; return n / 1000000 }
    { printf "%d %d\n", mib($1), mib($3) }'
}

record_memory() { # record_memory <label>
  echo "  memory (${1}):"
  kc get node "$PROFILE" -o json | jq -r '"    node capacity: \(.status.capacity.memory), allocatable: \(.status.allocatable.memory)"'
  echo "    sum of memory requests, all running pods: $(mem_requests_mib 'true') MiB; of the piece: $(mem_requests_mib "$TR_POD_SELECT") MiB"
  echo "    node container (podman stats): $(podman --connection "$MACHINE" stats --no-stream --format '{{.MemUsage}}' "$PROFILE")"
  podman machine ssh "$MACHINE" free -m | sed 's/^/    machine: /' || true
}

# memory_fits: the node has room for the piece's requests, or the piece is already there.
memory_fits() {
  local node_used node_limit others
  read -r node_used node_limit <<EOF_MEM
$(node_memory)
EOF_MEM
  case "$node_limit" in ''|0|*[!0-9]*) setup_fail "cannot read the memory limit of the node container ${PROFILE}: '${node_limit}'" ;; esac
  others="$(mem_requests_mib "($TR_POD_SELECT) | not")"
  echo "node container ${node_used} MiB used of ${node_limit} MiB; requests of the other pods ${others} MiB; the piece's ${TR_REQUESTS_MIB} MiB"
  [ $((others + TR_REQUESTS_MIB)) -le "$node_limit" ] \
    || setup_fail "the piece does not fit: requests ${others} + ${TR_REQUESTS_MIB} MiB > node limit ${node_limit} MiB"
  [ $((node_limit - node_used)) -ge "$TR_REQUESTS_MIB" ] || [ "$(mem_requests_mib "$TR_POD_SELECT")" -gt 0 ] \
    || setup_fail "the piece does not fit: ${node_used} of ${node_limit} MiB in use, the piece requests ${TR_REQUESTS_MIB} MiB"
}

# argocd_at_pin: Argo CD of the bootstrap, at its pin, every component ready, with the
# ApplicationSet and notifications controllers (design point 1). Setup error otherwise.
argocd_at_pin() {
  local want="quay.io/argoproj/argocd:${ARGOCD_VERSION}" chart obj img ready
  chart="$(hc -n argocd list -o json 2>/dev/null | jq -r '.[] | select(.name == "argocd") | .chart' || true)"
  [ "$chart" = "argo-cd-${ARGOCD_CHART_VERSION}" ] \
    || setup_fail "Argo CD Helm release is '${chart:-absent}', the pin is argo-cd-${ARGOCD_CHART_VERSION}: run task ref:gitops-bootstrap"
  for obj in deployment/argocd-server deployment/argocd-repo-server deployment/argocd-applicationset-controller \
             deployment/argocd-notifications-controller statefulset/argocd-application-controller; do
    img="$(kc -n argocd get "$obj" -o jsonpath='{.spec.template.spec.containers[0].image}' 2>/dev/null || true)"
    [ "$img" = "$want" ] || setup_fail "${obj} runs '${img:-absent}', the pin is ${want}: run task ref:gitops-bootstrap"
    ready="$(kc -n argocd get "$obj" -o json | jq -r '"\(.status.readyReplicas // 0)/\(.spec.replicas // 1)"')"
    [ "${ready%/*}" = "${ready#*/}" ] && [ "${ready%/*}" -ge 1 ] || setup_fail "${obj} is not ready (${ready}): run task ref:gitops-bootstrap"
    echo "  ${obj}: ${img}, ready ${ready}"
  done
  ready="$(kc -n argocd get deployment argocd-redis -o jsonpath='{.status.readyReplicas}' 2>/dev/null || true)"
  [ "${ready:-0}" -ge 1 ] || setup_fail "argocd-redis is not ready: run task ref:gitops-bootstrap"
}

# --- shared Argo CD settings the piece changes and restores (design point 3) -----------------
# The original value of the progressive-syncs entry is saved, before the first change, in the
# ConfigMap tr-saved-settings of the piece's namespace ("<absent>" when there was none), so
# that check.sh's exit trap and down.sh restore it even after a failed run.
save_progressive() {
  local orig
  kc -n "$TR_NS" get configmap tr-saved-settings >/dev/null 2>&1 && return 0
  orig="$(kc -n argocd get configmap argocd-cmd-params-cm -o json | jq -r --arg k "$TR_PS_KEY" '.data[$k] // "<absent>"')"
  kc -n "$TR_NS" create configmap tr-saved-settings --from-literal="progressive-syncs=${orig}" >/dev/null
  echo "  saved ${TR_PS_KEY}: ${orig}"
}
restart_appset_controller() {
  kc -n argocd rollout restart deployment/argocd-applicationset-controller >/dev/null
  kc -n argocd rollout status deployment/argocd-applicationset-controller --timeout=180s
}
# restore_progressive: removes the piece's RollingSync strategy, puts the entry back as it
# was, restarts the ApplicationSet controller. Does nothing if nothing was saved.
restore_progressive() {
  local saved
  saved="$(kc -n "$TR_NS" get configmap tr-saved-settings -o json 2>/dev/null | jq -r '.data["progressive-syncs"] // empty' || true)"
  [ -n "$saved" ] || return 0
  if [ -n "$(kc -n argocd get applicationset tenant-releases -o jsonpath='{.spec.strategy.type}' 2>/dev/null || true)" ]; then
    kc -n argocd patch applicationset tenant-releases --type json -p '[{"op":"remove","path":"/spec/strategy"}]' >/dev/null
    echo "  removed the RollingSync strategy of ApplicationSet tenant-releases"
  fi
  if [ "$saved" = "<absent>" ]; then
    if kc -n argocd get configmap argocd-cmd-params-cm -o json | jq -e --arg k "$TR_PS_KEY" '.data | has($k)' >/dev/null; then
      kc -n argocd patch configmap argocd-cmd-params-cm --type json -p "[{\"op\":\"remove\",\"path\":\"/data/${TR_PS_KEY}\"}]" >/dev/null
    fi
  else
    kc -n argocd patch configmap argocd-cmd-params-cm --type merge \
      -p "$(jq -cn --arg k "$TR_PS_KEY" --arg v "$saved" '{data: {($k): $v}}')" >/dev/null
  fi
  restart_appset_controller
  kc -n "$TR_NS" delete configmap tr-saved-settings >/dev/null
  echo "  restored ${TR_PS_KEY} (${saved}) and restarted the ApplicationSet controller"
}

# The notifications entries of the piece (manifests/notifications.yaml), all named tr-.
TR_NOTIFICATION_KEYS="service.webhook.tr-receiver template.tr-deployed trigger.tr-on-deployed"
remove_notifications() {
  local k
  for k in $TR_NOTIFICATION_KEYS; do
    if kc -n argocd get configmap argocd-notifications-cm -o json | jq -e --arg k "$k" '(.data // {}) | has($k)' >/dev/null; then
      kc -n argocd patch configmap argocd-notifications-cm --type json -p "[{\"op\":\"remove\",\"path\":\"/data/${k}\"}]" >/dev/null
      echo "  removed ${k} from argocd-notifications-cm"
    fi
  done
}

# --- the release repository ----------------------------------------------------------------
# repo_open: a port-forward to the piece's Git server and a clone of releases.git in $WORK.
repo_open() {
  pf_start "$TR_NS" svc/git 8080
  TR_GIT_URL="http://127.0.0.1:${PF_PORT}/git/releases.git"
  TR_GIT_PW="$(secret_field "$TR_NS" git-users users | sed -n 's/^releaser://p')"
  [ -n "$TR_GIT_PW" ] || setup_fail "no releaser password in ${TR_NS}/git-users: run up.sh"
  REPO="${WORK}/releases"
  wait_for 60 "the piece's Git server" git ls-remote "$TR_GIT_URL"
  rm -rf "$REPO"
  git clone --quiet "$TR_GIT_URL" "$REPO" 2>/dev/null
  tr_git checkout --quiet -B main
}
tr_git() { git -c "user.name=tr-promoter" -c "user.email=tr-promoter@cad.local" -c commit.gpgsign=false -C "$REPO" "$@"; }

# set_release <id> <release> <fail: true|false>: writes releases/<id>.yaml (not committed).
set_release() {
  printf '# Release of tenant %s, written by the promotion step (here: check.sh).\nrelease: %s\nmigration:\n  fail: %s\n' \
    "$1" "$2" "$3" > "${REPO}/releases/$1.yaml"
}

# push <message>: commits what changed and pushes; sets COMMIT and PUSHED_AT (SECONDS).
push() {
  tr_git add -A .
  tr_git commit --quiet -m "$1"
  GIT_CONFIG_COUNT=1 GIT_CONFIG_KEY_0=http.extraHeader \
    GIT_CONFIG_VALUE_0="Authorization: Basic $(printf 'releaser:%s' "$TR_GIT_PW" | base64 | tr -d '\n')" \
    git -C "$REPO" push --quiet origin main
  COMMIT="$(tr_git rev-parse HEAD)"
  PUSHED_AT=$SECONDS
  echo "  commit ${COMMIT:0:7} pushed at $(date -u +%H:%M:%S): $1"
}
