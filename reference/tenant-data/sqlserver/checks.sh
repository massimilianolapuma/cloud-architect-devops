# shellcheck shell=bash
# SQL Server 2022: database per tenant (Q1-Q3) and shared tables with
# row-level security (Q4-Q10). Sourced by ../check.sh after ../lib.sh;
# defines functions only.
#
# Client: sqlcmd (mssql-tools18) inside the SQL Server container, always
# over TCP to 127.0.0.1 with SQL authentication, the password handed over in
# SQLCMDPASSWORD by variable name. Expected error numbers are the design's
# predictions; any other number, or a success, fails the run.
#
# The image is linux/amd64 only and runs under Rosetta in machine cad, a
# configuration Microsoft does not support; results are recorded as such.

MS_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
SQLCMD="/opt/mssql-tools18/bin/sqlcmd"

ms_as() { # <login> <password variable> <db> <sqlcmd args...>
  local login="$1" pwvar="$2" db="$3"; shift 3
  SQLCMDPASSWORD="${!pwvar}" pc exec -i -e SQLCMDPASSWORD "$MSSQL" \
    "$SQLCMD" -C -S 127.0.0.1 -U "$login" -d "$db" -I -b -m 1 -h -1 -W -s '|' "$@"
}
ms_sa() { local db="$1"; shift; checked ms_as sa MSSQL_SA_PASSWORD "$db" "$@"; }

# First error number printed by sqlcmd ("Msg 916, Level 14, ...").
msg_of() {
  printf '%s\n' "$1" | grep -oE 'Msg [0-9]+,' | head -1 | grep -oE '[0-9]+' || true
}

ms_expect_refusal() { # <expected number> <what>: uses OUT and RC from capture
  local want="$1" what="$2" got
  [ "$RC" -ne 0 ] || fail "${what} succeeded; expected error ${want}. Output: ${OUT}"
  got="$(msg_of "$OUT")"
  [ "$got" = "$want" ] || fail "${what}: expected error ${want}, got '${got:-none}'. Output: ${OUT}"
}

ms_expect_ok() { # <what>
  [ "$RC" -eq 0 ] || fail "$1 failed (exit ${RC}): ${OUT}"
}

first_msg_line() { printf '%s\n' "$1" | grep -m1 -A1 -E '^Msg [0-9]+' | tr '\n' ' '; }

# Rows per tenant in shared.dbo.items as sa. The security policy filters sa
# too, so it is switched off inside a transaction that is rolled back.
ms_shared_counts() {
  ms_sa shared -Q "SET NOCOUNT ON; BEGIN TRAN; ALTER SECURITY POLICY security.tenant_policy WITH (STATE = OFF); SELECT STRING_AGG(CONCAT(tenant_id, '=', n) COLLATE DATABASE_DEFAULT, ',') WITHIN GROUP (ORDER BY tenant_id) FROM (SELECT tenant_id, COUNT(*) AS n FROM dbo.items GROUP BY tenant_id) s; ROLLBACK;"
}

ms_expect_seed_intact() {
  expect_eq "$(ms_shared_counts)" "a=${SEED_A},b=${SEED_B}" "shared.dbo.items after ${CURRENT}"
}

ms_up() {
  pc run -d --name "$MSSQL" --platform linux/amd64 -e ACCEPT_EULA=Y -e MSSQL_SA_PASSWORD \
    "$MSSQL_IMAGE" >/dev/null
}

# 0 when SQL Server answers; 1 while starting; 2 when the container died.
ms_probe() {
  local st
  st="$(state_of "$MSSQL")"
  [ "$st" = "running" ] || return 2
  ms_as sa MSSQL_SA_PASSWORD master -Q 'SET NOCOUNT ON; SELECT 1' >/dev/null 2>&1 || return 1
}

# Sets MS_UNAVAILABLE to the reason when SQL Server cannot be started.
ms_wait() {
  local end=$((SECONDS + 300)) rc
  MS_UNAVAILABLE=""
  while :; do
    rc=0; ms_probe || rc=$?
    [ "$rc" -eq 0 ] && return 0
    if [ "$rc" -eq 2 ]; then
      MS_UNAVAILABLE="container $(state_of "$MSSQL"), exit code $(pc inspect -f '{{.State.ExitCode}}' "$MSSQL" 2>/dev/null); last log lines: $(pc logs --tail 5 "$MSSQL" 2>&1 | tr '\n' ' ')"
      return 1
    fi
    if [ "$SECONDS" -ge "$end" ]; then
      MS_UNAVAILABLE="no answer to SELECT 1 within 300 s"
      return 1
    fi
    sleep 3
  done
}

