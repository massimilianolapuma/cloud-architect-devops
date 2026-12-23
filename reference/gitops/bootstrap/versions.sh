# shellcheck shell=bash
# shellcheck disable=SC2034 # used by the scripts that source this file
# Every version the control-plane bootstrap installs, in one place (plan Task 10).
# Sourced by up.sh, check.sh and reference/charts/check.sh; RESULTS.md records
# what was observed running.

# Kubernetes schemas for kubeconform: the version of the minikube profile cad.
K8S_SCHEMA_VERSION="1.37.0"

# Argo CD (>= 3.5 for sourceIntegrity), Helm chart argo/argo-cd. Not below v3.6.7: earlier 3.6
# releases let a repository run commands on the repo-server (GHSA-32j2-vqvw-hj3m).
ARGOCD_VERSION="v3.6.7"
ARGOCD_CHART_VERSION="10.20.13"
ARGOCD_CHART_REPO="https://argoproj.github.io/argo-helm"

# CloudNativePG operator (>= 1.30 for DatabaseRole), Helm chart cnpg/cloudnative-pg.
CNPG_VERSION="v1.30.2"
CNPG_CHART_VERSION="0.29.2"
CNPG_CHART_REPO="https://cloudnative-pg.github.io/charts"
# PostgreSQL 17, as the plan's tech stack; the minimal image of CloudNativePG.
PG_IMAGE="ghcr.io/cloudnative-pg/postgresql:17.12-minimal-trixie"

# OpenBao, Helm chart openbao/openbao. Not in dev mode (plan point 7).
OPENBAO_VERSION="v2.7.3"
OPENBAO_CHART_VERSION="0.30.8"
OPENBAO_CHART_REPO="https://openbao.github.io/openbao-helm"

# External Secrets Operator, Helm chart external-secrets/external-secrets.
ESO_VERSION="v2.15.0"
ESO_CHART_VERSION="2.15.0"
ESO_CHART_REPO="https://charts.external-secrets.io"

# OCI registry of the product's charts (ADR 0012).
REGISTRY_IMAGE="docker.io/library/registry:3.0.0"

# Images built in the cluster with `minikube -p cad image build`.
GIT_SERVER_IMAGE="localhost/cad/git-server:0.3.0"
TENANT_MANAGER_IMAGE="localhost/cad/tenant-manager:0.1.0"
PROVISIONER_IMAGE="localhost/cad/tenant-provisioner:0.1.0"
