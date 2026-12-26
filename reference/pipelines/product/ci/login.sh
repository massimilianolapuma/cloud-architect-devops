#!/bin/sh
# Signs in to the registry with the identity that the job already has. Nothing is stored in the pipeline.
# acr and gcp were not run: they need an account, and az or gcloud in the tools image.
set -eu
case "${REGISTRY_AUTH:?}" in
  none) ;;
  acr) user=00000000-0000-0000-0000-000000000000; token="$(az acr login --name "${REGISTRY%%.*}" --expose-token --query accessToken --output tsv)" ;;
  gcp) user=oauth2accesstoken; token="$(gcloud auth print-access-token)" ;;
  *) echo "refused: REGISTRY_AUTH is acr, gcp or none" >&2; exit 1 ;;
esac
[ "$REGISTRY_AUTH" = none ] && { echo "registry: no sign-in"; exit 0; }
host="${REGISTRY%%/*}"
printf %s "$token" | crane auth login "$host" --username "$user" --password-stdin # also read by cosign and trivy
printf %s "$token" | helm registry login "$host" --username "$user" --password-stdin