ms_setup() {
  step "MS-SETUP" "logins, databases, users, seed rows, security policy (sqlserver/setup.sql)"
  [ -f "${MS_DIR}/setup.sql" ] || setup_fail "missing ${MS_DIR}/setup.sql"
  # sqlcmd resolves $(PW_...) scripting variables from the environment.
  SQLCMDPASSWORD="$MSSQL_SA_PASSWORD" capture pc exec -i -e SQLCMDPASSWORD \
    -e PW_TENANT_A -e PW_TENANT_B -e PW_APP_USER -e PW_APP_PROBE "$MSSQL" \
    "$SQLCMD" -C -S 127.0.0.1 -U sa -d master -I -b < "${MS_DIR}/setup.sql"
  [ "$RC" -eq 0 ] || setup_fail "setup.sql: ${OUT}"
  pass "setup.sql applied ($(ms_sa master -Q "SET NOCOUNT ON; SELECT CONCAT(CAST(SERVERPROPERTY('ProductVersion') AS nvarchar(64)), ' ', CAST(SERVERPROPERTY('ProductLevel') AS nvarchar(64)), ' ', CAST(SERVERPROPERTY('ProductUpdateLevel') AS nvarchar(64)), ' ', CAST(SERVERPROPERTY('Edition') AS nvarchar(128)))"))"
}

