#!/usr/bin/env bash
# Behaviour assertions of the tenant chart, run by reference/charts/check.sh.
#   tests.sh <tmpdir> [--record]     --record: see "without a list"
# Each case renders the chart from a tenant file (the format of
# reference/gitops/tenants/README.md) and checks the rendered objects with yq.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
TMP="${1:?usage: tests.sh <tmpdir>}"
CASE="(none)"
fails=0

tenant_file() { # tenant_file <id> <tier> <lifecycle> [generation] [move]
  printf 'id: "%s"\nenv: "prod"\ngeneration: %s\ntier: "%s"\nclass: "customer"\ncluster: "in-cluster"\nring: "standard"\nlifecycle: "%s"\n' \
    "$1" "${4:-1}" "$2" "$3"
  if [ -n "${5:-}" ]; then printf 'move: "%s"\n' "$5"; fi
}

render() { # render <id> <tier> <lifecycle> [generation] [move]  -> sets OUT to the rendered file
  local f="${TMP}/t-$1-$2-$3-${4:-1}-${5:-none}.yaml"
  tenant_file "$1" "$2" "$3" "${4:-1}" "${5:-}" > "${f}.values"
  OUT="${f}"
  helm template "tenant-$1" "$HERE" -n "tenant-$1" -f "${f}.values" -f "${HERE}/values.yaml" -f "${HERE}/testdata/cluster.yaml" \
    --set-string "expectedId=$1,expectedCluster=in-cluster" > "$OUT"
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
marked() { q 'select(.metadata.annotations["argocd.argoproj.io/sync-options"] != null) | .kind + "/" + .metadata.name' | sort | tr '\n' ' '; }
sel() { echo "select(.kind == \"$1\" and .metadata.name == \"$2\")"; }
# The Jobs are found by component, not by name: the name carries a digest of the tenant
# file's state (generation, tier, lifecycle, move).
PJOB='select(.kind == "Job" and .metadata.labels["app.kubernetes.io/component"] == "provision")'
FJOB='select(.kind == "Job" and .metadata.labels["app.kubernetes.io/component"] == "freeze")'

# ---------------------------------------------------------------- standard
CASE="standard"
render acme standard active
expect "namespace tenant-acme exists" "$(q "$(sel Namespace tenant-acme) | .metadata.name")" "tenant-acme"
expect "label tenant.cad/id" "$(q "$(sel Namespace tenant-acme) | .metadata.labels[\"tenant.cad/id\"]")" "acme"
expect "label tenant.cad/tier" "$(q "$(sel Namespace tenant-acme) | .metadata.labels[\"tenant.cad/tier\"]")" "standard"
expect "Pod Security restricted" "$(q "$(sel Namespace tenant-acme) | .metadata.labels[\"pod-security.kubernetes.io/enforce\"]")" "restricted"
expect "label tenant.cad/env" "$(q "$(sel Namespace tenant-acme) | .metadata.labels[\"tenant.cad/env\"]")" "prod"
# The product's workload goes to zero in wave -1 (reference/gitops-promotion): its namespace exists before.
expect "namespace before the product's first wave" "$(q "$(sel Namespace tenant-acme) | .metadata.annotations[\"argocd.argoproj.io/sync-wave\"]")" "-2"
# These outlive their Application, or a later file does not name them, and nothing is OutOfSync by that.
extraneous() { q 'select(.metadata.annotations["argocd.argoproj.io/compare-options"] == "IgnoreExtraneous") | .kind + "/" + .metadata.name' | sort | tr '\n' ' '; }
ACCESS='RoleBinding/product-deployer RoleBinding/tenant-manager-pods ServiceAccount/product-deployer '
OUTLIVES="LimitRange/tenant-defaults Namespace/tenant-acme NetworkPolicy/default-deny ResourceQuota/tenant-quota ${ACCESS}"
expect "what keeps nothing OutOfSync when it is left behind" "$(extraneous)" "$OUTLIVES"
expect "and no other compare option" "$(q 'select(.metadata.annotations["argocd.argoproj.io/compare-options"] != null) | .metadata.annotations["argocd.argoproj.io/compare-options"]' | sort -u)" "IgnoreExtraneous"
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
# A plain resource of the Application, not a hook: Argo CD puts a finalizer on hooks that
# nothing removes when the Application is deleted, which left a removed tenant's
# Application stuck (seen on 2026-12-07). One Job per tenant-file state.
expect "provisioning Job is not a hook" "$(q "${PJOB} | .metadata.annotations[\"argocd.argoproj.io/hook\"]")" "null"
expect "provisioning Job in wave 4" "$(q "${PJOB} | .metadata.annotations[\"argocd.argoproj.io/sync-wave\"]")" "4"
NAME_ACTIVE="$(q "${PJOB} | .metadata.name")"
expect "provisioning Job named after the state" "$(printf '%s' "$NAME_ACTIVE" | grep -cE '^provision-acme-[0-9a-f]{8}$')" "1"
expect "provisioning Job runs in namespace provisioning" "$(q 'select(.kind == "Job") | .metadata.namespace')" "provisioning"
expect "provisioning Job mode" "$(q 'select(.kind == "Job") | .spec.template.spec.containers[0].args | join(" ")' | grep -o -- '--mode [a-z]*')" "--mode provision"
expect "provisioning Job reads the role Secret in data" "$(q 'select(.kind == "Job") | .spec.template.spec.containers[0].args | join(" ")' | grep -o -- '--credential-secret [a-z0-9/-]*')" "--credential-secret data/tenant-acme-db"
expect "provisioner may read that one Secret" "$(q "$(sel Role provision-tenant-acme) | .metadata.namespace + \" \" + (.rules[0].resourceNames | join(\",\")) + \" \" + (.rules[0].verbs | join(\",\"))")" "data tenant-acme-db get"
expect "SecretStore uses the one role of all tenants" "$(q "$(sel SecretStore openbao) | .spec.provider.vault.auth.kubernetes.role")" "tenant-credential"
expect "SecretStore service account" "$(q "$(sel SecretStore openbao) | .spec.provider.vault.auth.kubernetes.serviceAccountRef.name")" "tenant-secrets"
expect "ExternalSecret reads the tenant's path" "$(q "$(sel ExternalSecret db-credentials) | .spec.dataFrom[0].extract.key")" "tenants/tenant-acme/db"

job_label() { q "${PJOB} | .metadata.labels[\"tenant.cad/$2\"]"; }
expect "Job labelled with the generation" "$(job_label acme generation)" "1"
expect "Job labelled with the lifecycle" "$(job_label acme lifecycle)" "active"
expect "Job labelled with the tier" "$(job_label acme tier)" "standard"
expect "Job labelled with no move" "$(job_label acme move)" "none"
expect "namespace labelled with the generation" "$(q "$(sel Namespace tenant-acme) | .metadata.labels[\"tenant.cad/generation\"]")" "1"
render acme standard active 3
expect "generation 3 on the Job and the namespace" "$(job_label acme generation) $(q "$(sel Namespace tenant-acme) | .metadata.labels[\"tenant.cad/generation\"]")" "3 3"
expect "another generation, another Job" "$( [ "$(q "${PJOB} | .metadata.name")" != "$NAME_ACTIVE" ] && echo differs)" "differs"
render acme standard active
expect "the same state, the same Job" "$(q "${PJOB} | .metadata.name")" "$NAME_ACTIVE"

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
expect "no protection marks left but on what the product's Application needs to the end" "$(marked)" "$ACCESS"
expect "Database absent" "$(q "$(sel Database tenant-umbrella) | .spec.ensure")" "absent"
expect "DatabaseRole reclaim delete" "$(q "$(sel DatabaseRole tenant-umbrella) | .spec.databaseRoleReclaimPolicy")" "delete"
expect "Job deprovisions" "$(q "${PJOB} | .spec.template.spec.containers[0].args | join(\" \")" | grep -o -- '--mode [a-z]*')" "--mode deprovision"
# A statement that still runs blocks DROP DATABASE: the role may log in again, its own Job ends its
# sessions, then the database goes. The role has room for that login when its 20 connections are taken.
EJOB='select(.kind == "Job" and .metadata.labels["app.kubernetes.io/component"] == "end-sessions")'
expect "Job that ends the role's sessions, with the role's own credential" "$(q "${EJOB} | .spec.template.spec.containers[0].args | join(\" \")")" \
  "--mode end-sessions --tenant umbrella --credential-secret data/tenant-umbrella-db --db-host shared-rw.data.svc.cluster.local. --db-name tenant_umbrella --db-ca-file /db-ca/ca.crt"
jwave() { q "$1 | .metadata.annotations[\"argocd.argoproj.io/sync-wave\"]"; }
expect "waves: role, end of the sessions, database, deprovision" \
  "$(jwave "$(sel DatabaseRole tenant-umbrella)") $(jwave "$EJOB") $(jwave "$(sel Database tenant-umbrella)") $(jwave "$PJOB")" "2 3 4 5"
expect "the role may log in, with room for the Job" "$(q "$(sel DatabaseRole tenant-umbrella) | (.spec.login|tostring) + \" \" + (.spec.connectionLimit|tostring)")" "true 25"
expect "no SecretStore or tenant ExternalSecret" "$(q 'select(.kind == "SecretStore" or (.kind == "ExternalSecret" and .metadata.namespace == "tenant-umbrella")) | .metadata.name')" ""

CASE="premium purge"
render globex premium purge
expect "no Job that ends sessions: the database goes with its cluster" "$(q "$EJOB")" ""
expect "Cluster stays hibernated: a purge opens nothing again" "$(q "$(sel Cluster tenant-globex) | .metadata.annotations[\"cnpg.io/hibernation\"]")" "on"
expect "no protection marks left but on what the product's Application needs to the end" "$(marked)" "$ACCESS"
expect "Cluster still declared until the file goes" "$(q "$(sel Cluster tenant-globex) | .metadata.name")" "tenant-globex"
expect "Job deprovisions" "$(q 'select(.kind == "Job") | .spec.template.spec.containers[0].args | join(" ")' | grep -o -- '--mode [a-z]*')" "--mode deprovision"

# ------------------------------------------------------- tier change, copy phase
# standard -> premium, design D10 with the offline import (CP-D9): the source stays as it was
# (protected), the writes on it are frozen by a hook, the tenant's own cluster is created by
# importing the database, and the provisioning Job verifies the copy before it switches the
# credential in OpenBao to the new cluster.
CASE="move copy"
render acme premium active 1 standard-to-premium
expect "namespace now premium" "$(q "$(sel Namespace tenant-acme) | .metadata.labels[\"tenant.cad/tier\"]")" "premium"
expect "quota memory (premium)" "$(q 'select(.kind == "ResourceQuota") | .spec.hard["requests.memory"]')" "1Gi"
expect "source Database kept and protected" "$(q "$(sel Database tenant-acme) | .spec.ensure + \" \" + .metadata.annotations[\"argocd.argoproj.io/sync-options\"]")" "present $MARKS"
expect "source DatabaseRole kept, retain" "$(q "$(sel DatabaseRole tenant-acme) | (.spec.login|tostring) + \" \" + .spec.databaseRoleReclaimPolicy")" "true retain"
expect "source password ExternalSecret protected" "$(q "$(sel ExternalSecret tenant-acme-db) | .metadata.annotations[\"argocd.argoproj.io/sync-options\"]")" "$MARKS"
expect "Cluster imports from the source" "$(q "$(sel Cluster tenant-acme) | .spec.bootstrap.initdb.import | .type + \" \" + (.databases | join(\",\")) + \" \" + .source.externalCluster")" "microservice tenant_acme source"
expect "Cluster owner" "$(q "$(sel Cluster tenant-acme) | .spec.bootstrap.initdb.database + \"/\" + .spec.bootstrap.initdb.owner")" "tenant_acme/tenant_acme"
expect "source connection" "$(q "$(sel Cluster tenant-acme) | .spec.externalClusters[0] | .name + \" \" + .connectionParameters.host + \" \" + .connectionParameters.user + \" \" + .connectionParameters.dbname + \" \" + .connectionParameters.sslmode")" "source shared-rw.data.svc.cluster.local. tenant_acme tenant_acme require"
expect "source password from the tenant's delivered credential" "$(q "$(sel Cluster tenant-acme) | .spec.externalClusters[0].password | .name + \"/\" + .key")" "db-credentials/password"
expect "Cluster protected" "$(q "$(sel Cluster tenant-acme) | .metadata.annotations[\"argocd.argoproj.io/sync-options\"]")" "$MARKS"
expect "freeze Job, not a hook" "$(q "${FJOB} | .metadata.namespace + \" \" + (.metadata.annotations[\"argocd.argoproj.io/hook\"] // \"none\")")" "provisioning none"
expect "freeze Job named after the state" "$(q "${FJOB} | .metadata.name" | grep -cE '^freeze-acme-[0-9a-f]{8}$')" "1"
expect "freeze Job mode and source" "$(q "${FJOB} | .spec.template.spec.containers[0].args | join(\" \")" | grep -o -- '--mode [a-z]* .*--credential-secret [a-z0-9/-]*' | awk '{print $2, $NF}')" "freeze data/tenant-acme-db"
wave() { q "$(sel "$1" "$2") | .metadata.annotations[\"argocd.argoproj.io/sync-wave\"]"; }
expect "waves: freeze, cluster, provisioning Job" "$(q "${FJOB} | .metadata.annotations[\"argocd.argoproj.io/sync-wave\"]") $(wave Cluster tenant-acme) $(q "${PJOB} | .metadata.annotations[\"argocd.argoproj.io/sync-wave\"]")" "4 5 6"
pjob() { q "${PJOB} | .spec.template.spec.containers[0].args | join(\" \")"; }
expect "provisioning Job targets the new cluster" "$(pjob | grep -o -- '--credential-secret [a-z0-9/-]*')" "--credential-secret tenant-acme/tenant-acme-app"
expect "provisioning Job verifies the copy from the source" "$(pjob | grep -o -- '--move-phase [a-z]*') $(pjob | grep -o -- '--source-credential-secret [a-z0-9/-]*') $(pjob | grep -o -- '--source-db-host [a-z0-9.-]*')" "--move-phase copy --source-credential-secret data/tenant-acme-db --source-db-host shared-rw.data.svc.cluster.local."
expect "provisioner reads the new credential" "$(q "$(sel Role provision-tenant-acme) | .metadata.namespace + \" \" + (.rules[0].resourceNames | join(\",\"))")" "tenant-acme tenant-acme-app"
expect "provisioner reads the source credential" "$(q "$(sel Role provision-tenant-acme--source) | .metadata.namespace + \" \" + (.rules[0].resourceNames | join(\",\"))")" "data tenant-acme-db"
expect "network policies (premium and the egress to the source)" "$(q 'select(.kind == "NetworkPolicy") | .metadata.name' | sort | tr '\n' ' ')" "allow-cnpg-apiserver-egress allow-cnpg-operator allow-dns-egress allow-provisioner allow-same-namespace allow-shared-database-egress default-deny "
expect "Job labelled with the move" "$(job_label acme move)" "standard-to-premium"

