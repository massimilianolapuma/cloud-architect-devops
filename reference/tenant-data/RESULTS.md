# Tenant data isolation proof: results

Observed with `task ref:tenant-data` (script: `check.sh`). Only facts seen in
a run are recorded here.

## Run of 2026-12-04 on machine `cad`

### Environment

- macOS 27.2.1 arm64; Podman 6.1.4 (client and server), machine `cad`
  running (`task machine:status`: `project machine "cad" is active`, no
  Rosetta warning; `machine.sh rosetta`: `machine "cad" runs with Rosetta`).
- go-task 3.55.0; shellcheck 0.11.0 (`shellcheck -x check.sh`: no findings).
- Images, all in the Podman connection `cad`:

  | Image | Architecture | Digest | Version seen |
  |---|---|---|---|
  | `docker.io/library/postgres:17` | arm64 | `sha256:e6bb6bb75193a073127c65d9b002789653507ef3db1dff4242c5a9a17cf3ed40` | PostgreSQL 17.12 (Debian 17.12-1.pgdg13+1), psql 17.12 |
  | `docker.io/edoburu/pgbouncer:v1.26.1-p0` | arm64 | `sha256:3e89f38939cf42bb3639563e758a0d6f8a06f674bae790bf50c6415bf54d14ed` | PgBouncer 1.26.1 |
  | `mcr.microsoft.com/mssql/server:2022-latest` | amd64 (under Rosetta) | `sha256:4525e3efac9f3e241cb003bb2ff2a82818b502f37e12049d788b1a9fa7e13b7f` | 16.0.4325.4 RTM CU28 Developer Edition (64-bit) |
  | `docker.io/library/mongo:8` | arm64 | `sha256:af7530772bbc044310f24687ab01e63181627024beb8b814e07a9187009315e1` | server 8.3.17, mongosh 2.14.3 |

- SQL Server ran as `linux/amd64` under Rosetta, a configuration Microsoft
  does not test or support. Every Q result below comes from that
  configuration.
- No cluster was used. The minikube profile `cad` was already running in the
  machine and was not touched; the kube current context was `minikube`
  before and after the final run.

### How the piece was built (runs of the same day)

The checks (`check.sh`, `lib.sh`, `*/checks.sh`, `mongo/probe.js`) and the
task were written before the setup files.

1. `task ref:tenant-data`: `Error: unknown mount option "uid=70": invalid
   mount option`, exit 125 at START. The PgBouncer tmpfs options were changed
   to `rw,mode=1777`.
2. `SETUP FAILURE PG-SETUP: missing .../postgres/setup.sql` (the expected
   red: no setup yet).
3. With `postgres/setup.sql` and `postgres/pgbouncer.ini`: PG-SETUP passed;
   PG-PREFLIGHT failed on the check's own expectation (`concat_ws` prints
   booleans as `t`/`f`); the expectation was corrected.
4. With `mongo/setup.js` and `sqlserver/setup.sql`: `timeout waiting for
   mongo`. The log line looked for was present; `grep -q` closed the pipe and
   `pipefail` turned the SIGPIPE of `podman logs` into a failure. The
   readiness checks now read the whole log first.
5. MS-SETUP printed `Msg 257 ... Implicit conversion from data type
   sql_variant` (version query) and MS-PREFLIGHT stopped without a message (a
   failing query inside `$(...)`). Admin queries now go through `checked`,
   which prints the error; the next run showed `Msg 4191 ... Cannot resolve
   collation conflict for string_agg operation`, fixed with `COLLATE
   DATABASE_DEFAULT`.
6. P5 failed on a parser bug (the SQLSTATE pattern also matched `ERROR`);
   fixed. P13 failed on `t`/`f` output; the expectation was corrected.
7. Q2 failed because sqlcmd printed `Changed database context to
   'tenant_b'.`; sqlcmd now runs with `-m 1` (errors still shown).
8. **Q10 failed: a prediction of the design did not hold.** `ALTER SECURITY
   POLICY security.tenant_policy WITH (STATE = OFF)` as `app_user` returned
   error **33268**, not the predicted 15151. After the expectation for ALTER
   was changed, the next run showed `DROP SECURITY POLICY` returning error
   **3701**, not 15151. Both expected values in `sqlserver/checks.sh` now
   follow the observation, with a comment naming the prediction; see "Design
   predictions that did not hold".
