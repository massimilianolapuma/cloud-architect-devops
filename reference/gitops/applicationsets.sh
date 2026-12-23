#!/usr/bin/env bash
# Prints the two ApplicationSets of the tenants, one per release repository, from the one template
# applicationset.yaml.
#   applicationsets.sh <digest of the placeholder chart>
set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
placeholder="${1:?usage: applicationsets.sh <digest of the placeholder chart>}"
case "$placeholder" in sha256:*) ;; *) echo "not a digest: ${placeholder}" >&2; exit 1 ;; esac
render() { # render <name> <environments> <release repository>
  echo "---"
  sed "s|__NAME__|$1|; s|__ENVS__|$2|; s|__RELEASES__|$3|g; s|__PLACEHOLDER__|${placeholder}|g" "${HERE}/applicationset.yaml"
}
render tenants-nonprod "dev, test, preprod" releases
render tenants-prod "prod" releases-prod
