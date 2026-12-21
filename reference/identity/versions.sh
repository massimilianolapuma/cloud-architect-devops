# shellcheck shell=bash
# Pins of reference/identity (design "Planned runnable piece"). A pin that does not install is
# reported, not replaced by another one.
KUBERNETES_VERSION="v1.37.0"
GATEWAY_API_VERSION="v1.6.3"
GATEWAY_API_URL="https://github.com/kubernetes-sigs/gateway-api/releases/download/${GATEWAY_API_VERSION}/standard-install.yaml"
TRAEFIK_CHART_REPO="https://traefik.github.io/charts"
TRAEFIK_CHART_VERSION="42.4.1"
TRAEFIK_VERSION="v3.7.19"
KEYCLOAK_VERSION="26.8.2"
KEYCLOAK_BASE_URL="https://raw.githubusercontent.com/keycloak/keycloak-k8s-resources/${KEYCLOAK_VERSION}/kubernetes"
# Used in the manifests as they are: postgres:17 (keycloak/database.yaml),
# curlimages/curl:8.23.0 (tenants/tenant.yaml, fixtures/control.yaml),
# node:26.15.1-alpine3.25 (service/Dockerfile).
