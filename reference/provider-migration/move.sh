#!/usr/bin/env bash
# One step of the move of a tenant to another hub: move.sh <move> <step> [options]. RUNBOOK.md has the twelve steps.
# The services refuse what must not happen; this only calls them, carries files, and writes down who said what.
set -euo pipefail
umask 077
exec node "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/move.mjs" "$@"
