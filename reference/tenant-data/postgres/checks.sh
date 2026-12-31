# shellcheck shell=bash
# PostgreSQL 17: database per tenant (P1-P5), shared tables with row-level
# security (P6-P15) and the same through PgBouncer in transaction mode
# (B2, B1). Sourced by ../check.sh after ../lib.sh; defines functions only.
#
# Clients: psql inside the PostgreSQL container. Tenant and application
# roles always connect over TCP to 127.0.0.1 with a password (pg_as), so a
# refusal and its control differ only in the credential, the tenant value
# or the statement. Expected SQLSTATEs are the design's predictions; any
# other code, or a success, fails the run.

PG_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PG_PORT=5432
PGB_PORT=6432

# Superuser over the container's local socket: setup and preflight only.
pg_admin() { # <db> <psql args...>
  local db="$1"; shift
  checked pc exec -i "$PG" psql -X -q -U postgres -d "$db" -v ON_ERROR_STOP=1 -tA "$@"
}

# Any role over TCP with its password, taken from the variable named $2.
pg_as() { # <user> <password variable> <port> <db> <psql args...>
  local user="$1" pwvar="$2" port="$3" db="$4"; shift 4
  PGPASSWORD="${!pwvar}" pc exec -i -e PGPASSWORD -e PGCONNECT_TIMEOUT=10 "$PG" \
    psql -X -q -h 127.0.0.1 -p "$port" -U "$user" -d "$db" \
    -v ON_ERROR_STOP=1 -v VERBOSITY=verbose -tA "$@"
}

# First SQLSTATE printed by psql in verbose mode ("ERROR:  42501: ...").
sqlstate_of() {
  printf '%s\n' "$1" | sed -nE 's/.*(ERROR|FATAL):  ([0-9A-Z]{5}):.*/\2/p' | head -1
}

# expect_refusal <expected SQLSTATE> <what>: uses OUT and RC from capture.
pg_expect_refusal() {
  local want="$1" what="$2" got
  [ "$RC" -ne 0 ] || fail "${what} succeeded; expected SQLSTATE ${want}. Output: ${OUT}"
  got="$(sqlstate_of "$OUT")"
  [ "$got" = "$want" ] || fail "${what}: expected SQLSTATE ${want}, got '${got:-none}'. Output: ${OUT}"
}

pg_expect_ok() { # <what>: uses OUT and RC from capture
  [ "$RC" -eq 0 ] || fail "$1 failed (exit ${RC}): ${OUT}"
}

# Rows per tenant in shared.public.items, as the superuser (bypasses RLS).
shared_counts() {
  pg_admin shared -c "SELECT string_agg(tenant_id || '=' || n, ',' ORDER BY tenant_id) FROM (SELECT tenant_id, count(*) AS n FROM public.items GROUP BY tenant_id) s"
}

# Every write made by a control is rolled back; this proves it.
pg_expect_seed_intact() {
  local got
  got="$(shared_counts)"
  expect_eq "$got" "a=${SEED_A},b=${SEED_B}" "shared.items after ${CURRENT}"
}

pg_up() {
  pc pod create --name "$POD" --infra-name "${PREFIX}-infra" >/dev/null
  # log_line_prefix puts the SQLSTATE of every logged error into the server
  # log: P3's refusal happens at connection time, where psql does not print
  # the SQLSTATE, so P3 reads it from the log.
  pc run -d --pod "$POD" --name "$PG" -e POSTGRES_PASSWORD "$PG_IMAGE" \
    postgres -c 'log_line_prefix=%m [%p] sqlstate=%e user=%u db=%d ' >/dev/null
  # PgBouncer waits for its configuration, which pg_setup writes into a
  # tmpfs: the user list holds passwords and must not reach a disk.
  pc run -d --pod "$POD" --name "$PGB" --tmpfs /run/pgbouncer:rw,mode=1777 \
    --entrypoint sh "$PGB_IMAGE" -c \
    'until [ -f /run/pgbouncer/pgbouncer.ini ]; do sleep 0.2; done; exec pgbouncer /run/pgbouncer/pgbouncer.ini' >/dev/null
}

