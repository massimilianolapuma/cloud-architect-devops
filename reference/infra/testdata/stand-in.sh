#!/usr/bin/env bash
# Stands in for modules/local/cluster.sh in the tests: no cluster, only the file with the facts.
# STAND_IN_CONTEXT makes it answer for another cluster than the one asked for.
set -euo pipefail
echo "${CLUSTER_NAME} ${CLUSTER_CPUS} ${CLUSTER_MEMORY} ${CLUSTER_POD_CIDR} ${CLUSTER_SERVICE_CIDR} ${CLUSTER_STORAGE_ADDON}" >> "${FACTS_FILE}.calls"
case "$CLUSTER_STORAGE_ADDON" in
  storage-provisioner) provisioner=k8s.io/minikube-hostpath ;;
  *) provisioner=rancher.io/local-path ;;
esac
printf '{"kube_context":"%s","api_server":{"address":"192.0.2.%s","port":8443},"storage_provisioner":"%s"}\n' \
  "${STAND_IN_CONTEXT:-$CLUSTER_NAME}" "${#CLUSTER_NAME}" "$provisioner" > "$FACTS_FILE"
