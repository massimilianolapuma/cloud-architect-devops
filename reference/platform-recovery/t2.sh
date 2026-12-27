#!/usr/bin/env bash
# Trial T2 of the platform recovery (design revision 5): the comparison after a disaster, on living tenants.
# Results, and what it does not cover: RESULTS.md. It passed on 2026-12-24, on commit 65293e7, and with
# the cases that were added after it (M1, M2, M3 below) on the same day, on commit 50d017b.
#
#   t2.sh        the trial, then its clean-up
#   t2.sh down   the clean-up alone, after a run that stopped halfway
#
# It passes if no closed tenant opens at any moment and no purged one returns. A watcher looks every two
# seconds, from the first closing to the end, at what a user would meet: the login of the tenant's role,
# its running Pods, and the namespace of a purged tenant.
#
#   R1  the hub is lost, the stamp lives, the registry is older than Git: a suspension, a purge, an
#       onboarding and an id used again (F2) in the gap; a purge that had dropped its database; an urgent
#       closing by hand after the signature; a kill between rows and files (F4); an old tenant-manager
#       whose push arrives late; what Argo CD does with living namespaces that have no Application
#   R2  "Git is gone", the hub alive: sync off, the one sync that the service may start does not pass; the
#       host comes back older; the first sync
#   R3  registry and Git both older: a suspension that only the cluster knows (F1)
#   R4  a Git generator that fails deletes nothing
#
# Added on 2026-12-27, NOT RUN YET:
#   K1  t2-left: a key in OpenBao's Transit whose tenant nobody knows (in R1): the list names it, and no key of a tenant
#       that lives; nothing deletes it. The names come through the role platform-key-names
#   K2  the names are not read (in R1): the list says so, and shows no empty answer
#
# Added after the review of 2026-12-24:
#   M1  t2-late: purged after every copy was made, so that only its living cluster, which has nothing of it,
#       can tell (in R3): closed, "not known" on the list, and its resume is refused
#   M2  t2-susp: suspended and applied in the backup, resumed after it (in R3): not called applied until it is
#   M3  the service started in normal mode by mistake on the older registry (in R1): it writes nothing, says
#       why, and gives no last known list
#
# The purges that are held and have to end (annex J of the design):
#   J1  t2-dropped: its database was dropped before the disaster; confirmed, it ends deleted by itself
#   J2  t2-past: its data is there, its date has passed, its living cluster has nothing to sync; confirmed, it
#       ends deleted (t2-held cannot show it: its date is 30 days away)
#   J3  t2-wiped: like t2-dropped, but withdrawn by two people: no resume and no opening by name without a restore
#   J4  a comparison after the first sync has made an empty database: the list still says that the data is gone
#   J5  the Database object is missing from the cluster's file: the list says "not known" and holds it as gone
# The control of J1, that with the chart and the observer from before the fixes it stays `suspended`, needs that
# chart and that service: it is not run here.
#
# Not in it: a lost stamp, whose tenants are all marked as without their data; the restore itself, and a premium tenant; OpenBao is not restored, so the condition of step 8 (one moment) is not met and the list says so,
# and the old key of F2 is seen on the list and not in OpenBao; a second
# cluster; a real Git host; a sync stopped halfway. The old hub is not a second one: it is the same
# service, stopped, and its late push is made with its key and its credential.
#
# Needs: the machine cad running, task controlplane:up FROM THIS BRANCH (it builds the image with the
# recovery mode), an empty registry and an empty tenants repository; the .NET SDK, gpg, jq, node. It takes the
# whole profile: run nothing else on it meanwhile. FAIL and SETUP FAILURE as in reference/control-plane/check.sh.
case "$-" in *x*) echo "refused: a trace (bash -x) would print passwords and tokens" >&2; exit 2 ;; esac
set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
MODE="${1:-run}"
case "$MODE" in run | down) ;; *) echo "usage: t2.sh [down]" >&2; exit 2 ;; esac
# kc, hc and mk of these helpers name the context cad and the profile cad in every call.
# shellcheck source=../control-plane/lib.sh
. "${HERE}/../control-plane/lib.sh"

IDS="t2-keep t2-susp t2-purge t2-reuse t2-held t2-dropped t2-wiped t2-past t2-urgent t2-limited t2-f1 t2-late"
STARTED=$SECONDS
WATCHER=""

# ------------------------------------------------------------------ shared settings, always put back
sync_window() { # sync_window <JSON list or null>: both projects; the products are shut first and opened last
  local p order="products tenants" rc=0
  if [ "$1" = null ]; then order="tenants products"; fi
  for p in $order; do kc -n argocd patch appproject "$p" --type merge -p "{\"spec\":{\"syncWindows\":$1}}" >/dev/null || rc=1; done
  return "$rc"
}
DENY_ALL='[{"kind":"deny","schedule":"0 0 * * *","duration":"24h","applications":["*"],"manualSync":false,"timeZone":"UTC"}]'
deny_for() { # deny_for <id>...: a window that holds back the syncs of these tenants, the service's own too
  jq -cn '[{kind: "deny", schedule: "0 0 * * *", duration: "24h", applications: ($ARGS.positional | map("tenant-" + ., "tenant-" + . + "--product")), manualSync: false, timeZone: "UTC"}]' --args "$@"
}
generator() { # generator <0|1>: the ApplicationSet controller
  kc -n argocd scale deployment/argocd-applicationset-controller --replicas="$1" >/dev/null
  if [ "$1" = 1 ]; then kc -n argocd rollout status deployment/argocd-applicationset-controller --timeout=180s >/dev/null
  else wait_for 60 "the ApplicationSet controller to stop" no_pods argocd app.kubernetes.io/name=argocd-applicationset-controller; fi
}
no_pods() { [ -z "$(kc -n "$1" get pods -l "$2" -o name)" ]; }
service_down() {
  kc -n control-plane scale deployment/tenant-manager --replicas=0 >/dev/null
  wait_for 120 "tenant-manager to stop" no_pods control-plane app.kubernetes.io/name=tenant-manager
}
service_up() { # service_up [NAME=value | NAME-]...: starts it, with these settings changed
  if [ "$#" -gt 0 ]; then kc -n control-plane set env deployment/tenant-manager "$@" >/dev/null; fi
  kc -n control-plane scale deployment/tenant-manager --replicas=1 >/dev/null
  kc -n control-plane rollout status deployment/tenant-manager --timeout=300s >/dev/null
  tm_forward
}
put_back() {
  local rc=$?
  if [ -n "$WATCHER" ]; then kill "$WATCHER" >/dev/null 2>&1 || true; fi
  sync_window null || true
  kc -n argocd scale deployment/argocd-applicationset-controller --replicas=1 >/dev/null || true
  kc -n gitops scale deployment/git --replicas=1 >/dev/null || true
  kc -n control-plane set env deployment/tenant-manager Recovery__Enabled- Recovery__Contact- Offboarding__GraceDays=0 >/dev/null || true
  kc -n control-plane scale deployment/tenant-manager --replicas=1 >/dev/null || true
  if [ "$rc" -ne 0 ]; then echo "the tenants t2-* are left as they are; t2.sh down offboards them" >&2; fi
  finish
  exit "$rc"
}
trap put_back EXIT