pg_ready() {
  # Whole log read first: grep -q would close the pipe early (SIGPIPE + pipefail).
  local log; log="$(pc logs "$PG" 2>&1)"
  grep -q 'PostgreSQL init process complete; ready for start up.' <<<"$log" &&
    pc exec "$PG" pg_isready -q -h 127.0.0.1 -p "$PG_PORT"
}

pg_setup() {
  step "PG-SETUP" "roles, databases, seed rows, policy (postgres/setup.sql); PgBouncer configuration"
  wait_for 120 "postgres" pg_ready || setup_fail "PostgreSQL did not become ready"
  [ -f "${PG_DIR}/setup.sql" ] || setup_fail "missing ${PG_DIR}/setup.sql"
  capture pc exec -i -e PW_TENANT_A -e PW_TENANT_B -e PW_APP_OWNER -e PW_APP_RW "$PG" \
    psql -X -q -U postgres -d postgres -v ON_ERROR_STOP=1 < "${PG_DIR}/setup.sql"
  [ "$RC" -eq 0 ] || setup_fail "setup.sql: ${OUT}"
  [ -f "${PG_DIR}/pgbouncer.ini" ] || setup_fail "missing ${PG_DIR}/pgbouncer.ini"
  printf '"app_rw" "%s"\n"pgb_admin" "%s"\n' "$PW_APP_RW" "$PW_PGB_ADMIN" |
    pc exec -i "$PGB" sh -c 'umask 077; cat > /run/pgbouncer/userlist.txt'
  pc exec -i "$PGB" sh -c 'umask 077; cat > /run/pgbouncer/pgbouncer.ini.tmp && mv /run/pgbouncer/pgbouncer.ini.tmp /run/pgbouncer/pgbouncer.ini' \
    < "${PG_DIR}/pgbouncer.ini"
  wait_for 30 "pgbouncer" pg_as pgb_admin PW_PGB_ADMIN "$PGB_PORT" pgbouncer -c 'SHOW VERSION' ||
    setup_fail "PgBouncer did not answer: $(pc logs --tail 20 "$PGB" 2>&1)"
  pass "setup.sql applied; PgBouncer answers on ${PGB_PORT} ($(pg_as pgb_admin PW_PGB_ADMIN "$PGB_PORT" pgbouncer -c 'SHOW VERSION'))"
}

