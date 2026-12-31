#!/usr/bin/env bash
# Makes the local cluster with reference/testbed/profile.sh and writes what the module's outputs need.
# Called by main.tf, with the module's inputs in the environment. `cad-b` needs CAD_MIGRATION_PROOF=yes in the
# environment of `apply.sh`: which-profile.sh refuses it otherwise, and every other name always.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
TESTBED="${HERE}/../../../testbed"
export CAD_PROFILE="$CLUSTER_NAME"
# shellcheck source=../../../testbed/which-profile.sh
. "${TESTBED}/which-profile.sh"

CAD_NODE_CPUS="$CLUSTER_CPUS" CAD_NODE_MEMORY="$CLUSTER_MEMORY" CAD_POD_CIDR="$CLUSTER_POD_CIDR" \
  CAD_SERVICE_CIDR="$CLUSTER_SERVICE_CIDR" CAD_STORAGE_ADDON="$CLUSTER_STORAGE_ADDON" bash "${TESTBED}/profile.sh"

kc() { kubectl --context "$CTX" "$@"; }
# A profile that runs already is used as it is, so what was asked for is read back.
is() { # is <what> <in the cluster> <asked for>
  if [ "$2" != "$3" ]; then echo "refused: $1 of ${PROFILE} is '$2', not '$3'. A running profile is not changed: task testbed:down first" >&2; exit 1; fi
}
is "the range of the Services" "$(kc -n kube-system get pod "kube-apiserver-${PROFILE}" -o json \
  | jq -r '[.spec.containers[0].command[] | select(startswith("--service-cluster-ip-range=")) | ltrimstr("--service-cluster-ip-range=")] | join(" ")')" "$CLUSTER_SERVICE_CIDR"
is "the range of the Pods" "$(kc get ippools.crd.projectcalico.org -o json | jq -r '[.items[].spec.cidr] | map(select(contains(":") | not)) | join(" ")')" "$CLUSTER_POD_CIDR"

# The same two questions that the bootstrap asks (reference/gitops/bootstrap/parts.sh).
endpoint="$(kc get endpointslices -n default -l kubernetes.io/service-name=kubernetes -o json \
  | jq -c '.items[0] | {address: .endpoints[0].addresses[0], port: .ports[0].port}')"
storage="$(kc get storageclass -o json \
  | jq -r '[.items[] | select(.metadata.annotations["storageclass.kubernetes.io/is-default-class"] == "true") | .provisioner] | join(" ")')"
jq -en --arg name "$PROFILE" --argjson api "$endpoint" --arg storage "$storage" \
  'if ($api.address and $api.port and $storage != "" and ($storage | contains(" ") | not)) then {kube_context: $name, api_server: $api, storage_provisioner: $storage}
   else error("the cluster does not name its API server or its one default storage class") end' > "${FACTS_FILE}.new"
mv "${FACTS_FILE}.new" "$FACTS_FILE"