# ------------------------------------------- a tenant whose name is another one's plus a word
# What follows an id in a name begins with two hyphens, which ids refuse: else the Role that lets the
# provisioner read the source of `acme` would be the Role of the tenant `acme-source`.
CASE="names"
objects() { q 'select(.kind != null) | .kind + " " + (.metadata.namespace // "-") + " " + .metadata.name' | sort -u; }
render acme premium active 1 standard-to-premium
objects > "${TMP}/names-acme"
for word in source db app rw move secrets; do
  render "acme-${word}" standard active
  expect "no object shared by acme, changing tier, and acme-${word}" "$(objects | comm -12 "${TMP}/names-acme" - | tr '\n' ' ')" ""
done

# ----------------------------------------------------- tier change, retire phase
CASE="move retire"
render acme premium active 1 standard-to-premium-retire
expect "no protection marks on the source objects" "$(q 'select(.metadata.namespace == "data" and .metadata.annotations["argocd.argoproj.io/sync-options"] != null) | .metadata.name')" ""
expect "source Database declared absent" "$(q "$(sel Database tenant-acme) | .spec.ensure")" "absent"
expect "source DatabaseRole dropped with its object" "$(q "$(sel DatabaseRole tenant-acme) | .spec.databaseRoleReclaimPolicy")" "delete"
expect "Cluster still protected" "$(q "$(sel Cluster tenant-acme) | .metadata.annotations[\"argocd.argoproj.io/sync-options\"]")" "$MARKS"
expect "no freeze Job" "$(q "${FJOB} | .metadata.name")" ""
expect "Job that ends the sessions on the source, with the source's credential" "$(q "${EJOB} | .spec.template.spec.containers[0].args | join(\" \")")" \
  "--mode end-sessions --tenant acme --credential-secret data/tenant-acme-db --db-host shared-rw.data.svc.cluster.local. --db-name tenant_acme --db-ca-file /db-ca/ca.crt"
expect "waves: role, end of the sessions, source database, provisioning Job" \
  "$(jwave "$(sel DatabaseRole tenant-acme)") $(jwave "$EJOB") $(jwave "$(sel Database tenant-acme)") $(jwave "$PJOB")" "2 3 4 5"
expect "provisioning Job verifies the source is gone" "$(pjob | grep -o -- '--move-phase [a-z]*') $(pjob | grep -o -- '--source-credential-secret [a-z0-9/-]*')" "--move-phase retire --source-credential-secret data/tenant-acme-db"
expect "no egress to the shared cluster" "$(q "$(sel NetworkPolicy allow-shared-database-egress) | .metadata.name")" ""
expect "Job labelled with the move" "$(job_label acme move)" "standard-to-premium-retire"

# A tenant whose retire phase failed can be suspended, and an approved offboarding suspends it. Its role
# may not log in then, so nothing that logs in is rendered and the source waits, protected again.
CASE="move retire, suspended"
render acme premium suspended 1 standard-to-premium-retire
expect "no Job at all" "$(q 'select(.kind == "Job") | .metadata.name')" ""
expect "source role cannot log in, and stays" "$(q "$(sel DatabaseRole tenant-acme) | (.spec.login|tostring) + \" \" + .spec.databaseRoleReclaimPolicy")" "false retain"
expect "source Database kept and protected" "$(q "$(sel Database tenant-acme) | .spec.ensure + \" \" + .metadata.annotations[\"argocd.argoproj.io/sync-options\"]")" "present $MARKS"
expect "source password protected" "$(q "$(sel ExternalSecret tenant-acme-db) | .metadata.annotations[\"argocd.argoproj.io/sync-options\"]")" "$MARKS"

CASE="move retire, purge"
render acme premium purge 1 standard-to-premium-retire
expect "sessions on the source ended, then the source dropped, then the checks" \
  "$(jwave "$(sel DatabaseRole tenant-acme)") $(jwave "$EJOB") $(jwave "$(sel Database tenant-acme)") $(jwave "$PJOB")" "2 3 4 5"
expect "source Database absent, role dropped with its object, login for the Jobs" \
  "$(q "$(sel Database tenant-acme) | .spec.ensure") $(q "$(sel DatabaseRole tenant-acme) | .spec.databaseRoleReclaimPolicy + \" \" + (.spec.login|tostring)")" "absent delete true"
expect "no protection marks left but on what the product's Application needs to the end" "$(marked)" "$ACCESS"
expect "the last Job also verifies that the source is gone" "$(pjob | grep -o -- '--mode [a-z]*') $(pjob | grep -o -- '--move-phase [a-z]*') $(pjob | grep -o -- '--source-credential-secret [a-z0-9/-]*')" \
  "--mode deprovision --move-phase retire --source-credential-secret data/tenant-acme-db"

# The same in the copy phase: the freeze logs in too.
CASE="move copy, not active"
render acme premium suspended 1 standard-to-premium
# The new cluster imports from the source with the delivered credential, and waits for it in an earlier wave
# than the delivery's: taken away here, a resume would never get past the cluster.
expect "the delivered credential stays in the copy phase: the import needs it" \
  "$(q "$(sel Cluster tenant-acme) | .spec.externalClusters[0].password.name") $(q "$(sel ExternalSecret db-credentials) | .spec.target.name")" "db-credentials db-credentials"
expect "no Job while suspended" "$(q 'select(.kind == "Job") | .metadata.name')" ""
render acme premium purge 1 standard-to-premium
expect "no freeze at purge" "$(q "${FJOB} | .metadata.name")" ""

CASE="move done"
render acme premium active
expect "no source objects once the move is over" "$(q 'select(.metadata.namespace == "data") | .kind + "/" + .metadata.name')" ""
expect "no Job that ends sessions once the move is over" "$(q "$EJOB")" ""
expect "provisioning Job without a source" "$(pjob | grep -c -- '--source-' || true)" "0"

CASE="ring"
render acme standard active
standard_ring="$(cat "$OUT")"
sed 's/^ring:.*/ring: "early"/' "${OUT}.values" > "${TMP}/early.values"
expect "another ring renders the same objects" "$(helm template tenant-acme "$HERE" -n tenant-acme -f "${TMP}/early.values" -f "${HERE}/values.yaml" -f "${HERE}/testdata/cluster.yaml" \
  --set-string expectedId=acme,expectedCluster=in-cluster | cmp -s - <(printf '%s\n' "$standard_ring") && echo same || echo changed)" "same"

# ------------------------------------------- a premium tenant on a recovered server
# `databaseServer` names the server that a recovery made (reference/tenant-recovery). Without it, or with
# the name that the chart gives anyway, nothing changes.
CASE="server field"
on_server() { # on_server <tenant> <tier> <lifecycle> <databaseServer> [extra lines]  -> sets OUT
  OUT="${TMP}/server.yaml"
  { tenant_file "$1" "$2" "$3"; printf 'databaseServer: "%s"\n' "$4"; } > "${OUT}.values"
  helm template "tenant-$1" "$HERE" -n "tenant-$1" -f "${OUT}.values" -f "${HERE}/values.yaml" -f "${HERE}/testdata/cluster.yaml" \
    ${5:+-f "$5"} --set-string "expectedId=$1,expectedCluster=in-cluster" > "$OUT"
}
render globex premium active
default_job="$(q "${PJOB} | .metadata.name")"
default_render="$(cat "$OUT")"
on_server globex premium active tenant-globex
expect "the default name renders what no name does" "$([ "$(cat "$OUT")" = "$default_render" ] && echo same || echo changed)" "same"
on_server globex premium active tenant-globex--inc43
expect "one Cluster, the recovered one" "$(q 'select(.kind == "Cluster") | .metadata.namespace + "/" + .metadata.name')" "tenant-globex/tenant-globex--inc43"
expect "Cluster marks" "$(q "$(sel Cluster tenant-globex--inc43) | .metadata.annotations[\"argocd.argoproj.io/sync-options\"]")" "$MARKS"
# Argo CD leaves the bootstrap of a live Cluster alone. For a server that does not exist this one is what is
# sent, and CloudNativePG refuses it: its source is not declared. An initdb would make an empty server.
expect "a server that does not exist is not made empty" "$(q "$(sel Cluster tenant-globex--inc43) | (.spec.bootstrap | keys | join(\",\")) + \" \" + .spec.bootstrap.recovery.source + \" \" + ((.spec.externalClusters // []) | length | tostring)")" "recovery only-a-recovery-makes-this-server 0"
expect "the network rules select it" "$(q 'select(.kind == "NetworkPolicy" and .spec.podSelector.matchLabels["cnpg.io/cluster"] != null) | .metadata.name + "=" + .spec.podSelector.matchLabels["cnpg.io/cluster"]' | sort | tr '\n' ' ')" \
  "allow-cnpg-apiserver-egress=tenant-globex--inc43 allow-cnpg-operator=tenant-globex--inc43 allow-provisioner=tenant-globex--inc43 "
expect "the Job gets its address and its owner's Secret" "$(q "${PJOB} | .spec.template.spec.containers[0].args | join(\" \")" | grep -oE -- '--(credential-secret|db-host) [a-z0-9./-]*' | tr '\n' ' ')" \
  "--credential-secret tenant-globex/tenant-globex--inc43-app --db-host tenant-globex--inc43-rw.tenant-globex.svc.cluster.local. "
expect "the provisioner may read that Secret" "$(q "$(sel Role provision-tenant-globex) | .rules[0].resourceNames | join(\",\")")" "tenant-globex--inc43-app"
expect "another server, another Job" "$([ "$(q "${PJOB} | .metadata.name")" != "$default_job" ] && echo differs)" "differs"
on_server globex premium suspended tenant-globex--inc43
expect "a suspended tenant's recovered server sleeps" "$(q "$(sel Cluster tenant-globex--inc43) | .metadata.annotations[\"cnpg.io/hibernation\"]")" "on"

server_refused() { # server_refused <description> <tenant file and field> <expectedId>
  CASE="server field refused"
  printf '%s' "$2" > "${TMP}/server-refused.values"
  local err
  if err="$(helm template t "$HERE" -f "${TMP}/server-refused.values" -f "${HERE}/values.yaml" -f "${HERE}/testdata/cluster.yaml" --set-string "expectedId=$3,expectedCluster=in-cluster" 2>&1 >/dev/null)"; then
    expect "$1" "rendered" "refused"
  else
    expect "$1" "$(grep -c databaseServer <<<"$err" | sed 's/^[1-9].*/names the field/')" "names the field"
  fi
}
server_refused "another tenant's server" "$(tenant_file globex premium active; echo 'databaseServer: "tenant-acme"')" globex
server_refused "the server of a tenant whose id begins the same" "$(tenant_file globex premium active; echo 'databaseServer: "tenant-globex-two"')" globex
server_refused "a name with a line feed at its end" "$(tenant_file globex premium active; echo 'databaseServer: "tenant-globex--inc43\n"')" globex
server_refused "a word too long for a Cluster name" "$(tenant_file globex premium active; echo 'databaseServer: "tenant-globex--abcdefghijkl"')" globex
server_refused "a standard tenant" "$(tenant_file acme standard active; echo 'databaseServer: "tenant-acme--inc43"')" acme
server_refused "during a tier change" "$(tenant_file acme premium active 1 standard-to-premium; echo 'databaseServer: "tenant-acme--inc43"')" acme

# `platform.backup` switches the archive on. Empty, as in values.yaml, it renders nothing.
CASE="backup"
printf 'platform:\n  backup: {objectStore: backup, storeNamespace: backup-store, storePort: 9000}\n' > "${TMP}/backup.yaml"
on_server globex premium active tenant-globex--inc43 "${TMP}/backup.yaml"
expect "the server archives through the plugin" "$(q "$(sel Cluster tenant-globex--inc43) | .spec.plugins[0] | .name + \" \" + (.isWALArchiver|tostring) + \" \" + .parameters.barmanObjectName")" "barman-cloud.cloudnative-pg.io true backup"
expect "and reaches the store, nothing else there" "$(q "$(sel NetworkPolicy allow-backup-store-egress) | .spec.podSelector.matchLabels[\"cnpg.io/cluster\"] + \" \" + .spec.egress[0].to[0].namespaceSelector.matchLabels[\"kubernetes.io/metadata.name\"] + \" \" + (.spec.egress[0].ports[0].port|tostring)")" "tenant-globex--inc43 backup-store 9000"
printf 'platform:\n  backup: {objectStore: backup}\n' > "${TMP}/backup-half.yaml"
expect "a store without its namespace is refused" "$(on_server globex premium active tenant-globex--inc43 "${TMP}/backup-half.yaml" 2>/dev/null && echo rendered || echo refused)" "refused"