pg_preflight() {
  local got
  step "PG-PREFLIGHT" "databases, roles, grants, policy and seed rows as the superuser"
  got="$(pg_admin postgres -c "SELECT string_agg(datname || ':' || datallowconn, ',' ORDER BY datname) FROM pg_database WHERE datname IN ('tenant_a','tenant_b','open_c','shared')")"
  expect_eq "$got" "open_c:true,shared:true,tenant_a:true,tenant_b:true" "databases"
  got="$(pg_admin postgres -c "SELECT string_agg(rolname || ':' || rolsuper || ':' || rolbypassrls || ':' || rolcanlogin, ',' ORDER BY rolname) FROM pg_roles WHERE rolname IN ('tenant_a','tenant_b','app_owner','app_rw')")"
  expect_eq "$got" "app_owner:false:false:true,app_rw:false:false:true,tenant_a:false:false:true,tenant_b:false:false:true" "roles (super, bypassrls, login)"
  got="$(pg_admin postgres -c "SELECT concat_ws(',',
      has_database_privilege('tenant_a','tenant_a','CONNECT'),
      has_database_privilege('tenant_a','tenant_b','CONNECT'),
      has_database_privilege('tenant_b','tenant_b','CONNECT'),
      has_database_privilege('tenant_b','tenant_a','CONNECT'),
      has_database_privilege('tenant_a','open_c','CONNECT'),
      has_database_privilege('app_rw','shared','CONNECT'),
      has_database_privilege('tenant_a','shared','CONNECT'))")"
  expect_eq "$got" "t,f,t,f,t,t,f" \
    "CONNECT a->a, a->b, b->b, b->a, a->open_c, app_rw->shared, a->shared"
  got="$(pg_admin tenant_a -c 'SELECT count(*) FROM public.items')"
  expect_eq "$got" "$SEED_A" "seeded rows in tenant_a"
  got="$(pg_admin tenant_b -c 'SELECT count(*) FROM public.items')"
  expect_eq "$got" "$SEED_B" "seeded rows in tenant_b"
  got="$(pg_admin shared -c "SELECT concat_ws(',', c.relrowsecurity, c.relforcerowsecurity, pg_get_userbyid(c.relowner)) FROM pg_class c WHERE c.oid = 'public.items'::regclass")"
  expect_eq "$got" "t,t,app_owner" "shared.items RLS enabled, forced, owner"
  got="$(pg_admin shared -c "SELECT policyname || '|' || cmd || '|' || array_to_string(roles, ',') || '|' || qual || '|' || coalesce(with_check, '-') FROM pg_policies WHERE tablename = 'items'")"
  expect_eq "$got" "tenant_isolation|ALL|public|(tenant_id = NULLIF(current_setting('app.tenant_id'::text, true), ''::text))|-" "policy"
  got="$(pg_admin shared -c "SELECT concat_ws(',',
      has_table_privilege('app_rw','public.items','SELECT'),
      has_table_privilege('app_rw','public.items','INSERT'),
      has_table_privilege('app_rw','public.items','UPDATE'),
      has_table_privilege('app_rw','public.items','DELETE'),
      has_table_privilege('app_rw','public.items','TRUNCATE'))")"
  expect_eq "$got" "t,t,t,f,f" "app_rw SELECT, INSERT, UPDATE, DELETE, TRUNCATE"
  got="$(shared_counts)"
  expect_eq "$got" "a=${SEED_A},b=${SEED_B}" "shared.items rows per tenant (superuser)"
  A_ID="$(pg_admin shared -c "SELECT min(id) FROM public.items WHERE tenant_id = 'a'")"
  B_ID="$(pg_admin shared -c "SELECT min(id) FROM public.items WHERE tenant_id = 'b'")"
  pass "4 databases, 4 roles non-superuser NOBYPASSRLS, CONNECT as designed, seeds a=${SEED_A} b=${SEED_B}, RLS enabled+forced, owner app_owner; a's row id ${A_ID}, b's row id ${B_ID}"
}

