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
expect "no protection marks left" "$(q 'select(.metadata.annotations["argocd.argoproj.io/sync-options"] != null) | .metadata.name')" ""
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
expect "no protection marks left" "$(q 'select(.metadata.annotations["argocd.argoproj.io/sync-options"] != null) | .metadata.name')" ""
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
objects() { q '.kind + " " + (.metadata.namespace // "-") + " " + .metadata.name' | sort -u; }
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
expect "no protection marks left" "$(q 'select(.metadata.annotations["argocd.argoproj.io/sync-options"] != null) | .metadata.name')" ""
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
# The states are values of `move`; a rehearsal is a field of its own, because the target rehearses
# while the tenant is arriving. Each case: <name>|<lifecycle>|<the fields of the move>.
STOP='stop: 2'
CHART="arrivalChart: \"sha256:$(printf 'a%.0s' $(seq 64))\""
FIELDS='encryptedColumns: "public.orders.card,public.orders.note"'
ARRIVAL='arrival: {"generation": 5, "publicKey": "TUlJQ0lqQU4="}'
RESULT="$(printf 'b%.0s' $(seq 64))"
RESULT_R="$(printf 'c%.0s' $(seq 64))"
COPIED="copied: {\"result\": \"${RESULT}\", \"generation\": 7, \"stop\": 2}"
REHEARSED="rehearsal: {\"result\": \"${RESULT_R}\", \"generation\": 7, \"stop\": 1}"
REHEARSE='rehearsal: {"stop": 1}'
lines() { printf '%s\n' "$@"; }
DEPARTING="$(lines 'move: "departing"' "$STOP" "$ARRIVAL")"
ARRIVING="$(lines 'move: "arriving"' "$CHART")"
moving() { # moving <id> <lifecycle> <lines of the tenant file>  -> sets OUT
  OUT="${TMP}/moving-$1.yaml"
  { tenant_file "$1" standard "$2" 3; printf '%s\n' "$3"; } > "${OUT}.values"
  helm template "tenant-$1" "$HERE" -n "tenant-$1" -f "${OUT}.values" -f "${HERE}/values.yaml" -f "${HERE}/testdata/cluster.yaml" \
    --set-string "expectedId=$1,expectedCluster=in-cluster" > "$OUT"
}
MJOB='select(.kind == "Job" and .metadata.labels["app.kubernetes.io/component"] == "move")'
MODE() { echo "select(.kind == \"Job\" and .metadata.labels[\"tenant.cad/mode\"] == \"$1\")"; }
margs() { q "$(MODE "$1") | .spec.template.spec.containers[0].args | join(\" \")"; }
some() { margs "$1" | grep -oE -- '--(side|stop|db-name|transit-key|move-key|move-public-key|source-generation|source-result|encrypted-columns) [^ ]*' | tr '\n' ' '; }
pargs() { q "${PJOB} | .spec.template.spec.containers[0].args | join(\" \")"; }
mname() { q "$(MODE "$1") | .metadata.name"; }
mlabel() { q "${MJOB} | .metadata.labels[\"tenant.cad/$1\"]"; }
role_spec() { q "$(sel DatabaseRole tenant-acme) | .spec | tostring"; }
BAO='--openbao-address http://openbao.openbao.svc.cluster.local.:8200 --openbao-auth-mount kubernetes'
DB='--tenant-namespace tenant-acme --credential-secret data/tenant-acme-db --db-host shared-rw.data.svc.cluster.local.'

