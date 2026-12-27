# shellcheck shell=bash
# shellcheck disable=SC2034 # variables used by the scripts that source this file
# Helpers of up.sh, rebuild.sh, check.sh, failures.sh and down.sh. Sourced, never run. Built on the bootstrap:
# every kubectl call names context cad, every minikube call profile cad.
PR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=../gitops/bootstrap/versions.sh
. "${PR}/../gitops/bootstrap/versions.sh"
# shellcheck source=../gitops/bootstrap/lib.sh
. "${PR}/../gitops/bootstrap/lib.sh"
# shellcheck source=../gitops/bootstrap/parts.sh
. "${PR}/../gitops/bootstrap/parts.sh"
# shellcheck source=versions.sh
. "${PR}/versions.sh"
# shellcheck source=store.sh
. "${PR}/store.sh"
# shellcheck source=archive.sh
. "${PR}/archive.sh"

# What is outside the profile, between up.sh and down.sh: the store's certificates and users, the envelopes, the
# signers' keys. Mode 700, outside the repository. In an installation it is in several people's hands.
# A short name: the sockets of the GnuPG homes in it have to fit in about 100 characters.
STATE="${TMPDIR:-/tmp}"; STATE="${STATE%/}/cad-pr"
STORE_DIR="${STATE}/store"
ENVELOPES="${STATE}/envelopes"
OPENED="${STATE}/opened" # what step 2 of a rebuild took out of the envelope and the archive
PLUGIN=barman-cloud.cloudnative-pg.io

# The tar of macOS puts a second entry, ._<name>, in front of a file with attributes.
export COPYFILE_DISABLE=1

FINISHED=no
finish() { # bash 3.2 can end with 0 when a trap is set and the script stopped early: say so
  local rc=$?
  cleanup
  if [ "$FINISHED" != yes ] && [ "$rc" = 0 ]; then echo "FAIL: the script stopped before its end" >&2; rc=1; fi
  exit "$rc"
}
note() { echo "  $*"; }
refuse() { echo "REFUSED: $*" >&2; exit 3; }
now() { date -u +%Y-%m-%dT%H:%M:%SZ; }
until_ok() { local end=$((SECONDS + $1)); shift; until "$@" 2>/dev/null; do [ "$SECONDS" -lt "$end" ] || return 1; sleep 2; done; }
free_mb() { podman machine ssh "$MACHINE" df -Pm / </dev/null | awk 'END {print $4}' | tr -dc 0-9; }
disk() { # disk <what comes next> [least]: the machine is shared, and a full disk stops everybody
  local free; free="$(free_mb)"; note "free disk on the machine before $1: ${free} MB"
  [ "$free" -ge "${2:-3000}" ] || setup_fail "less than ${2:-3000} MB free: not started: $1"
}
rules() { local fn="$1"; shift; printf '%s\n' "$@" | jq -sc . | node "${PR}/rebuild.mjs" "$fn"; }
# INC is the incident.
# incident read, or incident <rule> <argument as JSON>...: prints the file as it is then
incident() { local what="$1"; shift
  printf '%s\n' "$@" | jq -sc . | STORE_URL="https://127.0.0.1:$(cat "${STORE_DIR}/port")" STORE_DIR="$STORE_DIR" node "${PR}/incident.mjs" "$INC" "$what"; }
# still: before an act that cannot be taken back. rebuild.sh asks there whether its try is still the one that runs.
still() { :; }
# same <a> <b>: the two are equal, and there is something to compare: two reads that both failed are not a match
same() { [ -n "$1" ] && [ "$1" != null ] && [ "$1" = "$2" ]; }
j() { jq -n --arg v "$1" '$v'; } # a text as JSON