9. Next run: every check PASS.
10. Mutation check: `REVOKE CONNECT ON DATABASE tenant_b FROM PUBLIC` removed
    from `postgres/setup.sql`: `FAIL PG-PREFLIGHT: CONNECT a->a, a->b, b->b,
    b->a, a->open_c, app_rw->shared, a->shared: expected 't,f,t,f,t,t,f', got
    't,t,t,f,t,t,f'`. The file was restored from a copy afterwards.
11. 21:32:33 to 21:33:02, final run from a clean state (no `cad-tenant-data`
    container before it): exit 0. Table below.

### Controller runs, 2026-12-05, after the build

12. 05:12:14, `task ref:tenant-data`: GUARD passed, then the start of the
    SQL Server container stalled in `Trying to pull
    mcr.microsoft.com/mssql/server:2022-latest` (the download stopped at
    192 MB, shortly after the host woke from sleep). Stopped by hand after
    about 16 minutes; no check ran; no container was left.
13. 05:28:40 to 05:29:25, `task ref:tenant-data` from a clean state: exit 0,
    last line `All tenant-data checks passed (P1-P15, B1-B2, Q1-Q10, M1-M4).`,
    `teardown: 0 cad-tenant-data containers left`. The image was pulled again
    and the tag `2022-latest` now resolved to another build: `MS-SETUP:
    setup.sql applied (16.0.4315.2 RTM CU27 Developer Edition (64-bit))`,
    digest `sha256:11927f5edc5122658e90b3a80ee36e8aef779310bf771415c1d89271859c73fd`. Run 11 used 16.0.4325.4 RTM CU28. So the checks passed on
    two builds of SQL Server 2022, and the tag is not a fixed version: with
    `--platform`, `podman run` asked the registry at every run.
14. Image pinned in `lib.sh` to
    `mcr.microsoft.com/mssql/server:2022-CU27-GDR2-ubuntu-22.04`. Read from
    the registry on 2026-12-05 before the change: that tag and `2022-latest`
    answer with the same digest
    (`sha256:11927f5edc5122658e90b3a80ee36e8aef779310bf771415c1d89271859c73fd`);
    the tag list of `mssql/server` holds no `2022-CU28` tag and a manifest
    request for `2022-CU28-ubuntu-22.04` answers 404, so the build of run 11
    (16.0.4325.4) can no longer be asked for by a version tag. Then
    `task ref:tenant-data` from a clean state, finished at 16:15:30 (start
    not recorded): exit 0, `MS-SETUP: setup.sql applied (16.0.4315.2 RTM
    CU27 Developer Edition (64-bit))`, last line `All tenant-data checks
    passed (P1-P15, B1-B2, Q1-Q10, M1-M4).`, `teardown: 0 cad-tenant-data
    containers left`. The server reports the build as "CU27"; the tag names
    it CU27-GDR2.

### Controller run, 2026-12-07: same-statement controls added

15. The three refusals that had no control running the same statement got
    one: Q7, `app_probe` (no column `DENY`) runs `UPDATE dbo.items SET
    tenant_id = N'a'` on a's row under context a, inside a transaction
    rolled back, and `app_user` runs the same statement and is refused with
    230; Q10, `sa` (dbo) runs `DROP SECURITY POLICY security.tenant_policy`
    inside a transaction, counts 0 policies, rolls back, and the policy is
    back and enabled; M3, `tenant_a` runs the same `find` on its own
    `tenant_a.items`. Then `task ref:tenant-data` from a clean state, 10:56:27
    to 10:56:55, image `2022-CU27-GDR2-ubuntu-22.04` (`MS-SETUP: setup.sql
    applied (16.0.4315.2 RTM CU27 Developer Edition (64-bit))`): exit 0.
    Observed: `PASS Q7: ... same statement (tenant_id to a) as app_probe
    updated 1 row (rolled back) and as app_user was refused: Msg 230 ...`;
    `PASS Q10: ... dbo's DROP inside a transaction removed it (0 policies)
    and the rollback restored it, enabled`; `PASS M3: control: find on
    tenant_a found 3; refusal: {"ok":false,"code":13,...}`. Last line `All
    tenant-data checks passed (P1-P15, B1-B2, Q1-Q10, M1-M4).`, `teardown: 0
    cad-tenant-data containers left`. Not run: a mutation that removes the
    column `DENY` to see Q7's refusal turn into a success.

