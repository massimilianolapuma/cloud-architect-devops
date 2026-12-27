#!/usr/bin/env bash
# The change-over of a hub from one Argo CD Application per tenant to two, without new Pods, and the way back.
# README.md says when, and what has to be there first.
#
#   changeover.sh plan  <folder>                    the list of what changes, for a person to read; changes nothing
#   changeover.sh apply <folder> --writer-stopped   shuts the hub, changes the marks of exactly that list, opens it
#   changeover.sh logins <folder>                   the last act, days later under the fence of the end: tenant-manager takes lists of logins
#   changeover.sh back  <folder>                    one Application per tenant again; also after an apply that stopped
#
# <folder> is kept from plan to back: the list, the ApplicationSets and the windows from before. No secret is in it.
# While the hub is shut nobody can close a tenant. So that time has a limit, after which the script stops and `back` runs.
#
# SPLIT_LIMIT_MINUTES  how long the hub may be shut (30)
# SPLIT_LOOK_SECONDS   how long it looks after each opening before it goes on (60)
# SPLIT_SETS           what prints the new ApplicationSets, called with the placeholder's digest (../applicationsets.sh)
set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "${HERE}/../../.." && pwd)"
# shellcheck source=reference/gitops/bootstrap/lib.sh
. "${ROOT}/reference/gitops/bootstrap/lib.sh"

usage() { echo "usage: changeover.sh plan|apply|logins|back <folder> [--writer-stopped]" >&2; exit 2; }
MODE="${1:-}"; KEPT="${2:-}"; WRITER="${3:-}"
case "$MODE" in plan | apply | logins | back) ;; *) usage ;; esac
[ -n "$KEPT" ] || usage
LIMIT=$((${SPLIT_LIMIT_MINUTES:-30} * 60))
LOOK="${SPLIT_LOOK_SECONDS:-60}"
SETS="${SPLIT_SETS:-bash ${ROOT}/reference/gitops/applicationsets.sh}"
PLACEHOLDER_VERSION=0.0.1 # the first that fails beside a waiting release
DENY='[{"kind":"deny","schedule":"0 0 * * *","duration":"24h","applications":["*"],"manualSync":false,"timeZone":"UTC"}]'
NOW="${WORK}/now"
SHUT="" # the second at which the hub was shut
require_machine "$ROOT"
trap finish EXIT
finish() {
  local rc=$?
  if [ "$rc" -ne 0 ] && [ "$(phase)" = shut ]; then
    echo "THE HUB IS SHUT: no tenant can be opened or closed. Now: changeover.sh back ${KEPT}" >&2
  fi
  cleanup
  exit "$rc"
}

rule() { node "${HERE}/plan.mjs" "$@"; }
phase() { cat "${KEPT}/phase" 2>/dev/null || true; } # planned, shut, done or back
set_phase() { echo "$1" > "${KEPT}/phase"; }
kept() { cat "${KEPT}/$1"; }