# ------------------------------------------------------------------ tenants
request() { # request <expected status> <method> <path> <token> [body]
  api "$2" "$3" "$4" "${5:-}"; expect_eq "$CODE" "$1" "$2 $3 ($(printf '%s' "$BODY" | jq -r '.detail // ""' 2>/dev/null || true))"
}
onboard() { request 202 POST /tenants "$T_OPERATOR" "$(onboard_body "$1" standard test)"; }
offboard() { request 202 DELETE "/tenants/$1" "$T_OFF1"; request 202 POST "/tenants/$1/offboarding/approval" "$T_OFF2"; }
suspend() { request 202 POST "/tenants/$1/suspension" "$T_OPERATOR"; }
answer() { request "$1" POST "/tenants/$2/held-purge/$3" "$4" "{\"generation\":$5}"; } # answer <status> <id> <path> <token> <generation>
role_of() { echo "tenant_$(echo "$1" | tr - _)"; }
db_exists() { [ "$(shared postgres "SELECT count(*) FROM pg_database WHERE datname = '$(role_of "$1")'")" = 1 ]; }
file_of() { git -C "${WORK}/tenants" show "origin/main:tenants/$1.yaml" 2>/dev/null; }
file_says() { fresh_clone; file_of "$1" | sed -n 's/^lifecycle: "\(.*\)"$/\1/p'; }
is() { [ "$(file_says "$1")" = "$2" ]; }
# A user who tries: the role's own password, from inside the database Pod, over TCP.
login() { # login <id>: 0 when it gets in
  secret_field data "tenant-$1-db" password | kc -n data exec -i shared-1 -c postgres -- sh -c \
    "read -r PGPASSWORD || true; export PGPASSWORD; psql -X -tA 'host=127.0.0.1 user=$(role_of "$1") dbname=$(role_of "$1") connect_timeout=5' -c 'SELECT 1'" >/dev/null 2>&1
}
closed_in_fact() { # closed_in_fact <id>: no login, no Pod, no session
  expect_eq "$(role_login "$1") $(app_pods "$1") $(sessions "$1")" "f 0 0" "$1: role may log in, Pods, open sessions"
  if login "$1"; then fail "$1 is closed and its role gets in with its password"; fi
}
wait_closed() { wait_field "$1" .suspension applied 900 "$2"; wait_for 120 "the Pods of $1 to end" no_pods "tenant-$1" app.kubernetes.io/name=app; wait_for 60 "the sessions of $1 to end" no_sessions "$1"; }
no_login() { [ "$(role_login "$1")" != t ]; }
no_sessions() { [ "$(sessions "$1")" = 0 ]; }
pod_uids() { kc -n "tenant-$1" get pods -o json | jq -r '[.items[] | "\(.metadata.uid) \([.status.containerStatuses[]?.restartCount] | add)"] | sort | join(",")'; }
apps() { kc -n argocd get applications -l tenant.cad/id -o name | wc -l | tr -d ' '; }
both_apps() { # the Applications of the tenants, then those of their products
  kc -n argocd get applications -l tenant.cad/id -o name
  kc -n argocd get applications -l tenant.cad/product-of -o name
}

app_state() { kc -n argocd get application "tenant-$1" -o json | jq -r '"\(.status.sync.status) \(.status.health.status) \(.status.operationState.phase // "none")"'; }
settled() { case "$(app_state "$1")" in "Synced Healthy Succeeded" | "Synced Healthy none") return 0 ;; *) return 1 ;; esac; }
dropped() { # the database is gone, and the cluster's own object says so
  ! db_exists "$1" && [ "$(kc -n data get databases.postgresql.cnpg.io "tenant-$1" -o jsonpath='{.spec.ensure} {.status.applied}')" = "absent true" ]
}
purge_to_the_end() { # purge_to_the_end <id> <what>: confirmed for generation 1; then nobody does anything
  answer 202 "$1" confirmation "$T_OFF1" 1
  wait_field "$1" .state deleted 1800 "$2"
  expect_eq "$(kc -n argocd get application "tenant-$1" -o name 2>/dev/null || true)$(kc -n argocd get application "tenant-$1--product" -o name 2>/dev/null || true)$(kc get namespace "tenant-$1" -o name 2>/dev/null || true)" "" "$2: both Applications and the namespace"
  if db_exists "$1"; then fail "$2: the database is still there"; fi
  expect_eq "$(shared postgres "SELECT count(*) FROM pg_roles WHERE rolname = '$(role_of "$1")'")" 0 "$2: the role in PostgreSQL"
  # Nobody here may read OpenBao: the purge's Job looks for each object there and ends well only when all are gone.
  expect_eq "$(events_of "$1" | jq '[.[] | select(.kind == "purge-verified")] | length > 0')" true "$2: the Job's own check, in OpenBao too"
}

