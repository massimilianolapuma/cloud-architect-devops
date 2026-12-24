#!/usr/bin/env bash
# shellcheck source-path=SCRIPTDIR
# Tenant data isolation proof (design: 01-multi-tenant/tenant-data,
# "Planned runnable piece"). Database per tenant, the recommendation, and
# shared tables with row-level security, the deviation, on PostgreSQL 17,
# SQL Server 2022 and MongoDB 8, plus PostgreSQL through PgBouncer in
# transaction mode.
#
# Order: preflight of each engine, then P1-P15, B2, B1, Q1-Q10, M1-M4.
# Prints PASS/FAIL per id with what it observed and exits non-zero at the
# first failure. A failed preflight is a SETUP FAILURE, never a pass.
#
# Containers run only in the dedicated Podman machine "cad" (connection
# "cad"), are named cad-tenant-data-*, and are removed at the start and at
# the end. No cluster is used. Passwords are generated per run, kept in this
# shell's environment and passed to containers by variable name.
#
# If SQL Server cannot start (it is linux/amd64 only and runs under Rosetta),
# Q1-Q10 are reported NOT EXERCISED and the run goes on with PostgreSQL and
# MongoDB (design decision TD-D6). Set CAD_KEEP=1 to keep the containers.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "${HERE}/../.." && pwd)"
. "${HERE}/lib.sh"
. "${HERE}/postgres/checks.sh"
. "${HERE}/sqlserver/checks.sh"
. "${HERE}/mongo/checks.sh"

# Never touch anything unless the dedicated machine is the running one.
step "GUARD" "machine cad is the running Podman machine"
bash "${ROOT}/reference/testbed/podman/machine.sh" status || setup_fail "project machine cad is not active"
pass "machine cad active"

teardown() {
  local c
  for c in "$PGB" "$PG" "$MONGO" "$MSSQL"; do
    pc rm -f -v -t 0 "$c" >/dev/null 2>&1 || true
  done
  pc pod rm -f "$POD" >/dev/null 2>&1 || true
}

on_exit() {
  local rc=$?
  if [ "${CAD_KEEP:-0}" = "1" ]; then
    echo "CAD_KEEP=1: containers left running"
  else
    teardown
    echo "teardown: $(pc ps -a --filter "name=^${PREFIX}" --format '{{.Names}}' | wc -l | tr -d ' ') cad-tenant-data containers left"
  fi
  [ "$rc" -eq 0 ] || echo "stopped at ${CURRENT} (exit ${rc})" >&2
  exit "$rc"
}
trap on_exit EXIT

export POSTGRES_PASSWORD MONGO_INITDB_ROOT_PASSWORD MSSQL_SA_PASSWORD
export PW_TENANT_A PW_TENANT_B PW_APP_OWNER PW_APP_RW PW_PGB_ADMIN PW_APP_USER PW_APP_PROBE
POSTGRES_PASSWORD="$(gen_pw)"
MONGO_INITDB_ROOT_PASSWORD="$(gen_pw)"
MSSQL_SA_PASSWORD="$(gen_pw)"
PW_TENANT_A="$(gen_pw)"
PW_TENANT_B="$(gen_pw)"
PW_APP_OWNER="$(gen_pw)"
PW_APP_RW="$(gen_pw)"
PW_PGB_ADMIN="$(gen_pw)"
PW_APP_USER="$(gen_pw)"
PW_APP_PROBE="$(gen_pw)"

step "START" "containers (leftovers of an earlier run removed first)"
teardown
# SQL Server first: it takes the longest to come up.
ms_up
pg_up
mg_up
pass "$(pc ps --filter "name=^${PREFIX}" --format '{{.Names}} {{.Image}}' | sort | tr '\n' ';')"

pg_setup
pg_preflight
mg_setup
mg_preflight

step "MS-START" "SQL Server answers SELECT 1 (linux/amd64 under Rosetta)"
MS_UNAVAILABLE=""
if ms_wait; then
  pass "answered"
  ms_setup
  ms_preflight
else
  echo "NOT EXERCISED Q1-Q10: SQL Server did not start: ${MS_UNAVAILABLE}"
fi

pg_db_per_tenant
pg_rls
pg_pgbouncer
if [ -z "$MS_UNAVAILABLE" ]; then
  ms_db_per_tenant
  ms_rls
fi
mg_assert

CURRENT="(end)"
if [ -z "$MS_UNAVAILABLE" ]; then
  echo "All tenant-data checks passed (P1-P15, B1-B2, Q1-Q10, M1-M4)."
else
  echo "Checks passed for PostgreSQL and MongoDB (P1-P15, B1-B2, M1-M4); Q1-Q10 NOT EXERCISED: ${MS_UNAVAILABLE}"
fi
