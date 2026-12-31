# shellcheck shell=bash
# Shared helpers for reference/tenant-data. Sourced by check.sh and the
# per-engine checks.sh files; not run on its own.
#
# Every container command goes through the connection "cad" (the dedicated
# Podman machine); the user's default machine is never referenced.

MACHINE="cad"
pc() { podman --connection "$MACHINE" "$@"; }

PREFIX="cad-tenant-data"
POD="${PREFIX}"
PG="${PREFIX}-postgres"
PGB="${PREFIX}-pgbouncer"
MONGO="${PREFIX}-mongo"
MSSQL="${PREFIX}-mssql"

PG_IMAGE="docker.io/library/postgres:17"
PGB_IMAGE="docker.io/edoburu/pgbouncer:v1.26.1-p0"
MONGO_IMAGE="docker.io/library/mongo:8"
# Pinned: the floating tag 2022-latest moved from CU28 back to CU27-GDR2 between
# 2026-12-04 and 2026-12-05, and no 2022-CU28 tag exists in the registry.
MSSQL_IMAGE="mcr.microsoft.com/mssql/server:2022-CU27-GDR2-ubuntu-22.04"

# Seeded rows per tenant, in every engine and in both models.
SEED_A=3
SEED_B=2

CURRENT="(start)"
step() { CURRENT="$1"; echo "==> ${CURRENT}: $2"; }
pass() { echo "PASS ${CURRENT}: $*"; }
fail() { echo "FAIL ${CURRENT}: $*"; exit 1; }
setup_fail() { echo "SETUP FAILURE ${CURRENT}: $*"; exit 1; }
note() { echo "     ${CURRENT}: $*"; }

# expect_eq <actual> <expected> <what>
expect_eq() {
  [ "$1" = "$2" ] || fail "$3: expected '$2', got '$1'"
}

# capture <command...>: runs the command (stdin passes through) and sets
# OUT (stdout and stderr) and RC (exit code) without stopping the script.
capture() {
  set +e
  OUT="$("$@" 2>&1)"
  RC=$?
  set -e
}

# A password generated for this run only. It lives in this shell's
# environment and is handed to containers by variable name (-e NAME), so it
# is never written to the repository or to the Mac's disk, and never appears
# on a command line.
gen_pw() { printf 'Cad-%s-Aa1' "$(openssl rand -hex 12)"; }

wait_for() { # wait_for <seconds> <description> <command...>
  local limit="$1" desc="$2"; shift 2
  local end=$((SECONDS + limit))
  until "$@" >/dev/null 2>&1; do
    if [ "$SECONDS" -ge "$end" ]; then echo "timeout waiting for ${desc}" >&2; return 1; fi
    sleep 2
  done
}

# checked <command...>: prints the command's output; on failure prints it to
# stderr with the current id and returns 1, so that a failing admin query
# inside $(...) is never silent.
checked() {
  local out
  if ! out="$("$@" 2>&1)"; then
    echo "FAIL ${CURRENT}: admin query failed: ${out}" >&2
    return 1
  fi
  printf '%s\n' "$out"
}

# Prints the state of a container ("running", "exited", ...) or "missing".
state_of() { pc inspect -f '{{.State.Status}}' "$1" 2>/dev/null || echo missing; }