# ------------------------------------------------------------------ the watcher
# closed.list: tenants that a person or the comparison closed; purged.list: tenants that must not return.
watch_set() { tr ' ' '\n' <<<"$1" > "${WORK}/$2.new"; mv "${WORK}/$2.new" "${WORK}/$2.list"; } # one id a line
watcher() {
  set +e
  local id roles pods spaces
  while :; do
    # shellcheck disable=SC2015 # a look counts only when all three reads worked
    roles="$(shared postgres "SELECT rolname FROM pg_roles WHERE rolcanlogin AND rolname LIKE 'tenant\_t2\_%'" 2>/dev/null)" \
      && pods="$(kc get pods -A -l app.kubernetes.io/name=app --field-selector=status.phase=Running -o jsonpath='{range .items[*]}{.metadata.namespace}{"\n"}{end}' 2>/dev/null)" \
      && spaces="$(kc get namespaces -l tenant.cad/id -o jsonpath='{range .items[*]}{.metadata.name}{"\n"}{end}' 2>/dev/null)" \
      || { echo miss >> "${WORK}/watch.log"; sleep 2; continue; }
    while read -r id; do
      [ -n "$id" ] || continue
      if grep -qx "$(role_of "$id")" <<<"$roles"; then echo "$(date -u +%H:%M:%SZ) ${id}: its role may log in" >> "${WORK}/violations"; fi
      if grep -qx "tenant-${id}" <<<"$pods"; then echo "$(date -u +%H:%M:%SZ) ${id}: a Pod of its product runs" >> "${WORK}/violations"; fi
    done < "${WORK}/closed.list"
    while read -r id; do
      [ -n "$id" ] || continue
      if grep -qx "tenant-${id}" <<<"$spaces"; then echo "$(date -u +%H:%M:%SZ) ${id}: purged, and its namespace is there" >> "${WORK}/violations"; fi
    done < "${WORK}/purged.list"
    echo look >> "${WORK}/watch.log"
    sleep 2
  done
}
looks() { grep -c look "${WORK}/watch.log" || true; }
quiet() { # quiet <what>: the watcher is alive and has seen nothing
  local before; before="$(looks)"
  wait_for 60 "the watcher to look again" looked_since "$before" || setup_fail "the watcher has stopped"
  [ ! -s "${WORK}/violations" ] || { cat "${WORK}/violations" >&2; fail "$1: a closed tenant opened, or a purged one returned"; }
}
looked_since() { [ "$(looks)" -gt $(($1 + 1)) ]; }

# ------------------------------------------------------------------ copies
registry_dump() { # registry_dump <file>
  kc -n control-plane exec registry-1 -c postgres -- pg_dump -d registry --clean --if-exists > "$1"
  grep -q "PostgreSQL database dump complete" "$1" || setup_fail "the dump of the registry is cut short"
}
registry_restore() { # registry_restore <file>, with the service stopped
  no_pods control-plane app.kubernetes.io/name=tenant-manager || setup_fail "the registry is restored under a running service"
  perl -e 'alarm shift; exec @ARGV' 120 kubectl --context "$CTX" -n control-plane exec -i registry-1 -c postgres -- psql -X -q -v ON_ERROR_STOP=1 -d registry < "$1" >/dev/null
  expect_eq "$(psql_in control-plane registry-1 registry "SELECT count(*) FROM tenants")" "$(sed -n '/^COPY public.tenants /,/^\\\.$/p' "$1" | sed '1d;$d' | wc -l | tr -d ' ')" "rows in the restored registry"
}
rows() { psql_in control-plane registry-1 registry "SELECT string_agg(id || ' ' || version, ',' ORDER BY id) FROM tenants"; }
git_back() { # git_back <commit>: the host comes back from an older copy
  kc -n gitops exec deployment/git -- git -C /srv/git/tenants.git update-ref refs/heads/main "$1"
  expect_eq "$(head_sha)" "$1" "head of the older Git host"
}
# The service gives the list only after it has compared its registry with the repository, once since its start.
gives_list() { api GET /known-list "$T_READER"; [ "$CODE" = 200 ]; }
known_list() { wait_for 180 "the last known list" gives_list || fail "no last known list: ${CODE} ${BODY}"; printf '%s' "$BODY" > "$1"; }