pg_db_per_tenant() {
  local before got

  step P1 "tenant_a connects to database tenant_a and reads its rows"
  capture pg_as tenant_a PW_TENANT_A "$PG_PORT" tenant_a -c 'SELECT count(*) FROM public.items'
  pg_expect_ok "SELECT as tenant_a"
  expect_eq "$OUT" "$SEED_A" "row count"
  pass "count=${OUT} (seeded ${SEED_A})"

  step P2 "tenant_b connects to database tenant_b (same host, port, method) and reads its rows"
  capture pg_as tenant_b PW_TENANT_B "$PG_PORT" tenant_b -c 'SELECT count(*) FROM public.items'
  pg_expect_ok "SELECT as tenant_b"
  expect_eq "$OUT" "$SEED_B" "row count"
  pass "count=${OUT} (seeded ${SEED_B})"

  step P3 "tenant_a, with its own password, connecting to database tenant_b is refused (SQLSTATE 42501)"
  before="$(pc logs "$PG" 2>&1 | wc -l)"
  capture pg_as tenant_a PW_TENANT_A "$PG_PORT" tenant_b -c 'SELECT 1'
  [ "$RC" -ne 0 ] || fail "tenant_a connected to tenant_b: ${OUT}"
  got=""
  for _ in $(seq 1 10); do
    got="$(pc logs "$PG" 2>&1 | tail -n +"$((before + 1))" | grep 'user=tenant_a db=tenant_b' | grep 'FATAL' | head -1 || true)"
    [ -n "$got" ] && break
    sleep 1
  done
  [ -n "$got" ] || fail "no FATAL line for user=tenant_a db=tenant_b in the server log; client said: ${OUT}"
  got="$(printf '%s' "$got" | grep -oE 'sqlstate=[0-9A-Z]{5}' | cut -d= -f2)"
  expect_eq "$got" "42501" "SQLSTATE in the server log"
  pass "psql exit ${RC}; client: $(printf '%s' "$OUT" | tr '\n' ' '); server log: sqlstate=${got}"

  step P4 "without the revoke every role can connect: tenant_a connects to open_c"
  capture pg_as tenant_a PW_TENANT_A "$PG_PORT" open_c -c 'SELECT current_database()'
  pg_expect_ok "connect to open_c as tenant_a"
  expect_eq "$OUT" "open_c" "current_database()"
  pass "connected, current_database()=${OUT}"

  step P5 "on tenant_a's connection, a cross-database reference to tenant_b fails (SQLSTATE 0A000); control on tenant_a"
  capture pg_as tenant_a PW_TENANT_A "$PG_PORT" tenant_a <<'SQL'
SELECT 'ctl|' || pg_backend_pid() || '|' || count(*) FROM tenant_a.public.items;
SELECT count(*) FROM tenant_b.public.items;
SQL
  got="$(printf '%s\n' "$OUT" | grep '^ctl|' | cut -d'|' -f3)"
  expect_eq "$got" "$SEED_A" "control count via tenant_a.public.items"
  pg_expect_refusal 0A000 "SELECT from tenant_b.public.items"
  pass "control count=${got}; refusal: $(printf '%s\n' "$OUT" | grep -m1 ERROR)"
}

# One context-setting transaction prefix for the RLS checks.
ctx() { printf "SELECT set_config('app.tenant_id', '%s', %s) AS ctx \\\\gset\n" "$1" "$2"; }