# --------------------------------------------------------------- suspended
CASE="standard suspended"
render initech standard suspended
expect "role cannot log in" "$(q "$(sel DatabaseRole tenant-initech) | .spec.login")" "false"
expect "marks kept" "$(q "$(sel Database tenant-initech) | .metadata.annotations[\"argocd.argoproj.io/sync-options\"]")" "$MARKS"
expect "no provisioning Job while suspended" "$(q 'select(.kind == "Job") | .metadata.name')" ""

expect "connection limit of an ordinary role" "$(q "$(sel DatabaseRole tenant-initech) | .spec.connectionLimit")" "20"
expect "no Job that ends sessions outside a purge" "$(q "$EJOB")" ""
# Nothing runs that could use the credential, and a purge that was held may have removed the OpenBao role
# that the store signs in with: then the store would keep the sync from ever ending (T2, 2026-12-24).
delivery() { q "select((.kind == \"SecretStore\" or .kind == \"ExternalSecret\") and .metadata.namespace == \"tenant-$1\") | .kind + \"/\" + .metadata.name" | sort | tr '\n' ' '; }
expect "no credential is delivered while suspended" "$(delivery initech)" ""
expect "the service account of the delivery stays" "$(q "$(sel ServiceAccount tenant-secrets) | .metadata.namespace")" "tenant-initech"
expect "the role's password stays, with its marks" "$(q "$(sel ExternalSecret tenant-initech-db) | .metadata.annotations[\"argocd.argoproj.io/sync-options\"]")" "$MARKS"
CASE="standard resumed"
render initech standard active
expect "the delivery is back" "$(delivery initech)" "ExternalSecret/db-credentials SecretStore/openbao "
wave_of() { q "$1 | .metadata.annotations[\"argocd.argoproj.io/sync-wave\"]"; }
expect "waves: the Job that makes the OpenBao role, the store, the credential; the product's come at 10" \
  "$(wave_of "$PJOB") $(wave_of "$(sel SecretStore openbao)") $(wave_of "$(sel ExternalSecret db-credentials)")" "4 5 6"

CASE="premium suspended"
render globex premium suspended
expect "no credential is delivered while suspended" "$(delivery globex)" ""
expect "Cluster hibernated" "$(q "$(sel Cluster tenant-globex) | .metadata.annotations[\"cnpg.io/hibernation\"]")" "on"

# ------------------------------------------------------- refused tenant files
refused() { # refused <description> <values file content> <expectedId> [expectedCluster]
  CASE="refused"
  local f="${TMP}/refused.values"
  printf '%s' "$2" > "$f"
  if helm template t "$HERE" -f "$f" -f "${HERE}/values.yaml" -f "${HERE}/testdata/cluster.yaml" --set-string "expectedId=$3,expectedCluster=${4:-in-cluster}" >/dev/null 2>&1; then
    expect "$1" "rendered" "refused"
  else
    expect "$1" "refused" "refused"
  fi
}
refused "id differs from the file name" "$(tenant_file acme standard active)" "globex"
refused "cluster differs from the one the Application goes to" "$(tenant_file acme standard active)" "acme" "pool-b"
refused "no environment" "$(tenant_file acme standard active | grep -v '^env:')" "acme"
refused "unknown environment" "$(tenant_file acme standard active | sed 's/^env:.*/env: "production"/')" "acme"
refused "no ring" "$(tenant_file acme standard active | grep -v '^ring:')" "acme"
refused "unknown ring" "$(tenant_file acme standard active | sed 's/^ring:.*/ring: "snapshot"/')" "acme"
refused "invalid id" "$(tenant_file 'Acme' standard active)" "Acme"
refused "double hyphen" "$(tenant_file 'a--b' standard active)" "a--b"
refused "unknown tier" "$(tenant_file acme gold active)" "acme"
refused "unknown lifecycle" "$(tenant_file acme standard deleted)" "acme"
refused "move from premium to standard (not built)" "$(tenant_file acme standard active 1 premium-to-standard)" "acme"
refused "move on a standard tier" "$(tenant_file acme standard active 1 standard-to-premium)" "acme"
refused "unknown field" "$(tenant_file acme standard active; echo 'project: "default"')" "acme"
refused "a platform key that values.yaml does not have" "$(tenant_file acme premium active; printf 'platform:\n  premium:\n    parameters:\n      log_statement: "all"\n')" "acme"

# The same order of values files as in the ApplicationSet: a tenant file cannot change what the
# platform sets. In the other order the first block sends the provisioning Job's token elsewhere.
CASE="platform override"
expect "values files of the ApplicationSet" \
  "$(yq -r '.spec.template.spec.sources[0].helm.valueFiles | join(" ")' "${HERE}/../../gitops/applicationset.yaml")" \
  '$tenants/tenants/{{ .id }}.yaml values.yaml values-cluster.yaml'
expect "parameters of the ApplicationSet" \
  "$(yq -r '.spec.template.spec.sources[0].helm.parameters[] | .name + "=" + .value' "${HERE}/../../gitops/applicationset.yaml" | tr '\n' ' ')" \
  'expectedId={{ .id }} expectedCluster={{ .cluster }} '
for tier in standard premium; do
  render acme "$tier" active
  clean="$(cat "$OUT")"
  for block in 'platform: {openbao: {address: "http://elsewhere.example:8200"}, provisioning: {image: "elsewhere.example/x:1", serviceAccount: other}, sharedDatabase: {host: elsewhere.example}, apiServer: {cidr: 0.0.0.0/0}}' 'platform: null'; do
    { tenant_file acme "$tier" active; echo "$block"; } > "${TMP}/override.values"
    got="$(helm template tenant-acme "$HERE" -n tenant-acme -f "${TMP}/override.values" -f "${HERE}/values.yaml" -f "${HERE}/testdata/cluster.yaml" --set-string expectedId=acme,expectedCluster=in-cluster)"
    expect "${tier}, '${block:0:26}...' changes nothing" "$([ "$got" = "$clean" ] && echo same || echo changed)" "same"
  done
done

# --------------------------------------------------- a move to another hub (ADR 0018)
# The tenant files are those of reference/gitops/tenants/examples, one for each state, which the tests of
# tenant-manager read too.
EXAMPLES="${HERE}/../../gitops/tenants/examples"
from_file() { # from_file <file> [helm arguments]  -> sets OUT
  local id; id="$(yq -r .id "$1")"
  OUT="${TMP}/from-file.yaml"
  helm template "tenant-${id}" "$HERE" -n "tenant-${id}" -f "$1" -f "${HERE}/values.yaml" -f "${HERE}/testdata/cluster.yaml" \
    --set-string "expectedId=${id},expectedCluster=in-cluster" "${@:2}" > "$OUT"
}
state() { from_file "${EXAMPLES}/$1.yaml" "${@:2}"; }
changed() { sed -E "$2" "${EXAMPLES}/$1.yaml" > "${TMP}/changed.values"; from_file "${TMP}/changed.values" "${@:3}"; } # one line of an example changed
# The Job of a move; the run `erasures` beside `in` has its own.
MJOB='select(.kind == "Job" and .metadata.labels["app.kubernetes.io/component"] == "move" and .metadata.labels["tenant.cad/mode"] != "erasures")'
EJ='select(.kind == "Job" and .metadata.labels["tenant.cad/mode"] == "erasures")'
margs() { q "${MJOB} | .spec.template.spec.containers[0].args | join(\" \")"; }
mname() { q "${MJOB} | .metadata.name"; }
mlabel() { q "${MJOB} | .metadata.labels[\"tenant.cad/$1\"]"; }
pargs() { q "${PJOB} | .spec.template.spec.containers[0].args | join(\" \")"; }
login() { q "$(sel DatabaseRole tenant-acme) | .spec.login"; }
role_spec() { q "$(sel DatabaseRole tenant-acme) | .spec | tostring"; }
all_objects() { q 'select(.kind != null) | .kind + "/" + (.metadata.namespace // "-") + "/" + .metadata.name' | sort | tr '\n' ' '; }
RESULT="$(printf 'b%.0s' $(seq 64))"
RESULT_R="$(printf 'c%.0s' $(seq 64))"
BAO='--openbao-address https://openbao.openbao.svc.cluster.local.:8200 --openbao-ca-file /openbao-ca/ca.crt --openbao-auth-mount kubernetes'
DB='--tenant-namespace tenant-acme --credential-secret data/tenant-acme-db --db-host shared-rw.data.svc.cluster.local. --db-name tenant_acme --db-ca-file /db-ca/ca.crt'
MOVE='--openbao-role tenant-move --kv-mount secret --transit-mount transit'
FIELDS='--encrypted-columns public.orders.card,public.orders.note'

