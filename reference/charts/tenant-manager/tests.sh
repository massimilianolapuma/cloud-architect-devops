#!/usr/bin/env bash
# Behaviour assertions of the tenant-manager chart, run by reference/charts/check.sh.
#   tests.sh <tmpdir>
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
TMP="${1:?usage: tests.sh <tmpdir>}"
OUT="${TMP}/tenant-manager-tests.yaml"
fails=0

helm template tenant-manager "$HERE" -n control-plane -f "${HERE}/examples/proof.yaml" > "$OUT"

q() { yq -r "$1" "$OUT" | grep -v '^---$' | sed '/^$/d' || true; }
expect() {
  if [ "$2" = "$3" ]; then echo "  ok   $1"; else echo "  FAIL $1: expected '$3', got '$2'"; fails=$((fails + 1)); fi
}
dep='select(.kind == "Deployment" and .metadata.name == "tenant-manager")'
env() { q "${dep} | .spec.template.spec.containers[0].env[] | select(.name == \"$1\") | (.value // (.valueFrom.secretKeyRef.name + \"/\" + .valueFrom.secretKeyRef.key))"; }

expect "one replica" "$(q "${dep} | .spec.replicas")" "1"
expect "deployment in control-plane" "$(q "${dep} | .metadata.namespace")" "control-plane"
expect "image built in the cluster, never pulled" "$(q "${dep} | .spec.template.spec.containers[0].imagePullPolicy")" "Never"
expect "runs as non-root" "$(q "${dep} | .spec.template.spec.securityContext.runAsNonRoot")" "true"
# Absolute name with a trailing dot: relative names time out in pods (reference/testbed/RESULTS.md).
expect "registry host is an absolute name" "$(env REGISTRY_HOST)" "registry-rw.control-plane.svc.cluster.local."
expect "registry password from the CloudNativePG app Secret" "$(env REGISTRY_PASSWORD)" "registry-app/password"
expect "registry connection string assembled from variables" "$(env ConnectionStrings__Registry)" 'Host=$(REGISTRY_HOST);Username=$(REGISTRY_USER);Password=$(REGISTRY_PASSWORD);Database=$(REGISTRY_DB);Timeout=10'
expect "schema applied at start" "$(env Registry__ApplySchema)" "true"
expect "token key from a Secret" "$(env Auth__SigningKey)" "tenant-manager-auth/signing-key"
expect "grace period 0 in the proof" "$(env Offboarding__GraceDays)" "0"
expect "GitOps remote from a Secret" "$(env GitOps__Remote)" "tenant-manager-git/remote"
expect "GitOps signing key fingerprint from a Secret" "$(env GitOps__SigningKey)" "tenant-manager-gpg/fingerprint"
expect "GnuPG home on an emptyDir" "$(env GitOps__GnupgHome)" "/gnupg"
expect "standard placement" "$(env Placement__StandardCluster)" "cad"
expect "private key imported by an init container" "$(q "${dep} | .spec.template.spec.initContainers[0].name")" "import-signing-key"
expect "Role in the Argo CD namespace" "$(q 'select(.kind == "Role" and .metadata.name == "tenant-manager-read-applications") | .metadata.namespace')" "argocd"
expect "Role reads Applications only" "$(q 'select(.kind == "Role" and .metadata.name == "tenant-manager-read-applications") | .rules[] | (.apiGroups | join(",")) + " " + (.resources | join(",")) + " " + (.verbs | join(","))')" "argoproj.io applications get,list,watch"
expect "RoleBinding to the service account" "$(q 'select(.kind == "RoleBinding" and .metadata.name == "tenant-manager-read-applications") | .subjects[0].namespace + "/" + .subjects[0].name')" "control-plane/tenant-manager"
expect "observer enabled" "$(env Observer__Enabled)" "true"
expect "failed deadline 30 minutes (D7, CP-D18)" "$(env Observer__FailedAfterMinutes)" "30"
expect "reconciler period" "$(env Reconciler__PeriodSeconds)" "150"
expect "reconciler confirmations" "$(env Reconciler__Confirmations)" "2"
expect "Role in provisioning lists Jobs only" "$(q 'select(.kind == "Role" and .metadata.name == "tenant-manager-read-jobs") | .metadata.namespace + " " + (.rules[] | (.apiGroups | join(",")) + " " + (.resources | join(",")) + " " + (.verbs | join(",")))')" "provisioning batch jobs list"
expect "ClusterRole reads namespaces and lists volumes" "$(q 'select(.kind == "ClusterRole" and .metadata.name == "tenant-manager-observe") | [.rules[] | (.resources | join(",")) + ":" + (.verbs | join(","))] | join(" ")')" "namespaces:get persistentvolumes:list"
expect "ClusterRoleBinding to the service account" "$(q 'select(.kind == "ClusterRoleBinding" and .metadata.name == "tenant-manager-observe") | .subjects[0].namespace + "/" + .subjects[0].name')" "control-plane/tenant-manager"
expect "no write verb anywhere" "$(q 'select(.kind == "Role" or .kind == "ClusterRole") | .rules[].verbs[]' | grep -vE '^(get|list|watch)$' || true)" ""
expect "no Secret rendered by the chart" "$(q 'select(.kind == "Secret") | .metadata.name')" ""

if [ "$fails" -ne 0 ]; then
  echo "tenant-manager chart: ${fails} assertion(s) failed" >&2
  exit 1
fi
echo "tenant-manager chart: all assertions passed"