CASE="move account"
# Every account that OpenBao's role of a move would take: tenant-* in this namespace.
accounts() { q 'select(.kind == "ServiceAccount" and .metadata.namespace == "provisioning" and .metadata.name == "tenant-*") | .metadata.name'; }
subjects() { q 'select(.kind == "RoleBinding") | .metadata.namespace as $n | .subjects[] | select(.name == "tenant-acme") | $n + ":" + .namespace' | sort | tr '\n' ' '; }
with_account() { expect "$1" "$(accounts) $(subjects)" "tenant-acme data:provisioning tenant-acme:provisioning "; }
without_account() { expect "$1" "$(accounts) $(subjects)" " "; }
for life in active suspended; do
  moving acme "$life" "$DEPARTING"; with_account "departing, ${life}"
  moving acme "$life" "$ARRIVING"; with_account "arriving, ${life}"
  moving acme "$life" "$(lines "$ARRIVING" "$REHEARSED")"; with_account "rehearsal at the target, ${life}"
  moving acme "$life" 'move: "departed"'; without_account "departed, ${life}"
  moving acme "$life" "$(lines 'move: "refused"' "$CHART")"; without_account "refused, ${life}"
  moving acme "$life" "$CHART"; without_account "accepted, ${life}"
  moving acme "$life" ''; without_account "ordinary, ${life}"
done
moving acme active "$(lines "$REHEARSE" "$ARRIVAL")"; with_account "rehearsal at the source"
moving acme purge ''; without_account "purge"
moving acme purge 'move: "departed"'; without_account "purge after the departure"
for move in standard-to-premium standard-to-premium-retire; do render acme premium active 1 "$move"; without_account "tier change ${move}"; done
moving acme active "$DEPARTING"
expect "its one Role reads the Pods of the tenant's namespace and nothing else" \
  "$(q 'select(.kind == "Role" and .metadata.name == "move-tenant-acme") | .metadata.namespace + " " + (.rules | length | tostring) + " " + (.rules[0].resources | join(",")) + " " + (.rules[0].verbs | join(","))')" "tenant-acme 1 pods list"
expect "and it is bound to that Role there, and to the one Secret of its login" \
  "$(q 'select(.kind == "RoleBinding" and (.subjects[] | select(.name == "tenant-acme"))) | .metadata.namespace + "/" + .roleRef.name' | sort | tr '\n' ' ')" "data/provision-tenant-acme tenant-acme/move-tenant-acme "
expect "that Role still opens one Secret" "$(q "$(sel Role provision-tenant-acme) | (.rules | length | tostring) + \" \" + (.rules[0].resourceNames | join(\",\")) + \" \" + (.rules[0].verbs | join(\",\"))")" "1 tenant-acme-db get"
expect "no ClusterRole and no ClusterRoleBinding" "$(q 'select(.kind == "ClusterRole" or .kind == "ClusterRoleBinding") | .metadata.name')" ""

CASE="prepared"
for life in active suspended; do
  moving acme "$life" 'move: "prepared"'
  expect "${life}: the account and the Job that makes the pair, nothing else" "$(q '.kind + "/" + (.metadata.namespace // "-") + "/" + .metadata.name' | sort | tr '\n' ' ')" \
    "Job/provisioning/move-acme--pair-3 ServiceAccount/provisioning/tenant-acme "
done
expect "its arguments: no database, no Secret" "$(margs pair)" \
  "--mode pair --tenant acme --generation 3 ${BAO} --openbao-role tenant-move --kv-mount secret --transit-mount transit --move-key tenant-acme--move-3"
expect "its labels" "$(mlabel mode) $(mlabel generation) $(mlabel move) $(mlabel stop)" "pair 3 prepared null"

