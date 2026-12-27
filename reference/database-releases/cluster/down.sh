#!/usr/bin/env bash
# Offboards what is left of the tenants of check.sh, as two offboarders do, and removes the images of both stacks. The platform
# stays, and so does what a deleted tenant leaves in it: its row, and the release files in Git.
set -euo pipefail
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
if ! minikube -p cad status >/dev/null 2>&1; then echo "profile cad is not running: nothing to remove on it"; exit 0; fi
if [ -z "$(kubectl --context cad -n control-plane get deployment tenant-manager --ignore-not-found -o name 2>/dev/null)" ]; then echo "no platform on profile cad: nothing to remove"; exit 0; fi
# shellcheck source=lib.sh
. "${HERE}/lib.sh"
tm_forward
begin; left=""
for id in $(living); do has "$OURS" "$id" && left="${left} ${id}"; done
for id in $left; do
  # Asked for already, or approved: then the end is waited for all the same.
  api DELETE "/tenants/${id}" "$T_OFF1"; case "$CODE" in 202 | 409) ;; *) fail "DELETE /tenants/${id} answered ${CODE}: ${BODY}" ;; esac
  api POST "/tenants/${id}/offboarding/approval" "$T_OFF2"; case "$CODE" in 202 | 409) ;; *) fail "the approval for ${id} answered ${CODE}: ${BODY}" ;; esac
done
for id in $left; do wait_field "$id" .state deleted 1800 "the end of ${id}"; note "${id} is deleted, after $(since)"; done
for s in python dotnet; do i="$(image_of "$s")"; if image_there "$i"; then mk image rm "$i"; fi; done
# The build cache of these images only (Python: about 280 MB): their base images and their steps. A record goes once
# nothing is built on it, so the list is gone through until it stops getting shorter.
cache() { mk ssh -- "sudo buildctl $*" 2>/dev/null | tr -d '\r'; }
for _ in 1 2 3 4 5 6 7 8; do
  for d in 'python:3.14-slim' 'alembic==1.20.1' '3/7. WORKDIR /app' 'COPY python/' 'COPY contract/postgres.sql' 'COPY builds.json' \
    'dotnet/runtime:11.0' 'COPY app /app/'; do cache "prune --filter 'description~=\"${d}\"'" >/dev/null || true; done
done
FINISHED=yes
