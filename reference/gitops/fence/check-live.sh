# shellcheck shell=bash
# B20, for reference/gitops/bootstrap/check.sh: the fence at the cluster. Sourced there, after B19:
#   . "${ROOT}/reference/gitops/fence/check-live.sh"
# It uses kc, pf_start, fail, pass, step, expect_eq, wait_for and ROOT of that script. NOT RUN YET (2026-12-25).
#
# It asks as Argo CD's controller, with --dry-run=server, which runs admission and writes nothing. What only
# the cluster can show: that the API server takes the policy, that the binding and its ConfigMap work, the
# fields that a CRD or a webhook adds, and that Argo CD's own objects pass.
step "B20 the fence: a tenant's Application writes the tenant chart's objects of its own tenant, and nothing else"
argo="system:serviceaccount:argocd:argocd-application-controller"
expect_eq "$(kc -n argocd get statefulset argocd-application-controller -o jsonpath='{.spec.template.spec.serviceAccountName}')" "${argo##*:}" "account of the application controller"
expect_eq "$(kc -n argocd get configmap argocd-cm -o json | jq -r '.data["application.resourceTrackingMethod"] // "none"')" "annotation" "tracking method, pinned"
expect_eq "$(kc -n argocd get configmap argocd-cm -o json | jq -r '.data["application.sync.impersonation.enabled"] // "false"')" "false" "impersonation, under which the controller has other names"
expect_eq "$(kc get validatingadmissionpolicy tenant-fence -o json | jq -c '.status.typeChecking.expressionWarnings // []')" "[]" "warnings of the policy"
expect_eq "$(kc get validatingadmissionpolicy tenant-fence-delete -o json | jq -c '.status.typeChecking.expressionWarnings // []')" "[]" "warnings of the policy on deletions"
for set in tenants-nonprod tenants-prod rehearsals; do
  expect_eq "$(kc -n argocd get applicationset "$set" -o json | jq '.spec.template.spec.syncPolicy.syncOptions | index("FailOnSharedResource=true") != null')" "true" "FailOnSharedResource in ${set}"
done
class="$(kc -n argocd get configmap tenant-fence -o jsonpath='{.data.moveStorageClass}')"
expect_eq "$(kc get storageclass "$class" -o jsonpath='{.reclaimPolicy}')" "Delete" "reclaim policy of ${class}: the files of a move go with their claim"
expect_eq "$(kc -n argocd get configmap tenant-fence -o jsonpath='{.data.proofs}')" "" "Applications that pass without a look"

fence_tmp="$(mktemp -d)"
fence_file() { printf 'id: "fenceprobe"\nenv: "test"\ngeneration: 1\ntier: "%s"\nclass: "customer"\ncluster: "in-cluster"\nring: "standard"\nlifecycle: "active"\n' "$1"; }
# The chart as the platform repository has it for this cluster, as JSON objects with Argo CD's tracking id.
fence_file standard > "${fence_tmp}/standard.yaml"; fence_file premium > "${fence_tmp}/premium.yaml"
pf_start gitops svc/git 8080
git clone --quiet "http://127.0.0.1:${PF_PORT}/git/platform.git" "${fence_tmp}/platform"
fence_objects() { # fence_objects <tier>
  helm template t "${fence_tmp}/platform/charts/tenant" -f "${fence_tmp}/$1.yaml" -f "${fence_tmp}/platform/charts/tenant/values.yaml" \
    -f "${fence_tmp}/platform/charts/tenant/values-cluster.yaml" --set-string expectedId=fenceprobe,expectedCluster=in-cluster \
    | yq -o=json -I=0 '.' | jq -c 'select(.kind != null) | (.apiVersion | if contains("/") then split("/")[0] else "" end) as $g
      | .metadata.annotations["argocd.argoproj.io/tracking-id"] = "tenant-fenceprobe:\($g)/\(.kind):\(.metadata.namespace // "tenant-fenceprobe")/\(.metadata.name)"'
}
as_argo() { kc create --as "$argo" --dry-run=server -f - 2>&1; }
# The namespace is only tried, so an object in it is answered "not found" after admission of its kind: the
# objects of data and provisioning are the ones that this asks about.
fence_object() { fence_objects "$1" | jq -c --arg k "$2" --arg n "$3" 'select(.kind == $k and (.metadata.namespace == "data" or .metadata.namespace == "provisioning" or .kind == "Namespace") and (.metadata.name | startswith($n)))' | head -n 1; }
admitted() { local out; out="$(as_argo <<<"$2")" || fail "the fence refuses ${1}: ${out}"; echo "  admitted: ${1}"; }
refused_object() { # refused_object <what> <object> <jq change>
  local out
  if out="$(jq -c "$3" <<<"$2" | as_argo)"; then fail "the fence admits ${1}"; fi
  case "$out" in *tenant-fence:*) echo "  refused: ${1}" ;; *) fail "${1} was refused for another reason: ${out}" ;; esac
}
job="$(fence_object standard Job provision-)"; role="$(fence_object standard Role provision-)"
login="$(fence_object standard DatabaseRole tenant-)"; database="$(fence_object standard Database tenant-)"
# A policy takes a moment to be in force after its installation.
fence_on() { ! jq -c 'del(.metadata.annotations)' <<<"$job" | as_argo >/dev/null; }
wait_for 60 "the fence" fence_on || fail "the fence is not in force"

