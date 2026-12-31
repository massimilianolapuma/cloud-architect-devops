#!/usr/bin/env bash
# E0 (the connection) and E1 to E7 of design.md: the same cases on three engines, one engine at a time, containers of machine cad.
#   check.sh [postgres] [sqlserver] [mongodb]      all three without an argument
# Exit 0 only when every asked case has run and passed.
set -euo pipefail
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
had_dotnet=yes # an image that this run did not bring is left there
finish() { bash "${DR}/down.sh" --keep-build; [ "$had_dotnet" = yes ] || pc rmi "$DOTNET_IMAGE" >/dev/null 2>&1 || true; }
trap finish EXIT
[ $# -gt 0 ] || set -- postgres sqlserver mongodb
bash "${DR}/down.sh" --keep-build
room
mkdir -p "$STATE"
DR_PASSWORD="Cad-$(openssl rand -hex 12)-Aa1"; export DR_PASSWORD DR_STATE="$STATE"
bash "${DR}/build.sh" "$@"
if [ -f "${STATE}/dotnet/Dbrel.dll" ]; then
  # The class check reads the SQL that EF Core generated: it has to be what the code of today generates.
  DR_ROOT="$DR" dotnet "${STATE}/dotnet/Dbrel.dll" sql "${STATE}/sql"
  diff -r "${STATE}/sql" "${DR}/dotnet/sql" || fail "dotnet/sql is not current: dotnet Dbrel.dll sql dotnet/sql"
fi
# The connections: first the drivers against servers of this machine's own making, then the engines (E0).
DR_CERTS="${STATE}/certs"; export DR_CERTS DOTNET_IMAGE
if [ -d "$DR_CERTS" ]; then rm -r "${DR_CERTS:?}"; fi
mkdir "$DR_CERTS"; bash "${DR}/suite/certs.sh" "$DR_CERTS"
node "${DR}/suite/tls-wire.mjs" "$@"
started=$SECONDS; bad=0; missing=""
for e in "$@"; do
  rc=0; port="$(bash "${DR}/up.sh" "$e")" || rc=$?
  if [ "$rc" = 3 ]; then echo "NOT EXERCISED ${e}: it did not start in 180 s"; missing="${missing} ${e}"; continue; fi
  [ "$rc" = 0 ] || fail "$e did not start"
  if [ "$e" = sqlserver ]; then pc image exists "$DOTNET_IMAGE" || { had_dotnet=no; pc pull -q "$DOTNET_IMAGE" >/dev/null; }; fi
  echo "== ${e} on port ${port}"
  DR_PORT="$port" node "${DR}/suite/run.mjs" "$e" || bad=$((bad + 1))
  bash "${DR}/down.sh" --keep-build
done
echo "engines done in $((SECONDS - started)) s"
[ -z "$missing" ] || fail "not complete: not exercised:${missing}"
[ "$bad" = 0 ] || fail "${bad} engine(s) with a failed case"