pg_rls() {
  local got t1 t2 t3

  step P6 "app_rw with set_config('app.tenant_id','a',true) sees only a's rows"
  capture pg_as app_rw PW_APP_RW "$PG_PORT" shared <<SQL
BEGIN;
$(ctx a true)
SELECT count(*) || '|' || count(*) FILTER (WHERE tenant_id <> 'a') FROM public.items;
COMMIT;
SQL
  pg_expect_ok "read under context a"
  expect_eq "$OUT" "${SEED_A}|0" "rows | rows of another tenant"
  pass "count=${SEED_A}, rows of another tenant=0"

  step P7 "app_rw without context sees zero rows (control: P6 and the preflight counts)"
  capture pg_as app_rw PW_APP_RW "$PG_PORT" shared -c 'SELECT count(*) FROM public.items'
  pg_expect_ok "read without context"
  expect_eq "$OUT" "0" "row count without context"
  pass "count=0; P6 saw ${SEED_A}, superuser sees $(shared_counts)"

  step P8 "under context a, INSERT of a row for b fails (SQLSTATE 42501); control inserts a row for a (rolled back)"
  capture pg_as app_rw PW_APP_RW "$PG_PORT" shared <<SQL
BEGIN;
$(ctx a true)
WITH i AS (INSERT INTO public.items (tenant_id, payload) VALUES ('a', 'p8-control') RETURNING 1) SELECT count(*) FROM i;
ROLLBACK;
SQL
  pg_expect_ok "control INSERT for a"
  expect_eq "$OUT" "1" "rows inserted by the control"
  capture pg_as app_rw PW_APP_RW "$PG_PORT" shared <<SQL
BEGIN;
$(ctx a true)
INSERT INTO public.items (tenant_id, payload) VALUES ('b', 'p8-refused');
ROLLBACK;
SQL
  pg_expect_refusal 42501 "INSERT for b under context a"
  pg_expect_seed_intact
  pass "control inserted 1 row (rolled back); refusal: $(printf '%s\n' "$OUT" | grep -m1 ERROR); seeds intact"

  step P9 "under context a, UPDATE moving a's row to b fails (SQLSTATE 42501); an UPDATE of b's row touches 0 rows"
  capture pg_as app_rw PW_APP_RW "$PG_PORT" shared <<SQL
BEGIN;
$(ctx a true)
WITH u AS (UPDATE public.items SET payload = payload WHERE id = ${A_ID} RETURNING 1) SELECT count(*) FROM u;
ROLLBACK;
SQL
  pg_expect_ok "control UPDATE of a's row"
  expect_eq "$OUT" "1" "rows updated by the control"
  capture pg_as app_rw PW_APP_RW "$PG_PORT" shared <<SQL
BEGIN;
$(ctx a true)
UPDATE public.items SET tenant_id = 'b' WHERE id = ${A_ID};
ROLLBACK;
SQL
  pg_expect_refusal 42501 "UPDATE tenant_id to b under context a"
  t1="$OUT"
  got="$(pg_admin shared -c "SELECT payload FROM public.items WHERE id = ${B_ID}")"
  capture pg_as app_rw PW_APP_RW "$PG_PORT" shared <<SQL
BEGIN;
$(ctx a true)
WITH u AS (UPDATE public.items SET payload = 'p9-tampered' WHERE id = ${B_ID} RETURNING 1) SELECT count(*) FROM u;
COMMIT;
SQL
  pg_expect_ok "UPDATE of b's row under context a"
  expect_eq "$OUT" "0" "rows of b updated under context a"
  expect_eq "$(pg_admin shared -c "SELECT payload FROM public.items WHERE id = ${B_ID}")" "$got" "b's row payload seen by the superuser"
  pg_expect_seed_intact
  pass "control updated 1 row (rolled back); refusal: $(printf '%s\n' "$t1" | grep -m1 ERROR); UPDATE of b's row (committed) touched 0 rows, payload unchanged ('${got}')"

  step P10 "one connection: tx1 context a, tx2 context b, tx3 no context sees zero rows"
  capture pg_as app_rw PW_APP_RW "$PG_PORT" shared <<SQL
BEGIN;
$(ctx a true)
SELECT 't1|' || pg_backend_pid() || '|' || count(*) FROM public.items;
COMMIT;
BEGIN;
$(ctx b true)
SELECT 't2|' || pg_backend_pid() || '|' || count(*) FROM public.items;
COMMIT;
BEGIN;
SELECT 't3|' || pg_backend_pid() || '|' || count(*) || '|' || coalesce(quote_literal(current_setting('app.tenant_id', true)), 'NULL') FROM public.items;
COMMIT;
SQL
  pg_expect_ok "three transactions"
  t1="$(printf '%s\n' "$OUT" | grep '^t1|')"; t2="$(printf '%s\n' "$OUT" | grep '^t2|')"; t3="$(printf '%s\n' "$OUT" | grep '^t3|')"
  expect_eq "$(echo "$t1" | cut -d'|' -f2)" "$(echo "$t3" | cut -d'|' -f2)" "backend pid tx1 vs tx3"
  expect_eq "$(echo "$t2" | cut -d'|' -f2)" "$(echo "$t3" | cut -d'|' -f2)" "backend pid tx2 vs tx3"
  expect_eq "$(echo "$t1" | cut -d'|' -f3)" "$SEED_A" "tx1 rows (context a)"
  expect_eq "$(echo "$t2" | cut -d'|' -f3)" "$SEED_B" "tx2 rows (context b)"
  expect_eq "$(echo "$t3" | cut -d'|' -f3)" "0" "tx3 rows (no context)"
  got="$(echo "$t3" | cut -d'|' -f4)"
  case "$got" in
    "''"|NULL) ;;
    *) fail "current_setting('app.tenant_id', true) in tx3: expected '' or NULL, got ${got}" ;;
  esac
  pass "pid $(echo "$t3" | cut -d'|' -f2) in all three; tx1=${SEED_A}, tx2=${SEED_B}, tx3=0; current_setting in tx3 = ${got}"

  step P11 "negative control for P10: set_config(..., false) in tx1 leaks a's rows into tx2"
  capture pg_as app_rw PW_APP_RW "$PG_PORT" shared <<SQL
