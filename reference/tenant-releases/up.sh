#!/usr/bin/env bash
# Brings up what check.sh of the tenant-releases proof expects, on the Argo CD of the
# bootstrap (reference/gitops/bootstrap, plan Task 10), shared and never installed here:
# the piece's namespaces, its Git server and webhook receiver in tenant-releases, the
# release repository with release r1 for the five tenants, the piece's entries in Argo
# CD's notifications configuration, its AppProject and ApplicationSet; then waits until the
# five Applications are Synced and Healthy on r1. Idempotent: what exists is kept (the
# repository is seeded only when empty). Never starts or restarts the profile. Restores
# the kube context.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=lib.sh
. "${HERE}/lib.sh"

require_machine "$TR_ROOT"
trap cleanup EXIT
started=$SECONDS

step "profile ${PROFILE} running; Argo CD of the bootstrap at its pin (design point 1)"
mk status >/dev/null 2>&1 || setup_fail "minikube profile ${PROFILE} is not running: run task ref:gitops-bootstrap"
argocd_at_pin
grep -q "${GIT_SERVER_IMAGE#localhost/}" <<<"$(mk image ls 2>/dev/null)" \
  || setup_fail "image ${GIT_SERVER_IMAGE} is not in profile ${PROFILE}: run task ref:gitops-bootstrap"
echo "  ${GIT_SERVER_IMAGE} present in the profile"

step "memory: does the piece fit? (design point 5)"
memory_fits

step "namespaces, Git server, webhook receiver (${TR_IMAGE})"
kc apply -f "${HERE}/manifests/namespaces.yaml"
if ! secret_exists "$TR_NS" git-users; then
  printf 'releaser:%s\n' "$(gen_secret)" | kc -n "$TR_NS" create secret generic git-users --from-file=users=/dev/stdin >/dev/null
  echo "  created ${TR_NS}/git-users (password generated for the run, never printed)"
fi
sed "s|__GIT_SERVER_IMAGE__|${GIT_SERVER_IMAGE}|" "${HERE}/manifests/git-server.yaml" | kc apply -f -
sed "s|__TR_IMAGE__|${TR_IMAGE}|" "${HERE}/manifests/receiver.yaml" | kc apply -f -
kc -n "$TR_NS" rollout status deployment/git --timeout=300s
kc -n "$TR_NS" rollout status deployment/receiver --timeout=300s
guard_pods

step "release repository: chart, tenant files, release r1 for every tenant"
repo_open
if tr_git rev-parse --verify --quiet HEAD >/dev/null; then
  echo "  repository has $(tr_git rev-parse --short HEAD); kept"
else
  cp -R "${HERE}/repo/chart" "${HERE}/repo/tenants" "${HERE}/repo/releases" "${REPO}/"
  sed -i.bak "s|__TR_IMAGE__|${TR_IMAGE}|" "${REPO}/chart/values.yaml" && rm -f "${REPO}/chart/values.yaml.bak"
  push "release r1 for every tenant"
fi

step "Argo CD: notification entries tr-*, AppProject tenant-releases, ApplicationSet tenant-releases"
kc -n argocd patch configmap argocd-notifications-cm --type merge --patch-file "${HERE}/manifests/notifications.yaml" >/dev/null
echo "  argocd-notifications-cm: $(kc -n argocd get configmap argocd-notifications-cm -o json | jq -r '.data | keys | join(", ")')"
kc apply -f "${HERE}/manifests/appproject.yaml"
kc apply -f "${HERE}/manifests/applicationset.yaml"

step "the five Applications Synced and Healthy on r1"
head0="$(tr_git rev-parse HEAD)"
for t in $TR_TENANTS; do
  until_true 600 "${t} deployed at ${head0:0:7}" deployed "$t" "$head0" \
    || setup_fail "Application ${t} not deployed at ${head0:0:7}: $(app_line "$t" 2>/dev/null || echo absent)"
  echo "  $(app_line "$t"); Deployment on $(release_of "$t"); Job migrate-r1 $(job_state "$t" r1)"
done
guard_pods
record_memory "after up.sh"
echo
echo "tenant-releases up in $((SECONDS - started)) s"