CASE="departing"
render acme standard active 3
before="$(role_spec)"
moving acme active "$(lines "$DEPARTING" "$FIELDS")"
# The operator sets the old password again when the role's specification changes, so it may not change here.
expect "the role is as it was" "$(role_spec)" "$before"
expect "the database stays, with its marks" "$(q "$(sel Database tenant-acme) | .spec.ensure + \" \" + .metadata.annotations[\"argocd.argoproj.io/sync-options\"]")" "present $MARKS"
expect "no credential is delivered" "$(delivery acme)" ""
expect "one Job of the move, named after the stop" "$(q "${MJOB} | .metadata.namespace + \"/\" + .metadata.name")" "provisioning/move-acme--out-2"
expect "it runs as the account of the move" "$(q "${MJOB} | .spec.template.spec | .serviceAccountName + \" \" + (.automountServiceAccountToken | tostring)")" "tenant-acme true"
expect "its labels name generation, mode and stop" "$(mlabel id) $(mlabel generation) $(mlabel mode) $(mlabel stop)" "acme 3 out 2"
expect "its arguments" "$(margs out)" \
  "--mode out --tenant acme --generation 3 --stop 2 ${DB} --db-name tenant_acme --db-ca-file /db-ca/ca.crt ${BAO} --openbao-role tenant-move --kv-mount secret --transit-mount transit --transit-key tenant-acme --move-entry moves/tenant-acme --move-key tenant-acme--move-5 --move-public-key TUlJQ0lqQU4= --encrypted-columns public.orders.card,public.orders.note"
expect "the provisioning Job makes the entry of this stop" "$(pargs | grep -o -- '--mode .* --tenant ') $(pargs | grep -o -- '--move-state.*')" "--mode provision --tenant  --move-state departing --generation 3 --stop 2 --db-ca-file /db-ca/ca.crt"
expect "waves: role, provisioning Job, Job of the move" "$(jwave "$(sel DatabaseRole tenant-acme)") $(jwave "$PJOB") $(jwave "$MJOB")" "2 4 20"
first="$(q "${PJOB} | .metadata.name")"
moving acme suspended "$DEPARTING"
expect "a tenant suspended before: the Job may log in" "$(q "$(sel DatabaseRole tenant-acme) | .spec.login")" "true"
# A new provisioning Job would run with a password that the `out` Job has changed.
expect "a suspension ordered during the stop starts no Job again" "$(q "${PJOB} | .metadata.name") $(q "${MJOB} | .metadata.name")" "${first} move-acme--out-2"
moving acme active "$(lines 'move: "departing"' 'stop: 3' "$ARRIVAL")"
expect "another stop, other Jobs" "$([ "$(q "${PJOB} | .metadata.name")" != "$first" ] && echo differs) $(q "${MJOB} | .metadata.name")" "differs move-acme--out-3"
moving acme active "$STOP"
expect "called off: the provisioning Job knows the last stop, whose password it takes back" "$(pargs | grep -o -- '--mode [a-z-]*') $(pargs | grep -o -- '--stop.*') $(q "${MJOB} | .metadata.name")" "--mode provision --stop 2 --db-ca-file /db-ca/ca.crt "

CASE="departed"
for life in active suspended; do
  moving acme "$life" 'move: "departed"'
  expect "${life}: no Job, no login, no credential" "$(q 'select(.kind == "Job") | .metadata.name') $(q "$(sel DatabaseRole tenant-acme) | .spec.login") $(delivery acme)" " false "
  expect "${life}: the data stay, with their marks" "$(q "$(sel Database tenant-acme) | .spec.ensure + \" \" + .metadata.annotations[\"argocd.argoproj.io/sync-options\"]")" "present $MARKS"
done
# The Jobs of the purge carry the generation and the name of the state, so only those may differ.
moving acme purge ''
ordinary="$(yq 'del(.metadata.labels["tenant.cad/move"]) | del(select(.kind == "Job") | .metadata.name)' "$OUT")"
moving acme purge 'move: "departed"'
expect "its purge is the ordinary one" "$([ "$(yq 'del(.metadata.labels["tenant.cad/move"]) | del(select(.kind == "Job") | .metadata.name)' "$OUT")" = "$ordinary" ] && echo same || echo changed)" "same"