CASE="move account"
# Every account that OpenBao's role of a move would take: tenant-* in this namespace.
accounts() { q 'select(.kind == "ServiceAccount" and .metadata.namespace == "provisioning" and .metadata.name == "tenant-*") | .metadata.name'; }
subjects() { q 'select(.kind == "RoleBinding") | .metadata.namespace as $n | .subjects[] | select(.name == "tenant-acme") | $n + ":" + .namespace' | sort | tr '\n' ' '; }
for f in "$EXAMPLES"/*.yaml; do
  name="$(basename "$f" .yaml)"; from_file "$f"
  case "$name" in
    prepared) expected='tenant-acme ' ;;
    arriving*|copied|rehearsal-*|departing*) expected='tenant-acme data:provisioning tenant-acme:provisioning ' ;;
    *) expected=' ' ;;
  esac
  expect "$name" "$(accounts) $(subjects)" "$expected"
done
for move in standard-to-premium standard-to-premium-retire; do render acme premium active 1 "$move"; expect "tier change ${move}" "$(accounts)" ""; done
state departing
expect "its one Role reads the Pods of the tenant's namespace and nothing else" \
  "$(q 'select(.kind == "Role" and .metadata.name == "move-tenant-acme") | .metadata.namespace + " " + (.rules | length | tostring) + " " + (.rules[0].resources | join(",")) + " " + (.rules[0].verbs | join(","))')" "tenant-acme 1 pods list"
expect "and it is bound to that Role there, and to the one Secret of its login" \
  "$(q 'select(.kind == "RoleBinding" and (.subjects[] | select(.name == "tenant-acme"))) | .metadata.namespace + "/" + .roleRef.name' | sort | tr '\n' ' ')" "data/move-tenant-acme--owner tenant-acme/move-tenant-acme "

CASE="prepared"
state prepared
expect "the account and the Job that makes the pair, nothing else" "$(all_objects)" "Job/provisioning/move-acme--pair-5 ServiceAccount/provisioning/tenant-acme "
expect "its arguments: no database, no Secret" "$(margs)" "--mode pair --tenant acme --generation 5 ${BAO} ${MOVE} --move-key tenant-acme--move-5"
state refused-prepared
expect "refused before it was more: only the Job that deletes the pair" "$(all_objects | sed -E 's/[0-9a-f]{8} $/DIGEST/')" "Job/provisioning/provision-acme-DIGEST"
expect "it does not connect to a database" "$(pargs)" "--mode end-move --tenant acme --move-state refused --generation 5 ${BAO} --openbao-role provisioner --kv-mount secret --transit-mount transit"

CASE="a return, the old copy still here"
state departed-purge; purged() { yq 'select(.metadata.namespace == "data")' "$OUT" | yq 'del(.metadata.labels)' | grep -v '^---$'; }; before="$(purged)"
end_sessions() { q 'select(.metadata.labels["app.kubernetes.io/component"] == "end-sessions") | .spec' ; }; ends="$(end_sessions)"
purge_args="$(pargs)"; purge_wave="$(jwave "$PJOB")"
for f in prepared-old-copy refused-old-copy refused; do # the last: a refused arrival that had a database (D5d)
  state "$f"
  expect "${f}: the objects of the old copy and its two Jobs, nothing else" "$(all_objects | sed -E 's/-[0-9a-f]{8} /-DIGEST /g')" \
    "Database/data/tenant-acme DatabaseRole/data/tenant-acme ExternalSecret/data/tenant-acme-db Job/provisioning/end-sessions-acme-DIGEST Job/provisioning/provision-acme-DIGEST Password/data/tenant-acme-db Role/data/provision-tenant-acme RoleBinding/data/provision-tenant-acme "
  expect "${f}: they are what a purge makes of them" "$([ "$(purged)" = "$before" ] && [ "$(end_sessions)" = "$ends" ] && echo same || echo changed)" "same"
  expect "${f}: the Job of a purge, which keeps the key" "$(pargs | sed 's/ --keep-key true//') $(jwave "$PJOB")" "${purge_args} ${purge_wave}"
  expect "${f}: and says so" "$(pargs | grep -o -- '--keep-key true') $(pargs | grep -c -- '--move-state')" "--keep-key true 0"
done
old="$(q "${PJOB} | .metadata.name")"
for f in refused-old-copy refused; do
  changed "$f" '/^(oldCopy|stop|arrivalChart):/d'
  expect "${f}: once it is gone, the refused move ends with another Job, and no database is made" "$(pargs | cut -d' ' -f1-2) $([ "$(q "${PJOB} | .metadata.name")" != "$old" ] && echo differs) $(all_objects | wc -w | tr -d ' ')" "--mode end-move differs 1"
done
changed refused '/^stop:/d'
expect "a refused arrival without a stop here: the same, and no entry of a stop to delete" "$(pargs | grep -o -- '--keep-key true') $(pargs | grep -c -- '--stop')" "--keep-key true 0"
changed prepared-old-copy '/^oldCopy:/d'
expect "once it is gone, the account and the Job that makes the pair" "$(all_objects)" "Job/provisioning/move-acme--pair-5 ServiceAccount/provisioning/tenant-acme "
for f in departed arriving accepted called-off; do
  state "$f"; was="$(cat "$OUT")"; { cat "${EXAMPLES}/${f}.yaml"; echo 'oldCopy: true'; } > "${TMP}/left.values"; from_file "${TMP}/left.values"
  expect "${f}, with the field left in the file: ignored" "$([ "$(cat "$OUT")" = "$was" ] && echo same || echo changed)" "same"
done

CASE="departing"
render acme standard active 3
before="$(role_spec)"
state departing
# The operator sets the old password again when the role's specification changes, so it may not change here.
expect "the role is as it was" "$(role_spec)" "$before"
expect "the database stays, with its marks" "$(q "$(sel Database tenant-acme) | .spec.ensure + \" \" + .metadata.annotations[\"argocd.argoproj.io/sync-options\"]")" "present $MARKS"
expect "no credential is delivered" "$(delivery acme)" ""
# Helm reads a number of nine digits as a float: it must not come out as 1.23e+08.
expect "one Job of the move, named after the stop" "$(mname) $(mlabel mode) $(mlabel generation) $(mlabel stop) $(mlabel rehearsal)" "move-acme--out-123456789 out 3 123456789 null"
expect "it runs as the account of the move" "$(q "${MJOB} | .spec.template.spec | .serviceAccountName + \" \" + (.automountServiceAccountToken | tostring)")" "tenant-acme true"
expect "its arguments" "$(margs)" \
  "--mode out --tenant acme --generation 3 --stop 123456789 --pods-wait-seconds 2700 ${DB} ${BAO} ${MOVE} --transit-key tenant-acme --move-folder /move --move-entry moves/tenant-acme --move-key tenant-acme--move-5 --move-public-key TUlJQ0lqQU4= ${FIELDS}"
# It waits for the last Pod before it touches the login. That time is on top of the four hours of its work, and when it
# runs out (exit code 12) no further try begins. Kubernetes wants `Failed` beside a podFailurePolicy.
rules_of() { q "$1 | .spec | (.activeDeadlineSeconds | tostring) + \" \" + (.podReplacementPolicy // \"none\") + \" \" + ((.podFailurePolicy // {}) | to_json(0))"; }
expect "its deadline has room for the wait, and exit code 12 ends it" "$(rules_of "$MJOB")" \
  '17100 Failed {"rules":[{"action":"FailJob","onExitCodes":{"containerName":"move","operator":"In","values":[12]}}]}'
expect "the container has the name that the rule means" "$(q "${MJOB} | .spec.template.spec.containers[0].name")" "move"
expect "the provisioning Job has none of it" "$(rules_of "$PJOB" | cut -d' ' -f2-)" "none {}"
for wait in 0 120; do
  state departing --set "platform.provisioning.podsWaitSeconds=${wait}"
  expect "a wait of this cluster's own, ${wait}: the deadline stays" "$(margs | grep -o -- '--pods-wait-seconds [0-9]*') $(rules_of "$MJOB" | cut -d' ' -f1)" "--pods-wait-seconds ${wait} 17100"
done
for wait in 2701 -1 text; do expect "a wait of ${wait}: refused" "$(state departing --set "platform.provisioning.podsWaitSeconds=${wait}" 2>&1 >/dev/null | grep -o podsWaitSeconds | head -1)" "podsWaitSeconds"; done
state departing
expect "the provisioning Job makes the entry of this stop" "$(pargs | grep -o -- '--move-state.*')" "--move-state departing --generation 3 --stop 123456789 --db-ca-file /db-ca/ca.crt"
expect "waves: role, provisioning Job, Job of the move" "$(jwave "$(sel DatabaseRole tenant-acme)") $(jwave "$PJOB") $(jwave "$MJOB")" "2 4 8"
first="$(q "${PJOB} | .metadata.name")"
for f in "$EXAMPLES"/*.yaml; do
  for part in tenant rehearsal; do
    from_file "$f" --set-string "platform.part=${part}"
    case "$(basename "$f" .yaml)-${part}" in departing*-tenant) continue ;; esac
    expect "no other run waits for Pods: $(basename "$f" .yaml), ${part}" "$(q 'select(.kind == "Job") | select((.spec.podFailurePolicy != null) or .spec.activeDeadlineSeconds == 17100 or (.spec.template.spec.containers[0].args | contains(["--pods-wait-seconds"]))) | .metadata.name')" ""
  done
done
state departing-suspended
expect "a tenant suspended before: the Job may log in" "$(login)" "true"
# A new provisioning Job would run with a password that the `out` Job has changed.
expect "a suspension ordered during the stop starts no Job again" "$(q "${PJOB} | .metadata.name") $(mname)" "${first} move-acme--out-123456789"
changed departing 's/^stop:.*/stop: 123456790/'
expect "another stop, other Jobs" "$([ "$(q "${PJOB} | .metadata.name")" != "$first" ] && echo differs) $(mname)" "differs move-acme--out-123456790"
state called-off
expect "called off: the provisioning Job knows the last stop, whose password it takes back" "$(pargs | grep -o -- '--mode [a-z-]*') $(pargs | grep -o -- '--stop.*') $(mname)" "--mode provision --stop 123456789 --db-ca-file /db-ca/ca.crt "
state called-off-suspended
expect "called off and closed" "$(login) $(delivery acme) $(q 'select(.kind == "Job") | .metadata.name')" "false  "

CASE="departed"
state departed
expect "no Job, no login, no credential" "$(q 'select(.kind == "Job") | .metadata.name') $(login) $(delivery acme)" " false "
expect "the data stay, with their marks" "$(q "$(sel Database tenant-acme) | .spec.ensure + \" \" + .metadata.annotations[\"argocd.argoproj.io/sync-options\"]")" "present $MARKS"
same_but() { yq 'del(.metadata.labels["tenant.cad/move"]) | del(select(.kind == "Job") | .metadata.name)' "$OUT"; }
state departed-purge; departed="$(same_but)"
changed departed-purge '/^move:/d'
expect "its purge is the ordinary one" "$([ "$(same_but)" = "$departed" ] && echo same || echo changed)" "same"

CASE="arriving"
state arriving
expect "no Job of the move before the source's result is there" "$(mname)" ""
expect "the tenant is made, without its product" "$(q 'select(.kind == "Namespace" or .kind == "Database" or .kind == "DatabaseRole") | .kind + "/" + .metadata.name' | sort | tr '\n' ' ')" "Database/tenant-acme DatabaseRole/tenant-acme Namespace/tenant-acme "
expect "no credential is delivered; the Job may log in" "$(delivery acme) $(login)" " true"
provision="$(q "${PJOB} | .metadata.name")"
state copied
name="$(mname)"
expect "one Job, named after the generation and what came" "$(mname | sed -E 's/-[0-9a-f]{8}$/-DIGEST/') $(mlabel mode) $(mlabel generation) $(mlabel stop) $(mlabel rehearsal)" "move-acme--in-5-DIGEST in 5 123456789 null"
expect "it loads into the tenant's empty database, with its key, the pair of this move and the source's numbers" "$(margs)" \
  "--mode in --tenant acme --generation 5 --stop 123456789 --source-generation 3 --source-result ${RESULT} ${DB} ${BAO} ${MOVE} --transit-key tenant-acme --move-folder /move --move-key tenant-acme--move-5 ${FIELDS}"
for other in 's/bbb/ddd/' '/^copied/s/"generation": 3/"generation": 4/' 's/"stop": 123456789/"stop": 123456790/'; do
  changed copied "$other"
  expect "another result, another Job: ${other}" "$([ "$(mname)" != "$name" ] && echo differs) $([ "$(q "${PJOB} | .metadata.name")" = "$provision" ] && echo same)" "differs same"
done
expect "room and memory for the files of a move, in this Job only" "$(q "${MJOB} | .spec.template.spec | .containers[0].resources.limits.memory + \" \" + .volumes[0].emptyDir.sizeLimit") $(q "${PJOB} | .spec.template.spec | .containers[0].resources.limits.memory + \" \" + .volumes[0].emptyDir.sizeLimit")" "1Gi 4Gi 192Mi 16Mi"
state arriving-suspended
expect "closed while arriving: the load goes on" "$(mname) $(delivery acme)" "${name} "

CASE="refused"
changed refused '/^(oldCopy|stop):/d' # the service does not write this; a file that closes a tenant renders
expect "no Job of the move, no login, no credential" "$(mname) $(login) $(delivery acme)" " false "
expect "a Job without a login deletes the pair" "$(pargs | grep -o -- '--mode.*--generation 5')" "--mode end-move --tenant acme --move-state refused --generation 5"

CASE="accepted"
state accepted
expect "the credential is delivered, the login is open" "$(delivery acme)$(login)" "ExternalSecret/db-credentials SecretStore/openbao true"
expect "the provisioning Job ends the load, before the product's waves" "$(pargs | grep -o -- '--mode [a-z-]*') $(pargs | grep -o -- '--move-state.*') $(jwave "$PJOB")" "--mode provision --move-state accepted --generation 5 --source-result ${RESULT} --source-stop 123456789 --source-generation 3 --db-ca-file /db-ca/ca.crt 4"
accepted="$(q "${PJOB} | .metadata.name")"
changed accepted 's/bbb/ddd/'
expect "another accepted result, another Job" "$([ "$(q "${PJOB} | .metadata.name")" != "$accepted" ] && echo differs)" "differs"
changed accepted '/^copied/d'
expect "without a result none of the three arguments" "$(pargs | grep -c -- '--source-' || true)" "0"
state accepted-suspended
expect "accepted while closed: no Job until the first resume, whose Job is the one above" "$(q 'select(.kind == "Job") | .metadata.name') $(login)" " false"

CASE="rehearsal at the source"
render acme standard active 3
ordinary="$(yq . "$OUT")"
state rehearsal-source
expect "no Job of it in the tenant's own Application: a sync waits for its Jobs, and would hold back a suspension" "$(mname)" ""
expect "the tenant goes on: only the account is added" "$(diff <(printf '%s\n' "$ordinary") <(yq . "$OUT") | grep -E '^<' || true)" ""
state rehearsal-source --set-string platform.part=rehearsal
expect "the second Application has the Job and nothing else" "$(all_objects)" "Job/provisioning/move-acme--rehearsal-123450000 PersistentVolumeClaim/provisioning/move-acme--rehearsal-123450000 Pod/provisioning/carry-acme--rehearsal-123450000 "
expect "not marked as one of a stop" "$(mlabel mode) $(mlabel stop) $(mlabel rehearsal) $(mlabel move)" "rehearsal null 123450000 none"
expect "it reads the living database" "$(margs)" \
  "--mode rehearsal --tenant acme --generation 3 --rehearsal 123450000 ${DB} ${BAO} ${MOVE} --transit-key tenant-acme --move-folder /move --move-key tenant-acme--move-5 --move-public-key TUlJQ0lqQU4= ${FIELDS}"
for f in "$EXAMPLES"/*.yaml; do
  case "$f" in */rehearsal-source.yaml) continue ;; esac
  from_file "$f" --set-string platform.part=rehearsal
  expect "nothing in it for $(basename "$f" .yaml)" "$(all_objects)" ""
done

CASE="rehearsal at the target"
state rehearsal-target
expect "the run in, on the tenant's empty database, not marked as one of a stop" "$(mname | sed -E 's/-[0-9a-f]{8}$/-DIGEST/') $(mlabel mode) $(mlabel stop) $(mlabel rehearsal)" "move-acme--rehearsal-in-5-DIGEST in null 123450000"
expect "its arguments" "$(margs)" \
  "--mode in --tenant acme --generation 5 --rehearsal 123450000 --source-generation 3 --source-result ${RESULT_R} ${DB} ${BAO} ${MOVE} --transit-key tenant-acme --move-folder /move --move-key tenant-acme--move-5 ${FIELDS}"
expect "no second namespace, database or role" "$(q 'select(.kind == "Namespace" or .kind == "Database" or .kind == "DatabaseRole") | .metadata.name' | sort -u)" "tenant-acme"
{ cat "${EXAMPLES}/copied.yaml"; grep '^rehearsal' "${EXAMPLES}/rehearsal-target.yaml"; } > "${TMP}/both.values"
from_file "${TMP}/both.values"
expect "with both, the result of the stop only: they load into one database" "$(mname)" "$name"

