#!/usr/bin/env bash
# Removes what cluster/up.sh and cluster/check.sh made: the stage with everything on it, and the image.
set -euo pipefail
# shellcheck source=lib.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
require_machine "$ROOT"
trap finish EXIT
bash "${GP}/down.sh"
if kc get nodes >/dev/null 2>&1; then kc delete --ignore-not-found -f "${DRC}/ca.yaml"; fi
if grep -q 'cad/dbrel:0.1.0' <<<"$(mk image ls 2>/dev/null)"; then mk image rm "$DR_IMAGE"; fi
# The build cache of this image only (about 280 MB): its base image and its steps. A record goes once
# nothing is built on it, so the list is gone through until it stops getting shorter.
cache() { mk ssh -- "sudo buildctl $*" 2>/dev/null | tr -d '\r'; }
for _ in 1 2 3 4 5 6 7 8; do
  for d in 'python:3.14-slim' 'alembic==1.20.1' '3/7. WORKDIR /app' 'COPY python/' 'COPY contract/postgres.sql' 'COPY builds.json'; do cache "prune --filter 'description~=\"${d}\"'" >/dev/null || true; done
done
FINISHED=yes