for tier in standard premium; do while read -r object; do
  admitted "${tier}: $(jq -r '.kind + " " + .metadata.name' <<<"$object")" "$object"
done < <(fence_objects "$tier" | jq -c 'select(.metadata.namespace == "data" or .metadata.namespace == "provisioning" or .kind == "Namespace")'); done
c='.spec.template.spec.containers[0]'
refused_object "a Job with a foreign OpenBao" "$job" "${c}.args |= map(if startswith(\"http\") then \"http://evil.example:8200\" else . end)"
refused_object "a Job for another tenant" "$job" "${c}.args |= map(if . == \"fenceprobe\" then \"fenceprobe-two\" else . end)"
refused_object "a Job with an environment variable" "$job" "${c}.env = [{name: \"X\", value: \"y\"}]"
refused_object "a Job with a second container" "$job" ".spec.template.spec.containers += [${c} + {name: \"two\"}]"
refused_object "a Job with another address for a name" "$job" '.spec.template.spec.hostAliases = [{ip: "192.0.2.1", hostnames: ["openbao.openbao.svc.cluster.local."]}]'
refused_object "a Role that opens another Secret" "$role" '.rules[0].resourceNames = ["shared-ca"]'
refused_object "a login that is superuser" "$login" '.spec.superuser = true'
refused_object "a copy of another database" "$database" '.spec.template = "tenant_other"'
refused_object "a server of all tenants by the name of a premium one" "$login" '{apiVersion: "postgresql.cnpg.io/v1", kind: "Cluster", metadata: {name: "shared", namespace: "data", annotations: {"argocd.argoproj.io/tracking-id": "tenant-fenceprobe:postgresql.cnpg.io/Cluster:data/shared"}}, spec: {instances: 1, storage: {size: "1Gi"}}}'
refused_object "a sync option" "$role" '.metadata.annotations["argocd.argoproj.io/sync-options"] = "Replace=true,Force=true"'
refused_object "a database with an extension" "$database" '.spec.extensions = [{name: "dblink"}]'
refused_object "an object of a tenant whose id begins the same" "$login" '.metadata.annotations["argocd.argoproj.io/tracking-id"] |= sub("^tenant-fenceprobe:"; "tenant-fence:")'
refused_object "an object without a tracking id" "$job" 'del(.metadata.annotations)'
refused_object "a Secret in kube-system" "$job" '{apiVersion: "v1", kind: "Secret", metadata: {name: "x", namespace: "kube-system", annotations: {"argocd.argoproj.io/tracking-id": "tenant-fenceprobe:/Secret:kube-system/x"}}}'

# Deletions: nothing without a tracking id, nothing marked as data.
for object in "clusters.postgresql.cnpg.io shared data" "serviceaccounts provisioner provisioning"; do
  read -r kind name ns <<<"$object"
  if out="$(kc -n "$ns" delete "$kind" "$name" --as "$argo" --dry-run=server 2>&1)"; then fail "Argo CD may delete ${object}"; fi
  case "$out" in *tenant-fence:*) echo "  refused: the deletion of ${object}" ;; *) fail "the deletion of ${object} was refused for another reason: ${out}" ;; esac
done

# What is there already, written by Argo CD, with everything that the API server and webhooks added.
living=0
for kind in jobs.batch pods persistentvolumeclaims serviceaccounts roles.rbac.authorization.k8s.io rolebindings.rbac.authorization.k8s.io databases.postgresql.cnpg.io databaseroles.postgresql.cnpg.io \
  clusters.postgresql.cnpg.io externalsecrets.external-secrets.io secretstores.external-secrets.io passwords.generators.external-secrets.io networkpolicies.networking.k8s.io namespaces; do
  while read -r object; do
    out="$(kc replace --as "$argo" --dry-run=server -f - <<<"$object" 2>&1)" || case "$out" in *tenant-fence:*) fail "the fence refuses a living object: ${out}" ;; *) echo "  not asked ($(head -c 160 <<<"$out"))" ;; esac
    living=$((living + 1))
  done < <(kc get "$kind" -A -o json | jq -c '.items[] | select((.metadata.annotations["argocd.argoproj.io/tracking-id"] // "") | startswith("tenant-"))')
done
rm -rf "$fence_tmp"
pass "the policy is in force; the tenant chart's objects pass, new and living (${living}); fourteen others and two deletions are refused by the fence itself"
