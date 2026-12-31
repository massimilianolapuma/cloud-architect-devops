# shellcheck shell=bash
# B20 to B24 of reference/gitops/bootstrap/check.sh, which sources this file after B19: the fence at the cluster, and
# what a move to another hub asks of the bootstrap, and (B24) the account of a product. It uses kc, pf_start, fail, pass, step, expect_eq, wait_for,
# setup_fail, secret_field, login, cap_of, refused_login, GIT_SERVER_IMAGE and ROOT of that script. Results: reference/gitops/bootstrap/RESULTS.md.
#
# It asks as Argo CD's controller, with --dry-run=server, which runs admission and writes nothing. What only
# the cluster can show: that the API server takes the policy, that the binding and its ConfigMap work, the
# fields that a CRD or a webhook adds, and that Argo CD's own objects pass.
step "B20 the fence: a tenant's Application writes the tenant chart's objects of its own tenant, and nothing else"
argo="system:serviceaccount:argocd:argocd-application-controller"
expect_eq "$(kc -n argocd get statefulset argocd-application-controller -o jsonpath='{.spec.template.spec.serviceAccountName}')" "${argo##*:}" "account of the application controller"
expect_eq "$(kc -n argocd get configmap argocd-cm -o json | jq -r '.data["application.resourceTrackingMethod"] // "none"')" "annotation" "tracking method, pinned"
expect_eq "$(kc -n argocd get configmap argocd-cm -o json | jq -r '.data["application.sync.impersonation.enabled"] // "false"')" "true" "impersonation: the platform's Applications name the controller's own account, the products another one"
expect_eq "$(kc get validatingadmissionpolicy tenant-fence -o json | jq -c '.status.typeChecking.expressionWarnings // []')" "[]" "warnings of the policy"
expect_eq "$(kc get validatingadmissionpolicy tenant-fence-delete -o json | jq -c '.status.typeChecking.expressionWarnings // []')" "[]" "warnings of the policy on deletions"
expect_eq "$(kc -n argocd get appproject tenants -o json | jq -r '[.spec.destinationServiceAccounts[].defaultServiceAccount] | join(",")')" "argocd:${argo##*:}" "whom Argo CD writes the platform's part as: the account that this fence looks at"
expect_eq "$(kc get validatingadmissionpolicy product-fence -o json | jq -c '.status.typeChecking.expressionWarnings // []')" "[]" "warnings of the policy on products"
for set in tenants-nonprod tenants-prod products-nonprod products-prod rehearsals; do
  expect_eq "$(kc -n argocd get applicationset "$set" -o json | jq '.spec.template.spec.syncPolicy.syncOptions | index("FailOnSharedResource=true") != null')" "true" "FailOnSharedResource in ${set}"
done
class="$(kc -n argocd get configmap tenant-fence -o jsonpath='{.data.moveStorageClass}')"
expect_eq "$(kc get storageclass "$class" -o jsonpath='{.reclaimPolicy}')" "Delete" "reclaim policy of ${class}: the files of a move go with their claim"
expect_eq "$(kc -n argocd get configmap tenant-fence -o jsonpath='{.data.proofs}')" "" "Applications that pass without a look"