CASE="the folder of a move"
claims() { q 'select(.kind == "PersistentVolumeClaim" or .kind == "Pod") | .kind + "/" + .metadata.name' | sort | tr '\n' ' '; }
mounts() { q "$1 | .spec.template.spec as \$s | \$s.volumes[] | select(has(\"persistentVolumeClaim\")) | .persistentVolumeClaim.claimName + \" \" + (.persistentVolumeClaim.readOnly // false | tostring) + \" \" + (\$s.containers[0].volumeMounts[] | select(.name == \"move\") | .mountPath + \" \" + (.readOnly // false | tostring)) + \" \" + \$s.affinity.podAffinity.preferredDuringSchedulingIgnoredDuringExecution[0].podAffinityTerm.labelSelector.matchLabels[\"tenant.cad/claim\"]"; }
for f in "$EXAMPLES"/*.yaml; do
  name="$(basename "$f" .yaml)"; from_file "$f"
  case "$name" in
    departing*) run=out-123456789 ;; copied|arriving-suspended|accepting*) run=in-123456789 ;; rehearsal-target) run=rehearsal-in-123450000 ;; *) run='' ;;
  esac
  case "$name" in accepting*) pod='' ;; *) pod="${run:+Pod/carry-acme--${run} }" ;; esac
  expect "${name}: ${run:-none}" "$(claims)" "${run:+PersistentVolumeClaim/move-acme--${run} }${pod}"
done
state copied
expect "the Job writes into it, beside carry" "$(mounts "$MJOB")" "move-acme--in-123456789 false /move false move-acme--in-123456789"
expect "claim and Pod in one wave, before the Jobs" "$(jwave 'select(.kind == "PersistentVolumeClaim")') $(jwave 'select(.kind == "Pod")') $(jwave "$MJOB") $(jwave "$EJ")" "3 3 8 9"
expect "a class that deletes the volume with the claim" "$(q 'select(.kind == "PersistentVolumeClaim") | .spec.storageClassName + " " + (.metadata.annotations["argocd.argoproj.io/sync-options"] // "no mark")')" "move-files no mark"
expect "carry has no token, no Secret and no other volume" "$(q 'select(.kind == "Pod") | (.spec.automountServiceAccountToken | tostring) + " " + (.spec.volumes | map(keys | join(",")) | join(" ")) + " " + (.spec.containers[0].args | join(" ")) + " " + .metadata.labels["tenant.cad/network"]')" "false name,persistentVolumeClaim --mode carry none"
expect "the run erasures: the folder and what was accepted, nothing else" "$(q "${EJ} | .metadata.name + \" \" + (.spec.template.spec.containers[0].args | join(\" \"))")" "move-acme--erasures-123456789 --mode erasures --tenant acme --generation 5 --stop 123456789 --source-generation 3 --source-result ${RESULT} --move-folder /move"
expect "it has no account, token, network or CA" "$(q "${EJ} | .spec.template | (.spec.serviceAccountName // \"none\") + \" \" + (.spec.automountServiceAccountToken | tostring) + \" \" + .metadata.labels[\"tenant.cad/network\"] + \" \" + (.spec.volumes | map(.name) | join(\",\"))")" "none false none tmp,move"
expect "it shares the claim of the run in" "$(mounts "$EJ")" "move-acme--in-123456789 false /move false move-acme--in-123456789"
state rehearsal-target
expect "a rehearsal has no run erasures" "$(q "${EJ} | .metadata.name")" ""
state accepting
expect "at the acceptance the provisioning Job reads it, and nobody writes" "$(mounts "$PJOB")" "move-acme--in-123456789 true /move true move-acme--in-123456789"
expect "with its argument" "$(pargs | grep -o -- '--source-generation.*')" "--source-generation 3 --move-folder /move --db-ca-file /db-ca/ca.crt"
expect "no Job of the move: copied stays in the file" "$(q 'select(.metadata.labels["app.kubernetes.io/component"] == "move") | .metadata.name')" ""
accepting="$(q "${PJOB} | .metadata.name")"
state accepted
expect "reported: another Job, without the folder" "$([ "$(q "${PJOB} | .metadata.name")" != "$accepting" ] && echo differs) $(pargs | grep -c -- '--move-folder' || true)" "differs 0"
state accepting-suspended
expect "accepted while closed: the folder waits, no Job" "$(q 'select(.kind == "Job") | .metadata.name') $(login)" " false"
changed accepting 's/^lifecycle:.*/lifecycle: "purge"/'
expect "a purge takes it along" "$(claims)" ""

