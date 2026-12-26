#!/usr/bin/env bash
# Keeps the registry of a hub as it is now, or puts it back whole, inside its container.
#   registry.sh save|restore <container> <name>
set -euo pipefail
# shellcheck source-path=SCRIPTDIR source=../lib.sh
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/../lib.sh"
what="${1:-}" container="${2:-}" name="${3:-}"
case "$container" in cad-pm-*) ;; *) refuse "not a container of this piece: ${container}" ;; esac
case "$name" in *[!a-z]* | "") refuse "not a name: ${name}" ;; esac
# shellcheck disable=SC2016 # $1 is of the shell in the container
case "$what" in
  save) pm exec "$container" sh -c 'pg_dump -U postgres -Fc -f "/tmp/$1.dump" registry' sh "$name" ;;
  # As a whole new database, as the README of the control plane asks: the recorded head does not count after it.
  restore) pm exec "$container" sh -c 'dropdb -U postgres --force registry && createdb -U postgres registry && pg_restore -U postgres --exit-on-error -d registry "/tmp/$1.dump"' sh "$name" ;;
  *) refuse "save or restore, not: ${what}" ;;
esac