# --- Argo CD: the windows and the first sync -------------------------------------------------------------------
# A tenant has two Applications, of two projects: `tenants` for the platform's part, `products` for the product's
# (`tenant-<id>--product`). Nothing here syncs: a window shuts a project, and is taken away.
DENY_ALL='[{"kind":"deny","schedule":"0 0 * * *","duration":"24h","applications":["*"],"manualSync":false,"timeZone":"UTC"}]'
window() { kc -n argocd patch appproject "$1" --type merge -p "{\"spec\":{\"syncWindows\":$2}}" >/dev/null; } # window <project> <JSON list or null>
# not_synced <label>: the tenants whose Application with this label is not Synced without a failed operation and an
# error, one id per line; one without an Application too, and an Application without a file. The files are in WORK/t.
not_synced() {
  local files apps
  files="$(git -C "${WORK}/t" ls-tree --name-only HEAD tenants/ | sed 's|^tenants/||; s|\.yaml$||')" || return 1
  apps="$(kc -n argocd get applications -l "$1" -o json)" || return 1
  jq -r --arg l "$1" --arg f "$files" '($f | split("\n") | map(select(. != ""))) as $files | [.items[].metadata.labels[$l]] as $all
    | [.items[] | select(.status.sync.status == "Synced" and (.status.operationState == null or .status.operationState.phase == "Succeeded") and ([.status.conditions[]? | select(.type == "ComparisonError")] | length) == 0) | .metadata.labels[$l]] as $good
    | (($files - $good) + ($all - $files)) | unique | .[]' <<<"$apps"
}
products_apart() { kc -n argocd get applicationsets -o json | jq -e 'any(.items[]; .spec.template.spec.project == "products")' >/dev/null; } # or is one Application both parts still?
products_follow() { # the window of the products names those whose tenant is not Synced yet: nobody waits for another tenant
  local late want
  late="$(not_synced tenant.cad/id)" || return 1
  want=null
  if [ -n "$late" ]; then want="$(jq -Rnc '[{kind: "deny", schedule: "0 0 * * *", duration: "24h", applications: [inputs | "tenant-\(.)--product"], manualSync: false, timeZone: "UTC"}]' <<<"$late")"; fi
  if [ "$want" != "${PRODUCTS_WINDOW:-}" ]; then window products "$want" || return 1; PRODUCTS_WINDOW="$want"; fi
  [ -z "$late" ]
}
products_synced() { # but for those whose window is shut
  local bad; bad="$(not_synced tenant.cad/product-of)" || return 1
  PRODUCTS_LATE="$(grep -vxF -f <(printf '%s\n' "${LATE:-/}") <<<"$bad" || true)"; [ -z "$PRODUCTS_LATE" ]
}
app_says() { kc -n argocd get applications -o json | jq -r --arg ids "$1" '($ids | split("\n")) as $w | [.items[] | select((.metadata.labels["tenant.cad/id"] // .metadata.labels["tenant.cad/product-of"]) as $i | $w | index($i)) | "\(.metadata.name) \(.status.sync.status) \(.status.operationState.phase // "-") \(.status.operationState.message // "" | .[0:160])"] | join("; ")' || true; }
# The first sync after a rebuild. The tenants first: their part makes namespace, account and rights, and a product's
# Application that came before them would use up its retries. Then the products, each behind its tenant. A tenant that
# does not get there keeps the window of its product, by name, and the step says so: run it again when it is repaired.
first_sync() { # sets FIRST_SYNC
  local n
  PRODUCTS_WINDOW="" LATE=""
  window tenants null
  until_ok 900 products_follow || true
  LATE="$(not_synced tenant.cad/id)" || fail "the Applications cannot be read"
  products_follow || [ -n "$LATE" ] || fail "the window of the products cannot be written"
  n="$(git -C "${WORK}/t" ls-tree --name-only HEAD tenants/ | wc -l | tr -d ' ')"
  FIRST_SYNC="${n} tenants Synced"
  if products_apart; then
    until_ok 900 products_synced || fail "the first sync did not end for the products of $(paste -sd ' ' - <<<"$PRODUCTS_LATE"): $(app_says "$PRODUCTS_LATE")"
    FIRST_SYNC="${n} tenants and ${n} products Synced"
  fi
  [ -z "$LATE" ] || fail "the first sync did not end for $(paste -sd ' ' - <<<"$LATE"). The window of their products stays shut, by name; every other product is open. $(app_says "$LATE")"
}

# --- PostgreSQL -----------------------------------------------------------------------------------------------
# sql <namespace> <server> <database>: SQL on standard input, as the administrator. Only for the platform's own
# databases and for the catalogue: a tenant's database can hold code of the tenant (tenant_sql is for that).
sql() { kc -n "$1" exec -i "$2-1" -c postgres -- psql -X -v ON_ERROR_STOP=1 -qtA -d "$3"; }
healthy() { [ "$(kc -n "$1" get clusters.postgresql.cnpg.io "$2" -o jsonpath='{.status.phase}/{.status.readyInstances}')" = "Cluster in healthy state/1" ]; }
SERVERS="control-plane/registry openbao/openbao-db data/shared"
of_server() { NS="${1%/*}" SRV="${1#*/}"; } # sets NS and SRV

