#!/usr/bin/env bash
# oasdiff from its image on machine cad, with the arguments of the command. The two files are copied in, nothing is mounted.
set -euo pipefail
. "$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)/lib.sh"
name="${PREFIX}-oasdiff-$$"; args=(); files=()
for a in "$@"; do if [ -f "$a" ]; then files+=("$a"); args+=("/$(basename "$a")"); else args+=("$a"); fi; done
trap 'pc rm -f "$name" >/dev/null 2>&1 || true' EXIT
pc create --name "$name" --network none "$OASDIFF_IMAGE" "${args[@]}" >/dev/null
for f in ${files[@]+"${files[@]}"}; do pc cp "$f" "${name}:/$(basename "$f")"; done
pc start -a "$name"
