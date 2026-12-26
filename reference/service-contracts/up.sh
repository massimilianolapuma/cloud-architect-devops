#!/usr/bin/env bash
# PostgreSQL and NATS, one container each on machine cad, their data in memory, both with TLS. Prints the two ports.
set -euo pipefail
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
SC_CRT="$(cat "${STATE}/certs/server.crt")"; SC_KEY="$(cat "${STATE}/certs/server.key")"; SC_CONF="$(node "${SC}/suite/nats-conf.mjs")"; export SC_CRT SC_KEY SC_CONF
POSTGRES_PASSWORD="${SC_ADMIN:?}" pc run -d --name "${PREFIX}-postgres" --memory 1g --tmpfs /var/lib/postgresql/data:rw,size=700m --tmpfs /tls -p 127.0.0.1::5432 -e POSTGRES_PASSWORD -e SC_CRT -e SC_KEY --entrypoint sh "$PG_IMAGE" \
  -c 'umask 077; echo "$SC_CRT" > /tls/crt; echo "$SC_KEY" > /tls/key; chown -R postgres /tls; unset SC_KEY; exec docker-entrypoint.sh postgres -c ssl=on -c ssl_cert_file=/tls/crt -c ssl_key_file=/tls/key -c fsync=off -c max_connections=200' >/dev/null
pc run -d --name "${PREFIX}-nats" --memory 256m --tmpfs /run/nats:mode=0700 -p 127.0.0.1::4222 -e SC_CRT -e SC_KEY -e SC_CONF --entrypoint sh "$NATS_IMAGE" \
  -c 'umask 077; echo "$SC_CRT" > /run/nats/crt; echo "$SC_KEY" > /run/nats/key; echo "$SC_CONF" > /run/nats/conf; unset SC_KEY SC_CONF; exec nats-server -c /run/nats/conf' >/dev/null
wait_for 60 pc exec "${PREFIX}-postgres" psql -h 127.0.0.1 -U postgres -c 'select 1' || fail "PostgreSQL did not start"
wait_for 30 sh -c "podman --connection cad logs ${PREFIX}-nats 2>&1 | grep 'Server is ready' >/dev/null" || { pc logs "${PREFIX}-nats" >&2; fail "NATS did not start"; }
for c in postgres:5432 nats:4222; do pc port "${PREFIX}-${c%:*}" "${c#*:}" | sed 's/.*://'; done