install_plugin() { # cert-manager and the Barman Cloud plugin, compared with their digests before they are applied
  local f url sha
  step "cert-manager ${CERT_MANAGER_VERSION} and the Barman Cloud plugin ${BARMAN_PLUGIN_VERSION}"
  if kc get crd objectstores.barmancloud.cnpg.io >/dev/null 2>&1; then note "the plugin is there"; return 0; fi
  for f in "cert-manager ${CERT_MANAGER_URL} ${CERT_MANAGER_SHA256}" "plugin ${BARMAN_PLUGIN_URL} ${BARMAN_PLUGIN_SHA256}"; do
    read -r f url sha <<<"$f"
    curl -fsSL --retry 3 -o "${WORK}/${f}.yaml" "$url"
    [ "$(shasum -a 256 "${WORK}/${f}.yaml" | cut -d' ' -f1)" = "$sha" ] || setup_fail "${url} is not the file with SHA-256 ${sha}"
  done
  kc apply -f "${WORK}/cert-manager.yaml" >/dev/null
  for f in cert-manager cert-manager-cainjector cert-manager-webhook; do kc -n cert-manager rollout status "deployment/${f}" --timeout=300s; done
  until_ok 120 kc apply -f "${WORK}/plugin.yaml" >/dev/null || setup_fail "the plugin's manifest is not accepted"
  # Its manifest asks for nothing and has no limit; every container of the platform has both (B2 of the bootstrap).
  kc -n cnpg-system set resources deployment/barman-cloud --requests=cpu=10m,memory=64Mi --limits=cpu=500m,memory=256Mi >/dev/null
  kc -n cnpg-system rollout status deployment/barman-cloud --timeout=300s
}
# object_store <namespace> <name> <server>, the store's keys (ak, sk) as JSON on standard input: an ObjectStore
# for the plugin with its Secrets. The server's folder is s3://backup/<server>/.
object_store() {
  local ns="$1" name="$2" server="$3"
  jq --arg n "$name" --rawfile key "${STORE_DIR}/keys/${server}" --rawfile ca "${STORE_DIR}/ca.crt" '. as $c | {apiVersion: "v1", kind: "List", items: [
    {apiVersion: "v1", kind: "Secret", metadata: {name: ($n + "--s3"), labels: {"cad.piece": "platform-recovery", "cnpg.io/reload": "true"}},
     stringData: {ak: $c.ak, sk: $c.sk, region: "us-east-1", key: ($key | rtrimstr("\n"))}},
    {apiVersion: "v1", kind: "Secret", metadata: {name: ($n + "--ca"), labels: {"cad.piece": "platform-recovery", "cnpg.io/reload": "true"}}, stringData: {"ca.crt": $ca}}]}' \
    | kc -n "$ns" apply --server-side --force-conflicts --field-manager=platform-recovery -f - >/dev/null
  kc -n "$ns" apply -f - >/dev/null <<EOF_STORE
