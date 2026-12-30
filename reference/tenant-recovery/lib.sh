# shellcheck shell=bash
# shellcheck disable=SC2034 # variables used by the scripts that source this file
# Helpers of up.sh, restore.sh, check.sh, failures.sh and down.sh. Sourced, never run. Built on the bootstrap's
# lib.sh: every kubectl call names context cad, every minikube call profile cad.
REC="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "${REC}/../.." && pwd)"
# shellcheck source=../gitops/bootstrap/versions.sh
. "${ROOT}/reference/gitops/bootstrap/versions.sh"
# shellcheck source=../gitops/bootstrap/lib.sh
. "${ROOT}/reference/gitops/bootstrap/lib.sh"
# shellcheck source=versions.sh
. "${REC}/versions.sh"

# Clones, the signing key and the encrypted dumps, between up.sh and down.sh. Mode 700.
STATE="${TMPDIR:-/tmp}/cad-tenant-recovery"
export GNUPGHOME="${STATE}/gpg"
L=cad.piece=tenant-recovery
FENCE=tenant-rec- # the piece's Applications
# The premium tenant is what the platform's chart makes, but for its archive. So it can go through the fence as in an
# installation: fence_shut lets nobody through any more, and gives the fence the values of this archive. fence_ajar: as before.
fence_archive() { kc -n argocd patch configmap tenant-fence --type merge -p "$(jq -nc --arg o "$1" --arg n "$2" '{data: {backupObjectStore: $o, backupNamespace: $n}}')" >/dev/null; }
fence_shut() { # fails if an object that is not this tenant's still passes
  local out
  fence_archive backup rec-store && fence_set_proofs "" || return 1
  asked() { out="$(jq -n '{apiVersion: "rbac.authorization.k8s.io/v1", kind: "Role", metadata: {name: "provision-tenant-rec-globex", namespace: "tenant-rec-globex",
      labels: {"tenant.cad/id": "rec-globex"},
      annotations: {"argocd.argoproj.io/tracking-id": "tenant-rec-globex:rbac.authorization.k8s.io/Role:tenant-rec-globex/provision-tenant-rec-globex"}},
      rules: [{apiGroups: [""], resources: ["secrets"], resourceNames: ["tenant-other-app"], verbs: ["get"]}]}' \
    | kc replace --as system:serviceaccount:argocd:argocd-application-controller --dry-run=server -f - 2>&1)"; [[ "$out" == *"tenant-fence: a Role in the tenant's namespace"* ]]; }
  until_ok 60 asked || { echo "the fence is not shut: ${out}" >&2; return 1; }
}
archive_forgotten() { # for down.sh: the fence knows this piece's archive no more. Another one's values stay
  local now; now="$(kc -n argocd get configmap tenant-fence --ignore-not-found -o json)" || return 1
  if [ -n "$now" ] && [ "$(jq -r .data.backupNamespace <<<"$now")" = rec-store ]; then fence_archive none none; fi
}
fence_ajar() { fence_set_proofs "$FENCE" && fence_archive none none; }
# own_roles <id> <server>: both Roles whose content follows the server have exactly the rule of the chart, and no name of before
own_roles() {
  local r name
  for r in "provision-tenant-$1 $2-app" "ca-reader-$1 $2-ca"; do read -r r name <<<"$r"
    kc -n "tenant-$1" get role "$r" -o json | jq -e --arg n "$name" '.rules == [{apiGroups: [""], resources: ["secrets"], resourceNames: [$n], verbs: ["get"]}]' >/dev/null || return 1
  done
}
REC_CA=rec-shared-ca-cert # in `provisioning`: the CA of the piece's shared server
# rec_values <address of the API server> <port> <CA of OpenBao>: this cluster's values for the platform's tenant chart
rec_values() {
  [ -n "${3:-}" ] || setup_fail "no values for the tenant chart without the CA of OpenBao"
  printf '# This cluster, for reference/tenant-recovery.\nplatform:\n  apiServer: {cidr: %s/32, port: %s}\n  sharedDatabase: {namespace: rec-data, cluster: shared, host: shared-rw.rec-data.svc.cluster.local., caSecret: %s}\n  openbao: {caSecret: openbao-ca-cert, caBundle: "%s"}\n  backup: {objectStore: backup, storeNamespace: rec-store, storePort: 9000}\n' \
    "$1" "$2" "$REC_CA" "$3"
}
PLUGIN=barman-cloud.cloudnative-pg.io
WINDOW_COPY_HOURS=72 DAMAGED_DAYS=30

