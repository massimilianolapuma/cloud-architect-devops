#!/usr/bin/env bash
# task multirepo:check. Offline: git, Node and yq; no container, no cluster, no network.
#   check.sh        M1 to M7
#   check.sh --ci   M1 to M5 only: git subtree was not checked on the CI runner
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
tests=("${HERE}/checks.test.mjs" "${HERE}/history.test.mjs")
case "${1:-}" in
  '') ;;
  --ci) tests=("${HERE}/checks.test.mjs") ;;
  *) echo "usage: check.sh [--ci]" >&2; exit 2 ;;
esac

for tool in git node yq; do
  command -v "$tool" >/dev/null || { echo "multirepo:check needs ${tool}" >&2; exit 1; }
done

echo "==> the skeleton as it is"
node "${HERE}/checks.mjs" "${HERE}/repos"
echo "==> planted faults and their controls"
node --test "${tests[@]}"
echo "multirepo:check OK"
