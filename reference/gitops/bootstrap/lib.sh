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

secret_exists() { kc -n "$1" get secret "$2" >/dev/null 2>&1; }

cluster_ready() { # cluster_ready <namespace> <name>: CloudNativePG cluster healthy
  [ "$(kc -n "$1" get clusters.postgresql.cnpg.io "$2" -o jsonpath='{.status.phase}' 2>/dev/null)" = "Cluster in healthy state" ]
}