FINISHED=no
finish() { # bash 3.2 can end with 0 when a trap is set and the script stopped early: say so
  local rc="${1:-$?}"
  cleanup
  if [ "$FINISHED" != yes ] && [ "$rc" = 0 ]; then echo "FAIL: the script stopped before its end" >&2; rc=1; fi
  exit "$rc"
}
note() { echo "  $*"; }
refuse() { echo "REFUSED: $*" >&2; exit 3; }
until_ok() { local end=$((SECONDS + $1)); shift; until "$@" 2>/dev/null; do [ "$SECONDS" -lt "$end" ] || return 1; sleep 2; done; }
free_mb() { mk ssh -- df -Pm /var </dev/null | awk 'END {print $4}' | tr -dc 0-9; }
disk() { # disk <what comes next>: the machine is shared, and a full disk stops everybody
  local free; free="$(free_mb)"; note "free disk in the node before $1: ${free} MB"
  [ "$free" -ge 3000 ] || setup_fail "less than 3000 MB free: not started: $1"
}

# --- the rules, the store -----------------------------------------------------------------------------------
# rules <function> <JSON argument>...: the functions of incident.mjs. A refusal ends the script.
rules() { local fn="$1"; shift; printf '%s\n' "$@" | jq -sc . | node "${REC}/incident.mjs" "$fn"; }
j() { jq -n --arg v "$1" '$v'; } # a text as JSON
now() { date -u +%Y-%m-%dT%H:%M:%SZ; }
s3() { local as="$1"; shift; kc -n rec-store exec -i s3 -- python3 /app/s3.py "$as" "$@"; } # reads standard input
s3n() { s3 "$@" </dev/null; }
incident_key() { echo "incidents/$1.json"; }
incident_get() { s3n incidents get evidence "$(incident_key "$1")"; }
incident_put() { s3 incidents put evidence "$(incident_key "$1")"; }
erasures() { s3n incidents get evidence "lists/erasures/$1.json"; }
purges() { s3n incidents get evidence lists/purges.json; }
utc_in() { node -e 'console.log(new Date(Date.now() + Number(process.argv[1]) * 3600e3).toISOString())' "$1"; }

# --- PostgreSQL ---------------------------------------------------------------------------------------------
# sql <namespace> <server> <database>: SQL on standard input, as the administrator, over the Pod's own socket.
sql() { kc -n "$1" exec -i "$2-1" -c postgres -- psql -X -v ON_ERROR_STOP=1 -qtA -d "$3"; }
# In a tenant's database the tenant's own code can run: triggers, constraints, casts, views. `SET ROLE` in an
# administrator's session does not hold it, because that code can call `RESET ROLE`, and on the shared server an
# administrator opens every tenant. So whatever may run such code has a login of its own, which is a member of the
# tenant's role and of nothing else, for as long as the program runs.
# as_tenant <namespace> <server> <the tenant's role> <database> <program> [arguments]: its standard input is passed on
as_tenant() {
  local ns="$1" srv="$2" role="$3" db="$4" login="$3__restore" pw rc=0; shift 4
  pw="$(openssl rand -hex 24)"
  sql "$ns" "$srv" postgres <<EOF_LOGIN || return 1
SET client_min_messages = warning;
DROP ROLE IF EXISTS "${login}";
CREATE ROLE "${login}" LOGIN NOSUPERUSER PASSWORD '${pw}' IN ROLE "${role}";
SELECT format('ALTER ROLE %I VALID UNTIL %L', '${login}', now() + interval '1 hour') \\gexec
EOF_LOGIN
  { echo "$pw"; cat; } | kc -n "$ns" exec -i "${srv}-1" -c postgres -- sh -c '
    read -r PGPASSWORD; export PGPASSWORD PGHOST=127.0.0.1 PGSSLMODE=require PGUSER="$1" PGDATABASE="$2" PGOPTIONS="-c role=$3 -c row_security=off"
    shift 3; exec "$@"' _ "$login" "$db" "$role" "$@" || rc=$?
  sql "$ns" "$srv" postgres <<<"DROP ROLE \"${login}\"" || return 1
  return "$rc"
}
tsql() { as_tenant "$1" "$2" "$3" "$4" psql -X -v ON_ERROR_STOP=1 -qtA; }
# admin <namespace> <server> <the tenant's database>: the administrator there, who finds only PostgreSQL's own functions
admin() { kc -n "$1" exec -i "$2-1" -c postgres -- env 'PGOPTIONS=-c search_path=pg_catalog' psql -X -v ON_ERROR_STOP=1 -qtA -d "$3"; }
sums() { sql "$1" "$2" "$3" < "${REC}/sql/sums.sql"; }
mark_of() { # mark_of <namespace> <server> <database>
  sql "$1" "$2" postgres <<<"SELECT coalesce(shobj_description(oid, 'pg_database'), 'no mark') FROM pg_database WHERE datname = '$3'"; }