CASE="arriving"
moving acme active "$ARRIVING"
expect "no Job of the move before the source's result is there" "$(q "${MJOB} | .metadata.name")" ""
expect "the tenant is made, without its product" "$(q 'select(.kind == "Namespace" or .kind == "Database" or .kind == "DatabaseRole") | .kind' | sort | tr '\n' ' ')" "Database DatabaseRole Namespace "
moving acme active "$(lines "$ARRIVING" "$COPIED" "$FIELDS")"
name="$(mname in)"
expect "one Job of the move, named after the generation and what came" "$(q "${MJOB} | .metadata.name" | sed -E 's/-[0-9a-f]{8}$/-DIGEST/') $(mlabel mode) $(mlabel generation) $(mlabel stop)" "move-acme--in-3-DIGEST in 3 2"
expect "it works on the copy, with the tenant's key, the pair of this move and the source's numbers" "$(margs in)" \
  "--mode in --tenant acme --generation 3 --stop 2 --source-generation 7 --source-result ${RESULT} ${DB} --db-name tenant_acme__move --db-ca-file /db-ca/ca.crt ${BAO} --openbao-role tenant-move --kv-mount secret --transit-mount transit --transit-key tenant-acme --move-key tenant-acme--move-3 --encrypted-columns public.orders.card,public.orders.note"
provision="$(q "${PJOB} | .metadata.name")"
for other in "${COPIED/bbb/ddd}" "${COPIED/7/8}" "${COPIED/\"stop\": 2/\"stop\": 3}"; do
  moving acme active "$(lines "$ARRIVING" "$other")"
  expect "another result, another Job: ${other: -24}" "$([ "$(mname in)" != "$name" ] && echo differs) $([ "$(q "${PJOB} | .metadata.name")" = "$provision" ] && echo same)" "differs same"
done
expect "no credential is delivered" "$(delivery acme)" ""
expect "the Job may log in" "$(q "$(sel DatabaseRole tenant-acme) | .spec.login")" "true"
expect "no closed namespace without a rehearsal" "$(q 'select(.kind == "Namespace") | .metadata.name')" "tenant-acme"

CASE="refused"
moving acme suspended "$(lines 'move: "refused"' "$CHART")"
expect "no Job of the move, no login, no credential" "$(q "${MJOB} | .metadata.name") $(q "$(sel DatabaseRole tenant-acme) | .spec.login") $(delivery acme)" " false "
expect "a Job without a login deletes the pair" "$(pargs)" \
  "--mode end-move --tenant acme --move-state refused --generation 3 --openbao-address http://openbao.openbao.svc.cluster.local.:8200 --openbao-auth-mount kubernetes --openbao-role provisioner --kv-mount secret --transit-mount transit"

CASE="accepted"
moving acme active "$CHART"
expect "the credential is delivered, the login is open" "$(delivery acme)$(q "$(sel DatabaseRole tenant-acme) | .spec.login")" "ExternalSecret/db-credentials SecretStore/openbao true"
expect "the provisioning Job deletes the pair" "$(pargs | grep -o -- '--mode [a-z-]*') $(pargs | grep -o -- '--move-state.*')" "--mode provision --move-state accepted --generation 3 --db-ca-file /db-ca/ca.crt"
moving acme suspended "$CHART"
expect "accepted and closed: a Job without a login deletes it" "$(pargs | grep -o -- '--mode.*--generation 3') $(q "$(sel DatabaseRole tenant-acme) | .spec.login")" "--mode end-move --tenant acme --move-state accepted --generation 3 false"

CASE="rehearsal at the source"
moving acme active ''
ordinary="$(yq 'select(.metadata.labels["app.kubernetes.io/component"] != "move")' "$OUT")"
moving acme active "$(lines "$REHEARSE" "$ARRIVAL" "$FIELDS")"
expect "one Job, not marked as one of a stop" "$(q "${MJOB} | .metadata.name" | sed -E 's/-[0-9a-f]{8}$/-DIGEST/') $(mlabel mode) $(mlabel stop) $(mlabel rehearsal) $(mlabel move)" "move-acme--rehearsal-DIGEST rehearsal null 1 none"
expect "it reads the living database" "$(some rehearsal)" \
  "--side source --stop 1 --db-name tenant_acme --transit-key tenant-acme --move-key tenant-acme--move-5 --move-public-key TUlJQ0lqQU4= --encrypted-columns public.orders.card,public.orders.note "
