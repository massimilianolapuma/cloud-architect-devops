#!/usr/bin/env bash
# up.sh postgres|sqlserver|mongodb: one engine in a container of machine cad, its data in memory.
# Prints the port on this machine. Exit 3: SQL Server did not start in 180 s.
set -euo pipefail
. "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"
export DR_PASSWORD="${DR_PASSWORD:?}"
# The certificate of suite/certs.sh. Every engine takes connections with and without TLS.
DR_CRT="$(cat "${DR_CERTS:?}/server.crt")"; DR_KEY="$(cat "${DR_CERTS}/server.key")"; DR_CA="$(cat "${DR_CERTS}/ca.crt")"; export DR_CRT DR_KEY DR_CA
case "$1" in
postgres)
  POSTGRES_PASSWORD="$DR_PASSWORD" pc run -d --name "${PREFIX}-postgres" --memory 1g --tmpfs /var/lib/postgresql/data:rw,size=600m --tmpfs /tls -p 127.0.0.1::5432 -e POSTGRES_PASSWORD -e DR_CRT -e DR_KEY --entrypoint sh "$PG_IMAGE" \
    -c 'umask 077; echo "$DR_CRT" > /tls/crt; echo "$DR_KEY" > /tls/key; chown -R postgres /tls; unset DR_KEY; exec docker-entrypoint.sh postgres -c ssl=on -c ssl_cert_file=/tls/crt -c ssl_key_file=/tls/key' >/dev/null
  wait_for 90 pc exec "${PREFIX}-postgres" psql -h 127.0.0.1 -U postgres -c 'select 1' || fail "PostgreSQL did not start"
  pc port "${PREFIX}-postgres" 5432 | sed 's/.*://' ;;
sqlserver)
  MSSQL_SA_PASSWORD="$DR_PASSWORD" pc run -d --name "${PREFIX}-sqlserver" --memory 2560m --tmpfs /var/opt/mssql:rw,size=900m,mode=0777 --platform linux/amd64 -p 127.0.0.1::1433 --hostname db.cad.test \
    -e ACCEPT_EULA=Y -e MSSQL_SA_PASSWORD -e MSSQL_MEMORY_LIMIT_MB=1536 -e DR_CRT -e DR_KEY --entrypoint sh "$MSSQL_IMAGE" \
    -c 'umask 077; d=/var/opt/mssql; echo "$DR_CRT" > $d/crt; echo "$DR_KEY" > $d/key; printf "[network]\ntlscert = %s\ntlskey = %s\ntlsprotocols = 1.2\n" $d/crt $d/key > $d/mssql.conf; unset DR_KEY; exec /opt/mssql/bin/launch_sqlservr.sh /opt/mssql/bin/sqlservr' >/dev/null
  export SQLCMDPASSWORD="$DR_PASSWORD"
  wait_for 180 pc exec -e SQLCMDPASSWORD "${PREFIX}-sqlserver" /opt/mssql-tools18/bin/sqlcmd -C -S 127.0.0.1 -U sa -b -Q 'select 1' || exit 3
  pc port "${PREFIX}-sqlserver" 1433 | sed 's/.*://' ;;
mongodb)
  pc run -d --name "${PREFIX}-mongodb" --user mongodb --memory 1200m --tmpfs /data/db:rw,size=600m,mode=0777 --tmpfs /data/configdb --tmpfs /key:mode=0777 -p 127.0.0.1::27017 -e DR_PASSWORD -e DR_CRT -e DR_KEY -e DR_CA --entrypoint sh "$MONGO_IMAGE" \
    -c 'umask 077; printf %s "$DR_PASSWORD" | base64 -w0 > /key/k; printf "%s\n%s\n" "$DR_CRT" "$DR_KEY" > /key/tls; echo "$DR_CA" > /key/ca; unset DR_KEY; exec mongod --tlsMode allowTLS --tlsCertificateKeyFile /key/tls --tlsCAFile /key/ca --tlsAllowConnectionsWithoutCertificates --replSet rs0 --bind_ip_all --keyFile /key/k --wiredTigerCacheSizeGB 0.3 --oplogSize 64 --setParameter indexBuildMinAvailableDiskSpaceMB=50' >/dev/null
  wait_for 90 pc exec "${PREFIX}-mongodb" mongosh --quiet --eval 'db.hello().ok' || fail "MongoDB did not start"
  pc exec "${PREFIX}-mongodb" mongosh --quiet --eval 'rs.initiate({_id: "rs0", members: [{_id: 0, host: "127.0.0.1:27017"}]}).ok' >/dev/null
  wait_for 60 pc exec "${PREFIX}-mongodb" mongosh --quiet --eval 'if (!db.hello().isWritablePrimary) quit(1)' || fail "MongoDB has no primary"
  pc exec -e DR_PASSWORD "${PREFIX}-mongodb" mongosh --quiet admin --eval 'db.createUser({user: "root", pwd: process.env.DR_PASSWORD, roles: ["root"]}).ok' >/dev/null
  pc port "${PREFIX}-mongodb" 27017 | sed 's/.*://' ;;
*) fail "unknown engine $1" ;;
esac