free_kb() { kc -n "$1" exec "$2-1" -c postgres -- df -Pk /var/lib/postgresql/data </dev/null | awk 'END {print $4}'; }
size_kb() { sql "$1" "$2" postgres <<<"SELECT pg_database_size('$3') / 1024"; }
# After the server was made, and again after it was made anew, with another CA. In an installation: the copies of
# reference/gitops/bootstrap/manifests/shared-ca.yaml. The certificate only: the Secret holds the private key too.
shared_ca() {
  kc -n rec-data get secret shared-ca -o json | jq -e --arg n "$REC_CA" '.data["ca.crt"] | select(. != null and . != "")
    | {apiVersion: "v1", kind: "Secret", metadata: {name: $n, namespace: "provisioning", labels: {"cad.piece": "tenant-recovery"}}, data: {"ca.crt": .}}' | kc apply -f - >/dev/null \
    || fail "the CA of rec-data/shared did not reach provisioning"
}
healthy() { [ "$(kc -n "$1" get clusters.postgresql.cnpg.io "$2" -o jsonpath='{.status.phase}/{.status.readyInstances}')" = "Cluster in healthy state/1" ]; }
# archive_path <namespace> <server>: the server's folder in the store
archive_path() { kc -n "$1" get clusters.postgresql.cnpg.io "$2" -o json | jq -r --arg p "$PLUGIN" '[.spec.plugins[]? | select(.name == $p) | .parameters.serverName][0] // .metadata.name'; }
# Closes the log file, prints its name. One byte back: right after a switch PostgreSQL 17 names the next file, still empty.
new_log() { sql "$1" "$2" postgres <<<"SELECT pg_walfile_name(pg_switch_wal() - 1)"; }
archived() { # everything up to that log file is in the store
  [ "$(sql "$1" "$2" postgres <<<"SELECT coalesce(last_archived_wal >= '$3', false) FROM pg_stat_archiver")" = t ]; }
backup() { # backup <namespace> <server> <name>
  kc -n "$1" apply -f - >/dev/null <<EOF_BACKUP
apiVersion: postgresql.cnpg.io/v1
kind: Backup
metadata: {name: $3, labels: {cad.piece: tenant-recovery}}
spec: {cluster: {name: $2}, method: plugin, pluginConfiguration: {name: ${PLUGIN}}}
EOF_BACKUP
  until_ok 300 backup_ended "$1" "$3" || fail "base backup $1/$3 did not end within 300 s"
  [ "$(kc -n "$1" get backups.postgresql.cnpg.io "$3" -o jsonpath='{.status.phase}')" = completed ] || fail "base backup $1/$3: $(kc -n "$1" get backups.postgresql.cnpg.io "$3" -o jsonpath='{.status.phase} {.status.error}')"
}
backup_ended() { case "$(kc -n "$1" get backups.postgresql.cnpg.io "$2" -o jsonpath='{.status.phase}')" in completed | failed) ;; *) return 1 ;; esac; }

