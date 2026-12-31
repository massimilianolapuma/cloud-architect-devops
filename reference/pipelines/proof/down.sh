#!/usr/bin/env bash
# Removes what up.sh, check.sh and failures.sh made, and puts Kyverno back as it was. Idempotent. The
# tools and Trivy's database stay in ~/Library/Caches/cad-pipelines, the small base image on the machine.
set -euo pipefail
# shellcheck source=lib.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
require_machine "$ROOT"
trap finish EXIT

step "containers and networks"
for c in $(pm ps -aq --filter name='^cad-pipelines-'); do pm rm -f -v -t 0 "$c" >/dev/null; done
for c in $(pm ps -aq --filter name='^act-'); do
  # Only act containers that sit on this piece's network.
  case "$(pm inspect "$c" --format '{{json .NetworkSettings.Networks}}')" in *"\"${OPEN}\""*) pm rm -f -v -t 0 "$c" >/dev/null ;; esac
done
pm network rm -f "$OPEN" "$CLOSED" >/dev/null 2>&1 || true
for v in $(pm volume ls -q | grep -E '^act-release-' || true); do pm volume rm "$v" >/dev/null 2>&1 || true; done
[ ! -e "${STATE}/toolcache-is-ours" ] || pm volume rm act-toolcache >/dev/null 2>&1 || true
pm image rm -f localhost/cad/pipelines-act:run >/dev/null 2>&1 || true

if kc get namespace kyverno >/dev/null 2>&1; then
  step "cluster"
  kc delete validatingpolicies.policies.kyverno.io,imagevalidatingpolicies.policies.kyverno.io -l cad.piece=pipelines --ignore-not-found --timeout="${LIMIT}s"
  kc delete namespace "$PROD" "$DEV" "$NS" --ignore-not-found --timeout="${LIMIT}s"
  node_registry_off
  kyverno_restore
fi
if [ -d "$STATE" ]; then rm -rf "$STATE"; fi
FINISHED=yes
echo "down"
