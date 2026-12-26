#!/usr/bin/env bash
# Removes the containers of this piece and its files outside the repository. Nothing else.
set -euo pipefail
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
for e in client postgres sqlserver mongodb; do
  if pc container exists "${PREFIX}-${e}"; then pc rm -f -v -t 2 "${PREFIX}-${e}" >/dev/null; echo "removed ${PREFIX}-${e}"; fi
done
if [ -d "${STATE:?}" ] && [ "${1:-}" != --keep-build ]; then rm -r "${STATE:?}"; fi