apiVersion: barmancloud.cnpg.io/v1
kind: ObjectStore
metadata: {name: ${name}, labels: {cad.piece: platform-recovery}}
spec:
  # No retentionPolicy: the store deletes, not the server. A server that may delete can hide its whole history.
  configuration:
    destinationPath: s3://backup/${server}/
    endpointURL: https://${STORE_NAME}:9000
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
# archive_on <namespace/server> <folder>: the server archives its log there, and makes a first base backup. Each
# life of a server has a folder of its own: a recovered one never writes into the folder that it came from.
archive_on() {
  of_server "$1"
  object_store "$NS" platform-backup "$SRV" < "${STORE_DIR}/${SRV}.json"
  kc -n "$NS" patch clusters.postgresql.cnpg.io "$SRV" --type merge -p "$(jq -n --arg p "$PLUGIN" --arg f "$2" '{spec: {plugins: [{name: $p, isWALArchiver: true, parameters: {barmanObjectName: "platform-backup", serverName: $f}}]}}')" >/dev/null
  with_sidecar() { kc -n "$NS" get pod "${SRV}-1" -o json | jq -e '[.spec.initContainers[]?.name, .spec.containers[].name] | index("plugin-barman-cloud") != null' >/dev/null && healthy "$NS" "$SRV"; }
  until_ok 420 with_sidecar || fail "$1 does not archive: $(kc -n "$NS" get clusters.postgresql.cnpg.io "$SRV" -o jsonpath='{.status.phase}: {.status.phaseReason}')"
  # Now, not before: a server that restarts for its sidecar takes no session, also when an earlier try asked for it.
  beat "$1"; of_server "$1"
  archives() { [ "$(sql "$NS" "$SRV" postgres <<<"SELECT pg_walfile_name(pg_switch_wal()) IS NOT NULL AND coalesce(last_archived_time > coalesce(last_failed_time, '-infinity'), false) FROM pg_stat_archiver")" = t ]; }
  until_ok 180 archives || fail "$1: no log file reaches the store"
  backup "$NS" "$SRV" "$2"
}
backup_phase() { kc -n "$1" get backups.postgresql.cnpg.io "$2" --ignore-not-found -o jsonpath='{.status.phase}'; } # nothing if there is none
backup() { # backup <namespace> <server> <name>: one that failed is made again, one that runs is waited for
  if [ "$(backup_phase "$1" "$2-$3")" = failed ]; then kc -n "$1" delete backups.postgresql.cnpg.io "$2-$3" --wait=true >/dev/null; fi
  kc -n "$1" apply -f - >/dev/null <<EOF_BACKUP
apiVersion: postgresql.cnpg.io/v1
kind: Backup
metadata: {name: $2-$3, labels: {cad.piece: platform-recovery}}
spec: {cluster: {name: $2}, method: plugin, pluginConfiguration: {name: ${PLUGIN}}}
EOF_BACKUP
  backup_ended() { case "$(backup_phase "$1" "$2")" in completed | failed) ;; *) return 1 ;; esac; }
  until_ok 300 backup_ended "$1" "$2-$3" || fail "base backup $1/$2-$3 did not end within 300 s"
  [ "$(backup_phase "$1" "$2-$3")" = completed ] || fail "base backup $1/$2-$3: $(kc -n "$1" get backups.postgresql.cnpg.io "$2-$3" -o jsonpath='{.status.phase} {.status.error}')"
}
# beat <namespace/server>...: one row with the time, in a database of its own. It gives the log a last commit to
# come back to when nobody writes, and after a recovery it says how far the server got. In an installation: a job,
# every minute.
beat() {
  local s
  for s in "$@"; do of_server "$s"
    if [ "$(sql "$NS" "$SRV" postgres <<<"SELECT count(*) FROM pg_database WHERE datname = 'recovery_check'")" = 0 ]; then
      sql "$NS" "$SRV" postgres <<<"CREATE DATABASE recovery_check"
      sql "$NS" "$SRV" recovery_check <<<"REVOKE CONNECT ON DATABASE recovery_check FROM PUBLIC; CREATE TABLE beat (at timestamptz PRIMARY KEY DEFAULT clock_timestamp())"
    fi
    sql "$NS" "$SRV" recovery_check <<<"INSERT INTO beat DEFAULT VALUES"
  done
}
last_beat() { sql "$1" "$2" recovery_check <<<"SELECT to_char(max(at) AT TIME ZONE 'UTC', 'YYYY-MM-DD\"T\"HH24:MI:SS\"Z\"') FROM beat"; }
close_log() { # close_log <namespace/server>...: everything written so far is in the store when this returns
  local s f
  for s in "$@"; do of_server "$s"
    # The file of the byte before: if the server has just switched by itself, the answer is the start of a new file
    # with nothing in it, which nobody closes (PostgreSQL 17 names that one).
    f="$(sql "$NS" "$SRV" postgres <<<"SELECT pg_walfile_name(pg_switch_wal() - 1)")"
    archived() { [ "$(sql "$NS" "$SRV" postgres <<<"SELECT coalesce(last_archived_wal >= '${f}', false) FROM pg_stat_archiver")" = t ]; }
    until_ok 120 archived || fail "$s: the log file ${f} did not reach the store"
  done
}
# lend <server>: a user of the store for this rebuild, which reads that server's folder and nothing else.
lend() { [ -s "${STORE_DIR}/rebuild-$1.json" ] || (umask 077; s3n root lend "rebuild-$1" "$1" > "${STORE_DIR}/rebuild-$1.json"); }
# recover <namespace/server> <folder in the store> <moment or latest>: the server under its own name, from its
# backup, in a profile that has none. The database's password is made new by CloudNativePG.
recover() {
  local lent spec at db owner
  of_server "$1"
  at="$(kc -n "$NS" get clusters.postgresql.cnpg.io "$SRV" -o jsonpath='{.metadata.annotations.cad\.recovery/moment}' 2>/dev/null || true)"
  if [ -n "$at" ]; then
    [ "$at" = "$3" ] || refuse "$1 is there, of the moment ${at}, not $3: somebody decides which one goes"
    note "$1 is there, of the moment ${at}: an earlier try made it"
    # Taken over on another computer, `lend` has given the store's user a new secret: the cluster still has the old one.
    if ! healthy "$NS" "$SRV"; then still; lend "$SRV"; object_store "$NS" "rebuild-${SRV}" "$SRV" < "${STORE_DIR}/rebuild-${SRV}.json"; fi
  else
    ! kc -n "$NS" get clusters.postgresql.cnpg.io "$SRV" >/dev/null 2>&1 || refuse "$1 is there and does not come from a recovery"
    still
    lent="rebuild-${SRV}"
    lend "$SRV"; object_store "$NS" "$lent" "$SRV" < "${STORE_DIR}/${lent}.json"
    spec="$(N="$SRV" yq -o json 'select(.metadata.name == strenv(N))' "${BOOT}/manifests/postgres.yaml")"
    db="$(jq -r .spec.bootstrap.initdb.database <<<"$spec")"; owner="$(jq -r .spec.bootstrap.initdb.owner <<<"$spec")"
    jq --arg at "$3" --arg store "$lent" --arg folder "$2" --arg p "$PLUGIN" --arg db "$db" --arg owner "$owner" '
      .metadata.annotations = {"cad.recovery/moment": $at}
      | .spec.bootstrap = {recovery: ({source: "origin", database: $db, owner: $owner} + (if $at == "latest" then {} else {recoveryTarget: {targetTime: $at}} end))}
      | .spec.externalClusters = [{name: "origin", plugin: {name: $p, parameters: {barmanObjectName: $store, serverName: $folder}}}]' <<<"$spec" | kc apply -f - >/dev/null
    note "$1 comes back from backup/${SRV}/$2 to ${3}"
  fi
  until_ok 600 healthy "$NS" "$SRV" || fail "$1 did not come back: $(kc -n "$NS" get clusters.postgresql.cnpg.io "$SRV" -o jsonpath='{.status.phase}: {.status.phaseReason}')"
}
# stand_alone <namespace/server>: it forgets where it came from, and the credential that read the backup is gone.
# As long as it names that ObjectStore, its Pod mounts the store's Secrets (reference/tenant-recovery).
stand_alone() {
  local spec
  of_server "$1"; still
  spec="$(N="$SRV" yq -o json 'select(.metadata.name == strenv(N)) | .spec.bootstrap' "${BOOT}/manifests/postgres.yaml")"
  kc -n "$NS" patch clusters.postgresql.cnpg.io "$SRV" --type merge -p "$(jq -n --argjson b "$spec" '{spec: {externalClusters: null, bootstrap: ($b + {recovery: null})}}')" >/dev/null
  kc -n "$NS" delete objectstores.barmancloud.cnpg.io "rebuild-${SRV}" --ignore-not-found >/dev/null
  kc -n "$NS" delete secret "rebuild-${SRV}--s3" "rebuild-${SRV}--ca" --ignore-not-found >/dev/null
  s3n root take-back "rebuild-${SRV}" >/dev/null; rm -f "${STORE_DIR}/rebuild-${SRV}.json"
}
# tenant_sql <id>: SQL on standard input in the tenant's database, as the tenant's own role with its own password,
# from the Secret beside the database. Never as an administrator: triggers and views there are the tenant's.
tenant_sql() {
  local role; role="tenant_$(tr - _ <<<"$1")"
  { owner_password "$1"; echo; cat; } | kc -n data exec -i shared-1 -c postgres -- sh -c \
    'read -r PGPASSWORD; export PGPASSWORD; exec psql -X -v ON_ERROR_STOP=1 -qtA "host=127.0.0.1 sslmode=require user=$1 dbname=$1 connect_timeout=5"' _ "$role"
}

