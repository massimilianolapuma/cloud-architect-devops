#!/usr/bin/env bash
# The gate on PostgreSQL (SR-D9): a copy of what a build removes, read back from the store into a scratch
# database and compared, by the backup identity. Runs after `migrate --until-shut` and before `migrate`.
#   pg-copy.sh <build> <attempt> <store folder>
# PG_RUN: how to reach the client tools (empty inside a Pod; "podman ... exec" in the engine tests).
# Exit 11: the copy does not hold every live value. It is not recorded, and the next run makes a new one.
set -euo pipefail
build="${1:?build}"; attempt="${2:?attempt}"; store="${3:?store}"; object=code
run() { ${PG_RUN:-} "$@"; }
# The rule of python/tls.py: only these three exact names may go without the check of the certificate.
case "${PGHOST:-}" in 127.0.0.1 | ::1 | localhost) verify="${DR_DB_CA:+yes}" ;; *) verify=yes ;; esac
if [ -n "$verify" ]; then tls="sslmode=verify-full sslrootcert=${DR_DB_CA:-system}"; else tls=sslmode=prefer; fi
q() { run psql -XqAt -v ON_ERROR_STOP=1 -d "dbname=$1 ${tls}" -c "$2"; }
db="${DR_DB:?}"; scratch="scratch_${db}"
name="${db}.${object}.${build}-${attempt}.$(date -u +%Y%m%dT%H%M%SZ).$$.dump"
work="$(mktemp -d)"
finish() { q postgres "DROP DATABASE IF EXISTS ${scratch} WITH (FORCE)" || true; rm -r "${work:?}"; }
trap finish EXIT

if [ "$(q "$db" "select count(*) from information_schema.columns where table_schema = 'app' and table_name = 'item' and column_name = '${object}'")" = 0 ]; then
  echo "nothing to copy: ${object} is already gone"; exit 0
fi
values="COPY (SELECT id, ${object} FROM app.item WHERE ${object} IS NOT NULL) TO STDOUT"
run pg_dump -Fc --no-owner --no-privileges -t app.item -d "dbname=${db} ${tls}" > "${store}/${name}"
q postgres "DROP DATABASE IF EXISTS ${scratch} WITH (FORCE)"
q postgres "CREATE DATABASE ${scratch}"
q "$scratch" "CREATE SCHEMA app"
run pg_restore --no-owner --no-privileges --exit-on-error -d "dbname=${scratch} ${tls}" < "${store}/${name}"
# For the proof only: a copy that lacks a value.
if [ -n "${DR_BREAK_COPY:-}" ]; then q "$scratch" "DELETE FROM app.item WHERE id = (SELECT min(id) FROM app.item WHERE ${object} IS NOT NULL)"; fi
q "$db" "$values" | LC_ALL=C sort > "${work}/live"
q "$scratch" "$values" | LC_ALL=C sort > "${work}/copy"
missing="$(LC_ALL=C comm -23 "${work}/live" "${work}/copy" | wc -l | tr -d ' ')"
if [ "$missing" != 0 ]; then
  rm "${store:?}/${name:?}"
  echo "refused: ${missing} live value(s) are not in the copy; it is not recorded"; exit 11
fi
sum="$(openssl dgst -sha256 -r "${store}/${name}" | cut -d' ' -f1)"
q "$db" "INSERT INTO release.copies (object, build, attempt, place, sha256, expires) VALUES ('${object}', '${build}', ${attempt}, '${name}', '${sum}', current_date + 90)"
echo "copied and compared: $(wc -l < "${work}/live" | tr -d ' ') value(s) in ${name}"
