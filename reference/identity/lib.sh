# shellcheck shell=bash
# Helpers of reference/identity (up.sh, check.sh, down.sh). Sourced, never run. Every kubectl
# call names context cad, every helm call --kube-context cad, every minikube call profile cad;
# minikube and podman reach the Podman machine cad only through its own connection. Secrets and
# tokens stay in shell variables or in a private temporary directory, reach kubectl and curl
# on standard input, never as arguments, and are never printed.
#
# Exit codes: 0 all passed, 1 a failed assertion, 2 a setup error.

CTX="cad"
PROFILE="cad"
MACHINE="cad"
ID_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ID_ROOT="$(cd "${ID_DIR}/../.." && pwd)"
# shellcheck source=versions.sh
. "${ID_DIR}/versions.sh"

# The two tenants. The design's ids are acme and globex. They can be set to others only to run
# next to another piece that owns tenant-acme and tenant-globex (IR-D9); RESULTS.md must then
# say which ids ran.
TENANT_A="${IDENTITY_TENANT_A:-acme}"
TENANT_B="${IDENTITY_TENANT_B:-globex}"
BASE_DOMAIN="cad.local"
GUARD_KEY="cad.local/piece"
GUARD_VALUE="identity"
ID_NAMESPACES="edge keycloak identity-control tenant-${TENANT_A} tenant-${TENANT_B}"
KC_HOST="keycloak-service.keycloak.svc.cluster.local"
# The issuer is fixed by Keycloak's hostname setting; requests use the absolute name (dot).
KC_URL="http://${KC_HOST}.:8080"
ISSUER="http://${KC_HOST}:8080/realms/cad"

kc() { kubectl --context "$CTX" "$@"; }
hc() { helm --kube-context "$CTX" "$@"; }
mk() { minikube -p "$PROFILE" "$@"; }
step() { echo; echo "==> $*"; }

STAGE="start"
ASSERTION_FAILED=0
fail() { ASSERTION_FAILED=1; echo "FAIL ${STAGE}: $*"; exit 1; }
setup_fail() { echo "SETUP FAILURE (${STAGE}): $*" >&2; exit 2; }

ORIG_CTX="$(kubectl config current-context 2>/dev/null || true)"
restore_context() {
  if [ -n "$ORIG_CTX" ] && [ "$(kubectl config current-context 2>/dev/null || true)" != "$ORIG_CTX" ]; then
    kubectl config use-context "$ORIG_CTX" >/dev/null 2>&1 || true
  fi
}

WORK="$(mktemp -d)"
chmod 700 "$WORK"
on_exit() {
  local rc=$?
  trap - EXIT
  if declare -F piece_cleanup >/dev/null; then piece_cleanup || true; fi
  rm -rf "$WORK"
  restore_context
  if [ "$rc" -ne 0 ] && [ "$ASSERTION_FAILED" -eq 0 ]; then
    [ "$rc" -eq 2 ] || echo "SETUP FAILURE (${STAGE}): a command ended with exit ${rc}" >&2
    rc=2
  fi
  exit "$rc"
}
trap on_exit EXIT

require_machine() {
  bash "${ID_ROOT}/reference/testbed/podman/machine.sh" status \
    || setup_fail "project machine cad is not active (see CLAUDE.md)"
  export CONTAINER_CONNECTION="$MACHINE"
}

# IR-D9: only namespaces labelled by this piece are created, changed or deleted.
guard_namespaces() {
  local ns label
  for ns in $ID_NAMESPACES; do
    if label="$(kc get namespace "$ns" -o json 2>/dev/null | jq -r --arg k "$GUARD_KEY" '.metadata.labels[$k] // "(none)"')" \
      && [ -n "$label" ] && [ "$label" != "$GUARD_VALUE" ]; then
      setup_fail "namespace ${ns} exists without the label ${GUARD_KEY}=${GUARD_VALUE}: it belongs to another piece and is not touched"
    fi
  done
}

wait_for() { # wait_for <tries> <seconds between> <description> <command...>; prints the tries
  local tries="$1" pause="$2" desc="$3" i; shift 3
  for i in $(seq 1 "$tries"); do
    if "$@" >/dev/null 2>&1; then echo "    ${desc}: after ${i} of ${tries} tries"; return 0; fi
    sleep "$pause"
  done
  setup_fail "${desc}: not reached after ${tries} tries, ${pause} s apart"
}

fetch() { # fetch <url> <file>
  curl -fsSL --retry 5 --retry-delay 3 --retry-all-errors -o "$2" "$1" || setup_fail "cannot download $1"
}

# The image tag is the hash of what goes into it, so a changed source rolls the Pods.
service_image() {
  local hash
  hash="$(cd "${ID_DIR}/service" && cat Dockerfile package.json package-lock.json src/*.ts | shasum -a 256 | cut -c1-12)"
  echo "cad/identity-sample:${hash}"
}

render() { # render <file> [<PLACEHOLDER>=<value>...]
  local file="$1" pair; shift
  local args=(-e "s|__TENANT_A__|${TENANT_A}|g" -e "s|__TENANT_B__|${TENANT_B}|g"
    -e "s|__BASE_DOMAIN__|${BASE_DOMAIN}|g" -e "s|__IMAGE__|$(service_image)|g"
    -e "s|__ISSUER__|${ISSUER}|g" -e "s|__KC_URL__|${KC_URL}|g" -e "s|__KC_HOST__|${KC_HOST}|g")
  for pair in "$@"; do args+=(-e "s|__${pair%%=*}__|${pair#*=}|g"); done
  sed "${args[@]}" "$file"
}

apply_tenants() {
  local id
  for id in "$TENANT_A" "$TENANT_B"; do
    render "${ID_DIR}/tenants/tenant.yaml" "ID=${id}" | kc apply -f -
  done
}

node_memory() { podman --connection "$MACHINE" stats --no-stream --format '{{.MemUsage}}' "$PROFILE"; }

# A Pod Pending for resources or a container killed for memory is a setup error.
guard_pods() {
  local ns bad
  for ns in $ID_NAMESPACES; do
    bad="$(kc -n "$ns" get pods -o json | jq -r '.items[]
      | select(any(.status.conditions[]?; .type == "PodScheduled" and .status == "False")
          or any(.status.containerStatuses[]?; .lastState.terminated.reason == "OOMKilled" or .state.terminated.reason == "OOMKilled"))
      | .metadata.name')"
    [ -z "$bad" ] || setup_fail "does not fit on the node (Pending or OOMKilled) in ${ns}: ${bad}"
  done
}
