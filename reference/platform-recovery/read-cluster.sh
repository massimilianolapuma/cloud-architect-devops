#!/usr/bin/env bash
# What a living cluster has of its tenants, as `recovery compare` and `recovery apply` read it (--cluster <name>=<file>).
#
#   read-cluster.sh <kube context> > cluster.json        reads only; a new file for every compare and every apply
#
# One list with every kind that the comparison looks at. `asked` names them, because a kind that nobody asked
# for looks like one of which nothing is there: a tenant would seem purged, or its data gone. If one of the
# reads fails, nothing is printed and the exit status is not 0. Look at the numbers on standard error, which
# the list repeats: a login that may read only a part does not fail for a kind that has no objects.
set -euo pipefail
CAD_PROFILE="${1:?usage: read-cluster.sh <kube context>}" # sets CTX, or refuses
# shellcheck source=../testbed/which-profile.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/../testbed/which-profile.sh"
LABELLED=(namespaces databases.postgresql.cnpg.io databaseroles.postgresql.cnpg.io clusters.postgresql.cnpg.io)
DIR="$(mktemp -d)"; trap 'rm -rf "$DIR"' EXIT
for kind in "${LABELLED[@]}"; do
  kubectl --context "$CTX" get "$kind" -A -l tenant.cad/id -o json > "${DIR}/${kind}.json"
done
# All of them: a volume carries its claim's namespace and not the tenant's label.
kubectl --context "$CTX" get persistentvolumes -o json > "${DIR}/persistentvolumes.json"
for kind in "${LABELLED[@]}" persistentvolumes; do
  jq -e '.items | type == "array"' "${DIR}/${kind}.json" >/dev/null || { echo "read-cluster: ${kind}: not a list" >&2; exit 1; }
  echo "read-cluster: $(jq '.items | length' "${DIR}/${kind}.json") ${kind}" >&2
done
jq -s '{kind: "List", asked: $ARGS.positional, items: (map(.items) | add)}' "${DIR}"/*.json --args "${LABELLED[@]}" persistentvolumes