BEGIN;
$(ctx a false)
SELECT 't1|' || pg_backend_pid() || '|' || count(*) FROM public.items;
COMMIT;
BEGIN;
SELECT 't2|' || pg_backend_pid() || '|' || count(*) FROM public.items;
COMMIT;
SQL
  pg_expect_ok "two transactions"
  t1="$(printf '%s\n' "$OUT" | grep '^t1|')"; t2="$(printf '%s\n' "$OUT" | grep '^t2|')"
  expect_eq "$(echo "$t1" | cut -d'|' -f2)" "$(echo "$t2" | cut -d'|' -f2)" "backend pid tx1 vs tx2"
  got="$(echo "$t2" | cut -d'|' -f3)"
  [ "$got" -gt 0 ] || fail "tx2 without set_config saw ${got} rows; expected a's rows (> 0)"
  pass "pid $(echo "$t2" | cut -d'|' -f2) in both; tx2 without set_config saw ${got} rows of a"

  step P12 "app_rw cannot DISABLE or NO FORCE row-level security (SQLSTATE 42501); app_owner can (rolled back)"
  capture pg_as app_rw PW_APP_RW "$PG_PORT" shared -c 'ALTER TABLE public.items DISABLE ROW LEVEL SECURITY'
  pg_expect_refusal 42501 "DISABLE ROW LEVEL SECURITY as app_rw"
  t1="$OUT"
  capture pg_as app_rw PW_APP_RW "$PG_PORT" shared -c 'ALTER TABLE public.items NO FORCE ROW LEVEL SECURITY'
  pg_expect_refusal 42501 "NO FORCE ROW LEVEL SECURITY as app_rw"
  t2="$OUT"
  capture pg_as app_owner PW_APP_OWNER "$PG_PORT" shared <<'SQL'
BEGIN;
ALTER TABLE public.items DISABLE ROW LEVEL SECURITY;
ALTER TABLE public.items NO FORCE ROW LEVEL SECURITY;
SELECT relrowsecurity || ',' || relforcerowsecurity FROM pg_class WHERE oid = 'public.items'::regclass;
ROLLBACK;
SQL
  pg_expect_ok "control as app_owner"
  expect_eq "$OUT" "false,false" "flags inside the owner's transaction"
  expect_eq "$(pg_admin shared -c "SELECT relrowsecurity || ',' || relforcerowsecurity FROM pg_class WHERE oid = 'public.items'::regclass")" "true,true" "flags after rollback"
  pass "app_rw: $(printf '%s\n' "$t1" | grep -m1 ERROR) / $(printf '%s\n' "$t2" | grep -m1 ERROR); app_owner turned both off inside a rolled-back transaction; flags now true,true"

  step P13 "app_rw cannot give itself BYPASSRLS (SQLSTATE 42501); the superuser can (rolled back)"
  capture pg_as app_rw PW_APP_RW "$PG_PORT" shared -c 'ALTER ROLE app_rw BYPASSRLS'
  pg_expect_refusal 42501 "ALTER ROLE app_rw BYPASSRLS as app_rw"
  t1="$OUT"
  capture pg_as postgres POSTGRES_PASSWORD "$PG_PORT" shared <<'SQL'
