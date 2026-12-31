# shellcheck shell=bash
# Helpers of the control-plane bootstrap (up.sh, check.sh) and of the provisioning tests.
# Sourced, never run. Every kubectl call names the context, every helm call
# --kube-context, every minikube call the profile: cad, or cad-b for the proof of the provider
# migration, and no other (reference/testbed/which-profile.sh). minikube reaches the Podman
# machine cad only through CONTAINER_CONNECTION=cad. Per-run secrets live in shell
# variables only: they are handed to kubectl and curl on standard input or through
# process substitution, never as command-line arguments, and never printed.

# shellcheck source=../../testbed/which-profile.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/../../testbed/which-profile.sh"

kc() { kubectl --context "$CTX" "$@"; }
hc() { helm --kube-context "$CTX" "$@"; }
mk() { minikube -p "$PROFILE" "$@"; }
# shellcheck source=keyring.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/keyring.sh"

step() { echo; echo "==> $*"; }
fail() { echo "FAIL: $*" >&2; exit 1; }
setup_fail() { echo "SETUP FAILURE: $*" >&2; exit 1; }

require_machine() {
  local root="$1"
  if ! bash "${root}/reference/testbed/podman/machine.sh" status; then
    echo "refusing to run: project machine cad is not active (see CLAUDE.md)" >&2
    exit 1
  fi
  export CONTAINER_CONNECTION="$MACHINE"
}

# Saves the current kube context once; restore_context puts it back (minikube start
# switches it).
ORIG_CTX="${ORIG_CTX:-$(kubectl config current-context 2>/dev/null || true)}"
restore_context() {
  if [ -n "$ORIG_CTX" ] && [ "$(kubectl config current-context 2>/dev/null || true)" != "$ORIG_CTX" ]; then
    kubectl config use-context "$ORIG_CTX" >/dev/null 2>&1 || true
  fi
}

WORK="$(mktemp -d)"
PF_PIDS=()
cleanup() {
  local pid
  for pid in "${PF_PIDS[@]+"${PF_PIDS[@]}"}"; do kill "$pid" >/dev/null 2>&1 || true; done
  rm -rf "$WORK"
  restore_context
}

# pf_start <namespace> <resource> <remote port>: kubectl port-forward on a free local
# port; sets PF_PORT. The forward is killed by cleanup.
pf_start() {
  local ns="$1" res="$2" remote="$3" log
  log="$(mktemp "${WORK}/pf.XXXXXX")"
  # kubectl itself, not the kc function: $! must be the PID of kubectl, or cleanup kills
  # only a subshell and the forward outlives the script (seen on 2026-12-07).
  kubectl --context "$CTX" -n "$ns" port-forward "$res" ":${remote}" >"$log" 2>&1 &
  PF_PIDS+=("$!")
  disown "$!" 2>/dev/null || true
  for _ in $(seq 1 60); do
    PF_PORT="$(sed -n 's/^Forwarding from 127\.0\.0\.1:\([0-9]*\) .*/\1/p' "$log" | head -n1)"
    if [ -n "$PF_PORT" ]; then return 0; fi
    sleep 0.5
  done
  cat "$log" >&2
  setup_fail "port-forward to ${ns}/${res}:${remote} did not start"
}

# --- OpenBao, from a script ----------------------------------------------------------------------------------------
# Through a port-forward, and checked as in the cluster: the name in the certificate and the CA of OpenBao. There is no
# way without: bao_forward ends the script if it does not get the CA, and curl takes no address but https.
BAO_NAME="openbao.openbao.svc.cluster.local"
bao_forward() { # bao_forward <resource> [port]: sets BAO, the address for bao_curl; BAO_CA_FILE is the CA
  BAO_CA_FILE="${WORK}/openbao-ca.crt"
  secret_field openbao openbao-ca-cert 'ca\.crt' > "$BAO_CA_FILE" && openssl x509 -noout -in "$BAO_CA_FILE" 2>/dev/null \
    || setup_fail "the CA of OpenBao cannot be read (openbao/openbao-ca-cert): nothing is sent without it"
  if grep -q "PRIVATE KEY" "$BAO_CA_FILE"; then setup_fail "openbao/openbao-ca-cert holds a private key: only the certificate may be handed out"; fi
  pf_start openbao "$1" "${2:-8200}"
  BAO="https://${BAO_NAME}:${PF_PORT}"
}
# The setting is for the curl of macOS, which otherwise accepts the CAs of the system beside --cacert. Elsewhere it does nothing.
bao_curl() { OPENSSL_X509_TEA_DISABLE=1 curl --proto '=https' --noproxy '*' --cacert "${BAO_CA_FILE:-${WORK}/openbao-ca.crt}" --connect-to "${BAO_NAME}::127.0.0.1:" "$@"; }
# The CA as the tenants' SecretStores and the fence get it: base64 in one line.
bao_ca_bundle() {
  local b; b="$(kc -n openbao get secret openbao-ca-cert -o 'jsonpath={.data.ca\.crt}')" && [ -n "$b" ] || setup_fail "the CA of OpenBao cannot be read (openbao/openbao-ca-cert)"
  printf '%s' "$b" | tr -d '\n'
}

