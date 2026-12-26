#!/usr/bin/env bash
# K4 with oasdiff, the connection, and B1 to B7 of design.md on PostgreSQL and NATS, in containers of machine cad.
#   check.sh [B1 B3 …]      every case without an argument
set -euo pipefail
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
trap 'bash "${SC}/down.sh"' EXIT
bash "${SC}/down.sh"
room
mkdir -m 700 "$STATE" "${STATE}/app" "${STATE}/certs"
for i in "$PG_IMAGE" "$NATS_IMAGE" "$OASDIFF_IMAGE"; do
  pc image exists "$i" || { pc pull -q "$i" >/dev/null; echo "$i" >> "${STATE}/images"; }
done
if [ $# = 0 ]; then
  echo "== K4: $(OASDIFF="${SC}/contracts/oasdiff-container.sh" node -e 'import(process.argv[1]).then((m) => console.log(m.oasdiff() ?? "oasdiff does not run"))' "${SC}/contracts/calls.mjs")"
  export SC_NEED_OASDIFF=1; OASDIFF="${SC}/contracts/oasdiff-container.sh" node --test "${SC}/contracts/calls.test.mjs"
fi
# A copy with its packages, so that nothing is installed inside the repository.
cp -R "${SC}/." "${STATE}/app/"
(cd -P "${STATE}/app" && npm ci --ignore-scripts --silent --no-audit --no-fund)
bash "${SC}/suite/certs.sh" "${STATE}/certs"
secret() { openssl rand -hex 16; }
SC_ADMIN="$(secret)"; SC_APP="$(secret)"; SC_LIST_PASSWORD="$(secret)"; SC_JOB_PASSWORD="$(secret)"; SC_PLATFORM="$(secret)"
SC_SEND_ACME="$(secret)"; SC_READ_ACME="$(secret)"; SC_SEND_GLOBEX="$(secret)"; SC_READ_GLOBEX="$(secret)"
export SC_ADMIN SC_APP SC_LIST_PASSWORD SC_JOB_PASSWORD SC_PLATFORM SC_SEND_ACME SC_READ_ACME SC_SEND_GLOBEX SC_READ_GLOBEX
ports="$(bash "${SC}/up.sh")"
SC_DB_HOST=127.0.0.1; SC_NATS_HOST=127.0.0.1; SC_DB_PORT="$(echo "$ports" | sed -n 1p)"; SC_NATS_PORT="$(echo "$ports" | sed -n 2p)"
SC_DB_CA="${STATE}/certs/ca.crt"; SC_NATS_CA="$SC_DB_CA"; SC_CERTS="${STATE}/certs"
export SC_DB_HOST SC_DB_PORT SC_NATS_HOST SC_NATS_PORT SC_DB_CA SC_NATS_CA SC_CERTS
node "${STATE}/app/suite/run.mjs" "$@"
