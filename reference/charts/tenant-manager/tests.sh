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
expect "placement: the name of the cluster in Argo CD" "$(env Placement__StandardCluster) $(env Placement__PremiumCluster)" "in-cluster in-cluster"
expect "private key imported by an init container" "$(q "${dep} | .spec.template.spec.initContainers[0].name")" "import-signing-key"
expect "Role in the Argo CD namespace" "$(q 'select(.kind == "Role" and .metadata.name == "tenant-manager-read-applications") | .metadata.namespace')" "argocd"
rules() { q "select(.kind == \"Role\" and .metadata.name == \"$1\") | .rules[] | (.apiGroups | join(\",\")) + \" \" + (.resources | join(\",\")) + \" \" + ((.resourceNames // []) | join(\",\")) + \" \" + (.verbs | join(\",\"))" | tr -s ' ' | tr '\n' ';'; }
expect "Role reads Applications and the one project whose sync windows matter" "$(rules tenant-manager-read-applications)" "argoproj.io applications get,list,watch;argoproj.io appprojects tenants get;"
expect "Role that starts a sync: patch on Applications, nothing else" "$(rules tenant-manager-start-sync)" "argoproj.io applications patch;"
expect "RoleBinding of the sync to the service account" "$(q 'select(.kind == "RoleBinding" and .metadata.name == "tenant-manager-start-sync") | .subjects[0].namespace + "/" + .subjects[0].name + " " + .roleRef.name')" "control-plane/tenant-manager tenant-manager-start-sync"
# The policy that narrows it (what each expression admits and refuses: B12 of the bootstrap, on the cluster).
vap='select(.kind == "ValidatingAdmissionPolicy" and .metadata.name == "tenant-manager-start-sync")'
expect "admission policy: fails closed, on updates of Applications by the service" "$(q "${vap} | .spec.failurePolicy + \" \" + (.spec.matchConstraints.resourceRules[0].operations | join(\",\")) + \" \" + .spec.matchConditions[0].expression")" \
  "Fail UPDATE request.userInfo.username == 'system:serviceaccount:control-plane:tenant-manager'"
expect "admission policy: bound, and denies" "$(q 'select(.kind == "ValidatingAdmissionPolicyBinding") | .spec.policyName + " " + (.spec.validationActions | join(","))')" "tenant-manager-start-sync Deny"
expect "RoleBinding to the service account" "$(q 'select(.kind == "RoleBinding" and .metadata.name == "tenant-manager-read-applications") | .subjects[0].namespace + "/" + .subjects[0].name')" "control-plane/tenant-manager"
expect "observer enabled" "$(env Observer__Enabled)" "true"
expect "failed deadline 30 minutes (D7, CP-D18)" "$(env Observer__FailedAfterMinutes)" "30"
expect "reconciler period" "$(env Reconciler__PeriodSeconds)" "150"
expect "reconciler confirmations" "$(env Reconciler__Confirmations)" "2"
expect "Role in provisioning lists Jobs, and Pods for the result of a move's Job" "$(q 'select(.kind == "Role" and .metadata.name == "tenant-manager-read-jobs") | .metadata.namespace') $(rules tenant-manager-read-jobs)" "provisioning batch jobs list; pods list;"
expect "ClusterRole reads namespaces and lists volumes" "$(q 'select(.kind == "ClusterRole" and .metadata.name == "tenant-manager-observe") | [.rules[] | (.resources | join(",")) + ":" + (.verbs | join(","))] | join(" ")')" "namespaces:get persistentvolumes:list"
expect "ClusterRoleBinding to the service account" "$(q 'select(.kind == "ClusterRoleBinding" and .metadata.name == "tenant-manager-observe") | .subjects[0].namespace + "/" + .subjects[0].name')" "control-plane/tenant-manager"
expect "one write verb in all" "$(q 'select(.kind == "Role" or .kind == "ClusterRole") | .rules[].verbs[]' | grep -vE '^(get|list|watch)$' || true)" "patch"
expect "project whose windows are read" "$(env Observer__Project)" "tenants"
expect "one Application per tenant unless a project of the products is given" "$(q "${dep} | .spec.template.spec.containers[0].env[] | select(.name == \"Observer__ProductsProject\") | \"[\" + .value + \"]\"")" "[]"
expect "late after 30 minutes: a deletion, and a purge that waits for Pods" "$(env Observer__DeletionLateMinutes) $(env Observer__PurgePodsLateMinutes)" "30 30"
expect "a move between hubs is reported after a day" "$(env Observer__MoveLateMinutes)" "1440"
expect "how late a comparison has to be before a tier change goes on" "$(env Observer__CloseSettleSeconds)" "240"
project_rule() { q "${vap} | .spec.validations[] | select(.message | test(\"in project\")) | .expression + \" | \" + .message"; }
expect "admission policy: one project" "$(project_rule)" "object.spec.project == 'tenants' | tenant-manager may start a sync in project tenants only"
expect "no right on Pods outside provisioning: the tenant chart gives it in each namespace" "$(q 'select(.kind == "Role" or .kind == "ClusterRole") | select(.rules[].resources[] == "pods") | .kind + "/" + .metadata.namespace')" "Role/provisioning"
helm template tenant-manager "$HERE" -n control-plane -f "${HERE}/examples/proof.yaml" --set argocd.productsProject=products,observer.closeSettleSeconds=60,observer.deletionLateMinutes=5,observer.purgePodsLateMinutes=6 > "$OUT"
expect "two Applications: the service knows the second project, and the limits that were given" "$(env Observer__ProductsProject) $(env Observer__CloseSettleSeconds) $(env Observer__DeletionLateMinutes) $(env Observer__PurgePodsLateMinutes)" "products 60 5 6"
expect "two Applications: the Role reads both projects, by name" "$(rules tenant-manager-read-applications)" "argoproj.io applications get,list,watch;argoproj.io appprojects tenants,products get;"
expect "two Applications: a sync is started in these two projects and in no other" "$(project_rule)" "object.spec.project in ['tenants', 'products'] | tenant-manager may start a sync in projects tenants and products only"
expect "two Applications: a list of logins is taken only if a value says so" "$(env Logins__Enabled)" "false"
expect "two Applications: still one write verb in all" "$(q 'select(.kind == "Role" or .kind == "ClusterRole") | .rules[].verbs[]' | grep -vE '^(get|list|watch)$' || true)" "patch"
helm template tenant-manager "$HERE" -n control-plane -f "${HERE}/examples/proof.yaml" > "$OUT"
expect "one Application: no list of logins, and the service is told so" "$(env Logins__Enabled)" "false"
logins_with() { helm template tenant-manager "$HERE" -n control-plane -f "${HERE}/examples/proof.yaml" --set "$1" > "$OUT" 2>&1 && env Logins__Enabled || grep -o 'logins.enabled needs argocd.productsProject' "$OUT" | head -n 1; }
expect "logins of releases, turned on beside two Applications" "$(logins_with logins.enabled=true,argocd.productsProject=products)" "true"
expect "logins of releases with one Application: refused before anything is changed" "$(logins_with logins.enabled=true)" "logins.enabled needs argocd.productsProject"
helm template tenant-manager "$HERE" -n control-plane -f "${HERE}/examples/proof.yaml" > "$OUT"
expect "no placeholder is known unless it is given" "$(env Observer__PlaceholderChart)" ""
expect "a ready tenant without a product is reported after 30 minutes" "$(env Observer__PlaceholderAfterMinutes)" "30"
expect "no value for the rows of an old registry unless it is given" "$(q "${dep} | .spec.template.spec.containers[0].env[].name" | grep -c Registry__Migration || true)" "0"
helm template tenant-manager "$HERE" -n control-plane -f "${HERE}/examples/proof.yaml" --set observer.placeholderChart=sha256:aa \
  --set registry.migration.env=prod,registry.migration.standardCluster=pool-a,registry.migration.premiumCluster='premium-\{id\}' > "$OUT"