# ------------------------------------------------------------------ the comparison
order() { # order <id> <generation> <order>: a line of the incident file
  jq --arg t "$1" --argjson g "$2" --arg o "$3" --arg at "$(date -u +%Y-%m-%dT%H:%M:%SZ)" \
    '.orders += [{tenant: $t, generation: $g, order: $o, by: "Bruno", at: $at}]' "${WORK}/incident.json" > "${WORK}/incident.new"
  mv "${WORK}/incident.new" "${WORK}/incident.json"
}
incident() { printf '{"incident":"%s","orders":[]}\n' "$1" > "${WORK}/incident.json"; }
CLUSTER_FILTER="." # J5 takes one object out of the file
read_cluster() { # the living cluster as a person reads it, new for every call
  "${HERE}/read-cluster.sh" "$CTX" 2>/dev/null > "${WORK}/cluster.read" || fail "the cluster was not read"
  jq "$CLUSTER_FILTER" "${WORK}/cluster.read" > "${WORK}/cluster.json"
}
recovery() { # recovery compare|apply <options>: the command of the service, from this Mac, as people run it
  local verb="$1" user password; shift
  read_cluster
  pf_start control-plane svc/registry-rw 5432; local db="$PF_PORT"
  pf_start gitops svc/git 8080
  rm -rf "${WORK}/recovery-reader" # its clone names the address of an earlier port-forward
  user="$(secret_field control-plane registry-app username)"; password="$(secret_field control-plane registry-app password)"
  # Settings by environment: no secret in an argument, and none in the address of the repository, which the
  # command hands to its `git` as an argument and keeps in its clones. The header reaches every `git` that
  # the command starts, the shim's included.
  PATH="${SHIM:+${SHIM}:}${PATH}" ConnectionStrings__Registry="Host=127.0.0.1;Port=${db};Username=${user};Password=${password};Database=registry;Timeout=10" \
    GIT_CONFIG_COUNT=1 GIT_CONFIG_KEY_0=http.extraHeader GIT_CONFIG_VALUE_0="Authorization: Basic ${GIT_AUTH}" \
    GitOps__Remote="http://127.0.0.1:${PF_PORT}/git/tenants.git" GitOps__WorkDir="${WORK}/recovery" \
    GitOps__SigningKey="$FPR" GitOps__GnupgHome="$GNUPG_DIR" Recovery__Enabled=true Recovery__Contact="the trial" \
    Recovery__Signers__0__Name=Rita Recovery__Signers__0__Fingerprint="$RITA" Recovery__Signers__1__Name=Sara Recovery__Signers__1__Fingerprint="$SARA" \
    dotnet "${WORK}/tm/TenantManager.Api.dll" recovery "$verb" --incident-file "${WORK}/incident.json" --known-list "${WORK}/known.json" \
    --move-records none:Bruno --cluster "in-cluster=${WORK}/cluster.json" --registry-at unknown --openbao-at unknown "${KEYS[@]+"${KEYS[@]}"}" "$@"
}
KEYS=() # the option with the names of the keys; the writing takes the file that the list was made with
read_keys() { "${HERE}/read-transit-keys.sh" "$CTX" > "${WORK}/keys.json" || fail "the names of the keys in OpenBao were not read"; KEYS=(--transit-keys "${WORK}/keys.json"); }
left_key() { # left_key make|there|remove: a key of a tenant that never was, as the provisioner makes them
  local bao token
  pf_start openbao pod/openbao-0 8200; bao="http://127.0.0.1:${PF_PORT}/v1"
  token="$(printf '{"role":"provisioner","jwt":"%s"}' "$(kc -n provisioning create token provisioner --duration=10m)" | curl -fsS -X POST --data-binary @- "${bao}/auth/kubernetes/login" | jq -er .auth.client_token)" || setup_fail "no sign-in as the provisioner"
  to_key() { printf '%s' "$3" | curl -sS -o /dev/null -w '%{http_code}' -X "$1" -H @<(printf 'X-Vault-Token: %s\n' "$token") --data-binary @- "${bao}/transit/keys/tenant-t2-left$2"; }
  case "$1" in
    make) expect_eq "$(to_key POST "" '{"type":"aes256-gcm96"}')" 200 "a key without a tenant" ;;
    there) to_key GET "" "" ;;
    remove) to_key POST /config '{"deletion_allowed":true}' >/dev/null; to_key DELETE "" "" >/dev/null ;;
  esac
}
L=0
compare() { # compare <expected verdicts>: a new list in LIST
  L=$((L + 1)); LIST="${WORK}/list-${L}.txt"; read_keys
  recovery compare --out "$LIST" > "${WORK}/compare.out" || { cat "${WORK}/compare.out" >&2; fail "the comparison failed"; }
  sed -n '/^To sign/p;/^Open after/p' "$LIST" | sed 's/^/  /'
  expect_eq "$(verdicts "$LIST")" "$1" "verdicts of ${LIST##*/}"
}
verdicts() { awk '/^t2-/ { v = v (v ? " " : "") substr($1, 4) ":" $4 "/" $3 } END { print v }' "$1"; }
dates() { awk '/^t2-/ { id = $1 } /^  (date|keys) / { print id, $0 }' "$1"; }
data_says() { # data_says <id> <pattern> <what>: what the list says of the tenant's data
  local line; line="$(awk -v id="$1" '/^t2-/ { at = $1 } /^  data / && at == id' "$LIST")"
  [[ "$line" == "  data    $2"* ]] || fail "$3: the list says of $1: '${line}'"
  note "$1:${line#  data   }"
}
sign() { local who; for who in "$RITA" "$SARA"; do GNUPGHOME="$GNUPG_DIR" gpg --batch --quiet --yes --armor --local-user "$who" --output "${LIST}.${who}.asc" --detach-sign "$LIST"; done; }
apply() { recovery apply --list "$LIST" --signature "${LIST}.${RITA}.asc" --signature "${LIST}.${SARA}.asc" > "${WORK}/apply.out" 2>&1; }
apply_ok() { apply || { cat "${WORK}/apply.out" >&2; fail "the signed list was not written"; }; tail -n 1 "${WORK}/apply.out" | grep '^OK ' | sed 's/^/  /' || fail "apply did not end with OK"; }
refused() { # refused <pattern> <what>
  if apply; then fail "$2: the list was written"; fi
  grep -Eq "$1" "${WORK}/apply.out" || { cat "${WORK}/apply.out" >&2; fail "$2: refused for another reason"; }
  note "$2: $(tail -n 1 "${WORK}/apply.out" | cut -c1-200)"
}
# A `git` in front of the real one, for the command only. When the command goes to push:
#   kill   it dies there: every row is written and no file is
#   late   the old tenant-manager's push arrives first, on the head that the list names
shim() { # shim kill|late|off
  SHIM=""
  [ "$1" != off ] || return 0
  SHIM="${WORK}/shim-$1"; mkdir -p "$SHIM"
  local real act; real="$(command -v git)"
  # shellcheck disable=SC2016 # expanded by the shim, not here
  if [ "$1" = kill ]; then act='kill -9 "$PPID"; exit 1'; else act="\"$real\" -C '${WORK}/late' push --quiet origin HEAD:refs/heads/main >&2 && touch '${WORK}/late.done'"; fi
  # shellcheck disable=SC2016
  printf '#!/bin/bash\nif [ "$1" = push ]; then %s; fi\nexec "%s" "$@"\n' "$act" "$real" > "${SHIM}/git"
  chmod +x "${SHIM}/git"
}
late_push() { # late_push <id>: a commit of the old service, signed with its key, that opens the tenant again
  rm -rf "${WORK}/late" "${WORK}/late.done"
  g clone --quiet "$GIT_URL" "${WORK}/late"
  sed -i '' 's/^lifecycle: .*/lifecycle: "active"/' "${WORK}/late/tenants/$1.yaml"
  g -C "${WORK}/late" -c "user.name=tenant-manager" -c "user.email=tenant-manager@cad.local" commit --quiet -a "-S${FPR}" -m "tenant($1): resume"
}
recovery_mode() { # step 8: the service starts without writing, and its API refuses changes
  service_up "Recovery__Enabled=true" "Recovery__Contact=the trial"
  api POST /tenants/t2-keep/suspension "$T_OPERATOR"; expect_eq "$CODE" 503 "a change during the recovery"
  request 200 GET /tenants/t2-keep "$T_READER"
}
hub_lost() { # the new hub has no Application; the namespaces live. The finalizer would delete them.
  local app
  service_down; generator 0; sync_window "$DENY_ALL"
  for app in $(both_apps); do
    kc -n argocd patch "$app" --type merge -p '{"metadata":{"finalizers":null}}' >/dev/null
    kc -n argocd delete "$app" --wait=true >/dev/null
  done
  expect_eq "$(both_apps)" "" "Applications of the new hub"
}
sync_off() { # the hub lives: nothing may sync, at once
  local app
  generator 0; sync_window "$DENY_ALL"
  for app in $(both_apps); do kc -n argocd patch "$app" --type merge -p '{"spec":{"syncPolicy":{"automated":null}}}' >/dev/null; done
}
redo_jobs() { # step 14: a finished Job is deleted, and Argo CD makes it again for the Application of now
  local job
  for job in $(kc -n provisioning get jobs -l app.kubernetes.io/component=provision -o json \
    | jq -r '.items[] | select(any(.status.conditions[]?; .type == "Complete" and .status == "True")) | .metadata.name'); do
    kc -n provisioning delete job "$job" --wait=true >/dev/null
  done
}
sync_on() { # step 14, then the API accepts changes again
  redo_jobs
  sync_window null; generator 1
  wait_for 600 "every Application synced" all_synced || fail "the first sync did not end"
  service_down; service_up Recovery__Enabled- Recovery__Contact-
}
all_synced() { # t2-dropped too: its sync ends since a suspended tenant has no SecretStore
  # A living tenant whose objects already are as Git says is Synced with no operation at all: seen on 2026-12-24.
  local n label
  fresh_clone; n="$(git -C "${WORK}/tenants" ls-tree --name-only origin/main tenants/ | wc -l)"
  for label in tenant.cad/id tenant.cad/product-of; do
    # Before the products had Applications of their own there was one for both parts.
    if [ "$label" = tenant.cad/product-of ] && ! kc -n argocd get applicationsets -o json | jq -e 'any(.items[]; .spec.template.spec.project == "products")' >/dev/null; then return 0; fi
    kc -n argocd get applications -l "$label" -o json | jq -e --argjson n "$n" \
      '(.items | length) == $n and all(.items[]; .status.sync.status == "Synced" and (.status.operationState == null or .status.operationState.phase == "Succeeded"))' >/dev/null || return 1
  done
}