expect "the tenant goes on: its own objects and Jobs are as they were" \
  "$(diff <(printf '%s\n' "$ordinary") <(yq 'select(.metadata.labels["app.kubernetes.io/component"] != "move")' "$OUT") | grep -E '^<' || true)" ""
expect "no closed namespace at the source" "$(q 'select(.kind == "Namespace") | .metadata.name')" "tenant-acme"

CASE="rehearsal at the target"
moving acme active "$(lines "$ARRIVING" "$REHEARSED")"
expect "its Job, and none for an arrival whose result is not there" "$(q "${MJOB} | .metadata.labels[\"tenant.cad/mode\"]")" "rehearsal"
moving acme active "$(lines "$ARRIVING" "$REHEARSED" "$COPIED")"
expect "with both results, both Jobs" "$(q "${MJOB} | .metadata.labels[\"tenant.cad/mode\"]" | sort | tr '\n' ' ')" "in rehearsal "
expect "it works on the copy, with the copy's key and its own numbers" "$(some rehearsal)" \
  "--side target --stop 1 --source-generation 7 --source-result ${RESULT_R} --db-name tenant_acme__rehearsal --transit-key tenant-acme--rehearsal --move-key tenant-acme--move-3 "
expect "and the arrival's Job with those of the stop" "$(some in)" \
  "--stop 2 --source-generation 7 --source-result ${RESULT} --db-name tenant_acme__move --transit-key tenant-acme --move-key tenant-acme--move-3 "
expect "the provisioning Job makes the copy's key" "$(pargs | grep -o -- '--move-state.*')" "--move-state arriving --generation 3 --rehearsal true --db-ca-file /db-ca/ca.crt"
CNS='tenant-acme--rehearsal'
expect "the closed namespace: Pod Security, the tenant's label, no protection marks" \
  "$(q "$(sel Namespace "$CNS") | .metadata.labels[\"pod-security.kubernetes.io/enforce\"] + \" \" + .metadata.labels[\"tenant.cad/id\"] + \" \" + (.metadata.annotations[\"argocd.argoproj.io/sync-options\"] // \"none\")")" "restricted acme none"
expect "what is in it" "$(q "select(.metadata.namespace == \"${CNS}\") | .kind + \"/\" + .metadata.name" | sort | tr '\n' ' ')" "LimitRange/tenant-defaults NetworkPolicy/closed ResourceQuota/tenant-quota "
expect "its one rule covers every Pod, both ways" "$(q "select(.metadata.namespace == \"${CNS}\" and .kind == \"NetworkPolicy\") | (.spec.podSelector | length | tostring) + \" \" + (.spec.policyTypes | sort | join(\",\"))")" "0 Egress,Ingress"
expect "in: itself only" "$(q "select(.metadata.namespace == \"${CNS}\" and .kind == \"NetworkPolicy\") | .spec.ingress | to_json(0)")" '[{"from":[{"podSelector":{}}]}]'
expect "out: itself, the shared server and OpenBao; no DNS, no address" \
  "$(q "select(.metadata.namespace == \"${CNS}\" and .kind == \"NetworkPolicy\") | .spec.egress[] | (.to[0].namespaceSelector.matchLabels[\"kubernetes.io/metadata.name\"] // \"self\") + \":\" + ((.ports // []) | map(.port | tostring) | join(\",\")) + \":\" + (.to | length | tostring) + \":\" + ((.to[0].ipBlock // \"\") | tostring)" | tr '\n' ' ')" "self::1: data:5432:1: openbao:8200:1: "

