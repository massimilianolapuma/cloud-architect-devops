#!/usr/bin/env bash
# Makes one target and writes its target.json.
#   apply.sh <target> [arguments of `tofu apply`]     (the targets are the folders of targets/)
# It needs the Podman machine `cad`, as reference/testbed/profile.sh does.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
target="${1:?usage: apply.sh <target> [arguments of tofu apply]}"
shift
dir="${HERE}/targets/${target}"
[ -f "${dir}/main.tf" ] || { echo "no such target: ${target}" >&2; exit 1; }

rm -f "${dir}/target.json" # an apply that fails leaves none, not the old one
tofu -chdir="$dir" init -input=false >/dev/null
tofu -chdir="$dir" apply -input=false "$@"
tofu -chdir="$dir" output -json target > "${dir}/target.json.new"
node "${HERE}/target.mjs" "${dir}/target.json.new" "$target"
mv "${dir}/target.json.new" "${dir}/target.json"