# object_store <namespace> <name> <user of the store> <Secret with the keys> <key name> [bucket]: an ObjectStore and its
# Secrets, moved from rec-store through a pipe. The key comes from the server's Secret or the custodian's.
# The user `lent:<folder>` is made for this recovery: it reads that folder and nothing else, because the namespace
# can be a tenant's, and take_back removes it.
object_store() {
  local ns="$1" name="$2" user="$3" from="$4" key="$5" lent=null
  case "$user" in lent:*) lent="$(s3n root lend "$name" "${user#lent:}")" || return 1 ;; esac
  { kc -n rec-store get secret store-users "$from" -o json; kc -n rec-store get configmap store-ca -o json; echo "$lent"; } | jq -s --arg n "$name" --arg u "$user" --arg k "$key" '
    (.[0].items) as $s | (if .[2] then .[2] | map_values(@base64) else {ak: $s[0].data[$u + ".ak"], sk: $s[0].data[$u + ".sk"]} end) as $c | {apiVersion: "v1", kind: "List", items: [
      {apiVersion: "v1", kind: "Secret", metadata: {name: ($n + "--s3"), labels: {"cad.piece": "tenant-recovery", "cnpg.io/reload": "true"}},
       data: {ak: $c.ak, sk: $c.sk, region: ("us-east-1" | @base64), key: $s[1].data[$k]}},
      {apiVersion: "v1", kind: "Secret", metadata: {name: ($n + "--ca"), labels: {"cad.piece": "tenant-recovery", "cnpg.io/reload": "true"}},
       data: {"ca.crt": (.[1].data["ca.crt"] | @base64)}}]}' | kc -n "$ns" apply -f - >/dev/null
  kc -n "$ns" apply -f - >/dev/null <<EOF_STORE
apiVersion: barmancloud.cnpg.io/v1
kind: ObjectStore
metadata: {name: ${name}, labels: {cad.piece: tenant-recovery}}
spec:
  # No retentionPolicy: the store deletes, not the server. A server that may delete can hide its whole history.
  configuration:
    destinationPath: s3://${6:-backup}/
    endpointURL: https://store.rec-store.svc:9000
    endpointCA: {name: ${name}--ca, key: ca.crt}
    s3Credentials:
      accessKeyId: {name: ${name}--s3, key: ak}
      secretAccessKey: {name: ${name}--s3, key: sk}
      region: {name: ${name}--s3, key: region}
      sseCustomerKey: {name: ${name}--s3, key: key}
    wal: {compression: gzip}
    data: {compression: gzip, immediateCheckpoint: true, jobs: 1}
  instanceSidecarConfiguration:
    resources: {requests: {cpu: 20m, memory: 64Mi}, limits: {cpu: 500m, memory: 384Mi}}
EOF_STORE
}
take_back() { s3n root take-back "$1" >/dev/null; } # take_back <name>: the store's user of that recovery is gone
# recovered_server <live Cluster as JSON> <namespace> <name> <folder in the store> <ObjectStore> <moment, or latest> [database owner's name]
# The new server's Cluster object: image, volume and parameters of the live one, no archive.
recovered_server() {
  jq --arg ns "$2" --arg name "$3" --arg path "$4" --arg store "$5" --arg at "$6" --arg db "${7:-}" --arg p "$PLUGIN" '{
    apiVersion, kind, metadata: {name: $name, namespace: $ns, labels: {"cad.piece": "tenant-recovery"}, annotations: {"cad.recovery/moment": $at}},
    spec: {instances: 1, imageName: .spec.imageName, enableSuperuserAccess: false,
      storage: (.spec.storage | {size, storageClass} | with_entries(select(.value != null))), resources: .spec.resources,
      postgresql: {parameters: (.spec.postgresql.parameters | {shared_buffers, max_connections})},
      bootstrap: {recovery: ({source: "origin"} + (if $at == "latest" then {} else {recoveryTarget: {targetTime: $at}} end) + (if $db == "" then {} else {database: $db, owner: $db} end))},
      externalClusters: [{name: "origin", plugin: {name: $p, parameters: {barmanObjectName: $store, serverName: $path}}}]}}' <<<"$1"
}
# stand_alone <namespace> <server> <database>: the server forgets where it was recovered from. As long as it names
# that ObjectStore, its Pod mounts the store's Secrets, and without them the plugin stops the operator's work on
# this server: no restart, no hibernation, no purge, while it still says that it is healthy (seen on 2026-12-24).
stand_alone() {
  kc -n "$1" patch clusters.postgresql.cnpg.io "$2" --type merge -p "$(jq -n --arg d "$3" '{spec: {externalClusters: null, bootstrap: {recovery: null, initdb: {database: $d, owner: $d}}}}')" >/dev/null
}
# clean <namespace> <server> <database> <tenant> <moment>: the erasures made since the moment; prints how many rows.
# Then it looks for them again: a trigger of the tenant that turns a DELETE into a mark would keep the person.
clean() {
  set -e # these run inside $( ), where bash 3.2 does not keep it
  local tables plan role rows left; role="$(db_of "$4")"
  tables="$(tsql "$1" "$2" "$role" "$3" <<<"SET search_path = pg_catalog; SELECT coalesce(json_agg(tablename), '[]') FROM pg_catalog.pg_tables WHERE schemaname = 'public'")"
  plan="$(rules eraseSql "$(erasures "$4")" "$(j "$5")" "$tables")"
  rows="$(jq -r .sql <<<"$plan" | tsql "$1" "$2" "$role" "$3")"
  left="$(jq -r .check <<<"$plan" | tsql "$1" "$2" "$role" "$3")"
  [ "$left" = 0 ] || fail "${left:-?} rows of the erasure list are still there in $3 after the DELETE: a trigger or a rule of the tenant keeps them. The product's owner erases them, then run the step again"
  echo "$rows"
}
# drop_purged <namespace> <server> <moment>: tenants purged since the moment; prints how many databases went.
drop_purged() {
  set -e # these run inside $( ), where bash 3.2 does not keep it
  local ids id n=0 db
  ids="$(rules purgedSince "$(purges)" "$(j "$3")" | jq -r '.[]')"
  for id in $ids; do
    for db in $(sql "$1" "$2" postgres <<<"SELECT datname FROM pg_database WHERE datname = '$(db_of "$id")' OR datname ~ '^$(db_of "$id")__(restored|damaged)_inc[0-9]+\$'"); do
      sql "$1" "$2" postgres <<<"DROP DATABASE \"${db}\" WITH (FORCE)"; n=$((n + 1))
    done
    sql "$1" "$2" postgres <<<"SELECT format('DROP ROLE %I', rolname) FROM pg_roles WHERE rolname ~ '^$(db_of "$id")(__r_[0-9_]+|__restore)?\$' \\gexec"
  done
  echo "$n"
}
db_of() { rules names '"inc0"' "$(j "$1")" | jq -r .db; }
# rewrite <namespace> <server> <database> <tenant>: every table of the erasure list written anew, statistics
# too, and the log file closed. A DELETE, and a plain VACUUM after it, leave the value in the files that go to
# the store. Prints the last log file that may hold the old rows.
rewrite() {
  set -e # these run inside $( ), where bash 3.2 does not keep it
  local t tables
  tables="$(erasures "$4" | jq -r '[.lines[].table] | unique[] | select(test("^[a-z_][a-z0-9_]{0,62}$"))')"
  for t in $tables; do
    [ "$(admin "$1" "$2" "$3" <<<"SELECT to_regclass('public.\"${t}\"') IS NOT NULL")" = t ] || continue
    admin "$1" "$2" "$3" <<<"VACUUM (FULL, ANALYZE) public.\"${t}\""
  done
  admin "$1" "$2" "$3" <<<'VACUUM FULL pg_statistic'
  sql "$1" "$2" postgres <<<'CHECKPOINT'
  new_log "$1" "$2"
  sql "$1" "$2" postgres <<<'CHECKPOINT'
}
tenant_dbs() { sql "$1" "$2" postgres <<<"SELECT datname FROM pg_database WHERE datname LIKE 'tenant\\_%' ORDER BY 1"; }