CASE="move names"
for words in "$DEPARTING" "$(lines "$ARRIVING" "$REHEARSED" "$COPIED")" 'move: "prepared"'; do
  moving acme active "$words"; objects > "${TMP}/names-acme"
  for word in move rehearsal pair out in out-2 in-3 move-3; do
    for theirs in "$words" ''; do
      moving "acme-${word}" active "$theirs"
      # Objects without a tenant's name of their own are apart by namespace.
      expect "no object shared by acme and acme-${word}, ${theirs:+both moving}" "$(objects | comm -12 "${TMP}/names-acme" - | tr '\n' ' ')" ""
      moved="$(q 'select(.kind == "Job") | .spec.template.spec.containers[0].args | join(" ")' | tr ' ' '\n' | grep -E '^(moves/|data/)?tenant[_-]acme' | sort -u || true)"
      expect "nor a database, a key or an entry" "$(comm -12 <(printf '%s\n' "$moved") <(printf '%s\n' tenant-acme tenant_acme tenant_acme__move tenant_acme__rehearsal tenant-acme--move-3 tenant-acme--move-5 tenant-acme--rehearsal moves/tenant-acme data/tenant-acme-db | sort) | tr '\n' ' ')" ""
    done
  done
done
long="$(printf 'a%.0s' $(seq 30))"
moving "$long" active "$(lines "$ARRIVING" "$REHEARSED" "$COPIED")"
expect "a Job's name fits, with the longest id" "$(q 'select(.kind == "Job") | .metadata.name | select(length > 63)')" ""

CASE="move, no workload"
for fields in "$DEPARTING" "$(lines "$ARRIVING" "$REHEARSED" "$COPIED")"; do
  moving acme active "$fields"
  expect "nothing of this chart runs in the tenant's namespaces" "$(q 'select(.metadata.namespace == "tenant-*" and (.kind == "Deployment" or .kind == "Job" or .kind == "Pod" or .kind == "Cluster")) | .metadata.name')" ""
done

CASE="CA of the database server"
# What a Job mounts, as path=Secret:keys, and its arguments about a CA.
mounted() { q "$1 | .spec.template.spec as \$s | \$s.volumes[] | select(has(\"secret\")) | .name as \$n | (\$s.containers[0].volumeMounts[] | select(.name == \$n) | .mountPath + \"(\" + (.readOnly | tostring) + \")\") + \"=\" + .secret.secretName + \":\" + (.secret.items | map(.key) | join(\",\"))" | tr '\n' ' '; }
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
expect "no Job runs as the reader, or mounts the Secret with the private key" "$(q 'select(.kind == "Job") | .spec.template.spec | .serviceAccountName + " " + ([.volumes[] | select(has("secret")) | .secret.secretName] | join(","))')" "provisioner ca-tenant-globex"
# OpenBao gives the role of a move to every account tenant-* in this namespace.
expect "the reader's name does not take the role of a move" "$(q 'select(.kind == "ServiceAccount" and .metadata.namespace == "provisioning") | .metadata.name' | grep -c '^tenant-' || true)" "0"
objects > "${TMP}/names-ca"
for word in ca cert reader; do
  render "globex-${word}" premium active
  expect "no object shared by globex and globex-${word}" "$(objects | comm -12 "${TMP}/names-ca" - | tr '\n' ' ')" ""
done
render globex premium suspended
expect "suspended: no Job, so no copy" "$(q "$(sel ExternalSecret ca-tenant-globex) | .metadata.name")" ""
moving acme suspended "$(lines 'move: "refused"' "$CHART")"
expect "a Job that does not connect gets none" "$(ca_args "$PJOB")$(mounted "$PJOB")" ""
for tier in standard premium; do
  tenant_file acme "$tier" active > "${TMP}/no-ca.values"
  expect "no CA in the values, ${tier}: refused" "$(helm template t "$HERE" -f "${TMP}/no-ca.values" -f "${HERE}/values.yaml" --set platform.apiServer.cidr=192.0.2.10/32 --set-string expectedId=acme,expectedCluster=in-cluster 2>&1 >/dev/null | grep -o 'platform.sharedDatabase.caSecret is required' | head -1)" "platform.sharedDatabase.caSecret is required"