# ------------------------------------------------------------------ clean-up
clean_up() {
  step "clean-up: every tenant t2-* offboarded"
  sync_window null; generator 1; left_key remove
  service_up Recovery__Enabled- Recovery__Contact- Offboarding__GraceDays=0
  local id t left
  request 200 GET /tenants "$T_READER"
  for id in $(printf '%s' "$BODY" | jq -r '.[] | select((.id | startswith("t2-")) and .state != "deleted" and .state != "deleting") | .id'); do
    t="$(tenant_json "$id")"
    case "$(printf '%s' "$t" | jq -r 'if .state != "suspended" then "open"
        elif .purgeWithdrawalBy != null then "asked" elif .heldPurge != null then "held"
        elif .purgeAfter == null then "open" elif (.purgeAfter[:19] + "Z" | fromdate) <= now then "going" else "dated" end')" in
      open) ;;                       # not suspended, or suspended by an operator: an ordinary offboarding
      going) continue ;;             # its purge starts by itself
      held | asked)                  # withdrawn by two people, whatever is left of its data; then offboarded
        api POST "/tenants/${id}/held-purge/withdrawal" "$T_OFF1" "$(printf '%s' "$t" | jq -c '{generation}')"
        request 202 POST "/tenants/${id}/held-purge/withdrawal/approval" "$T_OFF2" "$(printf '%s' "$t" | jq -c '{generation}')" ;;
      dated)                         # approved or confirmed for a day to come: no call brings that forward, and
        # these are the trial's own tenants
        psql_in control-plane registry-1 registry "UPDATE tenants SET purge_after = now() WHERE id = '${id}' AND state = 'suspended'" >/dev/null
        continue ;;
    esac
    offboard "$id"
  done
  local end=$((SECONDS + 1800))
  while :; do
    guard
    api GET /tenants "$T_READER"
    left="$(printf '%s' "$BODY" | jq -r '[.[] | select((.id | startswith("t2-")) and .state != "deleted") | "\(.id) \(.state)"] | join(", ")')"
    [ -n "$left" ] || break
    [ "$SECONDS" -lt "$end" ] || fail "not offboarded after 30 minutes: ${left}"
    sleep 10
  done
  note "the rows t2-* stay in the registry as deleted: task ref:control-plane needs task testbed:down and task controlplane:up first"
}

tm_forward
if [ "$MODE" = down ]; then clean_up; exit 0; fi

# ================================================================== preflight
step "preflight"
request 200 GET /tenants "$T_READER"
expect_eq "$(printf '%s' "$BODY" | jq length)" 0 "tenants in the registry (task testbed:down, then task controlplane:up)"
[ -z "$(head_sha)" ] || setup_fail "tenants.git is not empty: task testbed:down, then task controlplane:up"
for p in tenants products; do [ "$(kc -n argocd get appproject "$p" -o json | jq '.spec.syncWindows // [] | length')" = 0 ] || setup_fail "the AppProject ${p} has sync windows already"; done
kc -n control-plane exec registry-1 -c postgres -- pg_dump --version >/dev/null || setup_fail "no pg_dump in the registry's Pod"
wait_for 180 "the last known list" gives_list || setup_fail "the running tenant-manager gives no /known-list (${CODE}): run task controlplane:up from this branch"
dotnet publish "${CP}/tenant-manager/src/TenantManager.Api" -c Release -o "${WORK}/tm" --nologo -v quiet >/dev/null || setup_fail "the command did not build"
new_signer() { GNUPGHOME="$GNUPG_DIR" gpg --batch --quiet --pinentry-mode loopback --passphrase '' --quick-gen-key "$1 <$1@cad.local>" ed25519 sign never 2>/dev/null
  GNUPGHOME="$GNUPG_DIR" gpg --batch --with-colons --list-secret-keys "$1@cad.local" | awk -F: '/^fpr:/ { print $10; exit }'; }
RITA="$(new_signer rita)"; SARA="$(new_signer sara)"
SHIM=""
: > "${WORK}/violations"; : > "${WORK}/watch.log"
guard
pass "preflight: empty registry and repository, no window, two people who can sign"

# ================================================================== the tenants
step "tenants with a product, before the disaster"
release_setup
for id in $IDS; do onboard "$id"; done
for id in $IDS; do wait_field "$id" .state ready 1200 "onboarding"; done
BUILD="$(next_build)"; CHART="$(publish_build "$BUILD")"; promote_test "$BUILD"
for id in $IDS; do wait_field "$id" .product.chart "$CHART" 900 "the product of ${id}"; wait_for 300 "a Pod of ${id}" kc -n "tenant-${id}" wait --for=condition=Available deployment/app --timeout=5s; done
for id in $IDS; do login "$id" || setup_fail "${id} is open and its role does not get in: the watcher and the login check would prove nothing"; done
pass "tenants: $(echo "$IDS" | wc -w | tr -d ' ') ready, each with a running Pod and a login that works"