fence_tmp="$(mktemp -d)"
fence_file() { printf 'id: "fenceprobe"\nenv: "test"\ngeneration: 1\ntier: "%s"\nclass: "customer"\ncluster: "in-cluster"\nring: "standard"\nlifecycle: "active"\n' "$1"; }
# The chart as the platform repository has it for this cluster, as JSON objects with Argo CD's tracking id.
fence_file standard > "${fence_tmp}/standard.yaml"; fence_file premium > "${fence_tmp}/premium.yaml"
# A tenant with the logins of its releases (ADR 0014): one stays, one leaves, and the owner has left.
{ fence_file standard; printf 'logins: ["1.8"]\nloginsLeave: ["1.7", "owner"]\nloginsRequest: "5f0c9a3e"\n'; } > "${fence_tmp}/logins.yaml"
pf_start gitops svc/git 8080
git clone --quiet "http://127.0.0.1:${PF_PORT}/git/platform.git" "${fence_tmp}/platform"
fence_objects() { # fence_objects <standard|premium|logins>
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

for tier in standard premium logins; do while read -r object; do
  admitted "${tier}: $(jq -r '.kind + " " + .metadata.name' <<<"$object")" "$object"
done < <(fence_objects "$tier" | jq -c 'select(.metadata.namespace == "data" or .metadata.namespace == "provisioning" or .kind == "Namespace")'); done
c='.spec.template.spec.containers[0]'
refused_object "a Job with a foreign OpenBao" "$job" "${c}.args |= map(if startswith(\"http\") then \"https://evil.example:8200\" else . end)"
refused_object "a Job for another tenant" "$job" "${c}.args |= map(if . == \"fenceprobe\" then \"fenceprobe-two\" else . end)"
refused_object "a Job with an environment variable" "$job" "${c}.env = [{name: \"X\", value: \"y\"}]"
refused_object "a Job with a second container" "$job" ".spec.template.spec.containers += [${c} + {name: \"two\"}]"
refused_object "a Job with another address for a name" "$job" '.spec.template.spec.hostAliases = [{ip: "192.0.2.1", hostnames: ["openbao.openbao.svc.cluster.local"]}]'
refused_object "a Role that opens another Secret" "$role" '.rules[0].resourceNames = ["shared-ca"]'
refused_object "a login that is superuser" "$login" '.spec.superuser = true'
release="$(fence_object logins DatabaseRole tenant-fenceprobe--r-1-8)"; member="$(fence_object logins DatabaseRole tenant-)"; reader="$(fence_object logins Role provision-)"; told="$(fence_object logins Job provision-)"
expect_eq "$(jq -c .spec.inRoles <<<"$member")" '["tenant_fenceprobe__r_1_8","tenant_fenceprobe__r_1_7"]' "control: the owner is a member of its logins"
refused_object "a login of a release for another tenant" "$release" '.spec.name = "tenant_other__r_1_8"'
refused_object "an owner who is a member of another tenant's login" "$member" '.spec.inRoles += ["tenant_other__r_1_8"]'
refused_object "an owner who may end every session of the server" "$member" '.spec.inRoles += ["pg_signal_backend"]'
# What `kubectl auth reconcile` writes before Argo CD applies a Role: the old name, and each new one in a rule of its own.
merged="$(jq -c '.rules = [.rules[0] as $r | ("tenant-fenceprobe-db", $r.resourceNames[]) | $r + {resourceNames: [.]}]' <<<"$reader")"
admitted "a Role between two lists of logins" "$merged"
refused_object "the same with another tenant's Secret in it" "$merged" '.rules[1].resourceNames = ["tenant-other-db"]'
refused_object "the same with a rule for every Secret" "$merged" 'del(.rules[1].resourceNames)'
refused_object "a Role that opens another tenant's login" "$reader" '.rules[0].resourceNames += ["tenant-other--r-1-8-db"]'
refused_object "a Job with a list that is none" "$told" "${c}.args |= map(if . == \"1.8\" then \"1.8,postgres\" else . end)"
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
    # A product's objects are written by another account: B24 is about those.
    case "$(jq -r '.metadata.annotations["argocd.argoproj.io/tracking-id"] | split(":")[0]' <<<"$object")" in *--product) continue ;; esac
    out="$(kc replace --as "$argo" --dry-run=server -f - <<<"$object" 2>&1)" || case "$out" in *tenant-fence:*) fail "the fence refuses a living object: ${out}" ;; *) echo "  not asked ($(head -c 160 <<<"$out"))" ;; esac
    living=$((living + 1))
  done < <(kc get "$kind" -A -o json | jq -c '.items[] | select((.metadata.annotations["argocd.argoproj.io/tracking-id"] // "") | startswith("tenant-"))')
done
rm -rf "$fence_tmp"
pass "the policy is in force; the tenant chart's objects pass, new and living (${living}); nineteen others and two deletions are refused by the fence itself"