# --- the tenant files, through a port-forward that is opened again if it drops --------------------------------
# In an installation tenant-manager writes these files, after its approvals (ADR 0006, ADR 0014).
connect() {
  local pw r; pf_start rec-platform svc/git 8080; GIT_PORT="$PF_PORT"
  pw="$(secret_field rec-platform git-users users | sed -n 's/^platform://p')"
  for r in platform tenants; do
    [ -d "${STATE}/${r}/.git" ] || git init --quiet -b main "${STATE}/${r}"
    # In the clone's own configuration (folder of mode 700, removed by down.sh), never an argument.
    printf '[core]\n\trepositoryformatversion = 0\n[remote "origin"]\n\turl = http://127.0.0.1:%s/git/%s.git\n\tfetch = +refs/heads/*:refs/remotes/origin/*\n[http]\n\textraHeader = Authorization: Basic %s\n' \
      "$GIT_PORT" "$r" "$(printf 'platform:%s' "$pw" | base64 | tr -d '\n')" > "${STATE}/${r}/.git/config"
  done
}
GIT_PORT=""
g() { local r="$1"; shift; GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1 git -C "${STATE}/${r}" -c gpg.format=openpgp -c user.name=rec-tenants -c user.email=rec-tenants@example.invalid "$@"; }
# A port-forward can die between two calls, so the first failure opens another one.
sync_clone() {
  { [ -n "$GIT_PORT" ] && g "$1" fetch --quiet origin 2>/dev/null; } || { connect; g "$1" fetch --quiet origin; }
  g "$1" checkout --quiet --force --detach origin/main; g "$1" clean -qfd
}
push() { # push <repository> <message>: signed; nothing to commit is no error
  g "$1" add -A
  if ! g "$1" diff --cached --quiet; then
    g "$1" commit --quiet "--gpg-sign=$(cat "${STATE}/key")" -m "$2"
    g "$1" push --quiet origin HEAD:refs/heads/main
    note "$1 $(g "$1" rev-parse --short HEAD): $2"
  fi
}
file_of() { echo "${STATE}/tenants/tenants/$1.yaml"; }
text_json() { jq -Rs . < "$1"; }
tenant_json() { rules tenantFile "$(text_json "$(file_of "$1")")"; }
tenant_at() { # tenant_at <id> <moment in UTC>: the file at that moment, as JSON; null if there was none
  local c; c="$(g tenants rev-list -1 "--before=$2" HEAD)"
  if [ -z "$c" ] || ! g tenants show "${c}:tenants/$1.yaml" > "${WORK}/then.yaml" 2>/dev/null; then echo null; return; fi
  rules tenantFile "$(text_json "${WORK}/then.yaml")"
}
set_field() { # set_field <id> <field> <value> <message>: one signed commit
  sync_clone tenants
  rules setField "$(text_json "$(file_of "$1")")" "$(j "$2")" "$(j "$3")" > "${WORK}/new.yaml"
  cp "${WORK}/new.yaml" "$(file_of "$1")"
  push tenants "tenant($1): $4"
}

