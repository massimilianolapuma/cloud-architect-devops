# shellcheck shell=bash
# Helpers of reference/operator-access (up.sh, check.sh, down.sh). Sourced, never run.
# Builds on the bootstrap's lib.sh: every kubectl call names context cad, every minikube call
# profile cad (through CONTAINER_CONNECTION=cad). Secrets (OpenBao tokens, wrapping tokens,
# issued credentials, passwords) live in shell variables only: they reach curl, kubectl and
# jq on standard input or through process substitution, never as arguments, and are never
# printed. Request bodies that hold them are never written to disk.

OA_HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
OA_ROOT="$(cd "${OA_HERE}/../.." && pwd)"
# shellcheck source=../gitops/bootstrap/versions.sh
. "${OA_ROOT}/reference/gitops/bootstrap/versions.sh"
# shellcheck source=../gitops/bootstrap/lib.sh
. "${OA_ROOT}/reference/gitops/bootstrap/lib.sh"
# shellcheck source=versions.sh
. "${OA_HERE}/versions.sh"

# The piece's namespaces; operator-access belongs to the bootstrap (only the piece's objects
# in it are the piece's: RustFS and the label app=oa-rustfs).
OA_NAMESPACES="tenant-oa-a tenant-oa-b oa-data oa-runner-a oa-runner-b"
PG_HOST="oa-pg-rw.oa-data.svc.cluster.local."
# Memory requests of the piece (manifests/workloads.yaml), plus two SQL Jobs at a time.
OA_REQUESTS_MIB=$((256 + 64 + 8 + 8 + 2 * 32))

# --- OpenBao -------------------------------------------------------------------------
bao_open() { pf_start openbao svc/openbao 8200; BAO="http://127.0.0.1:${PF_PORT}"; }

# bao <token> <method> <path>, JSON body on stdin (use </dev/null for none).
# Sets BAO_CODE and BAO_BODY; never fails, never prints.
bao() {
  local out
  out="$(curl -sS -X "$2" -H @<(printf 'X-Vault-Token: %s\n' "$1") -H 'Content-Type: application/json' \
    --data-binary @- -w '\n%{http_code}' "${BAO}/v1/$3" || true)"
  BAO_CODE="${out##*$'\n'}"
  BAO_BODY="${out%$'\n'*}"
}
bao_errors() { printf '%s' "$BAO_BODY" | jq -r '(.errors // []) | map(gsub("\n|\t"; " ") | gsub("  +"; " ")) | join("; ")' 2>/dev/null || true; }

# admin_login: ADMIN_TOKEN for role operator-access-admin (policy oa-admin, OA-D26).
admin_login() {
  local jwt
  jwt="$(kc -n operator-access create token operator-access-admin --duration=60m)"
  bao "" POST auth/kubernetes/login < <(printf '{"role":"operator-access-admin","jwt":"%s"}' "$jwt")
  unset jwt
  ADMIN_TOKEN="$(printf '%s' "$BAO_BODY" | jq -r '.auth.client_token // empty')"
  [ -n "$ADMIN_TOKEN" ] || setup_fail "operator-access-admin cannot log in to OpenBao (${BAO_CODE}: $(bao_errors)); run task ref:gitops-bootstrap"
}

# user_login <user>: a new random password for the user (set with ADMIN_TOKEN), then a login.
# Sets LOGIN_TOKEN, LOGIN_ENTITY, LOGIN_TTL and LOGIN_PW (kept only for a later re-login).
user_login() {
  LOGIN_PW="$(gen_secret)"
  bao "$ADMIN_TOKEN" POST "auth/oa-userpass/users/$1/password" < <(printf '{"password":"%s"}' "$LOGIN_PW")
  [ "$BAO_CODE" = "204" ] || setup_fail "setting the password of $1: ${BAO_CODE} $(bao_errors)"
  user_relogin "$1"
}
user_relogin() { # user_relogin <user>: login with LOGIN_PW
  bao "" POST "auth/oa-userpass/login/$1" < <(printf '{"password":"%s"}' "$LOGIN_PW")
  LOGIN_TOKEN="$(printf '%s' "$BAO_BODY" | jq -r '.auth.client_token // empty')"
  LOGIN_ENTITY="$(printf '%s' "$BAO_BODY" | jq -r '.auth.entity_id // empty')"
  LOGIN_TTL="$(printf '%s' "$BAO_BODY" | jq -r '.auth.lease_duration // empty')"
  [ -n "$LOGIN_TOKEN" ] || setup_fail "login of $1: ${BAO_CODE} $(bao_errors)"
}