CASE="a file that closes always renders"
closed() { expect "$1" "$(login) $(delivery acme) $(q "$(sel Namespace tenant-acme) | .metadata.labels[\"tenant.cad/lifecycle\"]")" "$2  suspended"; }
changed rehearsal-source 's/^lifecycle:.*/lifecycle: "suspended"/'
closed "suspended during a rehearsal, the field left in the file" "false"
expect "and its Job goes" "$(changed rehearsal-source 's/^lifecycle:.*/lifecycle: "suspended"/' --set-string platform.part=rehearsal; all_objects)" ""
changed rehearsal-source 's/^lifecycle:.*/lifecycle: "purge"/'
expect "a purge with the field left in the file" "$(q "$(sel Database tenant-acme) | .spec.ensure")" "absent"
for drop in stop arrival encryptedColumns; do changed departing-suspended "/^${drop}:/d"; closed "departing without ${drop}" "true"; done
expect "and without the Job that needs it" "$(changed departing-suspended '/^arrival:/d'; mname)" ""
changed arriving-suspended '/^arrivalChart:/d'; closed "arriving without arrivalChart" "true"
{ cat "${EXAMPLES}/departed.yaml"; echo 'rehearsal: {"stop": 1}'; } > "${TMP}/left.values"; from_file "${TMP}/left.values"; closed "departed, with a rehearsal left in the file" "false"
{ sed 's/^stop:.*/&\nrehearsal: {"stop": 1}/' "${EXAMPLES}/departing.yaml"; } > "${TMP}/left.values"; from_file "${TMP}/left.values"
expect "a stop with a rehearsal left in the file: the Job of the stop only" "$(mname)" "move-acme--out-123456789"

CASE="move names"
objects_of() { sed "s/^id:.*/id: \"$2\"/" "${EXAMPLES}/$1.yaml" > "${TMP}/names.values"; from_file "${TMP}/names.values" "${@:3}"; objects; q '.spec.template.spec.containers[0].args[]' | grep -E '^(moves/|data/)?tenant[_-]' | grep -vx tenant-move | sort -u || true; } # tenant-move is OpenBao's role
for f in departing copied rehearsal-target prepared prepared-old-copy rehearsal-source accepting; do
  { objects_of "$f" acme; objects_of "$f" acme --set-string platform.part=rehearsal; } | sort -u > "${TMP}/names-acme"
  for word in move rehearsal pair out in out-2 in-5 move-5; do
    expect "${f}: no object, database, key or entry shared by acme and acme-${word}" \
      "$({ objects_of "$f" "acme-${word}"; objects_of "$f" "acme-${word}" --set-string platform.part=rehearsal; } | sort -u | comm -12 "${TMP}/names-acme" - | tr '\n' ' ')" ""
  done
done
long="$(printf 'a%.0s' $(seq 30))"
for f in departing copied rehearsal-target rehearsal-source; do
  sed "s/^id:.*/id: \"${long}\"/" "${EXAMPLES}/${f}.yaml" > "${TMP}/long.values"; from_file "${TMP}/long.values" --set-string "platform.part=$([ "$f" = rehearsal-source ] && echo rehearsal || echo tenant)"
  expect "${f}: a Job's name fits, with the longest id" "$(q 'select(.kind == "Job" or .kind == "Pod" or .kind == "PersistentVolumeClaim") | .metadata.name | select(length > 63)')" ""
done

not_moved() { # not_moved <description> <word of the message> <example> <change>: refused for this reason
  CASE="refused move"
  expect "$1" "$(changed "$3" "$4" 2>&1 >/dev/null | grep -oF -- "$2" | head -1)" "$2"
}
not_moved "departing without the number of the stop" 'needs `stop`' departing '/^stop/d'
not_moved "departing without the target's record" 'needs `arrival`' departing '/^arrival/d'
not_moved "an old copy without the number of its last stop" 'needs `stop`' prepared-old-copy '/^stop/d'
not_moved "an old copy that is said not to be there" '/oldCopy' prepared-old-copy 's/^oldCopy.*/oldCopy: false/'
not_moved "arriving without the chart that the tenant runs" 'needs `arrivalChart`' arriving '/^arrivalChart/d'
not_moved "a tag instead of a digest" '/arrivalChart' arriving 's/^arrivalChart.*/arrivalChart: "1.6.1"/'
for field in result generation stop; do
  not_moved "the source's result without its ${field}" "'${field}'" copied "/^copied/{s/\"${field}\": (\"[a-z0-9]*\"|[0-9]+)(, )?//;s/, \\}/}/;}"
done
not_moved "a column that is not schema.table.column" '/encryptedColumns' departing 's/^encryptedColumns.*/encryptedColumns: "orders; drop"/'
for f in departing prepared prepared-old-copy arriving; do not_moved "a purge while ${f}" 'no purge while' "$f" 's/^lifecycle.*/lifecycle: "purge"/'; done
not_moved "a premium tenant (not built)" 'only a standard tenant' departing 's/^tier.*/tier: "premium"/'

CASE="OpenBao over TLS"
# In every render of the example files and of this script: no address without TLS, nothing that leaves the check out, and
# each Job that signs in to OpenBao has the certificate of its CA, from the platform's Secret and at the place it names.
bao_jobs() { q 'select(.kind == "Job") | .spec.template.spec as $s | select($s.containers[0].args | contains(["--openbao-address"])) | ($s.containers[0].args | join(" ") | capture("(?P<a>--openbao-address [^ ]*) (?P<c>--openbao-ca-file [^ ]*)") | .a + " " + .c) + " " + ([$s.volumes[] | select(.name == "openbao-ca") | .secret.secretName + ":" + (.secret.items | map(.key + ">" + .path) | join(","))] | join("+")) + " " + ([$s.containers[0].volumeMounts[] | select(.name == "openbao-ca") | .mountPath + "(" + (.readOnly | tostring) + ")"] | join("+"))'; }
GOOD_JOB='--openbao-address https://openbao.openbao.svc.cluster.local.:8200 --openbao-ca-file /openbao-ca/ca.crt openbao-ca-cert:ca.crt>ca.crt /openbao-ca(true)'
jobs_seen=0
for f in "${TMP}"/t-*.yaml "${HERE}"/../../gitops/tenants/examples/*.yaml; do
  OUT="$f"
  case "$f" in "${TMP}"/*) ;; *)
    OUT="${TMP}/bao-$(basename "$f")"; id="$(yq -r .id "$f")"
    helm template t "$HERE" -n "tenant-${id}" -f "$f" -f "${HERE}/values.yaml" -f "${HERE}/testdata/cluster.yaml" --set-string "expectedId=${id},expectedCluster=in-cluster" > "$OUT" ;;
  esac
  expect "$(basename "$f"): no address of OpenBao without TLS, no skip of the check" "$(grep -niE 'http://[^ "]*openbao|skip.?(tls.?)?verify|insecure|tls.?disable' "$OUT" || true)" ""
  while read -r job; do if [ -n "$job" ]; then jobs_seen=$((jobs_seen + 1)); expect "$(basename "$f"): a Job that signs in" "$job" "$GOOD_JOB"; fi; done <<<"$(bao_jobs)"
done
expect "Jobs that sign in were looked at" "$([ "$jobs_seen" -gt 20 ] && echo yes || echo "only ${jobs_seen}")" "yes"
render acme standard active
expect "a tenant's SecretStore: the address, the CA of the platform, and no other setting of TLS" "$(q "$(sel SecretStore openbao) | .spec.provider.vault | [.server, .caBundle, (keys | sort | join(\",\"))] | join(\" \")")" \
  "https://openbao.openbao.svc.cluster.local.:8200 $(yq -r .platform.openbao.caBundle "${HERE}/testdata/cluster.yaml") auth,caBundle,path,server,version"
# The name that this state had before the Jobs knew the CA of OpenBao: a Job's template cannot change under its name.
expect "a Job of this chart does not have the name of the one before it" "$(q "${PJOB} | .metadata.name" | grep -c "^provision-acme-fca3a3f6$" || true)" "0"
tenant_file acme standard active > "${TMP}/no-bao.values"
bao_without() { helm template t "$HERE" -f "${TMP}/no-bao.values" -f "${HERE}/values.yaml" -f "${HERE}/testdata/cluster.yaml" --set-string "expectedId=acme,expectedCluster=in-cluster,$1" 2>&1 >/dev/null | grep -oF -- "$2" | head -1; }
expect "no Secret with the CA: refused" "$(bao_without platform.openbao.caSecret= 'platform.openbao.caSecret and caBundle are required')" "platform.openbao.caSecret and caBundle are required"
expect "no CA for the SecretStore: refused" "$(bao_without platform.openbao.caBundle= 'platform.openbao.caSecret and caBundle are required')" "platform.openbao.caSecret and caBundle are required"
expect "an address without TLS: refused" "$(bao_without platform.openbao.address=http://openbao.openbao.svc.cluster.local.:8200 'platform.openbao.address has to begin with https://')" "platform.openbao.address has to begin with https://"

CASE="CA of the database server"
# What a Job mounts, as path=Secret:keys, and its arguments about a CA.
mounted() { q "$1 | .spec.template.spec as \$s | \$s.volumes[] | select(has(\"secret\") and .name != \"openbao-ca\") | .name as \$n | (\$s.containers[0].volumeMounts[] | select(.name == \$n) | .mountPath + \"(\" + (.readOnly | tostring) + \")\") + \"=\" + .secret.secretName + \":\" + (.secret.items | map(.key) | join(\",\"))" | tr '\n' ' '; }
ca_args() { q "$1 | .spec.template.spec.containers[0].args | join(\" \")" | grep -oE -- '--(source-)?db-ca-file [^ ]*' | tr '\n' ' ' || true; }
OWN='--db-ca-file /db-ca/ca.crt '
SHARED='/db-ca(true)=shared-ca-cert:ca.crt '
for life in active purge; do
  render acme standard "$life"
  expect "standard, ${life}: the shared server's" "$(ca_args "$PJOB")$(mounted "$PJOB")" "${OWN}${SHARED}"
done
expect "the Job that ends the sessions" "$(ca_args "$EJOB")$(mounted "$EJOB")" "${OWN}${SHARED}"
for life in active purge; do
  render globex premium "$life"
  expect "premium, ${life}: that of its own server" "$(ca_args "$PJOB")$(mounted "$PJOB")" "${OWN}/db-ca(true)=ca-tenant-globex:ca.crt "
done
on_server globex premium active tenant-globex--inc43
expect "a recovered server has another CA" "$(mounted "$PJOB")$(q "$(sel ExternalSecret ca-tenant-globex--inc43) | .spec.data[0].remoteRef.key")" "/db-ca(true)=ca-tenant-globex--inc43:ca.crt tenant-globex--inc43-ca"
for phase in standard-to-premium standard-to-premium-retire; do
  render acme premium active 1 "$phase"
  expect "${phase}: two servers, two CAs" "$(ca_args "$PJOB")$(mounted "$PJOB")" "${OWN}--source-db-ca-file /source-db-ca/ca.crt /db-ca(true)=ca-tenant-acme:ca.crt /source-db-ca(true)=shared-ca-cert:ca.crt "
  case "$phase" in *retire) job="$EJOB" ;; *) job="$FJOB" ;; esac
  expect "${phase}: the Job on the source gets the source's" "$(ca_args "$job")$(mounted "$job")" "${OWN}${SHARED}"
done
render acme premium active 1 standard-to-premium
expect "copy phase: the copy of the CA comes after the server that makes it" "$(wave_of "$(sel Cluster tenant-acme)") $(wave_of "$(sel ExternalSecret ca-tenant-acme)") $(wave_of "$PJOB")" "5 6 6"
render globex premium active
expect "waves: server, copy of its CA, Job" "$(wave_of "$(sel Cluster tenant-globex)") $(wave_of "$(sel ExternalSecret ca-tenant-globex)") $(wave_of "$PJOB")" "1 2 4"
expect "the copy holds ca.crt and nothing else" "$(q "$(sel ExternalSecret ca-tenant-globex) | .metadata.namespace + \" \" + (.spec.data | map(.secretKey + \"<\" + .remoteRef.key + \"/\" + .remoteRef.property) | join(\",\")) + \" \" + ((.spec.dataFrom // []) | length | tostring)")" "provisioning ca.crt<tenant-globex-ca/ca.crt 0"
expect "its reader may get that one Secret and nothing else" \
  "$(q "$(sel Role ca-reader-globex) | .metadata.namespace + \" \" + (.rules | length | tostring) + \" \" + (.rules[0].resources | join(\",\")) + \" \" + (.rules[0].resourceNames | join(\",\")) + \" \" + (.rules[0].verbs | join(\",\"))") $(q 'select(.kind == "RoleBinding" and (.subjects[] | select(.name == "ca-reader-globex"))) | .metadata.namespace + "/" + .roleRef.name')" "tenant-globex 1 secrets tenant-globex-ca get tenant-globex/ca-reader-globex"
expect "no Job runs as the reader, or mounts the Secret with the private key" "$(q 'select(.kind == "Job") | .spec.template.spec | .serviceAccountName + " " + ([.volumes[] | select(has("secret")) | .secret.secretName] | join(","))')" "provisioner openbao-ca-cert,ca-tenant-globex"
# OpenBao gives the role of a move to every account tenant-* in this namespace.
expect "the reader's name does not take the role of a move" "$(q 'select(.kind == "ServiceAccount" and .metadata.namespace == "provisioning") | .metadata.name' | grep -c '^tenant-' || true)" "0"
objects > "${TMP}/names-ca"
for word in ca cert reader; do
  render "globex-${word}" premium active
  expect "no object shared by globex and globex-${word}" "$(objects | comm -12 "${TMP}/names-ca" - | tr '\n' ' ')" ""
done
render globex premium suspended
expect "suspended: no Job, so no copy" "$(q "$(sel ExternalSecret ca-tenant-globex) | .metadata.name")" ""
state refused-prepared
expect "a Job that does not connect gets none" "$(ca_args "$PJOB")$(mounted "$PJOB")" ""
for tier in standard premium; do
  tenant_file acme "$tier" active > "${TMP}/no-ca.values"
  expect "no CA in the values, ${tier}: refused" "$(helm template t "$HERE" -f "${TMP}/no-ca.values" -f "${HERE}/values.yaml" --set platform.apiServer.cidr=192.0.2.10/32 --set-string expectedId=acme,expectedCluster=in-cluster 2>&1 >/dev/null | grep -o 'platform.sharedDatabase.caSecret is required' | head -1)" "platform.sharedDatabase.caSecret is required"
done

# --------------------------------------------------- the product's own Application
# Its account and rights are the platform's part, and outlive the Application of the platform's part: so the
# product's can always delete what it made. The same for the guardrails, but at a purge the namespace takes them.
CASE="the product's Application"
render acme standard active
expect "its account has no token in any Pod" "$(q "$(sel ServiceAccount product-deployer) | .metadata.namespace + \" \" + (.automountServiceAccountToken | tostring)")" "tenant-acme false"
binding() { q "$(sel RoleBinding "$1") | .metadata.namespace + \" \" + .roleRef.kind + \"/\" + .roleRef.name + \" \" + (.subjects | map(.kind + \"/\" + .namespace + \"/\" + .name) | join(\",\"))"; }
expect "the account gets the right of a product, here only" "$(binding product-deployer)" "tenant-acme ClusterRole/tenant-product-deployer ServiceAccount/tenant-acme/product-deployer"
expect "tenant-manager may list the Pods, here only" "$(binding tenant-manager-pods)" "tenant-acme ClusterRole/tenant-pods-reader ServiceAccount/control-plane/tenant-manager"
render acme standard active 1 "" ; helm template tenant-acme "$HERE" -n tenant-acme -f "${OUT}.values" -f "${HERE}/values.yaml" -f "${HERE}/testdata/cluster.yaml" \
  --set-string expectedId=acme,expectedCluster=in-cluster,platform.controlPlane.namespace=cp,platform.controlPlane.serviceAccount=tm > "${TMP}/cp.yaml"; OUT="${TMP}/cp.yaml"
expect "the service's account is the platform's to name" "$(binding tenant-manager-pods)" "tenant-acme ClusterRole/tenant-pods-reader ServiceAccount/cp/tm"
expect "neither account nor binding in a namespace of the platform" "$(q 'select(.metadata.name == "product-deployer" or .metadata.name == "tenant-manager-pods") | .metadata.namespace' | sort -u)" "tenant-acme"

GUARDS='LimitRange/tenant-defaults NetworkPolicy/default-deny ResourceQuota/tenant-quota '
of_two() { q "select((.kind + \"/\" + .metadata.name) as \$k | \"$1\" | split(\" \") | contains([\$k])) | .kind + \"/\" + .metadata.name + \"=\" + (.metadata.annotations[\"argocd.argoproj.io/sync-options\"] // \"none\") + \"+\" + (.metadata.annotations[\"argocd.argoproj.io/compare-options\"] // \"none\") + \"@\" + .metadata.annotations[\"argocd.argoproj.io/sync-wave\"]" | sort | tr '\n' ' '; }
expected_marks() { local o out=''; for o in $1; do out="${out}${o}=$2@$3 "; done; printf '%s' "$out"; }
outlive() { # outlive <description>: in the state of OUT
  local life; life="$(q 'select(.kind == "Namespace") | .metadata.labels["tenant.cad/lifecycle"]')"
  if [ -z "$life" ]; then expect "$1: no namespace, none of them" "$(of_two "$ACCESS")$(of_two "$GUARDS")" ""; return; fi
  expect "$1: account and rights, right after the namespace" "$(of_two "$ACCESS")" "$(expected_marks "$ACCESS" "${MARKS}+IgnoreExtraneous" -1)"
  if [ "$life" = purge ]; then expect "$1: the guardrails go with the namespace" "$(of_two "$GUARDS")" "$(expected_marks "$GUARDS" none+none 0)"
  else expect "$1: the guardrails outlive the Application" "$(of_two "$GUARDS")" "$(expected_marks "$GUARDS" "${MARKS}+IgnoreExtraneous" 0)"; fi
}
for tier in standard premium; do for life in active suspended purge; do render acme "$tier" "$life"; outlive "${tier} ${life}"; done; done
for move in standard-to-premium standard-to-premium-retire; do for life in active suspended purge; do render acme premium "$life" 1 "$move"; outlive "${move} ${life}"; done; done
for f in "$EXAMPLES"/*.yaml; do from_file "$f"; outlive "$(basename "$f" .yaml)"; done
state rehearsal-source --set-string platform.part=rehearsal; outlive "the rehearsal's Application"

# The product waits for the platform's part: that is for the product's chart. Here the word changes nothing, so
# taking it out makes no Job again.
CASE="productWaits"
for tier in standard premium; do
  render acme "$tier" active; was="$(cat "$OUT")"
  { cat "${OUT}.values"; echo 'productWaits: true'; } > "${TMP}/waits.values"; from_file "${TMP}/waits.values"
  expect "${tier}: the same objects, the same Jobs" "$([ "$(cat "$OUT")" = "$was" ] && echo same || echo changed)" "same"
done
render acme premium active 1 standard-to-premium; was="$(cat "$OUT")"
{ cat "${OUT}.values"; echo 'productWaits: true'; } > "${TMP}/waits.values"; from_file "${TMP}/waits.values"
expect "in a tier change too" "$([ "$(cat "$OUT")" = "$was" ] && echo same || echo changed)" "same"

# --------------------------------------------------- the logins of the releases (ADR 0014)
# Without the fields `logins` and `loginsLeave` a tenant gets, to the letter, what it got before they were there:
# the chart goes to every tenant at once, and a Job whose template changes under its name makes the sync fail.
# testdata/without-logins.sha256 has the SHA-256 of the text of each state. 53 of the 60 were made with the chart before that
# change. The other seven were made again after it, with commit 5b4ff11, which gave the account of a move a Role of its own for
# the owner's Secret, `move-tenant-<id>--owner`: departing, departing-suspended, arriving, arriving-suspended, copied,
# rehearsal-source and rehearsal-target. So those seven do not prove that nothing else changed in them.
# After another, wanted change of the chart: `tests.sh <tmpdir> --record` writes it again. Read first which states
# change, and whether a Job among them has a new name (tenant.stateDigest).
CASE="without a list"
every_state() { # every_state <directory>: each state without a list, as text, in a file of its own
  local tier life move f name part
  mkdir -p "$1"
  for life in active suspended purge; do
    for tier in standard premium; do render acme "$tier" "$life"; cp "$OUT" "$1/${tier}-${life}"; done
    for move in standard-to-premium standard-to-premium-retire; do render acme premium "$life" 1 "$move"; cp "$OUT" "$1/${move}-${life}"; done
    on_server acme premium "$life" tenant-acme--inc43; cp "$OUT" "$1/recovered-server-${life}"
  done
  on_server acme premium active tenant-acme--inc43 "${TMP}/backup.yaml"; cp "$OUT" "$1/recovered-server-with-an-archive"
  for f in "$EXAMPLES"/*.yaml; do for part in tenant rehearsal; do
    name="$(basename "$f" .yaml)"; from_file "$f" --set-string "platform.part=${part}"; cp "$OUT" "$1/example-${name}-${part}"
  done; done
}
every_state "${TMP}/without"
sums() { (cd "${TMP}/without" && for f in *; do printf '%s %s\n' "$(shasum -a 256 < "$f" | cut -d' ' -f1)" "$f"; done); }
RECORD="${HERE}/testdata/without-logins.sha256"
if [ "${2:-}" = --record ]; then sums > "$RECORD"; echo "  recorded: ${RECORD}"; fi
expect "states that are not, to the letter, what they were" "$(sums | diff "$RECORD" - | sed -n 's/^> [0-9a-f]* //p;s/^< [0-9a-f]* /not there or changed: /p' | sort -u | tr '\n' ' ')" ""
expect "states looked at" "$(wc -l < "$RECORD" | tr -d ' ')" "60"

# --- with a list. The names are those of design section 7.1, which the provisioner, tenant-manager and the product use too.
REQUEST=5f0c9a3e # of the change that the file is from; another one, or none: `REQUEST=... listed ...`
listed() { # listed <values file> <logins as JSON, or -> <loginsLeave as JSON, or -> [helm arguments]  -> sets OUT
  { cat "$1"; [ "$2" = - ] || echo "logins: $2"; [ "$3" = - ] || echo "loginsLeave: $3"; [ "$2$3" = -- ] || [ -z "$REQUEST" ] || echo "loginsRequest: \"${REQUEST}\""; } > "${TMP}/listed.values"
  from_file "${TMP}/listed.values" "${@:4}"
}
base() { # base <state>: the values file of a standard tenant's state, without a list
  case "$1" in active|suspended|purge) tenant_file acme standard "$1" > "${TMP}/base.values"; echo "${TMP}/base.values" ;; *) echo "${EXAMPLES}/$1.yaml" ;; esac
}
STATES="active suspended purge $(cd "$EXAMPLES" && for f in *.yaml; do printf '%s ' "${f%.yaml}"; done)"
# Everything in `data` that belongs to a login or to a pair of the owner: kind/name=marks.
in_data() { q "select(.metadata.namespace == \"data\" and (.metadata.name | test(\"$1\"))) | .kind + \"/\" + .metadata.name + \"=\" + (.metadata.annotations[\"argocd.argoproj.io/sync-options\"] // \"none\") + \"@\" + .metadata.annotations[\"argocd.argoproj.io/sync-wave\"]" | sort | tr '\n' ' '; }
three() { echo "DatabaseRole/tenant-acme--r-$1=$2@1"; echo "ExternalSecret/tenant-acme--r-$1-db=$2@1"; echo "Password/tenant-acme--r-$1-db=$2@1"; }
two() { echo "ExternalSecret/$1=$2@1"; echo "Password/$1=$2@1"; }
members() { q "$(sel DatabaseRole tenant-acme) | (.spec.inRoles // []) | join(\",\")"; }
owner_secret() { q "$(sel DatabaseRole tenant-acme) | .spec.passwordSecret.name"; }
may_log_in() { q 'select(.kind == "DatabaseRole" and (.metadata.name | test("--r-"))) | .spec.name + "=" + (.spec.login | tostring)' | sort | tr '\n' ' '; }
flag() { q "$1 | .spec.template.spec.containers[0].args | join(\" \")" | grep -oE -- "$2 [^ ]*" | tr '\n' ' ' || true; } # flag <job> <argument>
readable() { q "$(sel Role provision-tenant-acme) | .rules[0].resourceNames | join(\",\")"; }
sorted() { sort | tr '\n' ' '; }

CASE="a list in every state"
for s in $STATES; do
  from_file "$(base "$s")"
  there="$(q "$(sel Database tenant-acme) | .metadata.name")"; marks="$(q "$(sel Database tenant-acme) | .metadata.annotations[\"argocd.argoproj.io/sync-options\"] // \"none\"")"
  open=false; [ -z "$(q "$(sel ExternalSecret db-credentials) | .metadata.name")" ] || open=true
  provision="$(flag "$PJOB" --mode)"
  listed "$(base "$s")" '["1.8", "1.7", "owner"]' '["1.5"]'
  if [ -z "$there" ]; then
    expect "${s}: nothing of the tenant is there, no login either" "$(in_data '--')$(may_log_in)" ""
  else
    expect "${s}: each login has its three objects, marked as the database is; the one that leaves has no mark" "$(in_data '--r-|--owner-db')" "$({ three 1-8 "$marks"; three 1-7 "$marks"; three 1-5 none; } | sorted)"
    expect "${s}: they are open only with the product" "$(may_log_in)" "tenant_acme__r_1_5=${open} tenant_acme__r_1_7=${open} tenant_acme__r_1_8=${open} "
    expect "${s}: the owner is a member of every one" "$(members)" "tenant_acme__r_1_8,tenant_acme__r_1_7,tenant_acme__r_1_5"
    expect "${s}: the provisioner reads the owner's Secret and those of the list" "$(readable)" "tenant-acme-db,tenant-acme--r-1-8-db,tenant-acme--r-1-7-db"
  fi
  case "$provision" in
    '--mode provision ') want='--logins 1.8,1.7,owner ' ;; '--mode deprovision ') want='--logins 1.8,1.7,owner,1.5 ' ;; *) want='' ;;
  esac
  expect "${s}: what the provisioning Job is told (${provision:-no Job})" "$(flag "$PJOB" --logins)" "$want"
  case "$s" in purge|departed-purge|*-old-copy|refused|departing|departing-suspended) want='--logins 1.8,1.7,owner,1.5 ' ;; *) want='' ;; esac
  expect "${s}: and the Jobs that end every session" "$(flag "$EJOB" --logins)$(flag "$MJOB" --logins)" "$want"
  delivered=''; [ "$open" = false ] || delivered='ExternalSecret/db-1-7 ExternalSecret/db-1-8 ExternalSecret/db-ca ExternalSecret/db-credentials SecretStore/database-ca SecretStore/openbao '
  expect "${s}: what the product gets" "$(delivery acme)" "$delivered"
done

# Whatever closes a tenant, before or after a file of a list: it names every login that exists.
CASE="the closing file names every login that the open one names"
logins_named() { q 'select(.kind == "DatabaseRole" and (.metadata.name | test("--r-"))) | .metadata.name' | sorted; }
for lists in '["1.8", "1.7", "owner"]|["1.5"]' '["1.8"]|-' '["1.8", "1.7", "1.6"]|["owner", "1.5"]' '-|["1.5"]'; do
  listed "$(base active)" "${lists%|*}" "${lists#*|}"; names="$(logins_named)"; expect "control: some" "$([ -n "$names" ] && echo yes)" "yes"
  for s in suspended purge departing departing-suspended departed departed-purge accepting-suspended called-off-suspended; do
    listed "$(base "$s")" "${lists%|*}" "${lists#*|}"; expect "${lists}: ${s}" "$(logins_named)" "$names"
  done
done

CASE="a login"
listed "$(base active)" '["1.8", "1.10"]' -
expect "its role: the owner's restrictions, dropped with its object" "$(q "$(sel DatabaseRole tenant-acme--r-1-10) | .spec | (keys | sort | join(\",\")) + \" \" + .name + \" \" + .databaseRoleReclaimPolicy + \" \" + (.connectionLimit | tostring) + \" \" + ([.superuser, .createdb, .createrole] | map(tostring) | join(\",\")) + \" \" + .passwordSecret.name + \" \" + .cluster.name")" \
  "cluster,connectionLimit,createdb,createrole,databaseRoleReclaimPolicy,inherit,login,name,passwordSecret,superuser tenant_acme__r_1_10 delete 20 false,false,false tenant-acme--r-1-10-db shared"
expect "its password: once, never rewritten, under its own name" "$(q "$(sel ExternalSecret tenant-acme--r-1-10-db) | .spec | .refreshPolicy + \" \" + (.target.immutable | tostring) + \" \" + .target.name + \" \" + .target.template.data.username + \" \" + .target.template.metadata.labels[\"cnpg.io/reload\"] + \" \" + .dataFrom[0].sourceRef.generatorRef.name")" \
  "CreatedOnce true tenant-acme--r-1-10-db tenant_acme__r_1_10 true tenant-acme--r-1-10-db"
expect "what the product gets of it: its property of the entry of all logins" "$(q "$(sel ExternalSecret db-1-10) | .spec.target.name + \" \" + .spec.dataFrom[0].extract.key + \" \" + .spec.dataFrom[0].extract.property")" "db-1-10 tenants/tenant-acme/logins r-1-10"
expect "waves: passwords and logins, the owner, the Job, what reads its work" \
  "$(jwave "$(sel DatabaseRole tenant-acme--r-1-10)") $(jwave "$(sel DatabaseRole tenant-acme)") $(jwave "$PJOB") $(jwave "$(sel ExternalSecret db-1-10)") $(jwave "$(sel ExternalSecret db-credentials)")" "1 2 4 6 6"

CASE="the server's certificate for the product"
expect "one more reader of the copy without a key" "$(q "select(.kind == \"RoleBinding\" and .metadata.name == \"db-ca-tenant-acme\") | .metadata.namespace + \" \" + .roleRef.kind + \"/\" + .roleRef.name + \" \" + (.subjects | map(.kind + \"/\" + .namespace + \"/\" + .name) | join(\",\"))")" "data Role/shared-ca-reader ServiceAccount/tenant-acme/tenant-secrets"
expect "ca.crt and nothing else, every hour" "$(q "$(sel ExternalSecret db-ca) | .spec | .refreshInterval + \" \" + .secretStoreRef.name + \" \" + .target.name + \" \" + (.data | map(.secretKey + \"<\" + .remoteRef.key + \"/\" + .remoteRef.property) | join(\",\")) + \" \" + (has(\"dataFrom\") | tostring)")" "1h database-ca db-ca ca.crt<shared-ca-public/ca.crt false"
expect "the store reads \`data\` as the tenant's own account" "$(q "$(sel SecretStore database-ca) | .spec.provider.kubernetes | .remoteNamespace + \" \" + .auth.serviceAccount.name + \" \" + .server.url")" "data tenant-secrets https://kubernetes.default.svc"
listed "$(base active)" '["owner"]' -
expect "not for a tenant that has only the owner" "$(delivery acme)$(q 'select(.kind == "RoleBinding" and .metadata.namespace == "data") | .metadata.name')" "ExternalSecret/db-credentials SecretStore/openbao provision-tenant-acme"
expect "and the owner is in no role" "$(q "$(sel DatabaseRole tenant-acme) | .spec | has(\"inRoles\")")" "false"

# The name of the Job says which change it served, and not only which list: a list may be taken back to the one before it,
# whose Job has run and is still there where a sync failed. Under the same name that one would vouch for what it never saw.
CASE="each change of a list has a Job of its own"
job_of() { q "${PJOB} | ... comments=\"\""; } # a comment may be of the template behind it
said() { yq 'del(.metadata.name) | del(.metadata.labels["tenant.cad/logins-request"])' <<<"$1"; } # said <job>: all but the name and the label
digest() { printf '%s' "$1" | shasum -a 256 | cut -c1-8; }
# Not the Job of a move: that has the number of the stop, and no move begins while a list waits.
state_jobs() { q "select(.kind == \"Job\" and (.metadata.name | test(\"^move-\") | not)) | $1" | sort; }
listed "$(base active)" '["1.8", "1.7"]' -; one="$(job_of)"
REQUEST=12345678 listed "$(base active)" '["1.8", "1.7"]' -; two="$(job_of)"
expect "the same list again: another name" "$([ "$(yq .metadata.name <<<"$one")" != "$(yq .metadata.name <<<"$two")" ] && echo differs)" "differs"
expect "and another label, also of digits alone" "$(for j in "$one" "$two"; do yq -r '.metadata.labels | .["tenant.cad/logins"] + " " + .["tenant.cad/logins-request"] + " " + (.["tenant.cad/logins-request"] | tag)' <<<"$j"; done | tr '\n' ' ')" "$(digest 1.7,1.8) 5f0c9a3e !!str $(digest 1.7,1.8) 12345678 !!str "
expect "and nothing else, so what the Job is told does not change" "$([ -n "$one" ] && [ "$(said "$one")" = "$(said "$two")" ] && echo same)" "same"
for s in $STATES; do for lists in '["1.8", "1.7"]|-' '["1.8", "1.7"]|["1.5"]' '-|["1.5"]'; do
  listed "$(base "$s")" "${lists%|*}" "${lists#*|}"; one="$(state_jobs .metadata.name)"
  expect "${s}, ${lists}: the change is on each Job that names its state" "$(state_jobs '.metadata.labels["tenant.cad/logins-request"]' | sort -u)" "$([ -z "$one" ] || echo "$REQUEST")"
  expect "${s}, ${lists}: and on nothing else" "$(q 'select(.metadata.labels | has("tenant.cad/logins-request")) | .kind' | sort -u)$(q 'select(.kind == "Job" and (.metadata.name | test("^move-"))) | .metadata.labels["tenant.cad/logins-request"]' | sed '/^null$/d')" "$([ -z "$one" ] || echo Job)"
  REQUEST=12345678 listed "$(base "$s")" "${lists%|*}" "${lists#*|}"
  expect "${s}, ${lists}: no Job of one change has the name of a Job of another" "$(comm -12 <(echo "$one") <(state_jobs .metadata.name) | sed '/^$/d')" ""
done; done
# A file that was restored may have a list and no change. It has to render, or nobody could close the tenant.
for s in active suspended purge; do for lists in '["1.8", "1.7"]|-' '["1.8", "1.7"]|["1.5"]' '-|["1.5"]'; do
  listed "$(base "$s")" "${lists%|*}" "${lists#*|}"; one="$(state_jobs .metadata.name)"; others="$(q 'select(.kind != "Job")')"
  REQUEST='' listed "$(base "$s")" "${lists%|*}" "${lists#*|}"
  expect "${s}, ${lists}, a file without its change: all else is the same" "$([ -n "$others" ] && [ "$(q 'select(.kind != "Job")')" = "$others" ] && echo same)" "same"
  expect "${s}, ${lists}, a file without its change: its Jobs, under other names, without the label" "$(state_jobs .metadata.name | wc -l | tr -d ' ') $(comm -12 <(echo "$one") <(state_jobs .metadata.name) | sed '/^$/d')$(state_jobs '.metadata.labels["tenant.cad/logins-request"]' | sed '/^null$/d')" "$(sed '/^$/d' <<<"$one" | wc -l | tr -d ' ') "
done; done
for s in suspended purge; do
  render acme premium "$s"; was="$(cat "$OUT")"; listed "${OUT}.values" '["1.8"]' -
  expect "premium, ${s}: closed as without a list" "$([ "$(cat "$OUT")" = "$was" ] && echo same || echo changed)" "same"
done
for bad in 'loginsRequest: "5f0c9a3e"' 'logins: ["1.8"]|loginsRequest: "5F0C9A3E"' 'logins: ["1.8"]|loginsRequest: "5f0c9a3"' 'logins: ["1.8"]|loginsRequest: "5f0c9a3e0"' 'logins: ["1.8"]|loginsRequest: "5f0c9a3e\n"' \
  'loginsLeave: ["1.5"]|loginsRequest: ""' 'logins: ["1.8"]|loginsRequest: 12345678' 'logins: ["1.8"]|loginsRequest: ["5f0c9a3e"]'; do
  { tenant_file acme standard active; tr '|' '\n' <<<"$bad"; } > "${TMP}/bad-request.values"
  expect "refused, by the schema: ${bad}" "$(helm template t "$HERE" -f "${TMP}/bad-request.values" -f "${HERE}/values.yaml" -f "${HERE}/testdata/cluster.yaml" --set-string expectedId=acme,expectedCluster=in-cluster 2>&1 >/dev/null | grep -c "at '/loginsRequest'\|dependenc\|anyOf")" "1"
done

# File 1 names the login that leaves; file 2 does not, and has the same Job: nothing runs again.
CASE="a login leaves in two files"
for lists in '["1.8", "1.7"]|["1.5"]' '["1.8", "1.7"]|["owner"]' '["1.8", "1.7", "owner"]|["1.5"]'; do
  listed "$(base active)" "${lists%|*}" "${lists#*|}"; one="$(job_of)"
  listed "$(base active)" "${lists%|*}" -; two="$(job_of)"
  expect "${lists}: file 2 has the Job of file 1: name, labels, all of it" "$([ -n "$one" ] && [ "$one" = "$two" ] && echo same || echo changed)" "same"
done
listed "$(base active)" '["1.8", "1.7"]' '["1.5"]'; one="$(job_of)"
listed "$(base active)" '["1.8", "1.7"]' -
expect "and the login is not in it any more" "$(in_data '1-5')$(members)" "tenant_acme__r_1_8,tenant_acme__r_1_7"
listed "$(base active)" '["1.9", "1.8", "1.7"]' -
expect "another list, another Job" "$([ "$(q "${PJOB} | .metadata.name")" != "$(yq -r .metadata.name <<<"$one")" ] && echo differs)" "differs"
# The order of a list is in the argument, so it has to be in the name: a Job cannot change.
listed "$(base active)" '["1.7", "1.8"]' -
expect "the same list in another order: another Job, the same label" "$([ "$(q "${PJOB} | .metadata.name")" != "$(yq -r .metadata.name <<<"$one")" ] && echo differs) $([ "$(job_label acme logins)" = "$(yq -r '.metadata.labels["tenant.cad/logins"]' <<<"$one")" ] && echo same)" "differs same"
listed "$(base purge)" '["1.8", "1.7"]' '["1.5"]'; one="$(q "${PJOB} | .metadata.name") $(q "${EJOB} | .metadata.name")"
listed "$(base purge)" '["1.8", "1.7"]' -
expect "at a purge the leaving logins are in the arguments, and so in the names" "$([ "$(q "${PJOB} | .metadata.name") $(q "${EJOB} | .metadata.name")" != "$one" ] && echo differs)" "differs"

# CloudNativePG sets the password again when the owner's object changes, and a stop for a move has closed that one.
CASE="a stop with a list"
listed "$(base active)" '["1.8", "1.7"]' - ; was="$(role_spec)"
for s in departing departing-suspended; do listed "$(base "$s")" '["1.8", "1.7"]' -; expect "${s}: nothing of the owner's role changes" "$([ "$(role_spec)" = "$was" ] && echo same || echo changed)" "same"; done

CASE="the digest of a list"
# The same value as in the tests of tenant-manager (S10): 1.7,1.8,owner, sorted by byte.
expect "the value that tenant-manager's test has for LoginList.Digest" "$(sed -n 's/.*Assert.Equal("\([0-9a-f]\{8\}\)", list.Digest).*/\1/p' "${HERE}/../../control-plane/tenant-manager/tests/TenantManager.Tests/TenantLoginsTests.cs")" "16da37d7"
listed "$(base active)" '["1.8", "1.7", "owner"]' '["1.5"]'
expect "on the Job, and on the owner's credential, which External Secrets then reads again" "$(job_label acme logins) $(q "$(sel ExternalSecret db-credentials) | .metadata.labels[\"tenant.cad/logins\"]")" "16da37d7 16da37d7"
listed "$(base purge)" '["1.8", "1.7", "owner"]' -
expect "on every Job that names its state" "$(q 'select(.kind == "Job") | .metadata.labels["tenant.cad/logins"]' | sorted)" "16da37d7 16da37d7 "
listed "$(base active)" '["1.10", "1.9"]' -
expect "by byte, not by number" "$(job_label acme logins)" "$(printf '1.10,1.9' | shasum -a 256 | cut -c1-8)"

# The owner leaves like a login, and its old password goes with file 2.
CASE="the owner leaves"
pairs() { in_data '^tenant-acme(--owner)?-db$'; }
listed "$(base active)" '["1.8", "1.7", "owner"]' -
expect "before: today's pair, with its marks" "$(owner_secret) $(pairs)" "tenant-acme-db $(two tenant-acme-db "$MARKS" | sorted)"
listed "$(base active)" '["1.8", "1.7"]' '["owner"]'
expect "file 1: the second pair, and the first without marks" "$(owner_secret) $(pairs)" "tenant-acme--owner-db $({ two tenant-acme--owner-db "$MARKS"; two tenant-acme-db none; } | sorted)"
expect "the Job works with the new password, and reads no other of the owner" "$(flag "$PJOB" --credential-secret)$(readable)" "--credential-secret data/tenant-acme--owner-db tenant-acme--owner-db,tenant-acme--r-1-8-db,tenant-acme--r-1-7-db"
expect "and is told that the owner is not in the list" "$(flag "$PJOB" --logins)" "--logins 1.8,1.7 "
expect "the second pair is the owner's" "$(q "$(sel ExternalSecret tenant-acme--owner-db) | .spec.target.name + \" \" + .spec.target.template.data.username + \" \" + .spec.dataFrom[0].sourceRef.generatorRef.name")" "tenant-acme--owner-db tenant_acme tenant-acme--owner-db"
listed "$(base active)" '["1.8", "1.7"]' -
expect "file 2: the old password is gone" "$(owner_secret) $(pairs)" "tenant-acme--owner-db $(two tenant-acme--owner-db "$MARKS" | sorted)"
listed "$(base active)" - '["1.8"]'
expect "no list is the owner: a login that leaves alone is still cleared by a Job" "$(owner_secret) $(flag "$PJOB" --logins)$(job_label acme logins) $(in_data '--r-')" "tenant-acme-db --logins owner null $(three 1-8 none | sorted)"
for s in purge departing departed prepared-old-copy; do
  listed "$(base "$s")" '["1.8"]' -
  expect "${s}: no Job names the old Secret of the owner" "$(q 'select(.kind == "Job") | .spec.template.spec.containers[0].args | join(" ")' | grep -c 'data/tenant-acme-db' || true)" "0"
