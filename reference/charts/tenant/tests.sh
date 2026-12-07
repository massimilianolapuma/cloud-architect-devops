#!/usr/bin/env bash
# Behaviour assertions of the tenant chart, run by reference/charts/check.sh.
#   tests.sh <tmpdir>
# Each case renders the chart from a tenant file (the format of
# reference/gitops/tenants/README.md) and checks the rendered objects with yq.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
TMP="${1:?usage: tests.sh <tmpdir>}"
CASE="(none)"
fails=0

tenant_file() { # tenant_file <id> <tier> <lifecycle> [generation]
  printf 'id: "%s"\ngeneration: %s\ntier: "%s"\nclass: "customer"\ncluster: "cad"\nlifecycle: "%s"\n' \
    "$1" "${4:-1}" "$2" "$3"
}

render() { # render <id> <tier> <lifecycle>  -> sets OUT to the rendered file
  local f="${TMP}/t-$1-$2-$3.yaml"
  tenant_file "$1" "$2" "$3" > "${f}.values"
  OUT="${f}"
  helm template "tenant-$1" "$HERE" -n "tenant-$1" -f "${HERE}/testdata/cluster.yaml" -f "${f}.values" \
    --set "expectedId=$1" > "$OUT"
}

q() { yq -r "$1" "$OUT" | grep -v '^---$' | sed '/^$/d' || true; }

expect() { # expect <description> <actual> <expected>
  if [ "$2" = "$3" ]; then
    echo "  ok   ${CASE}: $1"
  else
    echo "  FAIL ${CASE}: $1: expected '$3', got '$2'"
    fails=$((fails + 1))
  fi
}

MARKS='Prune=false,Delete=false'
sel() { echo "select(.kind == \"$1\" and .metadata.name == \"$2\")"; }