expect "placeholder and migration values reach the service" "$(env Observer__PlaceholderChart) $(env Registry__Migration__Env) $(env Registry__Migration__StandardCluster) $(env Registry__Migration__PremiumCluster)" "sha256:aa prod pool-a premium-{id}"
helm template tenant-manager "$HERE" -n control-plane -f "${HERE}/examples/proof.yaml" --set recovery.enabled=true,recovery.contact=on-call > "$OUT"
expect "recovery mode and its contact, when asked" "$(env Recovery__Enabled) $(env Recovery__Contact)" "true on-call"
if helm template tenant-manager "$HERE" -n control-plane -f "${HERE}/examples/proof.yaml" --set recovery.enabled=true > "$OUT" 2>&1; then got=rendered; else got=refused; fi
expect "recovery mode without a contact" "$got" "refused"
helm template tenant-manager "$HERE" -n control-plane -f "${HERE}/examples/proof.yaml" > "$OUT"
expect "no recovery mode unless it is asked for" "$(q "${dep} | .spec.template.spec.containers[0].env[].name" | grep -c Recovery__ || true)" "0"
expect "no moves between hubs unless a hub has a name" "$(q "${dep} | .spec.template.spec.containers[0].env[].name" | grep -c Moves__ || true) $(q "${dep} | .spec.template.spec.initContainers | length") $(q "${dep} | .spec.template.spec.volumes[] | select(.name == \"peers\")")" "0 1 "
F="$(printf 'A%.0s' $(seq 40))"; E="$(printf 'B%.0s' $(seq 40))"
moves="moves.hub=site-a,moves.onboardsFirst=site-a,moves.peer.name=site-b,moves.peer.fingerprint=${F},moves.emergencyKey=${E},moves.keysConfigMap=move-keys,moves.storeSecret=move-store"
helm template tenant-manager "$HERE" -n control-plane -f "${HERE}/examples/proof.yaml" --set "$moves" > "$OUT"
expect "moves: this hub, its peer, both keys, its own record store" "$(for v in Hub OnboardsFirst Peers__0__Name Peers__0__Fingerprint EmergencyKey StoreRemote StoreWorkDir; do env "Moves__${v}"; done | tr '\n' ' ')" "site-a site-a site-b ${F} ${E} move-store/remote /work/records "
expect "moves: only public keys, by name, from a ConfigMap" "$(q "${dep} | .spec.template.spec.initContainers[1] | .name + \" \" + (.command | join(\" \"))") $(q "${dep} | .spec.template.spec.volumes[] | select(.name == \"peers\") | .configMap.name")" "import-keys-of-moves gpg --batch --quiet --import /peers/peer.asc /peers/emergency.asc move-keys"
for part in moves.onboardsFirst moves.peer.name moves.peer.fingerprint moves.emergencyKey moves.keysConfigMap moves.storeSecret; do
  if helm template tenant-manager "$HERE" -n control-plane -f "${HERE}/examples/proof.yaml" --set "$moves" --set "${part}=" >/dev/null 2>&1; then got=rendered; else got=refused; fi
  expect "moves without ${part}" "$got" "refused"
done
helm template tenant-manager "$HERE" -n control-plane -f "${HERE}/examples/proof.yaml" > "$OUT"
expect "no Secret rendered by the chart" "$(q 'select(.kind == "Secret") | .metadata.name')" ""

if [ "$fails" -ne 0 ]; then
  echo "tenant-manager chart: ${fails} assertion(s) failed" >&2
  exit 1
fi
echo "tenant-manager chart: all assertions passed"