### Final run, 21:32:33 to 21:33:02: every check PASS

| Id | Result | Observed |
|---|---|---|
| GUARD | PASS | `project machine "cad" is active` |
| START | PASS | pod `cad-tenant-data` (infra, postgres, pgbouncer), `cad-tenant-data-mssql`, `cad-tenant-data-mongo` |
| PG-SETUP | PASS | `setup.sql` applied; PgBouncer 1.26.1 answers on 6432 |
| PG-PREFLIGHT | PASS | 4 databases; `tenant_a`, `tenant_b`, `app_owner`, `app_rw` not superuser, `NOBYPASSRLS`; `CONNECT` a->a t, a->b f, b->b t, b->a f, a->open_c t, app_rw->shared t, a->shared f; seeds a=3, b=2; `shared.items` RLS enabled and forced, owner `app_owner`; policy `tenant_isolation`, `ALL`, `public`, `(tenant_id = NULLIF(current_setting('app.tenant_id'::text, true), ''::text))`; `app_rw` SELECT, INSERT, UPDATE yes, DELETE, TRUNCATE no |
| MG-SETUP | PASS | `setup.js` applied, server 8.3.17 |
| MG-PREFLIGHT | PASS | `security.authorization` enabled; each tenant database holds one user with `readWrite` on itself only; `admin` holds `root` only; seeds a=3, b=2 |
| MS-START | PASS | answered `SELECT 1` |
| MS-SETUP | PASS | `setup.sql` applied, 16.0.4325.4 RTM CU28 Developer Edition (64-bit) |
| MS-PREFLIGHT | PASS | 3 databases ONLINE; each tenant database holds only its own user, no `guest` CONNECT, `SELECT` and `INSERT` only; `app_user`, `app_probe` not dbo, not `db_owner`, no `ALTER ANY SECURITY POLICY`, no `ALTER` on `security`; `UPDATE(tenant_id)` denied to `app_user` only; policy enabled with FILTER, BLOCK AFTER INSERT, BLOCK AFTER UPDATE; seeds a=3, b=2 |
| P1 | PASS | `tenant_a` in `tenant_a`: count 3 |
| P2 | PASS | `tenant_b` in `tenant_b`, same host, port and method: count 2 |
| P3 | PASS | psql exit 2, `FATAL:  permission denied for database "tenant_b"` / `DETAIL:  User does not have CONNECT privilege.`; server log `sqlstate=42501` |
| P4 | PASS | `tenant_a` connected to `open_c` |
| P5 | PASS | control count 3 on the same connection; `ERROR:  0A000: cross-database references are not implemented: "tenant_b.public.items"` |
| P6 | PASS | context a: 3 rows, 0 of another tenant |
| P7 | PASS | no context: 0 rows (P6 saw 3; superuser sees a=3, b=2) |
| P8 | PASS | control INSERT for a: 1 row, rolled back; INSERT for b: `ERROR:  42501: new row violates row-level security policy for table "items"`; seeds intact |
| P9 | PASS | control UPDATE: 1 row, rolled back; `SET tenant_id = 'b'`: `ERROR:  42501: new row violates row-level security policy for table "items"`; committed UPDATE of b's row under context a: 0 rows, payload still `b-1` |
| P10 | PASS | backend pid 128 in all three transactions; tx1 (a) 3, tx2 (b) 2, tx3 (none) 0; `current_setting('app.tenant_id', true)` in tx3 = `''` (empty string) |
| P11 | PASS | pid 130 in both; tx2 without `set_config` saw 3 rows of a |
| P12 | PASS | `app_rw`: `ERROR:  42501: must be owner of table items` for DISABLE and for NO FORCE; `app_owner` turned both off inside a rolled-back transaction; flags then `true,true` |
| P13 | PASS | `app_rw`: `ERROR:  42501: permission denied to alter role`; the superuser (over TCP with password) set `BYPASSRLS` inside a rolled-back transaction; `app_rw` still `NOBYPASSRLS` |
| P14 | PASS | control count 3; with `SET LOCAL row_security = off`: `ERROR:  42501: query would be affected by row-level security policy for table "items"` |
| P15 | PASS | inside one transaction, context a then b: 2 rows of b, 0 of another tenant |
| B-PREFLIGHT | PASS | `pool_mode` transaction, `default_pool_size` 1, `server_reset_query_always` 0; database `shared`: `pool_size` 1, `pool_mode` transaction |
| B2 | PASS | server pid 154 for clients 1 and 2 (and control client 3); client 1 (a, `true`) 3 rows, client 2 (no context) 0, control client 3 (b, `true`) 2 |
| B1 | PASS | server pid 154 for both; client 2, with no context, saw 3 rows of a after client 1 used `set_config(..., false)` |
| Q1 | PASS | `tenant_a` in `tenant_a`: count 3 |
| Q2 | PASS | `tenant_b`: connect `-d tenant_b`, `USE tenant_b`, `SELECT` (2), `INSERT` (1 row, rolled back) all succeeded |
| Q3 | PASS | `-d tenant_b` as `tenant_a`: errors captured by the Extended Events session `4060,18456,18456`, client `Cannot open database "tenant_b" requested by the login. The login failed.` and `Login failed for user 'tenant_a'.`; `USE tenant_b`, `SELECT` and `INSERT` each `Msg 916, Level 14, State 2` (`The server principal "tenant_a" is not able to access the database "tenant_b" under the current security context.`) |
| Q4 | PASS | context a (read-only): 3 rows, 0 of another tenant |
| Q5 | PASS | no context: 0 rows; control session with context b: 2 rows, 0 of another tenant |
| Q6 | PASS | control INSERT for a: 1 row, rolled back; INSERT for b: `Msg 33504, Level 16, State 1` (block predicate on `shared.dbo.items`); seeds intact |
| Q7 | PASS | control UPDATE of `payload`: 1 row, rolled back; `SET tenant_id = N'b'`: `Msg 230, Level 14, State 1` (`The UPDATE permission was denied on the column 'tenant_id' ...`) |
| Q8 | PASS | `app_probe` control: 1 row, rolled back; `SET tenant_id = N'b'`: `Msg 33504, Level 16, State 1`; UPDATE of b's row under context a: 0 rows, payload still `b-1` |
| Q9 | PASS | control without `@read_only`: a then b, context `b`, 2 rows; with `@read_only = 1` on a: `Msg 15664, Level 16, State 1, Procedure sp_set_session_context` (`Cannot set key 'tenant_id' in the session context. The key has been set as read_only for this session.`); new read-only session b: 2 rows, 0 of another tenant |
| Q10 | PASS | `app_user` ALTER: `Msg 33268, Level 16, State 7` (`Cannot find the object "security.tenant_policy" because it does not exist or you do not have permissions.`); DROP: `Msg 3701, Level 14, State 20` (`Cannot drop the security policy 'tenant_policy', because it does not exist or you do not have permission.`); as dbo (`sa`) ALTER to OFF succeeded (`is_enabled` 0), then back ON (`is_enabled` 1) |
| M1 | PASS | `tenant_a` count 3; inserted 1, deleted 1, count back to 3 |
| M2 | PASS | `tenant_b` count 2; inserted 1, deleted 1, count back to 2 |
| M3 | PASS | `find` on `tenant_b.items` as `tenant_a`: code 13, `Unauthorized` (`not authorized on tenant_b to execute command { find: "items", ... }`) |
| M4 | PASS | `insertOne` on `tenant_b.items` as `tenant_a`: code 13, `Unauthorized`; `tenant_b` still holds 2 documents |

