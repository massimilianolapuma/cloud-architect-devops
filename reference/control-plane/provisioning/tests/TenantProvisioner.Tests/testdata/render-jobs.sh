#!/usr/bin/env bash
# Writes chart-jobs.txt again: the arguments of every Job that the tenant chart renders for the example files.
#   render-jobs.sh <folder reference/ with charts/tenant, gitops/tenants/examples and examples-logins>
# Needs helm and yq; no cluster.
set -euo pipefail
R="${1:?usage: render-jobs.sh <reference folder>}"; C="${R}/charts/tenant"
OUT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/chart-jobs.txt"
jobs_of() { # jobs_of <name of the example> <tenant file> [helm arguments]
  local n="$1" f="$2" id; shift 2; id="$(yq -r .id "$f")"
  helm template "tenant-${id}" "$C" -n "tenant-${id}" -f "$f" -f "${C}/values.yaml" -f "${C}/testdata/cluster.yaml" \
    --set-string "expectedId=${id},expectedCluster=in-cluster" "$@" \
    | yq -r 'select(.kind == "Job") | [.metadata.name, .spec.template.spec.containers[0].args[]] | join(" ")' | sed '/^---$/d; /^$/d' | sed "s|^|${n} |"
}
{
  echo "# <example> <Job> <arguments>: every Job that the tenant chart renders for its example files. Made by render-jobs.sh."
  for f in "$R"/gitops/tenants/examples/*.yaml "$R"/gitops/tenants/examples-logins/*.yaml; do jobs_of "$(basename "$f" .yaml)" "$f"; done
  jobs_of rehearsal-source--rehearsal "$R/gitops/tenants/examples/rehearsal-source.yaml" --set platform.part=rehearsal
  for f in "$C"/examples/*.yaml; do jobs_of "chart-$(basename "$f" .yaml)" "$f"; done
} > "$OUT"
