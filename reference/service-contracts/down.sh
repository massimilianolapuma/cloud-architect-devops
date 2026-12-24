#!/usr/bin/env bash
# Removes the containers of this piece, the images that its run brought, and its files outside the repository. Nothing else.
set -euo pipefail
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
for e in $(pc ps -aq --filter "name=^${PREFIX}-"); do pc rm -f -v -t 2 "$e" >/dev/null; echo "removed container ${e}"; done
if [ -f "${STATE}/images" ]; then
  while read -r i; do if pc rmi "$i" >/dev/null 2>&1; then echo "removed image ${i%%@*}"; fi; done < "${STATE}/images"
fi
if [ -d "${STATE:?}" ]; then rm -r "${STATE:?}"; fi