# --- what the cluster says, as files for plan.mjs ----------------------------------------------------------------------
applications() { kc -n argocd get applications.argoproj.io -o json > "${NOW}/applications.json"; }
living() {
  kc get configmaps,services,serviceaccounts,deployments.apps,jobs.batch,cronjobs.batch,horizontalpodautoscalers.autoscaling,poddisruptionbudgets.policy -A -o json > "${NOW}/living.json"
}
pods() { kc get pods,jobs -A -o json > "${NOW}/pods.json" && rule pods "$NOW"; }
# The tenant repositories' tips, read without a credential. The clones of `plan` and of the preconditions.
clone() { # clone <repository>
  rm -rf "${NOW:?}/$1"; git clone --quiet "${GIT_URL}/$1.git" "${NOW}/$1" 2>/dev/null || setup_fail "the repository $1 cannot be read"
}
collect() {
  mkdir -p "$NOW"
  applications; living
  kc -n argocd get appprojects.argoproj.io -o json > "${NOW}/projects.json"
  # The sets of the tenants. The rehearsals have a set of their own, which stays as it is.
  kc -n argocd get applicationsets.argoproj.io -o json | jq '[.items[] | select(.spec.template.spec.project == "tenants" and .metadata.name != "rehearsals")]' > "${NOW}/sets.json"
  kc -n argocd get configmap argocd-cm -o json > "${NOW}/settings.json"
  kc get serviceaccounts,rolebindings.rbac.authorization.k8s.io -A -o json > "${NOW}/accounts.json"
  kc get validatingadmissionpolicies.admissionregistration.k8s.io -o json > "${NOW}/policies.json"
  # Read through to_jsonb, product_waits and logins may be missing: a registry from before the new service.
  kc -n control-plane exec registry-1 -c postgres -- psql -X -v ON_ERROR_STOP=1 -tA -d registry -c "SELECT coalesce(json_agg(json_build_object(
    'id', id, 'state', state, 'movePhase', move_phase, 'applied', suspension_applied_at IS NOT NULL, 'purge', purge_after IS NOT NULL OR purge_held_generation IS NOT NULL,
    'waits', coalesce((to_jsonb(t) ->> 'product_waits')::boolean, false),
    'logins', state <> 'deleted' AND to_jsonb(t) ->> 'logins' IS NOT NULL,
    'pending', EXISTS (SELECT 1 FROM outbox o WHERE o.tenant_id = t.id AND o.processed_at IS NULL)) ORDER BY id), '[]') FROM tenants t" > "${NOW}/rows.json"
  service_says > "${NOW}/service.json"
  clone tenants
}
collect_back() { # the old ApplicationSets decide what the project has to allow
  collect; jq .items "${KEPT}/old-sets.json" > "${NOW}/sets.json"
}
service_says() { # what tenant-manager was given, and what the registry holds
  local values
  values="$(hc get values tenant-manager -n control-plane --all -o json)"
  kc -n control-plane get deployment tenant-manager -o json | jq --argjson v "$values" --arg r "$(placeholder)" '{
    placeholder: ([.spec.template.spec.containers[0].env[] | select(.name == "Observer__PlaceholderChart") | .value][0] // ""),
    productsProject: (if ($v.argocd | has("productsProject")) then $v.argocd.productsProject else null end),
    logins: (if ($v.logins | type) == "object" and ($v.logins.enabled | type) == "boolean" then $v.logins.enabled else null end), registry: (if $r == "" then null else $r end)}'
}
placeholder() {
  curl -sS -o /dev/null -D - -H 'Accept: application/vnd.oci.image.manifest.v1+json' "http://127.0.0.1:${CHARTS_PORT}/v2/charts/product/manifests/${PLACEHOLDER_VERSION}" \
    | tr -d '\r' | awk 'tolower($1) == "docker-content-digest:" { print $2 }'
}
# The list as the charts themselves give it, before Argo CD has two Applications to compare: plan.json in $NOW.
list_beforehand() {
  local r
  for r in platform releases releases-prod; do clone "$r"; done
  rule offline "$NOW" "$CHARTS_URL"
}
connect() {
  pf_start gitops svc/git 8080; GIT_URL="http://127.0.0.1:${PF_PORT}/git"
  pf_start gitops svc/registry 5000; CHARTS_PORT="$PF_PORT"; CHARTS_URL="http://127.0.0.1:${CHARTS_PORT}/charts/product"
}

# --- waiting, never longer than the hub may be shut -----------------------------------------------------------------------
in_time() { [ -z "$SHUT" ] || [ $((SECONDS - SHUT)) -lt "$LIMIT" ] || fail "the hub has been shut for $(((SECONDS - SHUT) / 60)) minutes, its limit"; }
until_yes() { # until_yes <what> <command>...: the reasons are printed when it gives up
  local what="$1" why="${WORK}/why" end=$((SECONDS + 600)); shift
  while :; do
    in_time
    if "$@" 2> "$why"; then echo "  ${what}"; return 0; fi
    [ "$SECONDS" -lt "$end" ] || { cat "$why" >&2; fail "not after 10 minutes: ${what}"; }
    sleep 5
  done
}
is_compared() { applications && rule compared "$1" "$NOW"; }
is_settled() { applications && rule settled "$NOW" "${KEPT}/compared.json"; }
compare_anew() { # every Application, with the marks as they are now
  local names
  applications; cp "${NOW}/applications.json" "${KEPT}/compared.json"
  names="$(jq -r '.items[] | select(.spec.project == "tenants" or .spec.project == "products") | .metadata.name' "${NOW}/applications.json")"
  # shellcheck disable=SC2086 # one word for each name
  [ -z "$names" ] || kc -n argocd annotate applications.argoproj.io $names argocd.argoproj.io/refresh=hard --overwrite >/dev/null
  until_yes "every Application is Synced, with nothing to prune and no object of another" is_settled
}
same_pods() {
  local now; now="$(pods)"
  [ "$now" = "$(kept pods)" ] || { diff "${KEPT}/pods" - <<<"$now" >&2 || true; fail "Pods, restarts or Jobs are not those from before"; }
  echo "  the same Pods, restarts and Jobs"
}

