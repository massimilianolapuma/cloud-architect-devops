#!/usr/bin/env bash
# Applies one of the two ApplicationSets: appset.sh gp-nonprod|gp-prod [fixed chart digest].
# The fixed digest is the negative control of G1: the layout that ADR 0012 does not use.
# With retry.refresh on, a sync that is being retried takes the newest commit. RETRY_REFRESH=false turns it
# off: a newer commit then waits until the retries are used up (measured in `check.sh failures`).
set -euo pipefail
# shellcheck source=lib.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
trap finish EXIT
case "$1" in
  gp-nonprod) envs="dev, test, preprod"; repo=releases ;;
  gp-prod) envs="prod"; repo=releases-prod ;;
  *) fail "unknown ApplicationSet $1" ;;
esac
if [ -n "${2:-}" ]; then chart="$2"; else chart="{{ dig \"release\" \"chart\" \"$(digest placeholder)\" . }}"; fi
sed "s|__NAME__|$1|; s|__ENVS__|${envs}|; s|__RELEASES__|${repo}|g; s|__CHART__|${chart}|g; s|__REFRESH__|${RETRY_REFRESH:-true}|" "${GP}/manifests/applicationset.yaml" | kc apply -f -
FINISHED=yes