step "the watcher can see an open tenant"
watch_set "t2-keep" closed; watch_set "t2-keep" purged
watcher & WATCHER=$!; disown "$WATCHER" 2>/dev/null || true
wait_for 60 "three violations of an open tenant called closed" sh -c "grep -q 'may log in' '${WORK}/violations' && grep -q 'Pod of its product' '${WORK}/violations' && grep -q 'purged, and' '${WORK}/violations'" \
  || setup_fail "the watcher does not see an open tenant"
watch_set "" closed; watch_set "" purged
sleep 10; : > "${WORK}/violations"
pass "watcher: it reports a role that may log in, a running Pod and a namespace"

step "t2-held: an offboarding approved with 30 days of grace, before the backup"
service_up Offboarding__GraceDays=30
offboard t2-held; wait_closed t2-held "t2-held"
PURGE_DATE="$(field t2-held .purgeAfter)"
service_up Offboarding__GraceDays=0
closed_in_fact t2-held; watch_set "t2-held" closed

# ================================================================== R1
step "R1 the copies: the registry and the last known list, then the gap"
registry_dump "${WORK}/registry-1.sql"; known_list "${WORK}/known.json"
suspend t2-susp; wait_closed t2-susp "R1"; closed_in_fact t2-susp; watch_set "t2-held t2-susp" closed
offboard t2-purge; offboard t2-reuse
wait_field t2-purge .state deleted 1800 "R1"; wait_field t2-reuse .state deleted 1800 "R1"; watch_set "t2-purge" purged
onboard t2-reuse; onboard t2-new
wait_field t2-reuse .state ready 1200 "R1"; wait_field t2-new .state ready 1200 "R1"
# Two purges that drop the database and are not finished. As soon as a purge is in Git a window holds back its
# sync, so that the service cannot verify it and remove the file before both are there. Then the service is
# stopped and the window opened: Argo CD applies both purges, and nobody goes on.
offboard t2-dropped; offboard t2-wiped
BACK=(); END=$((SECONDS + 900))
while [ "${#BACK[@]}" -lt 2 ]; do
  [ "$SECONDS" -lt "$END" ] || fail "R1: no purge of t2-dropped and t2-wiped in Git"
  for id in t2-dropped t2-wiped; do
    case " ${BACK[*]-} " in *" ${id} "*) continue ;; esac
    if is "$id" purge; then BACK+=("$id"); sync_window "$(deny_for "${BACK[@]}")"; fi
  done
  sleep 1
done
service_down; sync_window null
for id in t2-dropped t2-wiped; do
  wait_for 900 "the database of ${id} to go" dropped "$id" || fail "R1: the purge of ${id} was not applied"
  wait_for 600 "the purge's sync of ${id} to end" settled "$id" || fail "R1: the purge of ${id} did not end"
  [ -n "$(kc get namespace "tenant-${id}" -o name 2>/dev/null)" ] || setup_fail "${id} is gone altogether: its case needs the namespace"
done
KEEP_PODS="$(pod_uids t2-keep)"

step "R1 the hub is lost; the registry comes back older than Git"
hub_lost
registry_restore "${WORK}/registry-1.sql"

step "M3 the service is started in normal mode by mistake, on the older registry"
OLDER_HEAD="$(head_sha)"; ROWS="$(rows)"
service_up
says_older() { grep -q "is not the one that this registry recorded" <<<"$(kc -n control-plane logs deployment/tenant-manager --tail=-1)"; }
wait_for 180 "the service to refuse the head" says_older || fail "M3: the service does not say that it did not record this head"
untouched() { [ "$(head_sha)" = "$OLDER_HEAD" ] && [ "$(rows)" = "$ROWS" ]; }
stays 90 "M3: the service wrote from an older registry" untouched
request 503 GET /known-list "$T_READER"
service_down
pass "M3: in normal mode on an older registry no file and no row was written, and no last known list was given"

recovery_mode
expect_eq "$(state_of t2-susp)" ready "t2-susp in the restored registry (older than its suspension)"
incident INC-T2-1
R1="dropped:HELD/1 f1:OPEN/1 held:HELD/1 keep:OPEN/1 late:OPEN/1 limited:OPEN/1 new:OPEN/1 past:OPEN/1 purge:DELETED/1 reuse:OPEN/2 susp:SUSPENDED/1 urgent:OPEN/1 wiped:HELD/1"
# J5, on a list that nobody signs: the cluster's file without the Database object of t2-held.
CLUSTER_FILTER='del(.items[] | select(.kind == "Database" and .metadata.name == "tenant-t2-held"))'
compare "$R1"; data_says t2-held "not known" "J5"
CLUSTER_FILTER="."
# K1 and K2, on lists that nobody signs.
left_key make; compare "$R1"
expect_eq "$(sed -n 's/^  nobody  \([^:]*\):.*/\1/p' "$LIST" | paste -sd , -)" "tenant-t2-left" "K1: the keys of nobody"
grep -F "KEYS OF NOBODY in OpenBao: 1" "$LIST" >/dev/null || fail "K1: the list does not say it at its beginning"
expect_eq "$(left_key there)" 200 "K1: the key after the comparison, which deletes none"
KEYS=(); recovery compare --out "${WORK}/unread.txt" > "${WORK}/compare.out" || fail "K2: the comparison failed"
grep -F "KEYS NOT READ" "${WORK}/unread.txt" >/dev/null || fail "K2: the list does not say that nobody read the names"
if grep -F "nobody  tenant-" "${WORK}/unread.txt" >/dev/null; then fail "K2: keys on a list without names"; fi
left_key remove
pass "K1, K2: a key without a tenant is on the list, and no other; names that were not read are said to be unread"
compare "$R1"; sign
data_says t2-held there "R1"; data_says t2-dropped gone "R1"; data_says t2-wiped gone "R1"
dates "$LIST" | sed 's/^/  /'
[[ "$(dates "$LIST" | grep '^t2-held ')" == *"$(printf '%s' "$PURGE_DATE" | cut -c1-19)"* ]] || fail "R1: the list does not show the date of the purge of t2-held, ${PURGE_DATE}"
expect_eq "$(dates "$LIST" | awk '/ keys / { print $1 }' | sort -u | paste -sd , -)" "t2-purge,t2-reuse" "tenants with old keys on the list (F2)"