# --- shut and open -----------------------------------------------------------------------------------------------------------
windows() { kc -n argocd patch appproject "$1" --type merge -p "{\"spec\":{\"syncWindows\":$2}}" >/dev/null; }
no_pods() { local all; all="$(kc -n "$1" get pods -l "app.kubernetes.io/name=$2" -o name)" && [ -z "$all" ]; }
scale() { # scale <namespace> <deployment> <replicas>
  kc -n "$1" scale "deployment/$2" "--replicas=$3" >/dev/null || return 1 # also where `set -e` does not count
  if [ "$3" = 0 ]; then until_yes "$2 has stopped" no_pods "$1" "$2"; else kc -n "$1" rollout status "deployment/$2" --timeout=300s >/dev/null; fi
}
keep_before() { # what shut changes, and the Pods; only while the hub is open
  local n
  jq '[.items[] | select(.metadata.name == "tenants" or .metadata.name == "products") | {key: .metadata.name, value: (.spec.syncWindows // null)}] | from_entries' "${NOW}/projects.json" > "${KEPT}/windows.json"
  # None: it did not start after an apply. Then the number from before that one stays.
  n="$(kc -n control-plane get deployment tenant-manager -o json | jq .spec.replicas)"; [ "$n" = 0 ] || echo "$n" > "${KEPT}/service-replicas"
  kc -n argocd get deployment argocd-applicationset-controller -o json | jq .spec.replicas > "${KEPT}/generator-replicas"
  pods > "${KEPT}/pods"
}
shut() {
  step "shut: tenant-manager, both projects, the ApplicationSet controller. The limit is $((LIMIT / 60)) minutes"
  SHUT=$SECONDS; set_phase shut
  scale control-plane tenant-manager 0
  windows tenants "$DENY"; windows products "$DENY"
  scale argocd argocd-applicationset-controller 0
}
# Nothing was changed yet: the windows, the controller and the service, with the setting it has, as they were.
reopen() { # reopen <phase>
  local p
  for p in tenants products; do windows "$p" "$(jq -c --arg p "$p" '.[$p]' "${KEPT}/windows.json")"; done
  generator; scale control-plane tenant-manager "$(kept service-replicas)"; set_phase "$1"
}
# logins true|false: whether tenant-manager takes lists of logins (ADR 0014), while the hub is open. Helm writes the number of Pods too.
logins() {
  local n; n="$(kc -n control-plane get deployment tenant-manager -o json | jq -er .spec.replicas)" && [ "$n" -gt 0 ] || return 1
  release --set "logins.enabled=$1" && scale control-plane tenant-manager "$n"
}
generator() { scale argocd argocd-applicationset-controller "$(kept generator-replicas)"; }
open_project() {
  windows "$1" "$(jq -c --arg p "$1" '.[$p]' "${KEPT}/windows.json")"
  echo "  ${1} is open; a look for ${LOOK} s"
  sleep "$LOOK"; compare_anew; same_pods
}
release() { # release <Helm arguments>: the settings of tenant-manager; the others stay
  # Helm 4 applies on the server, where the replicas are kubectl's since `scale`.
  local force=""
  case "$(hc upgrade --help 2>/dev/null)" in *--force-conflicts*) force=--force-conflicts ;; esac
  hc upgrade tenant-manager "${ROOT}/reference/charts/tenant-manager" -n control-plane --reset-then-reuse-values $force "$@" >/dev/null || return 1
}
service() { # service <value of argocd.productsProject>: its setting first, then its Pod. Lists of logins are off on both ways
  release --set "argocd.productsProject=$1,logins.enabled=false" || return 1
  scale control-plane tenant-manager "$(kept service-replicas)"
}