ms_preflight() {
  local got
  step "MS-PREFLIGHT" "databases, users, grants, guest, policy, predicates and seed rows as sa"
  got="$(ms_sa master -Q "SET NOCOUNT ON; SELECT STRING_AGG(CONCAT(name, '=', state_desc) COLLATE DATABASE_DEFAULT, ',') WITHIN GROUP (ORDER BY name) FROM sys.databases WHERE name IN ('tenant_a','tenant_b','shared')")"
  expect_eq "$got" "shared=ONLINE,tenant_a=ONLINE,tenant_b=ONLINE" "databases"
  for t in a b; do
    got="$(ms_sa "tenant_${t}" -Q "SET NOCOUNT ON; SELECT STRING_AGG(name COLLATE DATABASE_DEFAULT, ',') WITHIN GROUP (ORDER BY name) FROM sys.database_principals WHERE type IN ('S','U','G','E','X','C','K') AND name NOT IN ('dbo','guest','INFORMATION_SCHEMA','sys')")"
    expect_eq "$got" "tenant_${t}" "users in database tenant_${t}"
    got="$(ms_sa "tenant_${t}" -Q "SET NOCOUNT ON; SELECT COUNT(*) FROM sys.database_permissions WHERE grantee_principal_id = DATABASE_PRINCIPAL_ID('guest') AND permission_name = 'CONNECT' AND state IN ('G','W')")"
    expect_eq "$got" "0" "guest CONNECT in tenant_${t}"
    got="$(ms_sa "tenant_${t}" -Q "SET NOCOUNT ON; SELECT STRING_AGG(CONCAT(permission_name, ':', state_desc) COLLATE DATABASE_DEFAULT, ',') WITHIN GROUP (ORDER BY permission_name) FROM sys.database_permissions WHERE grantee_principal_id = DATABASE_PRINCIPAL_ID('tenant_${t}') AND class = 1 AND major_id = OBJECT_ID('dbo.items')")"
    expect_eq "$got" "INSERT:GRANT,SELECT:GRANT" "tenant_${t} permissions on dbo.items"
  done
  expect_eq "$(ms_sa tenant_a -Q 'SET NOCOUNT ON; SELECT COUNT(*) FROM dbo.items')" "$SEED_A" "seeded rows in tenant_a"
  expect_eq "$(ms_sa tenant_b -Q 'SET NOCOUNT ON; SELECT COUNT(*) FROM dbo.items')" "$SEED_B" "seeded rows in tenant_b"
  for u in app_user app_probe; do
    got="$(ms_sa shared -Q "SET NOCOUNT ON; SELECT CONCAT(IS_ROLEMEMBER('db_owner', '${u}'), ',', CASE WHEN DATABASE_PRINCIPAL_ID('${u}') = 1 THEN 1 ELSE 0 END)")"
    expect_eq "$got" "0,0" "${u}: db_owner member, is dbo"
    got="$(ms_sa shared -Q "SET NOCOUNT ON; EXECUTE AS USER = '${u}'; SELECT CONCAT(HAS_PERMS_BY_NAME(NULL, 'DATABASE', 'ALTER ANY SECURITY POLICY'), ',', HAS_PERMS_BY_NAME('security', 'SCHEMA', 'ALTER'), ',', HAS_PERMS_BY_NAME('dbo.items', 'OBJECT', 'SELECT'), ',', HAS_PERMS_BY_NAME('dbo.items', 'OBJECT', 'INSERT'), ',', HAS_PERMS_BY_NAME('dbo.items', 'OBJECT', 'UPDATE', 'payload', 'COLUMN'), ',', HAS_PERMS_BY_NAME('dbo.items', 'OBJECT', 'UPDATE', 'tenant_id', 'COLUMN'), ',', HAS_PERMS_BY_NAME('dbo.items', 'OBJECT', 'DELETE')); REVERT;")"
    if [ "$u" = app_user ]; then
      expect_eq "$got" "0,0,1,1,1,0,0" "${u}: ALTER ANY SECURITY POLICY, ALTER security, SELECT, INSERT, UPDATE(payload), UPDATE(tenant_id), DELETE"
    else
      expect_eq "$got" "0,0,1,1,1,1,0" "${u}: ALTER ANY SECURITY POLICY, ALTER security, SELECT, INSERT, UPDATE(payload), UPDATE(tenant_id), DELETE"
    fi
  done
  got="$(ms_sa shared -Q "SET NOCOUNT ON; SELECT CONCAT(SCHEMA_NAME(schema_id), '.', name, ':', is_enabled) FROM sys.security_policies")"
  expect_eq "$got" "security.tenant_policy:1" "security policy"
  got="$(ms_sa shared -Q "SET NOCOUNT ON; SELECT STRING_AGG(CONCAT(predicate_type_desc, ':', ISNULL(operation_desc, '-'), ':', OBJECT_NAME(target_object_id)) COLLATE DATABASE_DEFAULT, ',') WITHIN GROUP (ORDER BY predicate_type_desc, operation_desc) FROM sys.security_predicates")"
  expect_eq "$got" "BLOCK:AFTER INSERT:items,BLOCK:AFTER UPDATE:items,FILTER:-:items" "security predicates"
  expect_eq "$(ms_shared_counts)" "a=${SEED_A},b=${SEED_B}" "shared.dbo.items rows per tenant (policy off, rolled back)"
  MS_A_ID="$(ms_sa shared -Q "SET NOCOUNT ON; BEGIN TRAN; ALTER SECURITY POLICY security.tenant_policy WITH (STATE = OFF); SELECT MIN(id) FROM dbo.items WHERE tenant_id = N'a'; ROLLBACK;")"
  MS_B_ID="$(ms_sa shared -Q "SET NOCOUNT ON; BEGIN TRAN; ALTER SECURITY POLICY security.tenant_policy WITH (STATE = OFF); SELECT MIN(id) FROM dbo.items WHERE tenant_id = N'b'; ROLLBACK;")"
  expect_eq "$(ms_sa shared -Q "SET NOCOUNT ON; SELECT is_enabled FROM sys.security_policies WHERE name = 'tenant_policy'")" "1" "policy enabled after the rolled-back counts"
  pass "3 databases ONLINE; each tenant database holds only its own user, no guest CONNECT, SELECT+INSERT only; app_user and app_probe not dbo, not db_owner, no ALTER ANY SECURITY POLICY, no ALTER on security; tenant_id UPDATE denied to app_user only; policy on with FILTER, BLOCK AFTER INSERT, BLOCK AFTER UPDATE; seeds a=${SEED_A} b=${SEED_B}; a's row id ${MS_A_ID}, b's row id ${MS_B_ID}"
}