step "B21 the files of a move: a Pod with the label tenant.cad/network=none reaches nothing"
expect_eq "$(kc -n provisioning get networkpolicy no-network -o json | jq -c '[.spec.podSelector.matchLabels, (.spec.policyTypes | sort), .spec.ingress, .spec.egress]')" '[{"tenant.cad/network":"none"},["Egress","Ingress"],null,null]' "the policy no-network"
# The right to `exec` into such a Pod is made for one step of a move and one person (reference/provider-migration/hub.mjs).
left="$(kc -n provisioning get roles.rbac.authorization.k8s.io,rolebindings.rbac.authorization.k8s.io -l cad.piece=provider-migration -o json | jq -r '[.items[] | "\(.kind)/\(.metadata.name)"] | join(" ")')" || fail "the rights in provisioning cannot be read"
expect_eq "$left" "" "rights to the files of a move that a killed step has left: the next step of that move removes them (reference/provider-migration/RUNBOOK.md)"
address() { kc -n "$1" get service "$2" -o jsonpath='{.spec.clusterIP}'; }
bao_ip="$(address openbao openbao)"; db_ip="$(address data shared-rw)"; dns_ip="$(address kube-system kube-dns)"; api_ip="$(address default kubernetes)"
for ip in "$bao_ip" "$db_ip" "$dns_ip" "$api_ip"; do case "$ip" in *[0-9].[0-9]*) ;; *) setup_fail "a Service has no address: '${ip}'" ;; esac; done
api_node="$(kc -n argocd get configmap tenant-fence -o json | jq -r '(.data.apiServerCidr | rtrimstr("/32")) + " " + .data.apiServerPort')"
b21_down() { kc -n provisioning delete pod b21-open b21-closed --ignore-not-found --wait=false >/dev/null 2>&1 || true; }
trap 'b21_down; cleanup' EXIT
b21_pod() { # b21_pod <name> <labels as JSON>: one line, what this Pod reached
  jq -n --arg name "$1" --argjson labels "$2" --arg image "$GIT_SERVER_IMAGE" --arg bao "$bao_ip 8200" --arg db "$db_ip 5432" --arg dns "$dns_ip" --arg api "$api_ip 443" --arg node "$api_node" '{
    apiVersion: "v1", kind: "Pod", metadata: {name: $name, namespace: "provisioning", labels: $labels},
    spec: {restartPolicy: "Never", automountServiceAccountToken: false, securityContext: {runAsNonRoot: true, runAsUser: 1000, seccompProfile: {type: "RuntimeDefault"}},
      containers: [{name: "ask", image: $image, imagePullPolicy: "IfNotPresent",
        securityContext: {allowPrivilegeEscalation: false, readOnlyRootFilesystem: true, capabilities: {drop: ["ALL"]}},
        resources: {requests: {cpu: "10m", memory: "16Mi"}, limits: {cpu: "100m", memory: "32Mi"}},
        command: ["sh", "-c", "sleep 3; t() { w=$1; shift; if timeout 5 \"$@\" </dev/null >/dev/null 2>&1; then printf \"%s=yes \" $w; else printf \"%s=no \" $w; fi; }; t openbao nc -z -w 3 \($bao); t database nc -z -w 3 \($db); t dns nslookup kubernetes.default.svc.cluster.local. \($dns); t api nc -z -w 3 \($api); t api-node nc -z -w 3 \($node)"]}]}}' \
    | kc create -f - >/dev/null || fail "the Pod $1 was not made"
  kc -n provisioning wait --for=jsonpath='{.status.phase}'=Succeeded "pod/$1" --timeout=120s >/dev/null || setup_fail "the Pod $1 did not end"
  kc -n provisioning logs "$1"
}
b21_down; kc -n provisioning wait --for=delete pod/b21-open pod/b21-closed --timeout=60s >/dev/null 2>&1 || true
expect_eq "$(b21_pod b21-open '{}')" "openbao=yes database=yes dns=yes api=yes api-node=yes " "control: the same Pod without the label"
expect_eq "$(b21_pod b21-closed '{"tenant.cad/network":"none"}')" "openbao=no database=no dns=no api=no api-node=no " "the Pod with the label"
b21_down; trap cleanup EXIT
pass "OpenBao, the shared server, DNS and the API server (by its Service and by its own address) are out of reach with the label, and within reach without it; no right to the files of a move is left"

