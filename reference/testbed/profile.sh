#!/usr/bin/env bash
# The one way the project creates or starts its minikube profile (user decision OA-D27 of
# the operator-access design): cad, or cad-b for the proof of the provider migration (which-profile.sh). Called by reference/testbed/smoke.sh,
# reference/isolation/up.sh and reference/gitops/bootstrap/up.sh, so whichever runs first
# creates the profile with the API-server audit flags and the audit policy in place.
#
#   profile created here:  podman driver, containerd, Calico (CAD_CNI overrides it),
#                          6 GiB, 4 CPUs, and
#                          --extra-config=apiserver.audit-policy-file=/etc/ssl/certs/cad-audit-policy.yaml
#                          --extra-config=apiserver.audit-log-path=-   (events on the API server's stdout)
#   profile stopped:       started again with the same flags
#   profile running:       used as it is if the API server carries both flags; otherwise a
#                          setup error that asks for `task testbed:down`. A running profile
#                          is never stopped or restarted here: it may have workloads.
#
# Other values come from reference/infra through CAD_NODE_MEMORY, CAD_NODE_CPUS, CAD_POD_CIDR, CAD_SERVICE_CIDR
# and CAD_STORAGE_ADDON. The last three become arguments only when they are not minikube's own defaults.
#
# The policy file goes into the node of this profile only (`minikube -p <profile> cp`), never under
# ~/.minikube/files, which every profile shares. Every minikube call names the profile and
# reaches machine cad through CONTAINER_CONNECTION=cad; the kube context found is restored.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=which-profile.sh
. "${HERE}/which-profile.sh"
NODE_MEMORY="${CAD_NODE_MEMORY:-6g}"
NODE_CPUS="${CAD_NODE_CPUS:-4}"
CLUSTER_FLAGS=()
if [ "${CAD_POD_CIDR:-10.244.0.0/16}" != 10.244.0.0/16 ]; then CLUSTER_FLAGS+=("--extra-config=kubeadm.pod-network-cidr=${CAD_POD_CIDR}"); fi
if [ "${CAD_SERVICE_CIDR:-10.96.0.0/12}" != 10.96.0.0/12 ]; then CLUSTER_FLAGS+=("--service-cluster-ip-range=${CAD_SERVICE_CIDR}"); fi
if [ "${CAD_STORAGE_ADDON:-storage-provisioner}" != storage-provisioner ]; then CLUSTER_FLAGS+=("--addons=${CAD_STORAGE_ADDON}"); fi
CNI="${CAD_CNI:-calico}"
POLICY_SRC="${HERE}/audit-policy.yaml"
POLICY_NODE="/etc/ssl/certs/cad-audit-policy.yaml"
AUDIT_FLAGS=(
  "--extra-config=apiserver.audit-policy-file=${POLICY_NODE}"
  "--extra-config=apiserver.audit-log-path=-"
)

if ! bash "${HERE}/podman/machine.sh" status >/dev/null; then
  echo "refusing to run: project machine cad is not active (see CLAUDE.md)" >&2
  exit 1
fi
export CONTAINER_CONNECTION="$MACHINE"

ORIG_CTX="$(kubectl config current-context 2>/dev/null || true)"
restore_context() {
  if [ -n "$ORIG_CTX" ] && [ "$(kubectl config current-context 2>/dev/null || true)" != "$ORIG_CTX" ]; then
    kubectl config use-context "$ORIG_CTX" >/dev/null 2>&1 || true
  fi
}
trap restore_context EXIT

mk() { minikube -p "$PROFILE" "$@"; }
start() { # start [extra flags...]
  mk start --driver=podman --container-runtime=containerd --cni="$CNI" \
    --memory="$NODE_MEMORY" --cpus="$NODE_CPUS" --wait=all --wait-timeout=10m \
    ${CLUSTER_FLAGS[@]+"${CLUSTER_FLAGS[@]}"} "$@"
  restore_context
}

# Exit 0 when the API server of the profile runs with both audit flags.
audit_flags_on() {
  local cmd
  cmd="$(kubectl --context "$CTX" -n kube-system get pod "kube-apiserver-${PROFILE}" -o json 2>/dev/null \
    | jq -r '.spec.containers[0].command | join(" ")' 2>/dev/null || true)"
  case "$cmd" in
    *"--audit-policy-file=${POLICY_NODE}"*) ;;
    *) return 1 ;;
  esac
  case "$cmd" in
    *"--audit-log-path=-"*) return 0 ;;
    *) return 1 ;;
  esac
}

wait_audit_flags() { # the static Pod is rewritten after the second start; give it time
  local end=$((SECONDS + 180))
  until audit_flags_on; do
    if [ "$SECONDS" -ge "$end" ]; then return 1; fi
    sleep 3
  done
}

host="$(mk status --format '{{.Host}}' 2>/dev/null || true)"
case "$host" in
  Running)
    if audit_flags_on; then
      echo "profile ${PROFILE} is running with the audit flags; not restarted"
    else
      echo "SETUP FAILURE: profile ${PROFILE} is running WITHOUT the API-server audit flags (OA-D27)." >&2
      echo "It is not restarted here, because it may have workloads. Run: task testbed:down, then this again." >&2
      exit 1
    fi
    ;;
  Stopped)
    echo "profile ${PROFILE} exists and is stopped: starting it with the audit flags"
    start "${AUDIT_FLAGS[@]}"
    wait_audit_flags || { echo "SETUP FAILURE: profile ${PROFILE} started without the audit flags" >&2; exit 1; }
    ;;
  *)
    # Not created yet. The node must hold the policy file before the API server is
    # started with it, and the only place that exists before the first start is
    # ~/.minikube/files (shared by every profile). So: create the profile without the
    # flags, copy the file into its node, and start it again with the flags, which
    # rewrites the API server's static Pod. Nothing is on the profile yet but the system Pods.
    echo "creating profile ${PROFILE} (podman, containerd, ${CNI}, ${NODE_MEMORY}, ${NODE_CPUS} CPUs), then adding the audit flags"
    start
    mk cp "$POLICY_SRC" "${PROFILE}:${POLICY_NODE}"
    mk ssh -- sudo chmod 0644 "$POLICY_NODE"
    start "${AUDIT_FLAGS[@]}"
    wait_audit_flags || { echo "SETUP FAILURE: profile ${PROFILE} restarted without the audit flags" >&2; exit 1; }
    ;;
esac

kubectl --context "$CTX" -n kube-system get pod "kube-apiserver-${PROFILE}" -o json \
  | jq -r '.spec.containers[0].command[] | select(startswith("--audit-"))' | sed 's/^/audit flag: /'
mk ssh -- sudo sha256sum "$POLICY_NODE" | sed 's/^/policy in node: /'