# --- the marks -----------------------------------------------------------------------------------------------------------------
change_marks() { # change_marks <list>
  local resource ns name patch i=0 try object="${WORK}/object.json"
  while IFS="$(printf '\t')" read -r resource ns name patch <&3; do
    for try in 1 2 3 4 5; do
      in_time
      if kc -n "$ns" patch "$resource" "$name" --type merge -p "$patch" >/dev/null 2> "${WORK}/why"; then break; fi
      [ "$try" -lt 5 ] || { cat "${WORK}/why" >&2; fail "the mark of ${resource} ${ns}/${name} was not changed"; }
      # Somebody wrote the object since the list, its status for example: again on the new version, if it is the same object.
      kc -n "$ns" get "$resource" "$name" -o json > "$object" || fail "${resource} ${ns}/${name} cannot be read"
      patch="$(rule again "$1" "$i" "$object")" || fail "${resource} ${ns}/${name} is not the object of the list"
    done
    i=$((i + 1))
  done 3< <(rule patches "$1")
  [ "$i" = "$(jq length "$1")" ] || fail "the list was not read to its end"
  echo "  ${i} marks changed"
}

case "$MODE" in
plan)
  case "$(phase)" in shut) setup_fail "a change-over with this folder stopped halfway: run back" ;; "done") setup_fail "the hub of this folder is changed over" ;; esac
  connect
  step "what has to be there and at rest"
  collect
  if ! rule preconditions apply "$NOW"; then
    fail "not yet: see above"
  fi
  step "what changes its Application"
  list_beforehand || fail "nothing is changed over while one object does not fit"
  mkdir -p "$KEPT"; chmod 700 "$KEPT"
  cp "${NOW}/plan.json" "${KEPT}/plan.json"; set_phase planned
  rule show "${KEPT}/plan.json"
  echo; echo "$(jq length "${KEPT}/plan.json") objects. Read them, stop the release writer, then: changeover.sh apply ${KEPT} --writer-stopped"
  ;;

apply)
  [ "$WRITER" = --writer-stopped ] || setup_fail "stop the release writer first, and say so with --writer-stopped: this script cannot see it"
  case "$(phase)" in planned) ;; shut) setup_fail "a change-over with this folder stopped halfway: run back" ;; *) setup_fail "run plan first, and read its list" ;; esac
  connect
  step "what has to be there and at rest, and the list again"
  collect
  rule preconditions apply "$NOW" || fail "not yet: see above. Nothing was shut"
  list_beforehand || fail "nothing is changed over while one object does not fit. Nothing was shut"
  cp "${NOW}/plan.json" "${NOW}/now.json"
  rule same "${KEPT}/plan.json" "$NOW" || fail "the list is not the one that was read: run plan again. Nothing was shut"
  # shellcheck disable=SC2086 # a command with its arguments
  $SETS "$(jq -r .registry "${NOW}/service.json")" > "${KEPT}/new-sets.yaml"
  for s in tenants-nonprod tenants-prod products-nonprod products-prod; do
    [ "$(N="$s" yq -r 'select(.kind == "ApplicationSet" and .metadata.name == strenv(N)) | .metadata.name' "${KEPT}/new-sets.yaml")" = "$s" ] || setup_fail "the new ApplicationSets have no ${s}. Nothing was shut"
  done
  # As they were applied: without what the API server adds.
  jq '[.[] | {apiVersion: "argoproj.io/v1alpha1", kind: "ApplicationSet", metadata: (.metadata | {name, namespace, labels, annotations: ((.annotations // {}) | del(.["kubectl.kubernetes.io/last-applied-configuration"]))} | with_entries(select(.value != null))), spec}] | {apiVersion: "v1", kind: "List", items: .}' \
    "${NOW}/sets.json" > "${KEPT}/old-sets.json"
  keep_before

  shut
  # The service has stopped: no row and no file can change any more.
  collect
  if ! rule preconditions apply "$NOW"; then reopen planned; fail "a tenant began something before the service stopped: the hub is as it was. Wait, then again"; fi
  step "the new ApplicationSets"
  kc apply -f - < "${KEPT}/new-sets.yaml" >/dev/null
  generator
  until_yes "two Applications for each tenant, compared" is_compared split
  step "the list as Argo CD has it, against the one that was read"
  living; rule list split "$NOW" || fail "one object does not fit"
  rule same "${KEPT}/plan.json" "$NOW" || fail "the list is not the one that was read"
  step "the marks"
  change_marks "${NOW}/now.json"
  step "compare, still shut"
  compare_anew; same_pods
  step "open: tenants, then products"
  open_project tenants; open_project products
  step "tenant-manager, with two Applications for each tenant"
  set_phase "done" # the layout is there: from here on back finds it whole
  service products || fail "tenant-manager did not start with argocd.productsProject=products. Put that right, or run changeover.sh back ${KEPT}"
  echo; echo "changed over; the hub was shut for $((SECONDS - SHUT)) s. Keep ${KEPT}: back needs it. The kinds of a product leave the project tenants days later, never now, and the fence of the end comes with it. Only then: changeover.sh logins ${KEPT}."
  ;;