done

not_moved() { # not_moved <description> <word of the message> <fields> [tier] [lifecycle]: refused for this reason
  CASE="refused move"
  { tenant_file acme "${4:-standard}" "${5:-active}"; printf '%s\n' "$3"; } > "${TMP}/not-moved.values"
  expect "$1" "$(helm template t "$HERE" -f "${TMP}/not-moved.values" -f "${HERE}/values.yaml" -f "${HERE}/testdata/cluster.yaml" --set-string expectedId=acme,expectedCluster=in-cluster 2>&1 >/dev/null | grep -oF -- "$2" | head -1)" "$2"
}
not_moved "departing without the number of the stop" 'needs `stop`' "$(lines 'move: "departing"' "$ARRIVAL")"
not_moved "departing without the target's record" 'needs `arrival`' "$(lines 'move: "departing"' "$STOP")"
not_moved "a rehearsal at the source without the target's record" 'needs `arrival`' "$REHEARSE"
not_moved "arriving without the chart that the tenant runs" 'needs `arrivalChart`' 'move: "arriving"'
not_moved "a tag instead of a digest" '/arrivalChart' "$(lines 'move: "arriving"' 'arrivalChart: "1.6.1"')"
for field in result generation stop; do
  drop() { sed -E "s/\"$field\": (\"[a-z0-9]*\"|[0-9]+)(, )?//; s/, \}/}/" <<<"$1"; }
  not_moved "the source's result without its ${field}" "'${field}'" "$(lines "$ARRIVING" "$(drop "$COPIED")")"
  if [ "$field" = stop ]; then why="'stop'"; else why='needs result, generation and stop'; fi
  not_moved "the rehearsal's result without its ${field}" "$why" "$(lines "$ARRIVING" "$(drop "$REHEARSED")")"
done
not_moved "a rehearsal's result given for the stop" 'name the same result' "$(lines "$ARRIVING" "$REHEARSED" "${COPIED/$RESULT/$RESULT_R}")"
not_moved "a result while only prepared" 'belongs to `move: arriving`' "$(lines 'move: "prepared"' "$COPIED")"
not_moved "a result at the source" 'belongs to `move: arriving`' "$(lines "$DEPARTING" "$COPIED")"
not_moved "the target's half at the source" 'has a number only' "$(lines "$REHEARSED" "$ARRIVAL")"
for state in "$DEPARTING" 'move: "departed"' 'move: "refused"' 'move: "prepared"'; do
  not_moved "a rehearsal, $(head -1 <<<"$state")" 'a tenant that is ready' "$(lines "$state" "$REHEARSE")"
done
not_moved "a rehearsal of a suspended tenant" 'a tenant that is ready' "$(lines "$REHEARSE" "$ARRIVAL")" standard suspended
not_moved "a column that is not schema.table.column" '/encryptedColumns' "$(lines "$DEPARTING" 'encryptedColumns: "orders; drop"')"
for state in "$DEPARTING" "$ARRIVING" 'move: "prepared"' "$(lines "$REHEARSE" "$ARRIVAL")"; do
  not_moved "a purge, $(head -1 <<<"$state")" 'no purge while' "$state" standard purge
done
not_moved "a premium tenant (not built)" 'only a standard tenant' "$DEPARTING" premium
not_moved "a rehearsal of a premium tenant (not built)" 'only a standard tenant' "$REHEARSE" premium

if [ "$fails" -ne 0 ]; then
  echo "tenant chart: ${fails} assertion(s) failed" >&2
  exit 1
fi
echo "tenant chart: all assertions passed"
