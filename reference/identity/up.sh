#!/usr/bin/env bash
# Brings up what check.sh expects on minikube profile cad: the Gateway API CRDs (Standard),
# Traefik Proxy from its Helm chart, Keycloak with its Operator and two realms, the sample
# image, the validator, two tenants and the fixtures. Installs no NetworkPolicy: check.sh does,
# after its controls. Idempotent. Starts no Podman machine and switches none; starts profile
# cad only if it is stopped, through reference/testbed/profile.sh; restores the kube context.
# Exit 2 on any failure.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=lib.sh
. "${HERE}/lib.sh"
started=$SECONDS

STAGE=preflight; step "machine, profile, namespaces"
require_machine
CAD_PROFILE="$PROFILE" bash "${ID_ROOT}/reference/testbed/profile.sh"
restore_context
guard_namespaces
echo "node memory before: $(node_memory)"

STAGE=tests; step "unit tests of the sample (offline after npm ci)"
(cd "${HERE}/service" && npm ci --no-audit --no-fund && npm run typecheck && npm test)

STAGE=image; step "image $(service_image), built in the cluster"
if mk image ls | grep "$(service_image)" >/dev/null; then echo "already there"; else
  mk image build -t "$(service_image)" "${HERE}/service"
  mk image ls | grep "$(service_image)" || setup_fail "the image was not built"
fi

STAGE=namespaces; step "namespaces"
render "${HERE}/gateway/namespaces.yaml" | kc apply -f -

STAGE=crds; step "Gateway API CRDs, Standard channel ${GATEWAY_API_VERSION}"
have="$(kc get crd httproutes.gateway.networking.k8s.io -o json 2>/dev/null \
  | jq -r '.metadata.annotations | "\(.["gateway.networking.k8s.io/channel"]) \(.["gateway.networking.k8s.io/bundle-version"])"' || true)"
if [ -n "$have" ] && [ "$have" != "standard ${GATEWAY_API_VERSION}" ]; then
  setup_fail "Gateway API CRDs are installed already: ${have}; not replaced"
fi
fetch "$GATEWAY_API_URL" "${WORK}/gateway-api.yaml"
kc apply --server-side -f "${WORK}/gateway-api.yaml"
kc wait --for=condition=Established crd/gateways.gateway.networking.k8s.io crd/httproutes.gateway.networking.k8s.io --timeout=60s

STAGE=traefik; step "Traefik ${TRAEFIK_VERSION}, chart ${TRAEFIK_CHART_VERSION}"
hc upgrade --install traefik traefik --repo "$TRAEFIK_CHART_REPO" --version "$TRAEFIK_CHART_VERSION" \
  --namespace edge -f "${HERE}/gateway/traefik-values.yaml" --wait --timeout 5m >/dev/null
hc -n edge list
web_port="$(kc -n edge get deployment traefik -o json | jq -r '.spec.template.spec.containers[0].ports[] | select(.name == "web") | .containerPort')"
[ -n "$web_port" ] || setup_fail "Traefik has no entry point web"

STAGE=keycloak; step "Keycloak Operator ${KEYCLOAK_VERSION}, database, Keycloak"
kc -n keycloak get secret keycloak-db >/dev/null 2>&1 \
  || printf 'username=keycloak\npassword=%s\n' "$(openssl rand -hex 24)" \
    | kc -n keycloak create secret generic keycloak-db --from-env-file=/dev/stdin
kc -n keycloak get secret identity-passwords >/dev/null 2>&1 \
  || for k in ALICE_PASSWORD BOB_PASSWORD CAROL_PASSWORD MALLORY_PASSWORD BATCH_SECRET; do
    printf '%s=%s\n' "$k" "$(openssl rand -hex 16)"
  done | kc -n keycloak create secret generic identity-passwords --from-env-file=/dev/stdin
kc apply -f "${HERE}/keycloak/database.yaml"
for f in keycloaks.k8s.keycloak.org-v1.yml keycloakrealmimports.k8s.keycloak.org-v1.yml \
  keycloakoidcclients.k8s.keycloak.org-v1.yml keycloaksamlclients.k8s.keycloak.org-v1.yml kubernetes.yml; do
  fetch "${KEYCLOAK_BASE_URL}/${f}" "${WORK}/${f}"
  kc -n keycloak apply --server-side -f "${WORK}/${f}"
done
kc -n keycloak rollout status deployment/keycloak-db --timeout=300s
kc -n keycloak rollout status deployment/keycloak-operator --timeout=300s
render "${HERE}/keycloak/keycloak.yaml" | kc apply -f -
kc -n keycloak wait --for=condition=Ready keycloak/keycloak --timeout=600s
# One at a time: each import runs a second Keycloak for a moment.
for realm in cad other; do
  render "${HERE}/keycloak/realm-${realm}.yaml" | kc apply -f -
  kc -n keycloak wait --for=condition=Done "keycloakrealmimport/${realm}" --timeout=600s
done
kc -n keycloak wait --for=condition=Ready keycloak/keycloak --timeout=600s

STAGE=workloads; step "validator, Gateway, tenants, fixtures"
render "${HERE}/gateway/validator.yaml" | kc apply -f -
render "${HERE}/gateway/gateway.yaml" "WEB_PORT=${web_port}" | kc apply -f -
apply_tenants
render "${HERE}/fixtures/control.yaml" | kc apply -f -
kc -n edge rollout status deployment/validator --timeout=300s
for t in "$TENANT_A" "$TENANT_B"; do kc -n "tenant-${t}" rollout status deployment/web --timeout=300s; done

guard_pods
echo
echo "node memory after: $(node_memory)"
echo "identity piece up in $((SECONDS - started)) s; next: bash reference/identity/check.sh"