# --- Argo CD ----------------------------------------------------------------------------------------------------
app() { kc -n argocd get application "tenant-$1" -o json; }
tip() { g tenants rev-parse HEAD; }
# applied <id>: the tip of the tenants repository is what runs, in both Applications of a tenant that has two (incident.mjs)
app_or_null() { local a; a="$(kc -n argocd get application "$1" -o json --ignore-not-found)" && echo "${a:-null}"; }
applied() {
  local first second why
  first="$(app_or_null "tenant-$1")" && second="$(app_or_null "tenant-$1--product")" && why="$(rules whyNotApplied "$first" "$second" "$(j "$(tip)")")" && [ "$why" = null ]
}
app_line() { app "$1" | jq -r '"\(.status.sync.status)/\(.status.health.status), operation \(.status.operationState.phase // "-"): \(.status.operationState.message // "" | .[0:400])"'; }
wait_applied() { until_ok "$2" applied "$1" || { app "$1" | jq -c '[.status.resources[] | select(.status != "Synced" or (.health.status // "Healthy") != "Healthy")]' >&2; fail "tenant-$1 is not at the tip of its repository after $2 s: $(app_line "$1"); with a product of its own also tenant-$1--product"; }; }
# live <id>: sets LIVE_NS, LIVE_SERVER and LIVE_DB from the tenant's file
live() {
  local f; f="$(tenant_json "$1")"; LIVE_DB="$(db_of "$1")"
  if [ "$(jq -r .tier <<<"$f")" = premium ]; then LIVE_NS="tenant-$1"; LIVE_SERVER="$(jq -r '.databaseServer // "tenant-\(.id)"' <<<"$f")"
  else LIVE_NS=rec-data; LIVE_SERVER=shared; fi
}