# --- PostgreSQL ----------------------------------------------------------------------
# pgx <database>: SQL on stdin, run by postgres through the instance Pod (peer auth).
pgx() { kc -n oa-data exec -i oa-pg-1 -c postgres -- psql -X -v ON_ERROR_STOP=1 -qtA -d "$1"; }
role_exists() { [ "$(echo "SELECT count(*) FROM pg_roles WHERE rolname = '$1'" | pgx postgres)" = "1" ]; }

# --- Kubernetes ----------------------------------------------------------------------
# guard_pods: a Pod of the piece Pending for resources, or a container OOMKilled, is a
# setup error (design point 6), never a skipped or passed assertion.
guard_pods() {
  local bad
  bad="$(for ns in $OA_NAMESPACES operator-access; do kc -n "$ns" get pods -o json; done | jq -r '
    .items[] | .metadata.namespace as $ns | .metadata.name as $p
    | ( (.status.conditions // [])[] | select(.type == "PodScheduled" and .status == "False" and .reason == "Unschedulable")
        | "\($ns)/\($p) Pending: \(.message)" ),
      ( ((.status.containerStatuses // []) + (.status.initContainerStatuses // []))[]
        | select((.state.terminated.reason // .lastState.terminated.reason // "") == "OOMKilled")
        | "\($ns)/\($p)/\(.name) OOMKilled" )')"
  [ -z "$bad" ] || setup_fail "resources: ${bad}"
}

# mem_requests_mib <jq select expression on a Pod>: sum of the memory requests of the
# running or pending Pods that match, in MiB.
mem_requests_mib() {
  kc get pods -A -o json | jq "[.items[] | select(.status.phase == \"Running\" or .status.phase == \"Pending\") | select($1)
    | .spec.containers[] | .resources.requests.memory // \"0\"] | map(
      if test(\"Gi\$\") then (.[:-2] | tonumber * 1024) elif test(\"Mi\$\") then (.[:-2] | tonumber)
      elif test(\"Ki\$\") then (.[:-2] | tonumber / 1024) elif test(\"M\$\") then (.[:-1] | tonumber * 1000000 / 1048576)
      else (tonumber / 1048576) end) | add // 0 | floor"
}
OA_POD_SELECT='(.metadata.namespace | IN("tenant-oa-a","tenant-oa-b","oa-data","oa-runner-a","oa-runner-b")) or (.metadata.labels.app == "oa-rustfs")'

# node_memory: prints the node container's usage and limit in MiB, from podman stats
# (the Kubernetes node reports the machine's memory, not the 6 GiB limit of the profile).
node_memory() {
  podman --connection "$MACHINE" stats --no-stream --format '{{.MemUsage}}' "$PROFILE" | LC_ALL=C awk '
    function mib(s) { n = s + 0; if (s ~ /GB$/) return n * 1000; if (s ~ /MB$/) return n; if (s ~ /kB$/) return n / 1000; return n / 1000000 }
    { printf "%d %d\n", mib($1), mib($3) }'
}

record_memory() { # record_memory <label>
  echo "  memory (${1}):"
  kc get node "$PROFILE" -o json | jq -r '"    node capacity: \(.status.capacity.memory), allocatable: \(.status.allocatable.memory)"'
  echo "    sum of memory requests, all running pods: $(mem_requests_mib 'true') MiB; of the piece: $(mem_requests_mib "$OA_POD_SELECT") MiB"
  echo "    node container (podman stats): $(podman --connection "$MACHINE" stats --no-stream --format '{{.MemUsage}}' "$PROFILE")"
  podman machine ssh "$MACHINE" free -m | sed 's/^/    machine: /' || true
}

# run_sql_job <namespace> <job> <database> <deadline s> <sql>; username and password on
# stdin, one per line. The credential goes into a Secret of the runner namespace (created
# with kubectl create, so no copy lands in an annotation), the Job reads it as PGUSER and
# PGPASSWORD. Sets JOB_STATUS (Complete or Failed) and JOB_LOG; deletes Secret and Job.
run_sql_job() {
  start_sql_job "$@"
  wait_sql_job "$1" "$2" "$4"
}
start_sql_job() {
  local ns="$1" job="$2" db="$3" deadline="$4" sql="$5"
  jq -Rn --arg n "$job" --arg ns "$ns" '[inputs] as [$u, $p]
    | {apiVersion: "v1", kind: "Secret", metadata: {name: $n, namespace: $ns, labels: {app: "oa-sql"}},
       type: "Opaque", stringData: {username: $u, password: $p}}' | kc create -f - >/dev/null
  jq -n --arg n "$job" --arg ns "$ns" --arg db "$db" --arg sql "$sql" --arg img "$OA_PG_IMAGE" \
    --arg host "$PG_HOST" --argjson dl "$deadline" '
    {apiVersion: "batch/v1", kind: "Job", metadata: {name: $n, namespace: $ns, labels: {app: "oa-sql"}},
     spec: {backoffLimit: 0, activeDeadlineSeconds: $dl, ttlSecondsAfterFinished: 900,
       template: {metadata: {labels: {app: "oa-sql"}}, spec: {
         restartPolicy: "Never", automountServiceAccountToken: false,
         securityContext: {runAsNonRoot: true, runAsUser: 26, runAsGroup: 26, seccompProfile: {type: "RuntimeDefault"}},
         containers: [{name: "psql", image: $img, command: ["psql", "-X", "-v", "ON_ERROR_STOP=1", "-tA", "-c", $sql],
           env: [{name: "PGHOST", value: $host}, {name: "PGDATABASE", value: $db}, {name: "PGSSLMODE", value: "require"},
                 {name: "PGCONNECT_TIMEOUT", value: "10"}, {name: "PGAPPNAME", value: $n},
                 {name: "PGUSER", valueFrom: {secretKeyRef: {name: $n, key: "username"}}},
                 {name: "PGPASSWORD", valueFrom: {secretKeyRef: {name: $n, key: "password"}}}],
           resources: {requests: {cpu: "20m", memory: "32Mi"}, limits: {cpu: "200m", memory: "64Mi"}},
           securityContext: {allowPrivilegeEscalation: false, capabilities: {drop: ["ALL"]}}}]}}}}' \
    | kc apply -f - >/dev/null
}
wait_sql_job() { # wait_sql_job <namespace> <job> <deadline s>
  local ns="$1" job="$2" end=$((SECONDS + $3 + 60)) s f
  JOB_STATUS=""
  while [ "$SECONDS" -lt "$end" ]; do
    guard_pods
    s="$(kc -n "$ns" get job "$job" -o jsonpath='{.status.succeeded}')"
    f="$(kc -n "$ns" get job "$job" -o jsonpath='{.status.failed}')"
    if [ "${s:-0}" -ge 1 ]; then JOB_STATUS="Complete"; break; fi
    if [ "${f:-0}" -ge 1 ]; then JOB_STATUS="Failed"; break; fi
    sleep 1
  done
  [ -n "$JOB_STATUS" ] || setup_fail "Job ${ns}/${job} neither completed nor failed in time"
  JOB_LOG="$(kc -n "$ns" logs "job/${job}" 2>&1 | tr '\n' ' ' | sed 's/  */ /g')"
  kc -n "$ns" delete job "$job" --wait=false >/dev/null 2>&1 || true
  kc -n "$ns" delete secret "$job" >/dev/null 2>&1 || true
}

# --- Kubernetes audit log on the API server (E10) -----------------------------------------
# apiserver_files: the API server's log files (rotated ones included), found as root
# (the ssh user of the node cannot list /var/log/pods).
apiserver_files() {
  mk ssh -- "sudo find /var/log/pods -path '*/kube-system_kube-apiserver-${PROFILE}_*/kube-apiserver/*' -type f" 2>/dev/null | tr -d '\r' | tr '\n' ' '
}
# apiserver_lines <fixed string>: audit events of the API server's log that contain the
# string, one JSON event per line.
apiserver_lines() {
  { mk ssh -- "sudo zgrep -hF -- '$1' $(apiserver_files)" 2>/dev/null || true; } \
    | tr -d '\r' | sed -n 's/^[^ ]* std[a-z]* [FP] //p' | grep '"kind":"Event"' || true
}
apiserver_count() { # apiserver_count <fixed string>: lines of the API server's log that contain it
  { mk ssh -- "sudo zgrep -chF -- '$1' $(apiserver_files)" 2>/dev/null || true; } \
    | tr -d '\r' | awk '{ s += $1 } END { print s + 0 }'
}

# --- Kubernetes API with a bearer token (E7) ----------------------------------------------
api_init() {
  API_SERVER="$(kubectl config view --context "$CTX" --minify -o jsonpath='{.clusters[0].cluster.server}')"
  API_CA="$(kubectl config view --context "$CTX" --minify -o jsonpath='{.clusters[0].cluster.certificate-authority}')"
}
api_get() { # api_get <token> <path>: sets API_CODE and API_BODY
  local out
  out="$(curl -sS --cacert "$API_CA" -H @<(printf 'Authorization: Bearer %s\n' "$1") -w '\n%{http_code}' "${API_SERVER}$2" || true)"
  API_CODE="${out##*$'\n'}"
  API_BODY="${out%$'\n'*}"
}