BEGIN;
ALTER ROLE app_rw BYPASSRLS;
SELECT rolbypassrls FROM pg_roles WHERE rolname = 'app_rw';
ROLLBACK;
SQL
  pg_expect_ok "control as the superuser"
  expect_eq "$OUT" "t" "rolbypassrls inside the superuser's transaction"
  expect_eq "$(pg_admin postgres -c "SELECT rolbypassrls FROM pg_roles WHERE rolname = 'app_rw'")" "f" "rolbypassrls after rollback"
  pass "app_rw: $(printf '%s\n' "$t1" | grep -m1 ERROR); superuser set it inside a rolled-back transaction; app_rw is NOBYPASSRLS"

  step P14 "app_rw with row_security = off gets an error (SQLSTATE 42501), not all rows; control with it on"
  capture pg_as app_rw PW_APP_RW "$PG_PORT" shared <<SQL
BEGIN;
$(ctx a true)
SELECT count(*) FROM public.items;
COMMIT;
SQL
  pg_expect_ok "control SELECT with row_security on"
  expect_eq "$OUT" "$SEED_A" "control count"
  capture pg_as app_rw PW_APP_RW "$PG_PORT" shared <<SQL
BEGIN;
$(ctx a true)
SET LOCAL row_security = off;
SELECT count(*) FROM public.items;
COMMIT;
SQL
  pg_expect_refusal 42501 "SELECT with row_security off"
  pass "control count=${SEED_A}; refusal: $(printf '%s\n' "$OUT" | grep -m1 ERROR)"

  step P15 "the weakness: inside a transaction with context a, app_rw sets context b and reads b's rows"
  capture pg_as app_rw PW_APP_RW "$PG_PORT" shared <<SQL
BEGIN;
$(ctx a true)
$(ctx b true)
SELECT count(*) || '|' || count(*) FILTER (WHERE tenant_id <> 'b') FROM public.items;
COMMIT;
SQL
  pg_expect_ok "switch context inside a transaction"
  expect_eq "$OUT" "${SEED_B}|0" "rows of b | rows of another tenant"
  pass "after switching from a to b, app_rw read ${SEED_B} rows of b (the database trusts the declared tenant)"
}

