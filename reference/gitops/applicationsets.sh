#!/usr/bin/env bash
# Prints the four ApplicationSets of the tenants, two for each release repository: the platform's part of its
# environments (applicationset.yaml) and their products (products-applicationset.yaml).
#   applicationsets.sh <digest of the placeholder chart>
set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
placeholder="${1:?usage: applicationsets.sh <digest of the placeholder chart>}"
case "$placeholder" in sha256:*) ;; *) echo "not a digest: ${placeholder}" >&2; exit 1 ;; esac
render() { # render <template> <name> <environments> <release repository>
  echo "---"
  sed "s|__NAME__|$2|; s|__ENVS__|$3|; s|__RELEASES__|$4|g; s|__PLACEHOLDER__|${placeholder}|g" "${HERE}/$1.yaml"
}
render applicationset tenants-nonprod "dev, test, preprod" releases
render applicationset tenants-prod "prod" releases-prod
render products-applicationset products-nonprod "dev, test, preprod" releases
render products-applicationset products-prod "prod" releases-prod
