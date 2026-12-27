#!/usr/bin/env bash
# Removes what cluster/up.sh and cluster/check.sh made: the stage with everything on it, and the images of both stacks.
set -euo pipefail
# shellcheck source=lib.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
require_machine "$ROOT"
trap finish EXIT
bash "${GP}/down.sh"
if kc get nodes >/dev/null 2>&1; then kc delete --ignore-not-found -f "${DRC}/ca.yaml"; fi
for s in python dotnet; do i="$(image_of "$s")"; if image_there "$i"; then mk image rm "$i"; fi; done
# The build cache of these images only (Python: about 280 MB): their base images and their steps. A record goes once
# nothing is built on it, so the list is gone through until it stops getting shorter.
cache() { mk ssh -- "sudo buildctl $*" 2>/dev/null | tr -d '\r'; }
for _ in 1 2 3 4 5 6 7 8; do
  for d in 'python:3.14-slim' 'alembic==1.20.1' '3/7. WORKDIR /app' 'COPY python/' 'COPY contract/postgres.sql' 'COPY builds.json' \
    'dotnet/runtime:11.0' 'COPY app /app/'; do cache "prune --filter 'description~=\"${d}\"'" >/dev/null || true; done
done
FINISHED=yes