Last lines of the run: `All tenant-data checks passed (P1-P15, B1-B2,
Q1-Q10, M1-M4).` and `teardown: 0 cad-tenant-data containers left`. Task exit
code 0. Duration 29 s with the images already in the machine.

### Design predictions that did not hold

- **Q10**: the design predicted error 15151 for both statements. Observed:
  `ALTER SECURITY POLICY` as `app_user` returned **33268**, `DROP SECURITY
  POLICY` returned **3701** (the runs of steps 8, 9 and 11, the final run). Both messages
  say "does not exist or you do not have permission(s)", so, as the design
  expected for 15151, the code does not tell a missing policy from a missing
  permission; the preflight (policy present and enabled, `app_user` without
  `ALTER ANY SECURITY POLICY` or `ALTER` on `security`) and the dbo control
  carry the weight. The design and the chapter need the two codes corrected.

Every other expected code held as predicted: 42501 (P3, P8, P9, P12, P13,
P14), 0A000 (P5), 4060 and 916 (Q3), 33504 (Q6, Q8), 230 (Q7), 15664 (Q9), 13
(M3, M4). P10 recorded the empty string, one of the two values the design
allowed. P15 held: the application role can switch tenant inside a
transaction.

### How the codes were read

- PostgreSQL: psql with `VERBOSITY=verbose` prints the SQLSTATE of query
  errors. For P3, a refusal at connection time, psql prints only the message,
  so the server runs with `log_line_prefix` containing `sqlstate=%e
  user=%u db=%d` and the check reads the FATAL line for `user=tenant_a
  db=tenant_b` from the container log.