wait_for() { # wait_for <seconds> <description> <command...>
  local limit="$1" desc="$2"; shift 2
  local end=$((SECONDS + limit))
  until "$@" >/dev/null 2>&1; do
    if [ "$SECONDS" -ge "$end" ]; then echo "timeout after ${limit}s waiting for ${desc}" >&2; return 1; fi
    sleep 3
  done
}

gen_secret() { openssl rand -hex 24; }

# secret_field <namespace> <secret> <key>: the decoded value, for a shell variable.
secret_field() {
  kc -n "$1" get secret "$2" -o "jsonpath={.data.${3}}" | base64 -d
}

# The Secret in `data` that opens the role of a tenant's owner, and its password: the one that the role's object names. A
# tenant whose list of logins has lost `owner` has another one than before (ADR 0014).
owner_secret() { kc -n data get databaseroles.postgresql.cnpg.io "tenant-$1" -o json | jq -er '.spec.passwordSecret.name'; }
owner_password() { local s; s="$(owner_secret "$1")" && secret_field data "$s" password; }

secret_exists() { kc -n "$1" get secret "$2" >/dev/null 2>&1; }

cluster_ready() { # cluster_ready <namespace> <name>: CloudNativePG cluster healthy
  [ "$(kc -n "$1" get clusters.postgresql.cnpg.io "$2" -o jsonpath='{.status.phase}' 2>/dev/null)" = "Cluster in healthy state" ]
}

# --- the fence around a tenant's Application (reference/gitops/fence), for the proofs that share this Argo CD ---
# Such a proof has charts or servers of its own, which the fence would refuse. It names the beginning of its own
# Applications while it runs. Its down.sh takes the name out again, also when it stops before its end: until then
# the fence does not look at them.
fence_proofs() { # what is let through now; a ConfigMap that is not there, or a kubectl that fails, is a failure
  local all; all="$(kc -n argocd get configmap tenant-fence -o json)" || return 1
  jq -r '.data.proofs // ""' <<<"$all"
}
fence_set_proofs() { kc -n argocd patch configmap tenant-fence --type merge -p "$(jq -nc --arg p "$1" '{data: {proofs: $p}}')" >/dev/null; }
fence_open() { # fence_open <beginning of its Applications>
  local now
  now="$(fence_proofs)" || setup_fail "the fence is not on this cluster: run task ref:gitops-bootstrap"
  case "$now" in
    "" | "$1") fence_set_proofs "$1" || setup_fail "the fence was not told of $1" ;;
    *) setup_fail "the fence lets '${now}' through: another proof runs, or stopped halfway. Run its down.sh" ;;
  esac
  echo "  the fence lets ${1}* through until down.sh"
}
fence_close() { # fence_close <beginning>: only this one, never another proof's
  local all now
  all="$(kc -n argocd get configmap tenant-fence -o json --ignore-not-found)" || { echo "NOT CLOSED: the fence cannot be read, and may still let ${1}* through. Run down.sh again" >&2; return 1; }
  if [ -z "$all" ]; then return 0; fi # a cluster without a fence
  if [ "$(jq -r '.data.proofs // ""' <<<"$all")" != "$1" ]; then return 0; fi
  if fence_set_proofs "" && now="$(fence_proofs)" && [ -z "$now" ]; then echo "  the fence lets no proof through any more"; return 0; fi
  echo "NOT CLOSED: the fence still lets ${1}* through. Run down.sh again" >&2; return 1
}