step "B22 the CA of the shared server is in provisioning, without its key"
expect_eq "$(kc -n provisioning get secret shared-ca-cert -o json | jq -c '.data | keys')" '["ca.crt"]' "keys of provisioning/shared-ca-cert"
[ -n "$(secret_field data shared-ca 'ca\.crt')" ] || fail "data/shared-ca has no certificate"
expect_eq "$(secret_field provisioning shared-ca-cert 'ca\.crt')" "$(secret_field data shared-ca 'ca\.crt')" "the certificate"
b22_may() { kc auth can-i get "secret/$1" -n data --as "system:serviceaccount:provisioning:$2" 2>/dev/null || true; }
expect_eq "$(b22_may shared-ca-public shared-ca-reader) $(b22_may shared-ca shared-ca-reader) $(b22_may shared-ca provisioner)" "yes no no" "who in provisioning reads the copy, and the Secret with the key"
pass "the provisioning Jobs have the certificate that the shared server's CA has now; nobody in provisioning reads its key"

step "B23 OpenBao: a run of a move has the right of its own tenant"
b23_down() { kc -n provisioning delete serviceaccount tenant-bprobe tenant-bprobe-move --ignore-not-found >/dev/null 2>&1 || true; kc delete namespace tenant-bprobe --ignore-not-found --wait=false >/dev/null 2>&1 || true; }
trap 'b23_down; cleanup' EXIT
for a in tenant-bprobe tenant-bprobe-move; do kc -n provisioning create serviceaccount "$a" >/dev/null; done
kc create namespace tenant-bprobe >/dev/null; kc -n tenant-bprobe create serviceaccount tenant-bprobe >/dev/null
for me in tenant-bprobe tenant-bprobe-move; do
  if [ "$me" = tenant-bprobe ]; then other=tenant-bprobe-move; else other=tenant-bprobe; fi
  t="$(login provisioning "$me" tenant-move)"; [ -n "$t" ] && [ "$t" != null ] || fail "${me} cannot sign in"
  for x in "transit/decrypt/@ update" "transit/encrypt/@ update" "transit/keys/@--move-1 create,read,update" "transit/decrypt/@--move-1 update" "secret/data/moves/@ read,update"; do
    read -r path rights <<<"$x"
    expect_eq "$(cap_of "$t" "${path/@/$me}")" "$rights" "${me} on ${path/@/$me}"
    expect_eq "$(cap_of "$t" "${path/@/$other}")" "deny" "${me} on ${path/@/$other}"
  done
  for path in "transit/keys/${me}" "secret/metadata/moves/${me}" "secret/data/tenants/${me}/db" secret/data/platform/tenant-manager-gpg sys/policies/acl/tenant-move; do expect_eq "$(cap_of "$t" "$path")" "deny" "${me} on ${path}"; done
done
unset t
expect_eq "$(refused_login provisioning tenant-bprobe tenant-move)" "200" "control: the sign-in of a run"
expect_eq "$(refused_login tenant-bprobe tenant-bprobe tenant-move)" "403" "an account of that name in the tenant's own namespace"
expect_eq "$(refused_login provisioning provisioner tenant-move) $(refused_login provisioning shared-ca-reader tenant-move)" "403 403" "the platform's own accounts"
b23_down; trap cleanup EXIT
pass "each of two tenants whose names begin alike has its own key, pair and entry, and nothing of the other's; no other account gets the role"

step "B24 the account of a product: its eight kinds in its tenant's namespace, and there not everything"
# A namespace as the tenant chart makes it, without a tenant. Everything is asked with --dry-run=server, which runs the
# rights and the admission policies and writes nothing.
b24_down() { kc delete namespace tenant-bprobe tenant-bprobe-two --ignore-not-found --wait=false >/dev/null 2>&1 || true; }
trap 'b24_down; cleanup' EXIT
b24_free() { [ -z "$(kc get namespace tenant-bprobe tenant-bprobe-two --ignore-not-found -o name)" ]; }
wait_for 180 "the namespace of B23 to go" b24_free || setup_fail "the namespace tenant-bprobe is still there"
for ns in tenant-bprobe tenant-bprobe-two; do
  kc create namespace "$ns" >/dev/null; kc -n "$ns" create serviceaccount product-deployer >/dev/null
  kc -n "$ns" create rolebinding product-deployer --clusterrole=tenant-product-deployer "--serviceaccount=${ns}:product-deployer" >/dev/null