pg_pgbouncer() {
  local hdr row c1 c2 c3
  step B-PREFLIGHT "PgBouncer admin console: transaction mode, pool size 1 for database shared"
  capture pg_as pgb_admin PW_PGB_ADMIN "$PGB_PORT" pgbouncer -c 'SHOW CONFIG'
  pg_expect_ok "SHOW CONFIG"
  expect_eq "$(printf '%s\n' "$OUT" | awk -F'|' '$1 == "pool_mode" { print $2 }')" "transaction" "pool_mode"
  expect_eq "$(printf '%s\n' "$OUT" | awk -F'|' '$1 == "default_pool_size" { print $2 }')" "1" "default_pool_size"
  expect_eq "$(printf '%s\n' "$OUT" | awk -F'|' '$1 == "server_reset_query_always" { print $2 }')" "0" "server_reset_query_always"
  capture pg_as pgb_admin PW_PGB_ADMIN "$PGB_PORT" pgbouncer -c '\pset tuples_only off' -c 'SHOW DATABASES'
  pg_expect_ok "SHOW DATABASES"
  # Header row kept, so that columns are found by name, not position.
  hdr="$(printf '%s\n' "$OUT" | head -1)"
  row="$(printf '%s\n' "$OUT" | awk -F'|' '$1 == "shared"')"
  [ -n "$row" ] || fail "database shared not in SHOW DATABASES: ${OUT}"
  expect_eq "$(paste -d= <(printf '%s\n' "$hdr" | tr '|' '\n') <(printf '%s\n' "$row" | tr '|' '\n') | grep -E '^pool_size=' | cut -d= -f2)" "1" "pool_size of shared"
  expect_eq "$(paste -d= <(printf '%s\n' "$hdr" | tr '|' '\n') <(printf '%s\n' "$row" | tr '|' '\n') | grep -E '^pool_mode=' | cut -d= -f2)" "transaction" "pool_mode of shared"
  pass "pool_mode=transaction, default_pool_size=1, server_reset_query_always=0; shared: pool_size=1, pool_mode=transaction"

  # B2 runs before B1: B1 leaves a's session value on the one server
  # connection, which would then show through B2 as well.
  step B2 "through PgBouncer: client 1 uses set_config(..., true); client 2 with no context sees zero rows"
  capture pg_as app_rw PW_APP_RW "$PGB_PORT" shared <<SQL
BEGIN;
$(ctx a true)
SELECT 'c1|' || pg_backend_pid() || '|' || count(*) FROM public.items;
COMMIT;
SQL
  pg_expect_ok "client 1"
  c1="$(printf '%s\n' "$OUT" | grep '^c1|')"
  capture pg_as app_rw PW_APP_RW "$PGB_PORT" shared <<'SQL'
BEGIN;
SELECT 'c2|' || pg_backend_pid() || '|' || count(*) FROM public.items;
COMMIT;
SQL
  pg_expect_ok "client 2"
  c2="$(printf '%s\n' "$OUT" | grep '^c2|')"
  capture pg_as app_rw PW_APP_RW "$PGB_PORT" shared <<SQL
BEGIN;
$(ctx b true)
SELECT 'c3|' || pg_backend_pid() || '|' || count(*) FROM public.items;
COMMIT;
SQL
  pg_expect_ok "client 3 (control)"
  c3="$(printf '%s\n' "$OUT" | grep '^c3|')"
  [ "$(echo "$c1" | cut -d'|' -f2)" = "$(echo "$c2" | cut -d'|' -f2)" ] ||
    setup_fail "clients 1 and 2 did not share the server connection: ${c1} / ${c2}"
  expect_eq "$(echo "$c1" | cut -d'|' -f3)" "$SEED_A" "client 1 rows (context a)"
  expect_eq "$(echo "$c2" | cut -d'|' -f3)" "0" "client 2 rows (no context)"
  expect_eq "$(echo "$c3" | cut -d'|' -f3)" "$SEED_B" "client 3 rows (context b, control)"
  pass "server pid $(echo "$c1" | cut -d'|' -f2) for clients 1 and 2 (client 3: $(echo "$c3" | cut -d'|' -f2)); client 1 saw ${SEED_A}, client 2 saw 0, control client 3 saw ${SEED_B}"

  step B1 "negative control for B2: client 1 uses set_config(..., false); client 2 with no context sees a's rows"
  capture pg_as app_rw PW_APP_RW "$PGB_PORT" shared <<SQL
BEGIN;
$(ctx a false)
SELECT 'c1|' || pg_backend_pid() || '|' || count(*) FROM public.items;
COMMIT;
SQL
  pg_expect_ok "client 1"
  c1="$(printf '%s\n' "$OUT" | grep '^c1|')"
  capture pg_as app_rw PW_APP_RW "$PGB_PORT" shared <<'SQL'
BEGIN;
SELECT 'c2|' || pg_backend_pid() || '|' || count(*) FROM public.items;
COMMIT;
SQL
  pg_expect_ok "client 2"
  c2="$(printf '%s\n' "$OUT" | grep '^c2|')"
  [ "$(echo "$c1" | cut -d'|' -f2)" = "$(echo "$c2" | cut -d'|' -f2)" ] ||
    setup_fail "clients 1 and 2 did not share the server connection: ${c1} / ${c2}"
  [ "$(echo "$c2" | cut -d'|' -f3)" -gt 0 ] || fail "client 2 saw $(echo "$c2" | cut -d'|' -f3) rows; expected a's rows (> 0)"
  pass "server pid $(echo "$c1" | cut -d'|' -f2) for both clients; client 2, which set no context, saw $(echo "$c2" | cut -d'|' -f3) rows of a"
}
