#!/usr/bin/env bash
# Brings up what check.sh expects on the dedicated Podman machine "cad":
# minikube profile cad with Calico (started only if it is not running),
# Kyverno from Helm chart 3.10.0 (app v1.20.0) with one admission-controller
# replica, and the ValidatingPolicy require-limits. Idempotent.
# Every kubectl/helm call targets context cad; every minikube call profile cad;
# the original current kube context is restored on exit.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "${HERE}/../.." && pwd)"
MACHINE="cad"
PROFILE="cad"
CTX="cad"
KYVERNO_REPO="https://kyverno.github.io/kyverno/"
KYVERNO_CHART_VERSION="3.10.0"
KYVERNO_APP_VERSION="v1.20.0"

if ! bash "${ROOT}/reference/testbed/podman/machine.sh" status; then
  echo "refusing to run: project machine cad is not active (see CLAUDE.md)" >&2
  exit 1
fi
# minikube reaches machine cad through this connection only.
export CONTAINER_CONNECTION="$MACHINE"

ORIG_CTX="$(kubectl config current-context 2>/dev/null || true)"
restore_context() {
  if [ -n "$ORIG_CTX" ]; then
    kubectl config use-context "$ORIG_CTX" >/dev/null 2>&1 || true
  fi
}
trap restore_context EXIT

kc() { kubectl --context "$CTX" "$@"; }

echo "==> cluster: minikube profile ${PROFILE} with Calico"
if minikube status -p "$PROFILE" >/dev/null 2>&1; then
  echo "profile ${PROFILE} is running; not restarted"
else
  minikube start -p "$PROFILE" --driver=podman --container-runtime=containerd \
    --cni=calico --memory=6g --cpus=4 --wait=all --wait-timeout=10m
  restore_context
fi
kc get nodes -o wide

echo "==> Kyverno chart ${KYVERNO_CHART_VERSION} (app ${KYVERNO_APP_VERSION}), one admission-controller replica"
helm upgrade --install kyverno kyverno --repo "$KYVERNO_REPO" \
  --version "$KYVERNO_CHART_VERSION" --kube-context "$CTX" \
  --namespace kyverno --create-namespace \
  --set admissionController.replicas=1
kc -n kyverno wait --for=condition=Available deployment --all --timeout=600s
app_version="$(helm list --kube-context "$CTX" -n kyverno -f '^kyverno$' -o json | jq -r '.[0].app_version')"
chart="$(helm list --kube-context "$CTX" -n kyverno -f '^kyverno$' -o json | jq -r '.[0].chart')"
echo "kyverno release: chart ${chart}, app ${app_version}"
if [ "$app_version" != "$KYVERNO_APP_VERSION" ]; then
  echo "expected Kyverno ${KYVERNO_APP_VERSION}, got ${app_version}; stopping" >&2
  exit 1
fi

echo "==> ValidatingPolicy require-limits"
# On a fresh install the Deployment is Available before the Service of the
# policy webhook accepts connections: the first apply can fail with
# "failed calling webhook validate-policy.kyverno.svc ... connection refused"
# (seen on 2026-12-04, cold start). Retry for up to 2 minutes; any other
# outcome after that is a failure.
tries=0
until kc apply -f "${HERE}/kyverno/require-limits.yaml"; do
  tries=$((tries + 1))
  if [ "$tries" -ge 24 ]; then
    echo "require-limits not accepted after ${tries} tries; stopping" >&2
    exit 1
  fi
  sleep 5
done
echo "require-limits applied after $((tries + 1)) tries"
kc get validatingpolicies.policies.kyverno.io require-limits