# --- OpenBao ---------------------------------------------------------------------------------------------------
# root_token <folder of keys>: a new root token with two shares, through the second listener that bao_values adds
# on request. Sets BAO_ROOT_TOKEN; whoever calls it revokes it.
root_token() {
  local a n at main="${BAO:-}"
  bao_forward pod/openbao-0 8210; at="${BAO}/v1/sys/generate-root" BAO="$main"
  wait_for 30 "the second listener" bao_curl -fsS -o /dev/null "${at}/attempt" || fail "the second listener does not answer"
  bao_curl -fsS -X DELETE "${at}/attempt" >/dev/null
  a="$(echo '{}' | bao_curl -fsS -X POST --data-binary @- "${at}/attempt")"
  for n in 0 1; do
    jq -c --argjson n "$n" --slurpfile a <(printf '%s' "$a") '{key: .[$n], nonce: $a[0].nonce}' "$1/shares.json" | bao_curl -fsS -X POST --data-binary @- "${at}/update" > "${WORK}/root"
  done
  BAO_ROOT_TOKEN="$(printf '%s\n%s' "$(jq -r '.encoded_token // .encoded_root_token' "${WORK}/root")" "$(jq -r .otp <<<"$a")" | node -e '
    const [e, otp] = require("fs").readFileSync(0, "utf8").split("\n"), k = Buffer.from(otp);
    process.stdout.write(Buffer.from(Buffer.from(e, "base64").map((b, i) => b ^ k[i])).toString());')"
  rm -f "${WORK}/root"
}
# `bao status` ends with 0 or 2 when somebody answers, and with 1 when nobody does or the certificate is not good. So the
# first listener is asked in the same way beside it: it has to answer. A kubectl that fails is neither.
no_second_listener() { [ "$(kc -n openbao exec openbao-0 -c openbao -- sh -c 'for p in 8200 8210; do BAO_ADDR=https://127.0.0.1:$p bao status >/dev/null 2>&1; printf "%s=%s " $p $?; done' </dev/null)" = "8200=0 8210=1 " ]; }
# Which try of step 9 has OpenBao: an annotation of its StatefulSet. It is written, and OpenBao is stopped, only on the
# version of the object that was read (--resource-version), so no try takes or stops what has become another one's.
bao_sts() { kc -n openbao get statefulset openbao --ignore-not-found -o json; }
bao_mark() { jq -r '.metadata.annotations["cad.recovery/try"] // empty' <<<"$1"; }
bao_take() { # bao_take <try> [new]: nothing if there is no OpenBao yet. With `new` only one that nobody has
  local now was="" first=yes n
  if [ "${2:-}" = new ]; then first=no; fi
  for n in 1 2 3 4 5 6 7 8 9 10; do
    now="$(bao_sts)" || fail "OpenBao cannot be read"
    if [ -z "$now" ] || [ "$(bao_mark "$now")" = "$1" ]; then return 0; fi
    [ "$first" = yes ] || [ "$(bao_mark "$now")" = "$was" ] || refuse "another try has taken OpenBao: $(bao_mark "$now")"
    was="$(bao_mark "$now")" first=no
    still
    if kc -n openbao annotate statefulset openbao "cad.recovery/try=$1" --overwrite --resource-version="$(jq -r .metadata.resourceVersion <<<"$now")" >/dev/null 2>&1; then return 0; fi
  done
  fail "OpenBao changes all the time, and was not taken"
}
# bao_mine <try>: in front of each act on OpenBao: the incident file has this try as the one that runs, and OpenBao too
bao_mine() {
  local now; still; now="$(bao_sts)" || fail "OpenBao cannot be read"
  [ -n "$now" ] && [ "$(bao_mark "$now")" = "$1" ] || refuse "another try has taken OpenBao, or it is gone"
}
# bao_stop <try>: no copy that was not found whole stays open, nor one with a root token. Only this try's own. It is
# called while the shell leaves, so it says what it could not do and goes on.
bao_stop() {
  local now="" pod n stopped=no
  if [ -n "${BAO_ROOT_TOKEN:-}" ]; then
    # Its own token, whoever has OpenBao now. That it is gone, OpenBao has to say itself.
    echo '{}' | bao_curl -fsS --max-time 10 -X POST -H @<(printf 'X-Vault-Token: %s\n' "$BAO_ROOT_TOKEN") --data-binary @- "${BAO}/v1/auth/token/revoke-self" >/dev/null || true
    [ "$(bao_curl -s --max-time 10 -o /dev/null -w '%{http_code}' -H @<(printf 'X-Vault-Token: %s\n' "$BAO_ROOT_TOKEN") "${BAO}/v1/auth/token/lookup-self" || true)" = 403 ] \
      || echo "the root token of this try could not be revoked. Nobody has it any more; the next step 9 that finds the copy whole revokes it with every other token" >&2
    unset BAO_ROOT_TOKEN
  fi
  for n in 1 2 3 4 5 6 7 8 9 10; do
    if ! now="$(bao_sts)"; then sleep 1; continue; fi
    if [ -z "$now" ]; then return 0; fi
    if [ "$(bao_mark "$now")" != "$1" ]; then echo "OpenBao belongs to another try, or this one never took it: it is left alone" >&2; return 0; fi
    if kc -n openbao scale statefulset openbao --replicas=0 --resource-version="$(jq -r .metadata.resourceVersion <<<"$now")" >/dev/null 2>&1; then stopped=yes; break; fi
  done
  bao_gone() { pod="$(kc -n openbao get pod openbao-0 --ignore-not-found -o name)" && [ -z "$pod" ]; }
  if [ "$stopped" = yes ] && until_ok 120 bao_gone; then echo "OpenBao was stopped" >&2; return 0; fi
  echo "OpenBao may be open: it could not be stopped. kubectl --context ${CTX} -n openbao scale statefulset openbao --replicas=0" >&2
  return 1
}
# living_secrets: step 14 on a stamp that lives, while its External Secrets is stopped. Of each tenant the credential
# in the cluster is compared with OpenBao; where they differ, the one that opens the database wins and is written
# back, with the provisioning Job's own role, which writes credentials and keys of tenants only. Sets LIVING_SAID. A
# value that could not be read is not one that is equal: each read is checked. The logins of the releases (ADR 0014)
# in the same way, by their hashes: each living `db-<a>-<b>` with its property of the entry `logins`.
digest() { shasum -a 256 | cut -d' ' -f1; }
login_living() { # login_living <id> <a>-<b>: the five fields as the product has them; fails if one is missing or empty
  kc -n "tenant-$1" get secret "db-$2" -o json | jq -ceS '.data | {username, password, host, port, dbname} | select(all(.[]; . != null and . != "")) | map_values(@base64d)'
}
login_opens() { # login_opens <id> <a>-<b>: whether the password that the operator gave this login opens the database
  local db said; db="tenant_$(tr - _ <<<"$1")"
  said="$({ secret_field data "tenant-$1--r-$2-db" password; echo; echo "SELECT 1"; } | kc -n data exec -i shared-1 -c postgres -- sh -c \
    'read -r PGPASSWORD; export PGPASSWORD; exec psql -X -v ON_ERROR_STOP=1 -qtA "host=127.0.0.1 sslmode=require user=$1 dbname=$2 connect_timeout=5"' _ "${db}__r_$(tr - _ <<<"$2")" "$db")" && [ "$said" = 1 ]
}
living_secrets() {
  local ids id token there now own names name entry newer=0 left=0 compared=0 round
  LIVING_SAID=""
  ids="$(kc get secrets -A --field-selector metadata.name=db-credentials -o json | jq -r '.items[].metadata.namespace | select(startswith("tenant-")) | ltrimstr("tenant-")')" || fail "the living Secrets cannot be read"
  [ -n "$ids" ] || fail "no living Secret was found: nothing was compared"
  bao_connect
  token="$(kc -n provisioning create token provisioner --duration=10m)" || fail "no token for the provisioner"
  token="$(printf '{"role":"provisioner","jwt":"%s"}' "$token" | bao_curl -fsS -X POST --data-binary @- "${BAO}/v1/auth/kubernetes/login" | jq -er .auth.client_token)" || fail "OpenBao does not take the provisioner's sign-in"
  held() { bao_curl -fsS -H @<(printf 'X-Vault-Token: %s\n' "$token") "${BAO}/v1/secret/data/tenants/tenant-$1/db"; }
  # The entry as it is; {} where OpenBao has none (404), as one from before the list. Any other answer is a failure.
  held_logins() {
    local said; said="$(bao_curl -sS -w '\n%{http_code}' -H @<(printf 'X-Vault-Token: %s\n' "$token") "${BAO}/v1/secret/data/tenants/tenant-$1/logins")" || return 1
    case "${said##*$'\n'}" in 200) printf '%s' "${said%$'\n'*}" | jq -ce '.data.data | objects' ;; 404) echo '{}' ;; *) return 1 ;; esac
  }
  for round in write look; do
    for id in $ids; do
      names="$(kc -n "tenant-${id}" get secrets -o json | jq -r '.items[].metadata.name | select(test("^db-[0-9]+-[0-9]+$")) | ltrimstr("db-")')" || fail "${id}: its living logins cannot be read"
      for name in $names; do
        entry="$(held_logins "$id")" || fail "${id}: OpenBao does not say its logins"
        now="$(printf '%s' "$entry" | jq -cS --arg p "r-${name}" '.[$p] // {} | {username, password, host, port, dbname}' | digest)" || fail "${id}, login ${name}: OpenBao's value cannot be read"
        there="$(login_living "$id" "$name" | digest)" || fail "${id}, login ${name}: its living Secret cannot be read"
        [ "$round" = look ] || compared=$((compared + 1))
        if [ "$now" = "$there" ]; then continue; fi
        if [ "$round" = look ]; then left=$((left + 1)); continue; fi
        own="$(secret_field data "tenant-${id}--r-${name}-db" password | digest)" && [ "$(login_living "$id" "$name" | jq -j .password | digest)" = "$own" ] && login_opens "$id" "$name" || fail "${id}, login ${name}: neither value is known to open its database: a person decides"
        printf '%s' "$entry" | jq -c --arg p "r-${name}" --slurpfile v <(login_living "$id" "$name") '{data: (. + {($p): $v[0]})}' | bao_curl -fsS -X POST -H @<(printf 'X-Vault-Token: %s\n' "$token") --data-binary @- "${BAO}/v1/secret/data/tenants/tenant-${id}/logins" >/dev/null || fail "${id}, login ${name}: the living value was not written back"
        newer=$((newer + 1))
      done
      now="$(held "$id" | jq -er '.data.data.password | strings | select(. != "")')" || fail "${id}: OpenBao gives no credential"
      there="$(secret_field "tenant-${id}" db-credentials password)" && [ -n "$there" ] || fail "${id}: its living Secret cannot be read"
      [ "$round" = look ] || compared=$((compared + 1))
      if [ "$now" = "$there" ]; then continue; fi
      if [ "$round" = look ]; then left=$((left + 1)); continue; fi
      own="$(owner_password "$id")" && same "$there" "$own" && [ "$(echo "SELECT 1" | tenant_sql "$id")" = 1 ] || fail "${id}: neither value is known to open its database: a person decides"
      held "$id" | jq --rawfile p <(printf '%s' "$there") '{data: (.data.data + {password: $p})}' | bao_curl -fsS -X POST -H @<(printf 'X-Vault-Token: %s\n' "$token") --data-binary @- "${BAO}/v1/secret/data/tenants/tenant-${id}/db" >/dev/null || fail "${id}: the living value was not written back"
      newer=$((newer + 1))
    done
  done
  LIVING_SAID="${compared} living values compared, ${newer} newer than OpenBao and written back, ${left} left"
}

# --- people, their keys ----------------------------------------------------------------------------------------
# person_key <folder> <name>: a GnuPG home with one key; prints its fingerprint
person_key() {
  local out
  (umask 077; mkdir -p "$1")
  out="$(GNUPGHOME="$1" gpg --batch --quiet --pinentry-mode loopback --passphrase '' --quick-gen-key "$2 <$2@cad.local>" ed25519 sign never 2>&1)" || fail "no key for $2: ${out}"
  out="$(GNUPGHOME="$1" gpg --batch --with-colons --list-secret-keys "$2@cad.local" 2>/dev/null | awk -F: '/^fpr:/ && !n++ { print $10 }')"
  [ "${#out}" = 40 ] || fail "no fingerprint of the key of $2"
  echo "$out"
}
gpg_down() { local d; for d in "$STATE"/people/* "$OPENED"/gpg "$STATE"/hub-archive; do [ ! -d "$d" ] || gpgconf --homedir "$d" --kill all >/dev/null 2>&1 || true; done; }