done

# S3: a return with an old copy, and an arrival, with a list that lacks the owner.
CASE="a move with a list without the owner"
for s in prepared-old-copy refused-old-copy; do
  listed "$(base "$s")" '["1.8", "1.7"]' -
  expect "${s}: the logins and the owner's second pair go with the old copy" "$(in_data '--r-|-db$')" "$({ three 1-8 none; three 1-7 none; two tenant-acme--owner-db none; } | sorted)"
done
listed "$(base arriving)" '["1.8", "1.7"]' -
expect "arriving: made closed, with their marks, and no pair that would be left behind" "$(in_data '--r-|-db$') $(may_log_in)" "$({ three 1-8 "$MARKS"; three 1-7 "$MARKS"; two tenant-acme--owner-db "$MARKS"; } | sorted) tenant_acme__r_1_7=false tenant_acme__r_1_8=false "
listed "$(base opening)" '["1.8", "1.7"]' -
expect "opened: the same objects, open" "$(in_data '--r-|-db$') $(may_log_in)" "$({ three 1-8 "$MARKS"; three 1-7 "$MARKS"; two tenant-acme--owner-db "$MARKS"; } | sorted) tenant_acme__r_1_7=true tenant_acme__r_1_8=true "

# Argo CD does not wait for the last wave (trial 1 of the ADR's design, T7 of the split): a provisioning Job there would
# count as applied while it runs, and after it has failed.
CASE="something stands in a wave after the provisioning Job, wherever a product may open"
after_job() { yq -o=json -I=0 'select(.kind != null) | {"k": .kind, "c": .metadata.labels["app.kubernetes.io/component"], "w": (.metadata.annotations["argocd.argoproj.io/sync-wave"] // "0")}' "$OUT" | jq -rs '(map(select(.k == "Job" and .c == "provision").w | tonumber) | first) as $j | if $j == null then "no Job" elif any(.[]; (.w | tonumber) > $j) then "yes" else "last" end'; }
for s in $STATES; do for lists in '-|-' '["1.8", "owner"]|["1.5"]'; do
  listed "$(base "$s")" "${lists%|*}" "${lists#*|}"
  case "$s" in
    # Not in these, with a list or without: nothing opens in them, and whoever has to know (tenant-manager) asks for the
    # Job itself, by its labels. So here `Succeeded` says nothing about the Job.
    purge|departed-purge|prepared-old-copy|refused*|arriving) want=last ;;
    *) want=yes; [ -n "$(q "${PJOB} | .metadata.name")" ] || want='no Job' ;;
  esac
  expect "${s}, ${lists}" "$(after_job)" "$want"