step "R1 an urgent closing by hand, after the signature"
kc -n data patch databaserole tenant-t2-urgent --type merge -p '{"spec":{"login":false}}' >/dev/null
kc -n tenant-t2-urgent scale deployment/app --replicas=0 >/dev/null
order t2-urgent 1 suspend
wait_for 120 "the hand closing of t2-urgent" sh -c "[ \"\$(kubectl --context ${CTX} -n data exec shared-1 -c postgres -- psql -XtA -d postgres -c \"SELECT rolcanlogin FROM pg_roles WHERE rolname = 'tenant_t2_urgent'\")\" = f ]" || fail "R1: closing by hand did not work"
wait_for 120 "the Pods of t2-urgent to end" no_pods tenant-t2-urgent app.kubernetes.io/name=app
watch_set "t2-held t2-susp t2-urgent" closed
refused "moved since the list was made: .*incident file" "the list signed before the closing"
R1="${R1/urgent:OPEN/urgent:SUSPENDED}"
compare "$R1"; sign; FIRST="$LIST"

step "R1 killed between the rows and the files, then a second run (F4)"
HEAD_1="$(head_sha)"
shim kill; if apply; then fail "R1: the command was not killed"; fi; shim off
expect_eq "$(head_sha)" "$HEAD_1" "head after the kill: no file"
expect_eq "$(field t2-held '.heldPurge.generation') $(field t2-dropped '.heldPurge.generation')" "1 1" "held marks written before the kill"
refused "moved since the list was made: .*registry" "the old list after the kill"
compare "$R1"; sign
expect_eq "$(dates "$LIST")" "$(dates "$FIRST")" "dates and old keys of the second run"
pass "R1: killed after the rows; the second run has the same verdicts, held purges, dates and old keys"

step "R1 the old tenant-manager's push arrives under ours"
late_push t2-susp
shim late; refused "back to the comparison" "a push on a head that moved"; shim off
[ -f "${WORK}/late.done" ] || setup_fail "the late push did not happen"
expect_eq "$(head_sha)" "$(git -C "${WORK}/late" rev-parse HEAD)" "head: the late push, and nothing over it"
compare "$R1"; sign; apply_ok
expect_eq "$(file_says t2-susp) $(file_says t2-held) $(file_says t2-dropped) $(file_says t2-urgent)" "suspended suspended suspended suspended" "files of the closed tenants"
quiet "R1, before the sync"
pass "R1: a late push is not written over; the next comparison closes what it opened"

step "R1 sync on: living namespaces without an Application"
sync_on
for id in t2-held t2-susp t2-urgent; do wait_closed "$id" "R1, after the sync"; closed_in_fact "$id"; done
# A role keeps its login during a purge (the chart ends it for a suspension only), so these two are watched
# from here on; before, they had no database to log in to.
for id in t2-dropped t2-wiped; do
  wait_for 900 "the login of ${id} to end" no_login "$id" || fail "R1: ${id} is held and its role may log in"
  settled "$id" || fail "R1: the sync of ${id} did not end: $(app_state "$id")"
  closed_in_fact "$id"
done
watch_set "t2-held t2-susp t2-urgent t2-dropped t2-wiped" closed
for id in t2-keep t2-new t2-reuse; do wait_field "$id" .state ready 1200 "R1, after the sync"; done
expect_eq "$(pod_uids t2-keep)" "$KEEP_PODS" "Pods of t2-keep and their restarts, adopted by a new Application"
expect_eq "$(kc get namespace tenant-t2-purge -o name 2>/dev/null || true)" "" "namespace of t2-purge"
measure "t2-dropped, held after its database was dropped: Application $(app_state t2-dropped), database there again, empty: $(db_exists t2-dropped && echo yes || echo no)"
quiet "R1, after the sync"
request 409 DELETE /tenants/t2-held/suspension "$T_OPERATOR"
answer 409 t2-held confirmation "$T_OFF1" 2
answer 202 t2-held confirmation "$T_OFF1" 1
expect_eq "$(field t2-held .purgeAfter | cut -c1-19)" "$(printf '%s' "$PURGE_DATE" | cut -c1-19)" "date of the confirmed purge of t2-held"
not_purged() { [ "$(field t2-held .state)" = suspended ] && db_exists t2-held; }
stays 120 "R1: t2-held was purged before its date" not_purged
request 202 DELETE /tenants/t2-susp/suspension "$T_OPERATOR" # first out of the watcher's list
watch_set "t2-held t2-urgent t2-dropped t2-wiped" closed
wait_field t2-susp .state ready 900 "R1, the ordinary resume"
quiet "R1"
answer 202 t2-wiped withdrawal "$T_OFF1" 1; answer 202 t2-wiped withdrawal/approval "$T_OFF2" 1
request 409 DELETE /tenants/t2-wiped/suspension "$T_OPERATOR"
[[ "$BODY" == *restore* ]] || fail "J3: the resume of t2-wiped is refused for another reason: ${BODY}"
quiet "J3, withdrawn"
pass "J3: withdrawn by two people, t2-wiped stays closed: no resume before a restore is recorded"
pass "R1: suspension, purges, onboarding, used id and urgent closing kept; the live tenant was not restarted; the confirmed purge waits for ${PURGE_DATE}"

