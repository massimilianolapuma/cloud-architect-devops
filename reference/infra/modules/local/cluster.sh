#!/usr/bin/env bash
# Makes the local cluster with reference/testbed/profile.sh and writes what the module's outputs need.
# Called by main.tf, with the module's inputs in the environment.
#
# profile.sh takes no arguments yet: name, CPUs, memory, address ranges and storage are fixed in it. So this
# script refuses every other value, instead of making the cluster `cad` under another name. When profile.sh
# takes a profile (the rest of piece N11), hand the values over here and drop the refusal.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PROFILE_SCRIPT="${PROFILE_SCRIPT:-${HERE}/../../../testbed/profile.sh}" # another one only in the tests

fixed() { sed -n "s/^$1=\"\\(.*\\)\"\$/\\1/p" "$PROFILE_SCRIPT"; }
only() { # only <what> <wanted> <what profile.sh makes>
  if [ "$2" != "$3" ]; then
    echo "refused: $1 is '$2', and reference/testbed/profile.sh makes '$3' only: nothing was started" >&2
    exit 1
  fi
}
only "the name" "$CLUSTER_NAME" "$(fixed PROFILE)"
only "the memory" "$CLUSTER_MEMORY" "$(fixed NODE_MEMORY)"
only "the number of CPUs" "$CLUSTER_CPUS" "$(fixed NODE_CPUS)"
# Not in profile.sh: what minikube takes when nothing is said.
only "the range of the Pods" "$CLUSTER_POD_CIDR" "10.244.0.0/16"
only "the range of the Services" "$CLUSTER_SERVICE_CIDR" "10.96.0.0/12"
only "the storage addon" "$CLUSTER_STORAGE_ADDON" "storage-provisioner"

bash "$PROFILE_SCRIPT"

# The same two questions that the bootstrap asks (reference/gitops/bootstrap/parts.sh).
kc() { kubectl --context "$CLUSTER_NAME" "$@"; }
endpoint="$(kc get endpointslices -n default -l kubernetes.io/service-name=kubernetes -o json \
  | jq -c '.items[0] | {address: .endpoints[0].addresses[0], port: .ports[0].port}')"
storage="$(kc get storageclass -o json \
  | jq -r '[.items[] | select(.metadata.annotations["storageclass.kubernetes.io/is-default-class"] == "true") | .provisioner] | first // empty')"
jq -en --arg name "$CLUSTER_NAME" --argjson api "$endpoint" --arg storage "$storage" \
  'if ($api.address and $api.port and $storage != "") then {kube_context: $name, api_server: $api, storage_provisioner: $storage}
   else error("the cluster does not name its API server or its default storage class") end' > "${FACTS_FILE}.new"
mv "${FACTS_FILE}.new" "$FACTS_FILE"