# ---------------------------------------------------------------- standard
CASE="standard"
render acme standard active
expect "namespace tenant-acme exists" "$(q "$(sel Namespace tenant-acme) | .metadata.name")" "tenant-acme"
expect "label tenant.cad/id" "$(q "$(sel Namespace tenant-acme) | .metadata.labels[\"tenant.cad/id\"]")" "acme"
expect "label tenant.cad/tier" "$(q "$(sel Namespace tenant-acme) | .metadata.labels[\"tenant.cad/tier\"]")" "standard"
expect "Pod Security restricted" "$(q "$(sel Namespace tenant-acme) | .metadata.labels[\"pod-security.kubernetes.io/enforce\"]")" "restricted"
expect "namespace carries the protection marks" "$(q "$(sel Namespace tenant-acme) | .metadata.annotations[\"argocd.argoproj.io/sync-options\"]")" "$MARKS"
expect "network policies" "$(q 'select(.kind == "NetworkPolicy") | .metadata.name' | sort | tr '\n' ' ')" "allow-dns-egress allow-same-namespace allow-shared-database-egress default-deny "
expect "egress to the shared cluster on 5432 only" "$(q "$(sel NetworkPolicy allow-shared-database-egress) | .spec.egress[0].ports[0].port")" "5432"
expect "quota memory (standard)" "$(q 'select(.kind == "ResourceQuota") | .spec.hard["requests.memory"]')" "512Mi"
expect "LimitRange sets defaultRequest only" "$(q 'select(.kind == "LimitRange") | .spec.limits[0] | keys | sort | join(",")')" "defaultRequest,type"
expect "Database in namespace data" "$(q "$(sel Database tenant-acme) | .metadata.namespace")" "data"
expect "Database name" "$(q "$(sel Database tenant-acme) | .spec.name")" "tenant_acme"
expect "Database owner" "$(q "$(sel Database tenant-acme) | .spec.owner")" "tenant_acme"
expect "Database on the shared cluster" "$(q "$(sel Database tenant-acme) | .spec.cluster.name")" "shared"
expect "Database present" "$(q "$(sel Database tenant-acme) | .spec.ensure")" "present"
expect "Database reclaim retain" "$(q "$(sel Database tenant-acme) | .spec.databaseReclaimPolicy")" "retain"
expect "Database marks" "$(q "$(sel Database tenant-acme) | .metadata.annotations[\"argocd.argoproj.io/sync-options\"]")" "$MARKS"
expect "DatabaseRole name" "$(q "$(sel DatabaseRole tenant-acme) | .spec.name")" "tenant_acme"
expect "DatabaseRole login" "$(q "$(sel DatabaseRole tenant-acme) | .spec.login")" "true"
expect "DatabaseRole password Secret" "$(q "$(sel DatabaseRole tenant-acme) | .spec.passwordSecret.name")" "tenant-acme-db"
expect "DatabaseRole reclaim retain" "$(q "$(sel DatabaseRole tenant-acme) | .spec.databaseRoleReclaimPolicy")" "retain"
expect "DatabaseRole marks" "$(q "$(sel DatabaseRole tenant-acme) | .metadata.annotations[\"argocd.argoproj.io/sync-options\"]")" "$MARKS"
expect "password ExternalSecret marks" "$(q "$(sel ExternalSecret tenant-acme-db) | .metadata.annotations[\"argocd.argoproj.io/sync-options\"]")" "$MARKS"
expect "password generated once, never rewritten" "$(q "$(sel ExternalSecret tenant-acme-db) | .spec.refreshPolicy + \" \" + (.spec.target.immutable|tostring)")" "CreatedOnce true"
expect "password Secret is basic-auth" "$(q "$(sel ExternalSecret tenant-acme-db) | .spec.target.template.type")" "kubernetes.io/basic-auth"
wave() { q "$(sel "$1" "$2") | .metadata.annotations[\"argocd.argoproj.io/sync-wave\"]"; }
expect "waves: secret, role, database" "$(wave ExternalSecret tenant-acme-db) $(wave DatabaseRole tenant-acme) $(wave Database tenant-acme)" "1 2 3"
expect "no CloudNativePG Cluster for standard" "$(q 'select(.kind == "Cluster") | .metadata.name')" ""
expect "provisioning Job is a Sync hook" "$(q 'select(.kind == "Job") | .metadata.annotations["argocd.argoproj.io/hook"]')" "Sync"
expect "provisioning Job runs in namespace provisioning" "$(q 'select(.kind == "Job") | .metadata.namespace')" "provisioning"
expect "provisioning Job mode" "$(q 'select(.kind == "Job") | .spec.template.spec.containers[0].args | join(" ")' | grep -o -- '--mode [a-z]*')" "--mode provision"
expect "provisioning Job reads the role Secret in data" "$(q 'select(.kind == "Job") | .spec.template.spec.containers[0].args | join(" ")' | grep -o -- '--credential-secret [a-z0-9/-]*')" "--credential-secret data/tenant-acme-db"
expect "provisioner may read that one Secret" "$(q "$(sel Role provision-tenant-acme) | .metadata.namespace + \" \" + (.rules[0].resourceNames | join(\",\")) + \" \" + (.rules[0].verbs | join(\",\"))")" "data tenant-acme-db get"
expect "SecretStore uses the tenant's role" "$(q "$(sel SecretStore openbao) | .spec.provider.vault.auth.kubernetes.role")" "tenant-acme"
expect "SecretStore service account" "$(q "$(sel SecretStore openbao) | .spec.provider.vault.auth.kubernetes.serviceAccountRef.name")" "tenant-secrets"
expect "ExternalSecret reads the tenant's path" "$(q "$(sel ExternalSecret db-credentials) | .spec.dataFrom[0].extract.key")" "tenants/acme/db"

# ----------------------------------------------------------------- premium
CASE="premium"
render globex premium active
expect "label tenant.cad/tier" "$(q "$(sel Namespace tenant-globex) | .metadata.labels[\"tenant.cad/tier\"]")" "premium"
expect "Cluster in the tenant namespace" "$(q "$(sel Cluster tenant-globex) | .metadata.namespace")" "tenant-globex"
expect "Cluster one instance" "$(q "$(sel Cluster tenant-globex) | .spec.instances")" "1"
expect "Cluster on tenant-data-retain" "$(q "$(sel Cluster tenant-globex) | .spec.storage.storageClass")" "tenant-data-retain"
expect "Cluster database" "$(q "$(sel Cluster tenant-globex) | .spec.bootstrap.initdb.database + \"/\" + .spec.bootstrap.initdb.owner")" "tenant_globex/tenant_globex"
expect "Cluster revokes CONNECT on postgres" "$(q "$(sel Cluster tenant-globex) | .spec.bootstrap.initdb.postInitSQL[0]")" "REVOKE CONNECT ON DATABASE postgres FROM PUBLIC"
expect "Cluster marks" "$(q "$(sel Cluster tenant-globex) | .metadata.annotations[\"argocd.argoproj.io/sync-options\"]")" "$MARKS"
expect "Cluster memory request = limit" "$(q "$(sel Cluster tenant-globex) | .spec.resources.requests.memory + \"/\" + .spec.resources.limits.memory")" "256Mi/256Mi"
expect "no Database or DatabaseRole on the shared cluster" "$(q 'select(.kind == "Database" or .kind == "DatabaseRole") | .metadata.name')" ""
expect "quota memory (premium)" "$(q 'select(.kind == "ResourceQuota") | .spec.hard["requests.memory"]')" "1Gi"
expect "operator may reach the instance" "$(q "$(sel NetworkPolicy allow-cnpg-operator) | .spec.ingress[0].from[0].namespaceSelector.matchLabels[\"kubernetes.io/metadata.name\"]")" "cnpg-system"
expect "instance may reach the API server" "$(q "$(sel NetworkPolicy allow-cnpg-apiserver-egress) | .spec.podSelector.matchLabels[\"cnpg.io/cluster\"]")" "tenant-globex"
expect "provisioner may reach the instance on 5432" "$(q "$(sel NetworkPolicy allow-provisioner) | .spec.ingress[0].ports[0].port")" "5432"
expect "provisioning Job reads the app Secret" "$(q 'select(.kind == "Job") | .spec.template.spec.containers[0].args | join(" ")' | grep -o -- '--credential-secret [a-z0-9/-]*')" "--credential-secret tenant-globex/tenant-globex-app"
expect "no egress to the shared cluster" "$(q "$(sel NetworkPolicy allow-shared-database-egress) | .metadata.name")" ""