# Error numbers raised at login time, captured by an Extended Events
# session: sqlcmd prints only the message text for login failures.
ms_xe_start() {
  ms_sa master -Q "SET NOCOUNT ON;
IF EXISTS (SELECT 1 FROM sys.server_event_sessions WHERE name = 'cad_tenant_data_login') DROP EVENT SESSION cad_tenant_data_login ON SERVER;
CREATE EVENT SESSION cad_tenant_data_login ON SERVER
  ADD EVENT sqlserver.error_reported (WHERE (error_number = 4060 OR error_number = 18456))
  ADD TARGET package0.ring_buffer WITH (MAX_DISPATCH_LATENCY = 1 SECONDS);
ALTER EVENT SESSION cad_tenant_data_login ON SERVER STATE = START;" >/dev/null
}
ms_xe_errors() { # comma-separated error numbers captured so far
  ms_sa master -Q "SET NOCOUNT ON;
SELECT ISNULL(STRING_AGG(CAST(e.x.value('(data[@name=\"error_number\"]/value)[1]', 'int') AS varchar(10)) COLLATE DATABASE_DEFAULT, ','), '')
FROM (SELECT CAST(t.target_data AS xml) AS xd FROM sys.dm_xe_session_targets t
      JOIN sys.dm_xe_sessions s ON s.address = t.event_session_address
      WHERE s.name = 'cad_tenant_data_login' AND t.target_name = 'ring_buffer') q
CROSS APPLY q.xd.nodes('RingBufferTarget/event') AS e(x);"
}
ms_xe_stop() {
  ms_sa master -Q "IF EXISTS (SELECT 1 FROM sys.server_event_sessions WHERE name = 'cad_tenant_data_login') DROP EVENT SESSION cad_tenant_data_login ON SERVER;" >/dev/null
}

ms_db_per_tenant() {
  local got r1 r2 r3

  step Q1 "login tenant_a connected to database tenant_a reads its rows"
  capture ms_as tenant_a PW_TENANT_A tenant_a -Q 'SET NOCOUNT ON; SELECT COUNT(*) FROM dbo.items'
  ms_expect_ok "SELECT as tenant_a"
  expect_eq "$OUT" "$SEED_A" "row count"
  pass "count=${OUT} (seeded ${SEED_A})"

  step Q2 "login tenant_b runs Q3's four statements against database tenant_b, all succeed"
  capture ms_as tenant_b PW_TENANT_B tenant_b -Q 'SET NOCOUNT ON; SELECT DB_NAME()'
  ms_expect_ok "connect with -d tenant_b"
  expect_eq "$OUT" "tenant_b" "DB_NAME() after -d tenant_b"
  capture ms_as tenant_b PW_TENANT_B tenant_b -Q 'SET NOCOUNT ON; USE tenant_b; SELECT DB_NAME()'
  ms_expect_ok "USE tenant_b"
  expect_eq "$OUT" "tenant_b" "DB_NAME() after USE tenant_b"
  capture ms_as tenant_b PW_TENANT_B tenant_b -Q 'SET NOCOUNT ON; SELECT COUNT(*) FROM tenant_b.dbo.items'
  ms_expect_ok "SELECT from tenant_b.dbo.items"
  expect_eq "$OUT" "$SEED_B" "row count"
  capture ms_as tenant_b PW_TENANT_B tenant_b -Q "SET NOCOUNT ON; BEGIN TRAN; INSERT INTO tenant_b.dbo.items (tenant_id, payload) VALUES (N'b', N'q2-control'); SELECT @@ROWCOUNT; ROLLBACK;"
  ms_expect_ok "INSERT into tenant_b.dbo.items"
  expect_eq "$OUT" "1" "rows inserted (rolled back)"
  expect_eq "$(ms_sa tenant_b -Q 'SET NOCOUNT ON; SELECT COUNT(*) FROM dbo.items')" "$SEED_B" "tenant_b rows after rollback"
  pass "connect -d tenant_b, USE tenant_b, SELECT (count ${SEED_B}) and INSERT (1 row, rolled back) all succeeded"

  step Q3 "login tenant_a cannot open or reach database tenant_b (4060 at login, 916 otherwise)"
  ms_xe_start
  capture ms_as tenant_a PW_TENANT_A tenant_b -Q 'SELECT 1'
  [ "$RC" -ne 0 ] || { ms_xe_stop; fail "tenant_a connected to tenant_b: ${OUT}"; }
  r1="$(printf '%s' "$OUT" | tr '\n' ' ')"
  got=""
  for _ in $(seq 1 15); do
    got="$(ms_xe_errors)"
    case ",${got}," in *,4060,*) break ;; esac
    sleep 1
  done
  ms_xe_stop
  case ",${got}," in
    *,4060,*) ;;
    *) fail "login with -d tenant_b: expected error 4060 among the errors, captured '${got:-none}'; client said: ${r1}" ;;
  esac
  capture ms_as tenant_a PW_TENANT_A tenant_a -Q 'USE tenant_b'
  ms_expect_refusal 916 "USE tenant_b"
  r2="$(first_msg_line "$OUT")"
  capture ms_as tenant_a PW_TENANT_A tenant_a -Q 'SET NOCOUNT ON; SELECT COUNT(*) FROM tenant_b.dbo.items'
  ms_expect_refusal 916 "SELECT from tenant_b.dbo.items"
  r3="$(first_msg_line "$OUT")"
  capture ms_as tenant_a PW_TENANT_A tenant_a -Q "SET NOCOUNT ON; INSERT INTO tenant_b.dbo.items (tenant_id, payload) VALUES (N'a', N'q3-refused')"
  ms_expect_refusal 916 "INSERT into tenant_b.dbo.items"
  expect_eq "$(ms_sa tenant_b -Q 'SET NOCOUNT ON; SELECT COUNT(*) FROM dbo.items')" "$SEED_B" "tenant_b rows after the refused INSERT"
  pass "login -d tenant_b: errors captured ${got}; client: ${r1}| USE: ${r2}| SELECT: ${r3}| INSERT: $(first_msg_line "$OUT")"
}

