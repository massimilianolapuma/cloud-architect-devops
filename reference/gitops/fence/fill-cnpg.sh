#!/usr/bin/env bash
# Makes cnpg-filled.json again, for the version of CloudNativePG in ../bootstrap/versions.sh: what the operator's
# mutating webhook adds to a Cluster of the tenant chart. It runs the operator's own code, from its source at that
# version. Needs Go, curl, helm, yq, node and the network; some minutes the first time. No cluster.
#   bash reference/gitops/fence/fill-cnpg.sh [--check]     --check: only compares
# Then: node reference/gitops/fence/generate.mjs, and read the difference of both files before committing: each new
# field is one that the fence will admit on a premium tenant's server.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=../bootstrap/versions.sh
. "${HERE}/../bootstrap/versions.sh"
tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT

curl -fsSL --retry 3 "https://codeload.github.com/cloudnative-pg/cloudnative-pg/tar.gz/refs/tags/${CNPG_VERSION}" | tar -xz -C "$tmp"
src="$(find "$tmp" -mindepth 1 -maxdepth 1 -type d)"
# The Helm chart of the operator sets this ConfigMap; without it no monitoring query is added.
queries="$(helm template cnpg cloudnative-pg --repo "$CNPG_CHART_REPO" --version "$CNPG_CHART_VERSION" -f "${HERE}/../bootstrap/values/cnpg.yaml" \
  | yq -r 'select(.kind == "Deployment") | .spec.template.spec.containers[0].env[] | select(.name == "MONITORING_QUERIES_CONFIGMAP") | .value')"
[ -n "$queries" ] || { echo "the operator's chart names no ConfigMap with monitoring queries: look at it" >&2; exit 1; }
# Inside the source, because it uses a package that is internal to it.
mkdir "${src}/cmd/fence-fill"
cat > "${src}/cmd/fence-fill/main.go" <<'EOF_GO'
package main

import (
	"encoding/json"
	"os"

	apiv1 "github.com/cloudnative-pg/cloudnative-pg/api/v1"
	"github.com/cloudnative-pg/cloudnative-pg/internal/configuration"
)

func main() {
	configuration.Current.MonitoringQueriesConfigmap = os.Args[1]
	var clusters []apiv1.Cluster
	if err := json.NewDecoder(os.Stdin).Decode(&clusters); err != nil {
		panic(err)
	}
	for i := range clusters {
		clusters[i].Default()
	}
	if err := json.NewEncoder(os.Stdout).Encode(clusters); err != nil {
		panic(err)
	}
}
EOF_GO
(cd "$src" && go build -o "${tmp}/fill" ./cmd/fence-fill)
node "${HERE}/fill-cnpg.mjs" "${tmp}/fill" "$queries" "$CNPG_VERSION" "$@"