# ------------------------------------------------------------------- purge
CASE="standard purge"
render umbrella standard purge
expect "no protection marks left" "$(q 'select(.metadata.annotations["argocd.argoproj.io/sync-options"] != null) | .metadata.name')" ""
expect "Database absent" "$(q "$(sel Database tenant-umbrella) | .spec.ensure")" "absent"
expect "DatabaseRole reclaim delete" "$(q "$(sel DatabaseRole tenant-umbrella) | .spec.databaseRoleReclaimPolicy")" "delete"
expect "Job deprovisions" "$(q 'select(.kind == "Job") | .spec.template.spec.containers[0].args | join(" ")' | grep -o -- '--mode [a-z]*')" "--mode deprovision"
expect "no SecretStore or tenant ExternalSecret" "$(q 'select(.kind == "SecretStore" or (.kind == "ExternalSecret" and .metadata.namespace == "tenant-umbrella")) | .metadata.name')" ""

CASE="premium purge"
render globex premium purge
expect "no protection marks left" "$(q 'select(.metadata.annotations["argocd.argoproj.io/sync-options"] != null) | .metadata.name')" ""
expect "Cluster still declared until the file goes" "$(q "$(sel Cluster tenant-globex) | .metadata.name")" "tenant-globex"
expect "Job deprovisions" "$(q 'select(.kind == "Job") | .spec.template.spec.containers[0].args | join(" ")' | grep -o -- '--mode [a-z]*')" "--mode deprovision"

# --------------------------------------------------------------- suspended
CASE="standard suspended"
render initech standard suspended
expect "role cannot log in" "$(q "$(sel DatabaseRole tenant-initech) | .spec.login")" "false"
expect "marks kept" "$(q "$(sel Database tenant-initech) | .metadata.annotations[\"argocd.argoproj.io/sync-options\"]")" "$MARKS"
expect "no provisioning Job while suspended" "$(q 'select(.kind == "Job") | .metadata.name')" ""

CASE="premium suspended"
render globex premium suspended
expect "Cluster hibernated" "$(q "$(sel Cluster tenant-globex) | .metadata.annotations[\"cnpg.io/hibernation\"]")" "on"

# ------------------------------------------------------- refused tenant files
refused() { # refused <description> <values file content> <expectedId>
  CASE="refused"
  local f="${TMP}/refused.values"
  printf '%s' "$2" > "$f"
  if helm template t "$HERE" -f "${HERE}/testdata/cluster.yaml" -f "$f" --set "expectedId=$3" >/dev/null 2>&1; then
    expect "$1" "rendered" "refused"
  else
    expect "$1" "refused" "refused"
  fi
}
refused "id differs from the file name" "$(tenant_file acme standard active)" "globex"
refused "invalid id" "$(tenant_file 'Acme' standard active)" "Acme"
refused "double hyphen" "$(tenant_file 'a--b' standard active)" "a--b"
refused "unknown tier" "$(tenant_file acme gold active)" "acme"
refused "unknown lifecycle" "$(tenant_file acme standard deleted)" "acme"
refused "unknown field" "$(tenant_file acme standard active; echo 'project: "default"')" "acme"

if [ "$fails" -ne 0 ]; then
  echo "tenant chart: ${fails} assertion(s) failed" >&2
  exit 1
fi
echo "tenant chart: all assertions passed"