logins)
  [ "$(phase)" = "done" ] || setup_fail "only a hub that was changed over with this folder takes logins of releases"
  connect
  step "the fence of the end, and two Applications for each tenant"
  collect
  rule preconditions logins "$NOW" || fail "not yet: see above. Nothing was changed"
  logins true || fail "logins.enabled was not turned on: look at tenant-manager, then run this again"
  echo; echo "tenant-manager takes lists of logins. There is no way back to one Application for this hub once a tenant has one."
  ;;

back)
  OFF=""
  case "$(phase)" in "done") from=back ;; shut) from=back-halfway ;; *) setup_fail "nothing to take back: no apply was made with this folder" ;; esac
  connect
  step "what has to be there and at rest"
  collect_back
  if [ "$from" = back ]; then
    rule preconditions lists "$NOW" || fail "there is no way back: see above. Nothing was changed"
    # Before anything else, also before the fence of step 0 is there: under that one nobody can close a tenant with a list.
    if [ "$(jq .logins "${NOW}/service.json")" != false ]; then
      logins false || fail "the lists of logins were not turned off: nothing else was changed. Look at tenant-manager, then again"
      OFF=" logins.enabled is off now, and stays off: changeover.sh logins turns it on again"
      collect_back
    fi
  fi
  rule preconditions "$from" "$NOW" || fail "not yet: see above. Nothing ${OFF:+else }was changed.${OFF}"
  if [ "$from" = back ]; then keep_before; fi

  shut
  # The service has stopped: no row and no file can change any more. With the old setting it would not start on a row that waits.
  collect_back
  if ! rule preconditions "$from" "$NOW"; then
    if [ "$from" = back ]; then reopen "done"; fail "a tenant began something before the service stopped: the hub is as it was. Wait, then again.${OFF}"; fi
    fail "a tenant is being opened"
  fi
  step "the second Applications go, their objects stay"
  kc -n argocd get applicationsets.argoproj.io -o json | jq -r '.items[] | select(.spec.template.spec.project == "products") | .metadata.name' | sort > "${WORK}/second-sets"
  while read -r s; do kc -n argocd delete applicationset "$s" --cascade=orphan >/dev/null; done < "${WORK}/second-sets"
  applications
  jq -r '.items[] | select(.spec.project == "products" and (.metadata.name | endswith("--product"))) | .metadata.name' "${NOW}/applications.json" | sort > "${WORK}/second"
  while read -r a; do
    kc -n argocd patch application "$a" --type merge -p '{"metadata":{"finalizers":null}}' >/dev/null
    # With its finalizer the deletion would take the product along.
    [ "$(kc -n argocd get applications.argoproj.io -o json | jq --arg a "$a" '[.items[] | select(.metadata.name == $a) | .metadata.finalizers // [] | length] | add')" = 0 ] || fail "${a} still has a finalizer"
    kc -n argocd delete application "$a" >/dev/null
  done < "${WORK}/second"
  echo "  $(wc -l < "${WORK}/second" | tr -d ' ') Applications gone"
  step "the marks"
  living; rule list back "$NOW" || fail "one object does not fit"
  change_marks "${NOW}/now.json"
  step "the old ApplicationSets"
  kc apply -f - < "${KEPT}/old-sets.json" >/dev/null
  generator
  until_yes "one Application for each tenant, compared" is_compared one
  step "compare, still shut"
  compare_anew; same_pods
  step "open: tenants, then products"
  open_project tenants; open_project products
  step "tenant-manager last, with one Application for each tenant"
  service ""
  set_phase back
  echo; echo "back; the hub was shut for $((SECONDS - SHUT)) s. A new change-over begins with plan."
  ;;
esac