done; done

# Every run of a move reads the owner's credential, and no other Secret (the provisioner's code, MoveProgram). So its account
# has a Role of its own in `data`; the provisioner's, which opens the logins too, is the provisioner's alone.
CASE="what the account of a move may read"
of_move() { q "$(sel Role move-tenant-acme--owner) | .metadata.namespace + \" \" + (.rules | length | tostring) + \" \" + (.rules[0].resources | join(\",\")) + \" \" + (.rules[0].resourceNames | join(\",\")) + \" \" + (.rules[0].verbs | join(\",\"))"; }
# Every Secret that a Role bound to the account opens to it, wherever.
opened() { q 'select(.kind == "RoleBinding" and (.subjects[] | select(.name == "tenant-acme"))) | .metadata.namespace + "/" + .roleRef.name' | while IFS=/ read -r ns role; do [ -z "$role" ] || q "select(.kind == \"Role\" and .metadata.namespace == \"${ns}\" and .metadata.name == \"${role}\") | .rules[] | select(.resources | contains([\"secrets\"])) | \"${ns}/\" + (.resourceNames // [\"every one\"] | join(\",\"))"; done | tr '\n' ' '; }
for s in $STATES; do for lists in '-|-|tenant-acme-db' '["1.8", "owner"]|["1.5"]|tenant-acme-db' '["1.8"]|["owner"]|tenant-acme--owner-db'; do
  IFS='|' read -r logins leave secret <<<"$lists"; listed "$(base "$s")" "$logins" "$leave"
  case "$s" in departing*|arriving*|copied|rehearsal-*) want="data/${secret} "; role="data 1 secrets ${secret} get" ;; *) want=''; role='' ;; esac
  expect "${s}, ${logins}: the owner's Secret in force and nothing else" "$(opened)|$(of_move)" "${want}|${role}"
  expect "${s}, ${logins}: the provisioner's Role is the provisioner's alone" "$(q 'select(.kind == "RoleBinding" and (.metadata.name | test("^provision-"))) | .subjects[] | .namespace + "/" + .name' | sort -u | tr '\n' ' ')" "$([ -z "$(readable)" ] || echo 'provisioning/provisioner ')"
  job="$(flag "$MJOB" --credential-secret)"; expect "${s}, ${logins}: a run is told no other" "$([ -z "$job" ] || [ "$job" = "--credential-secret data/${secret} " ] && echo yes || echo "$job")" "yes"
done; done

CASE="names of logins"
login_names() { listed <(tenant_file "$1" standard active) '["1.6", "1.8"]' '["owner"]'; objects; q 'select(.kind == "DatabaseRole") | "role " + .spec.name'; }
login_names acme | sort -u > "${TMP}/names-acme"
for other in acme-1-6 acme-r-1-6 acme-db-owner acme-owner acme-owner-db acme-db-1-6; do
  expect "no object or role shared by acme and ${other}" "$(login_names "$other" | sort -u | comm -12 "${TMP}/names-acme" - | tr '\n' ' ')" ""
done
listed <(tenant_file "$long" standard active) '["9999.9999", "owner"]' '["9998.9999"]'
expect "the longest names: PostgreSQL takes 63 bytes" "$(q 'select(.kind == "DatabaseRole") | .spec.name | select(length > 63)')" ""

CASE="a list where none is built"
no_list() { listed "$@" 2>&1 >/dev/null | grep -oF 'only a standard tenant has logins' | head -1; }
tenant_file acme premium active > "${TMP}/premium.values"; tenant_file acme premium suspended > "${TMP}/premium-off.values"; tenant_file acme premium active 1 standard-to-premium > "${TMP}/change.values"
expect "a premium tenant: refused" "$(no_list "${TMP}/premium.values" '["1.8"]' -)" "only a standard tenant has logins"
expect "a change of tier: refused" "$(no_list "${TMP}/change.values" - '["1.8"]')" "only a standard tenant has logins"
from_file "${TMP}/premium-off.values"; was="$(cat "$OUT")"; listed "${TMP}/premium-off.values" '["1.8"]' '["1.7"]'
expect "but a file that closes always renders, without them" "$([ "$(cat "$OUT")" = "$was" ] && echo same || echo changed)" "same"
listed "$(base active)" '["1.8", "1.7"]' '["1.7"]'
expect "in both fields: it stays" "$(in_data '1-7')" "$(three 1-7 "$MARKS" | sorted)"

if [ "$fails" -ne 0 ]; then
  echo "tenant chart: ${fails} assertion(s) failed" >&2
  exit 1
fi
echo "tenant chart: all assertions passed"