# Statement that sets the tenant for one session.
sctx() { printf "EXEC sp_set_session_context N'tenant_id', N'%s'%s;" "$1" "${2:+, @read_only = 1}"; }

ms_rls() {
  local got r1

  step Q4 "app_user with context a sees only a's rows"
  capture ms_as app_user PW_APP_USER shared -Q "SET NOCOUNT ON; $(sctx a ro) SELECT CONCAT(COUNT(*), '|', SUM(CASE WHEN tenant_id <> N'a' THEN 1 ELSE 0 END)) FROM dbo.items"
  ms_expect_ok "read under context a"
  expect_eq "$OUT" "${SEED_A}|0" "rows | rows of another tenant"
  pass "count=${SEED_A}, rows of another tenant=0"

  step Q5 "app_user with no context sees zero rows; control: a new session with context b"
  capture ms_as app_user PW_APP_USER shared -Q 'SET NOCOUNT ON; SELECT COUNT(*) FROM dbo.items'
  ms_expect_ok "read without context"
  expect_eq "$OUT" "0" "rows without context"
  capture ms_as app_user PW_APP_USER shared -Q "SET NOCOUNT ON; $(sctx b ro) SELECT CONCAT(COUNT(*), '|', SUM(CASE WHEN tenant_id <> N'b' THEN 1 ELSE 0 END)) FROM dbo.items"
  ms_expect_ok "read under context b"
  expect_eq "$OUT" "${SEED_B}|0" "control: rows of b | rows of another tenant"
  pass "no context: 0 rows; control session with context b: ${SEED_B} rows, none of another tenant; Q4 saw ${SEED_A}"

  step Q6 "under context a, app_user's INSERT of a row for b fails (error 33504); control inserts for a (rolled back)"
  capture ms_as app_user PW_APP_USER shared -Q "SET NOCOUNT ON; $(sctx a ro) BEGIN TRAN; INSERT INTO dbo.items (tenant_id, payload) VALUES (N'a', N'q6-control'); SELECT @@ROWCOUNT; ROLLBACK;"
  ms_expect_ok "control INSERT for a"
  expect_eq "$OUT" "1" "rows inserted by the control"
  capture ms_as app_user PW_APP_USER shared -Q "SET NOCOUNT ON; $(sctx a ro) INSERT INTO dbo.items (tenant_id, payload) VALUES (N'b', N'q6-refused');"
  ms_expect_refusal 33504 "INSERT for b under context a"
  ms_expect_seed_intact
  pass "control inserted 1 row (rolled back); refusal: $(first_msg_line "$OUT"); seeds intact"

  step Q7 "under context a, app_user's UPDATE of tenant_id fails on the column DENY (error 230); the same UPDATE succeeds as app_probe"
  capture ms_as app_user PW_APP_USER shared -Q "SET NOCOUNT ON; $(sctx a ro) BEGIN TRAN; UPDATE dbo.items SET payload = payload WHERE id = ${MS_A_ID}; SELECT @@ROWCOUNT; ROLLBACK;"
  ms_expect_ok "control UPDATE of payload"
  expect_eq "$OUT" "1" "rows updated by the control"
  # Same-statement control: app_probe holds no column DENY. It sets the tenant
  # column to the value it already has ('a'), which the AFTER UPDATE block
  # predicate allows under context a; rolled back.
  capture ms_as app_probe PW_APP_PROBE shared -Q "SET NOCOUNT ON; $(sctx a ro) BEGIN TRAN; UPDATE dbo.items SET tenant_id = N'a' WHERE id = ${MS_A_ID}; SELECT @@ROWCOUNT; ROLLBACK;"
  ms_expect_ok "same-statement control: UPDATE tenant_id to a as app_probe"
  expect_eq "$OUT" "1" "rows updated by the same-statement control"
  capture ms_as app_user PW_APP_USER shared -Q "SET NOCOUNT ON; $(sctx a ro) UPDATE dbo.items SET tenant_id = N'a' WHERE id = ${MS_A_ID};"
  ms_expect_refusal 230 "UPDATE tenant_id to a as app_user"
  r1="$(first_msg_line "$OUT")"
  capture ms_as app_user PW_APP_USER shared -Q "SET NOCOUNT ON; $(sctx a ro) UPDATE dbo.items SET tenant_id = N'b' WHERE id = ${MS_A_ID};"
  ms_expect_refusal 230 "UPDATE tenant_id as app_user"
  ms_expect_seed_intact
  pass "control updated 1 row (rolled back); same statement (tenant_id to a) as app_probe updated 1 row (rolled back) and as app_user was refused: ${r1}; refusal (tenant_id to b): $(first_msg_line "$OUT")"

  step Q8 "app_probe (no column DENY): the AFTER UPDATE block predicate refuses moving a's row to b (error 33504)"
  capture ms_as app_probe PW_APP_PROBE shared -Q "SET NOCOUNT ON; $(sctx a ro) BEGIN TRAN; UPDATE dbo.items SET payload = payload WHERE id = ${MS_A_ID}; SELECT @@ROWCOUNT; ROLLBACK;"
  ms_expect_ok "control UPDATE of payload as app_probe"
  expect_eq "$OUT" "1" "rows updated by the control"
  capture ms_as app_probe PW_APP_PROBE shared -Q "SET NOCOUNT ON; $(sctx a ro) UPDATE dbo.items SET tenant_id = N'b' WHERE id = ${MS_A_ID};"
  ms_expect_refusal 33504 "UPDATE tenant_id to b as app_probe"
  r1="$(first_msg_line "$OUT")"
  got="$(ms_sa shared -Q "SET NOCOUNT ON; BEGIN TRAN; ALTER SECURITY POLICY security.tenant_policy WITH (STATE = OFF); SELECT payload FROM dbo.items WHERE id = ${MS_B_ID}; ROLLBACK;")"
  capture ms_as app_probe PW_APP_PROBE shared -Q "SET NOCOUNT ON; $(sctx a ro) UPDATE dbo.items SET payload = N'q8-tampered' WHERE id = ${MS_B_ID}; SELECT @@ROWCOUNT;"
  ms_expect_ok "UPDATE of b's row under context a"
  expect_eq "$OUT" "0" "rows of b updated under context a"
  expect_eq "$(ms_sa shared -Q "SET NOCOUNT ON; BEGIN TRAN; ALTER SECURITY POLICY security.tenant_policy WITH (STATE = OFF); SELECT payload FROM dbo.items WHERE id = ${MS_B_ID}; ROLLBACK;")" "$got" "b's row payload seen by sa"
  ms_expect_seed_intact
  pass "control updated 1 row (rolled back); refusal: ${r1}; UPDATE of b's row touched 0 rows, payload unchanged ('${got}')"

  step Q9 "after a read-only context a, setting b in the same session fails (error 15664); control without @read_only"
  capture ms_as app_user PW_APP_USER shared -Q "SET NOCOUNT ON; $(sctx a) $(sctx b) SELECT CONCAT(CAST(SESSION_CONTEXT(N'tenant_id') AS nvarchar(64)), '|', COUNT(*)) FROM dbo.items"
  ms_expect_ok "control: a then b without @read_only"
  expect_eq "$OUT" "b|${SEED_B}" "control: context | rows"
  capture ms_as app_user PW_APP_USER shared -Q "SET NOCOUNT ON; $(sctx a ro) $(sctx b) SELECT COUNT(*) FROM dbo.items"
  ms_expect_refusal 15664 "setting b after a read-only a"
  r1="$(first_msg_line "$OUT")"
  capture ms_as app_user PW_APP_USER shared -Q "SET NOCOUNT ON; $(sctx b ro) SELECT CONCAT(COUNT(*), '|', SUM(CASE WHEN tenant_id <> N'b' THEN 1 ELSE 0 END)) FROM dbo.items"
  ms_expect_ok "new session with b read-only"
  expect_eq "$OUT" "${SEED_B}|0" "new session b: rows | rows of another tenant"
  pass "control (no @read_only) switched a -> b and saw ${SEED_B} rows; refusal: ${r1}; new read-only session b saw ${SEED_B} rows, none of another tenant"

  # The design predicted error 15151 for both statements. The run of
  # 2026-12-04 showed 33268 for ALTER ("Cannot find the object ... because it
  # does not exist or you do not have permissions") and 3701 for DROP
  # ("Cannot drop the security policy ..., because it does not exist or you
  # do not have permission"). The expected values follow that observation;
  # RESULTS.md records the failed prediction for the design and the chapter.
  step Q10 "app_user cannot switch off (error 33268) or drop (error 3701) the security policy; dbo can switch it off"
  capture ms_as app_user PW_APP_USER shared -Q 'ALTER SECURITY POLICY security.tenant_policy WITH (STATE = OFF)'
  ms_expect_refusal 33268 "ALTER SECURITY POLICY as app_user"
  r1="$(first_msg_line "$OUT")"
  capture ms_as app_user PW_APP_USER shared -Q 'DROP SECURITY POLICY security.tenant_policy'
  ms_expect_refusal 3701 "DROP SECURITY POLICY as app_user"
  got="$(first_msg_line "$OUT")"
  capture ms_sa shared -Q "SET NOCOUNT ON; ALTER SECURITY POLICY security.tenant_policy WITH (STATE = OFF); SELECT is_enabled FROM sys.security_policies WHERE name = 'tenant_policy';"
  ms_expect_ok "control: ALTER as dbo (sa)"
  expect_eq "$OUT" "0" "policy state after dbo's ALTER"
  capture ms_sa shared -Q "SET NOCOUNT ON; ALTER SECURITY POLICY security.tenant_policy WITH (STATE = ON); SELECT is_enabled FROM sys.security_policies WHERE name = 'tenant_policy';"
  ms_expect_ok "set the policy back on"
  expect_eq "$OUT" "1" "policy enabled again"
  # Same-statement control for DROP: dbo (sa) drops the policy inside a
  # transaction, sees it gone, and rolls back; the policy must be back and on.
  capture ms_sa shared -Q "SET NOCOUNT ON; BEGIN TRAN; DROP SECURITY POLICY security.tenant_policy; SELECT COUNT(*) FROM sys.security_policies WHERE name = 'tenant_policy'; ROLLBACK; SELECT CONCAT(COUNT(*), '|', MAX(CAST(is_enabled AS int))) FROM sys.security_policies WHERE name = 'tenant_policy';"
  ms_expect_ok "control: DROP as dbo (sa), rolled back"
  expect_eq "$OUT" "$(printf '0\n1|1')" "policies inside the transaction, then count|enabled after the rollback"
  pass "ALTER: ${r1}| DROP: ${got}| dbo switched it off (is_enabled 0) and back on (is_enabled 1); dbo's DROP inside a transaction removed it (0 policies) and the rollback restored it, enabled"
}