done
kc -n tenant-bprobe create serviceaccount tenant-secrets >/dev/null
kc -n tenant-bprobe annotate serviceaccount tenant-secrets "argocd.argoproj.io/tracking-id=tenant-bprobe:/ServiceAccount:tenant-bprobe/tenant-secrets" >/dev/null
kc -n tenant-bprobe create rolebinding tenant-manager-pods --clusterrole=tenant-pods-reader --serviceaccount=control-plane:tenant-manager >/dev/null
deployer="system:serviceaccount:tenant-bprobe:product-deployer"
b24_may() { kc auth can-i "$1" "$2" -n "$3" --as "$deployer" 2>/dev/null || true; }
for kind in configmaps services serviceaccounts deployments.apps jobs.batch cronjobs.batch horizontalpodautoscalers.autoscaling poddisruptionbudgets.policy; do
  for verb in get create update patch delete; do expect_eq "$(b24_may "$verb" "$kind" tenant-bprobe)" "yes" "product-deployer: ${verb} ${kind}"; done
  for ns in tenant-bprobe-two data provisioning argocd; do expect_eq "$(b24_may create "$kind" "$ns")" "no" "product-deployer: create ${kind} in ${ns}"; done
done
for kind in secrets pods networkpolicies.networking.k8s.io roles.rbac.authorization.k8s.io rolebindings.rbac.authorization.k8s.io resourcequotas limitranges persistentvolumeclaims externalsecrets.external-secrets.io clusters.postgresql.cnpg.io; do
  expect_eq "$(b24_may create "$kind" tenant-bprobe) $(b24_may delete "$kind" tenant-bprobe) $(b24_may get "$kind" tenant-bprobe)" "no no no" "product-deployer: create, delete, get ${kind}"
done
service_may() { kc auth can-i "$1" pods -n "$2" --as system:serviceaccount:control-plane:tenant-manager 2>/dev/null || true; }
expect_eq "$(service_may list tenant-bprobe) $(service_may list tenant-bprobe-two) $(service_may delete tenant-bprobe)" "yes no no" "tenant-manager: list Pods where the tenant chart binds it, elsewhere, delete them"

# The sample product, packaged and rendered as the release writer does it, with the mark that Argo CD writes.
product="${WORK}/product"; mkdir -p "$product"
node --input-type=module -e '
const [piece, out] = process.argv.slice(1);
const { packageProduct } = await import(`${piece}/charts/build.mjs`);
const { renderChart, objects } = await import(`${piece}/writer/chart.mjs`);
const { renderRelease } = await import(`${piece}/writer/format.mjs`);
const commit = "c".repeat(40), chart = `sha256:${"d".repeat(64)}`, id = "bprobe", env = "test", generation = 1;
const tgz = packageProduct({ version: "1.6.1", commit, imageDigest: `sha256:${"a".repeat(64)}`, out });
const rendered = renderChart(tgz, { tenantText: `id: "bprobe"\nenv: "test"\ngeneration: 1\ntier: "standard"\nclass: "customer"\ncluster: "in-cluster"\nring: "standard"\nlifecycle: "active"\n`,
  releaseText: renderRelease({ env, id, generation, release: { number: "1.6", build: "1.6.1", commit, chart, attempt: 1, config: { commit, values: {} } } }), expected: { expectedId: id, expectedEnv: env, expectedGeneration: "1", expectedChart: chart } });