- SQL Server: sqlcmd prints `Msg <number>` for statement errors. For Q3's
  login with `-d tenant_b`, sqlcmd prints only the ODBC messages, so the
  check starts an Extended Events session on `error_reported` for errors 4060
  and 18456 (ring buffer, dispatch latency 1 s), reads the error numbers
  after the attempt and drops the session.
- MongoDB: `mongo/probe.js` prints the `code` and `codeName` of the
  exception.

### Observations

- B2 runs before B1, unlike the order in the design: B1 leaves a's
  session-level value on the single server connection, which would show
  through B2 as well. In the final run all clients of B2 and B1 used server
  pid 154.
- In the RLS database both engines name the database `shared`; the design
  named it only for SQL Server.
- Passwords were generated per run. The three administrator passwords were
  passed to the containers at creation (by variable name), so they sat in
  those containers' configuration inside machine `cad` until the containers
  were removed at the end of the run; the PgBouncer user list was written to
  a tmpfs. No password was written to the repository or the Mac's disk.
- State left behind: no `cad-tenant-data` container or pod
  (`podman --connection cad ps -a` listed only `cad`, the minikube node that
  was running before). The images stay in the machine.
- The kube contexts `dol-lab-aks` and `minikube`, the minikube profiles
  `minikube` and `cad`, and the user's default Podman machine were not
  touched.

## Rerun of 2026-12-22 in `task e2e`

`task e2e` ran this piece from a clean state: every check PASS (P1-P15, B1-B2, Q1-Q10, M1-M4), with SQL Server 16.0.4315.2 under Rosetta and MongoDB 8.3.17. The whole run, its environment and the earlier runs of that day are in `reference/RESULTS-phase-1.md`.

## Not exercised live

- The `NOT EXERCISED` path for SQL Server (TD-D6): SQL Server started in
  every run, so the branch that goes on without it did not run.
- The guard refusing to run when `cad` is not the running machine: not
  tried, because that needs a machine switch.
- Everything on a managed service: customer-managed keys, tenant-owned keys
  and their disable and destroy behaviour, Azure built-in PgBouncer, Cloud
  SQL Managed Connection Pooling, Cloud SQL for SQL Server, Azure SQL,
  DocumentDB and Cosmos DB roles, Firestore IAM conditions, Atlas roles.
- CloudNativePG on AKS, GKE or anywhere else: its `Pooler`, backups,
  recovery and volume encryption; the move of a tenant database from
  CloudNativePG into a managed instance.
- The SqlClient (or any driver) pool reset of `SESSION_CONTEXT`: sqlcmd opens
  a new session per call; no driver pool was used.
- TDE, `pg_tde`, client-side field-level encryption, per-database restore.
- Load, connection limits and pool sizing per tenant (D6).
- Everything in "Beyond the database" (object storage, cache, search,
  messaging, attribution of load).
