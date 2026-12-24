#!/usr/bin/env bash
# The gate on SQL Server: a copy-only backup of the database, taken out of the server into the store,
# brought back from there, restored beside under a scratch name, and compared.
#   mssql-copy.sh <build> <attempt> <store folder>     exit 11: the copy lacks a live value
#   mssql-copy.sh --read                               prints the values of the newest copy
# Runs as sa here: a backup identity of its own (db_backupoperator, dbcreator) was not tried.
set -euo pipefail
# -C (trust the certificate) below: sqlcmd runs inside the server's own container and only ever asks 127.0.0.1.
db="${DR_DB:?}"; scratch="scratch_${db}"; object=code; box="${BOX:?}"; dir=/var/opt/mssql/data
pc() { podman --connection cad "$@"; }
# -I: quoted identifiers on, which a table with a filtered index needs. sqlcmd writes its errors to stdout.
q() {
  local out
  if ! out="$(pc exec -e SQLCMDPASSWORD "$box" /opt/mssql-tools18/bin/sqlcmd -C -I -S 127.0.0.1 -U sa -b -h -1 -W -s '|' -d "$1" -Q "SET NOCOUNT ON; $2")"; then echo "$out" >&2; return 1; fi
  printf '%s\n' "$out"
}
drop() { q master "IF DB_ID('${scratch}') IS NOT NULL BEGIN ALTER DATABASE ${scratch} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE ${scratch} END" >/dev/null; }
beside() { drop; q master "RESTORE DATABASE ${scratch} FROM DISK = '${dir}/readback.bak' WITH MOVE '${db}' TO '${dir}/${scratch}.mdf', MOVE '${db}_log' TO '${dir}/${scratch}.ldf'" >/dev/null; }
trap drop EXIT
if [ "$1" = --read ]; then beside; q "$scratch" "SELECT id, ${object} FROM app.item WHERE ${object} IS NOT NULL ORDER BY id"; exit 0; fi
build="${1:?build}"; attempt="${2:?attempt}"; store="${3:?store}"
name="${db}.${object}.${build}-${attempt}.$(date -u +%Y%m%dT%H%M%SZ).$$.bak"
q master "BACKUP DATABASE ${db} TO DISK = '${dir}/copy.bak' WITH COPY_ONLY, INIT, FORMAT, CHECKSUM" >/dev/null
pc exec "$box" cat "${dir}/copy.bak" > "${store}/${name}"
pc exec -i "$box" sh -c "cat > ${dir}/readback.bak" < "${store}/${name}"
beside
if [ -n "${DR_BREAK_COPY:-}" ]; then q "$scratch" "DELETE TOP (1) FROM app.item WHERE ${object} IS NOT NULL" >/dev/null; fi
missing="$(q master "SELECT COUNT(*) FROM (SELECT id, ${object} FROM ${db}.app.item WHERE ${object} IS NOT NULL EXCEPT SELECT id, ${object} FROM ${scratch}.app.item) x" | tr -d ' \r')"
if [ "$missing" != 0 ]; then rm "${store:?}/${name:?}"; echo "refused: ${missing} live value(s) are not in the copy; it is not recorded"; exit 11; fi
sum="$(openssl dgst -sha256 -r "${store}/${name}" | cut -d' ' -f1)"
q "$db" "INSERT INTO release.copies (object, build, attempt, place, sha256, expires) VALUES ('${object}', '${build}', ${attempt}, '${name}', '${sum}', DATEADD(day, 90, SYSUTCDATETIME()))" >/dev/null
echo "copied and compared in ${name}"