for (const o of objects(rendered)) {
  const group = o.apiVersion.includes("/") ? o.apiVersion.split("/")[0] : "";
  o.metadata.namespace = "tenant-bprobe"; o.metadata.annotations = { ...o.metadata.annotations, "argocd.argoproj.io/tracking-id": `tenant-bprobe--product:${group}/${o.kind}:tenant-bprobe/${o.metadata.name}` };
  console.log(JSON.stringify(o));
}' "$PROMOTION" "$product" > "${product}/objects"
as_product() { kc create --as "$deployer" --dry-run=server -f - 2>&1; }
b24_on() { ! jq -c 'select(.kind == "ConfigMap") | del(.metadata.annotations)' "${product}/objects" | as_product >/dev/null; }
wait_for 60 "the fence around products" b24_on || fail "the fence around products is not in force"
kinds=""
while read -r object; do
  out="$(as_product <<<"$object")" || fail "the sample product is refused: ${out}"; kinds="${kinds}$(jq -r .kind <<<"$object") "
done < "${product}/objects"
case " $kinds" in *" Deployment "*) ;; *) setup_fail "the sample product has no Deployment: ${kinds}" ;; esac
b24_object() { # b24_object <apiVersion> <kind> [more, as JSON]: one with the product's mark
  local more="${3:-}"; [ -n "$more" ] || more='{}'
  jq -nc --arg v "$1" --arg k "$2" --argjson more "$more" '{apiVersion: $v, kind: $k, metadata: {name: "probe", namespace: "tenant-bprobe", annotations: {"argocd.argoproj.io/tracking-id": "tenant-bprobe--product:\($v | if contains("/") then split("/")[0] else "" end)/\($k):tenant-bprobe/probe"}}} * $more'
}
service="$(b24_object v1 Service '{"spec": {"ports": [{"port": 80}], "selector": {"app": "x"}}}')"; map="$(b24_object v1 ConfigMap)"; workload="$(jq -c 'select(.kind == "Deployment")' "${product}/objects")"
for object in "$service" "$map"; do out="$(as_product <<<"$object")" || fail "control: a product's $(jq -r .kind <<<"$object") is refused: ${out}"; done
b24_refused() { # b24_refused <what> <answer>
  case "$2" in *product-fence:*) echo "  refused: $1" ;; *) fail "$1 was refused for another reason: $2" ;; esac
}
b24_no() { # b24_no <what> <object> <jq change>
  local out; if out="$(jq -c "$3" <<<"$2" | as_product)"; then fail "a product may make $1"; fi; b24_refused "$1" "$out"
}
for account in tenant-secrets product-deployer tenant-bprobe; do b24_no "a Pod that runs as ${account}" "$workload" ".spec.template.spec.serviceAccountName = \"${account}\""; done
b24_no "a Service on a node's port" "$service" '.spec.type = "NodePort"'
b24_no "a Service with addresses outside" "$service" '.spec.externalIPs = ["192.0.2.1"]'
b24_no "an object with a finalizer" "$map" '.metadata.finalizers = ["example.com/never"]'
b24_no "a Pod with a finalizer" "$workload" '.spec.template.metadata.finalizers = ["example.com/never"]'
b24_no "a Pod that pushes others out" "$workload" '.spec.template.spec.priorityClassName = "system-node-critical"'
b24_no "an object with an owner" "$map" '.metadata.ownerReferences = [{apiVersion: "v1", kind: "ConfigMap", name: "x", uid: "x"}]'
b24_no "an object with the platform's mark" "$map" '.metadata.annotations["argocd.argoproj.io/tracking-id"] |= sub("--product"; "")'
b24_no "an object that Argo CD may replace" "$map" '.metadata.annotations["argocd.argoproj.io/sync-options"] = "Replace=true,Force=true"'
if out="$(kc -n tenant-bprobe get serviceaccount tenant-secrets -o json | jq -c '.automountServiceAccountToken = true' | kc replace --as "$deployer" --dry-run=server -f - 2>&1)"; then fail "a product may change tenant-secrets"; fi
b24_refused "a change of tenant-secrets" "$out"
if out="$(kc -n tenant-bprobe delete serviceaccount tenant-secrets --as "$deployer" --dry-run=server 2>&1)"; then fail "a product may delete tenant-secrets"; fi
b24_refused "the deletion of tenant-secrets" "$out"
b24_down; trap cleanup EXIT
pass "product-deployer has five verbs on eight kinds in its own namespace and nothing elsewhere; the sample product (${kinds% }) passes the fence, thirteen other requests do not; tenant-manager lists Pods only where the tenant chart lets it"