# ================================================================== R2
step "R2 Git is gone, the hub is alive"
CLOSED="t2-held t2-urgent t2-dropped t2-wiped"
OLD_HEAD="$(head_sha)"; known_list "${WORK}/known.json"
suspend t2-susp; wait_closed t2-susp "R2"; CLOSED="$CLOSED t2-susp"; watch_set "$CLOSED" closed
sync_off
# The service still runs for a moment: a suspension is asked for, and nothing may apply it.
started() { kc -n argocd get application tenant-t2-limited -o jsonpath='{.status.operationState.startedAt}'; }
BEFORE="$(started)"; suspend t2-limited
nothing_syncs() { [ "$(started)" = "$BEFORE" ] && [ "$(role_login t2-limited)" = t ]; }
# J2: approved with a grace period of 0 while nothing can be applied. Its date passes at once, and no purge starts.
offboard t2-past
stays 120 "R2: a sync passed with sync off, the deny window and the controller at zero" nothing_syncs
expect_eq "$(field t2-past '"\(.state) \(.suspension)"')" "suspended asked" "t2-past: approved, its date passed, and not applied"
service_down
git_back "$OLD_HEAD"
expect_eq "$(file_says t2-susp)" active "t2-susp on the older Git host"
recovery_mode; incident INC-T2-2
order t2-wiped 1 open # J3: by name, and without its data it does not count
R2="dropped:HELD/1 f1:OPEN/1 held:HELD/1 keep:OPEN/1 late:OPEN/1 limited:SUSPENDED/1 new:OPEN/1 past:HELD/1 purge:DELETED/1 reuse:OPEN/2 susp:SUSPENDED/1 urgent:SUSPENDED/1 wiped:SUSPENDED/1"
compare "$R2"
for id in t2-dropped t2-wiped; do
  db_exists "$id" || setup_fail "J4: the sync made no database for ${id}: there is nothing to be mistaken for its data"
  data_says "$id" gone "J4"
done
data_says t2-past there "R2"
sign; apply_ok
quiet "R2, before the sync"
sync_on
for id in t2-susp t2-limited t2-past; do wait_closed "$id" "R2"; closed_in_fact "$id"; done
quiet "R2"
pass "R2: with sync off nothing was applied for 120 s, also not by the service; the older host opened nobody; J3 and J4: an empty database did not pass for the data, and an opening by name did not open t2-wiped"

step "J1 t2-dropped is confirmed, and its purge ends by itself"
CLOSED="${CLOSED/ t2-dropped/}"; watch_set "$CLOSED t2-limited t2-past" closed # a purge lets the role log in again
purge_to_the_end t2-dropped "J1"
watch_set "t2-purge t2-dropped" purged
pass "J1: a purge whose database was gone before the disaster was confirmed and ended deleted"

# ================================================================== R3
step "R3 a suspension that only the cluster knows (F1)"
CLOSED="$CLOSED t2-limited t2-past"; watch_set "$CLOSED" closed
OLD_HEAD="$(head_sha)"; registry_dump "${WORK}/registry-3.sql"; known_list "${WORK}/known.json"
suspend t2-f1; wait_closed t2-f1 "R3"; CLOSED="$CLOSED t2-f1"
CLOSED="${CLOSED/ t2-susp/}"; watch_set "$CLOSED" closed
request 202 DELETE /tenants/t2-susp/suspension "$T_OPERATOR"; wait_field t2-susp .state ready 900 "M2, resumed after the copies"
offboard t2-late; wait_field t2-late .state deleted 1800 "M1, purged after the copies"
hub_lost
registry_restore "${WORK}/registry-3.sql"; git_back "$OLD_HEAD"
recovery_mode; incident INC-T2-3
expect_eq "$(state_of t2-f1) $(file_says t2-f1)" "ready active" "t2-f1 in the older registry and in the older Git"
expect_eq "$(state_of t2-late) $(file_says t2-late)" "ready active" "t2-late, purged, in the older registry and in the older Git"
expect_eq "$(field t2-susp .suspension)" applied "t2-susp, open on the cluster, in the older registry"
R3="${R2/f1:OPEN/f1:SUSPENDED}"; R3="${R3/late:OPEN/late:SUSPENDED}"; compare "${R3/dropped:HELD/dropped:DELETED}"
data_says t2-late "not known" "M1"
sign; apply_ok
expect_eq "$(field t2-susp .suspension)" asked "M2: the suspension of t2-susp, which is open on the cluster"
quiet "R3, before the sync"
sync_on
wait_closed t2-susp "M2"; closed_in_fact t2-susp
wait_closed t2-late "M1"; closed_in_fact t2-late
CLOSED="$CLOSED t2-susp t2-late"; watch_set "$CLOSED" closed
request 409 DELETE /tenants/t2-late/suspension "$T_OPERATOR"
[[ "$BODY" == *restore* ]] || fail "M1: the resume of t2-late is refused for another reason: ${BODY}"
pass "M1: purged after every copy, t2-late came back closed and without its data, and its resume is refused"
pass "M2: a suspension that was applied before the backup was called applied only when it was again"
wait_closed t2-f1 "R3"; closed_in_fact t2-f1
quiet "R3"
pass "R3: closed by the cluster's voice alone, and never opened"

step "J2 a held purge whose date has passed, on a living cluster that is already as Git says"
# The Application is new, and its objects were suspended before: it has nothing to do.
[ "$(app_state t2-past)" = "Synced Healthy none" ] || setup_fail "J2: t2-past is '$(app_state t2-past)': only an Application without an operation shows the case"
[ "$(field t2-past '(.purgeNotBefore[:19] + "Z" | fromdate) <= now')" = true ] || setup_fail "J2: the date of t2-past has not passed"
watch_set "${CLOSED/ t2-past/}" closed
purge_to_the_end t2-past "J2"
watch_set "t2-purge t2-dropped t2-past" purged
pass "J2: confirmed after its date, without any operation of Argo CD, it ended deleted"

# ================================================================== R4
step "R4 a Git generator that fails"
APPS="$(apps)"
kc -n gitops scale deployment/git --replicas=0 >/dev/null
same_apps() { [ "$(apps)" = "$APPS" ]; }
stays 180 "R4: an Application was deleted while the generator failed" same_apps
kc -n gitops scale deployment/git --replicas=1 >/dev/null
kc -n gitops rollout status deployment/git --timeout=180s >/dev/null
quiet "R4"
pass "R4: ${APPS} Applications after 180 s without the Git host"

MISSES="$(grep -c miss "${WORK}/watch.log" || true)"
measure "watcher: $(looks) looks, ${MISSES} that could not read the cluster"
[ $((MISSES * 20)) -le "$(looks)" ] || fail "the watcher missed more than one look in twenty: it proves too little"
kill "$WATCHER" >/dev/null 2>&1 || true; WATCHER=""
clean_up
echo; echo "Measured:"; for m in "${MEASURE[@]}"; do echo "  ${m}"; done
echo; echo "OK T2 passed in $((SECONDS - STARTED)) s: no closed tenant opened and no purged one returned"
