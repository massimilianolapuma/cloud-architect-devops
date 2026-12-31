# Tenant data isolation proof

Proves, on local database containers in the Podman machine `cad`, what the
chapter `01-multi-tenant/tenant-data` claims about keeping one tenant's data
away from another's:

- **The recommendation, a database per tenant**, on PostgreSQL 17, SQL Server
  2022 and MongoDB 8: a tenant's credential reaches its own database and is
  refused on the other tenant's, at connection time and by name inside a
  query (P1-P5, Q1-Q3, M1-M4).
- **The deviation, shared tables with row-level security**, on PostgreSQL and
  SQL Server: with the tenant set for the transaction (PostgreSQL) or the
  session, read-only (SQL Server), the application sees and writes only that
  tenant's rows, sees nothing without a tenant, and cannot switch the policy
  off or bypass it (P6-P14, Q4-Q10). P15 shows the weakness: the database
  trusts the tenant that the session declares.
- **PostgreSQL through PgBouncer in transaction mode**: a tenant set with
  `set_config(..., true)` does not reach the next client on the same server
  connection, while a session-level `set_config(..., false)` does (B2, B1).

Every refusal is matched on its error code (SQLSTATE, SQL Server error
number, MongoDB code), not on its message, and has a control next to it that
must succeed. Since 2026-12-07 every refusal also has a control that runs
the same statement where it is allowed: `DROP SECURITY POLICY` in Q10 (dbo,
inside a transaction rolled back), `find` in M3 (on the tenant's own
database) and the `UPDATE` of the tenant column in Q7 (as `app_probe`, which
has no column `DENY`, to the value the row already holds). A preflight confirms every object the assertions rely
on; its failure is reported as `SETUP FAILURE`, never as a passed refusal.

It does not prove anything on a managed service (Azure, Google Cloud),
CloudNativePG or its `Pooler`, keys, backups or restores. Results and what
was not exercised: `RESULTS.md`. Design: `.work/tenant-data/design.md`,
"Planned runnable piece" (decisions TD-D5, TD-D6).

## Files

| File | What |
|---|---|
| `check.sh` | Entry point: guard on machine `cad`, starts the containers, runs setup, preflights and every assertion in order, removes the containers |
| `lib.sh` | Shared helpers: container names and images, `PASS`/`FAIL` output, per-run passwords |
| `postgres/setup.sql` | The conventions to copy: role and database per tenant with `REVOKE CONNECT ... FROM PUBLIC`; `shared.public.items` owned by `app_owner`, `ENABLE` and `FORCE ROW LEVEL SECURITY`, policy `tenant_isolation` on `NULLIF(current_setting('app.tenant_id', true), '')`, `app_rw` `NOBYPASSRLS` |
| `postgres/pgbouncer.ini` | PgBouncer in transaction mode, one server connection for `app_rw`/`shared` |
| `postgres/checks.sh` | PG-PREFLIGHT, P1-P15, B-PREFLIGHT, B2, B1 |
| `sqlserver/setup.sql` | The conventions to copy: login, database and user per tenant; in `shared`, schema `security` with the predicate function and `security.tenant_policy` (filter, block `AFTER INSERT`, block `AFTER UPDATE`), `app_user` with `DENY UPDATE` on `tenant_id`, `app_probe` without it |
| `sqlserver/checks.sh` | MS-PREFLIGHT, Q1-Q10 |
| `mongo/setup.js` | The conventions to copy: one user per tenant database, `readWrite` on it only |
| `mongo/probe.js` | One tenant-user operation, printed as JSON with the error code |
| `mongo/checks.sh` | MG-PREFLIGHT, M1-M4 |

## Containers

All in the Podman connection `cad`, named `cad-tenant-data-*`, removed at the
start (leftovers) and at the end of every run:

| Container | Image |
|---|---|
| `cad-tenant-data-postgres` (pod `cad-tenant-data`) | `docker.io/library/postgres:17` |
| `cad-tenant-data-pgbouncer` (same pod, so 127.0.0.1 reaches PostgreSQL) | `docker.io/edoburu/pgbouncer:v1.26.1-p0` |
| `cad-tenant-data-mssql` | `mcr.microsoft.com/mssql/server:2022-CU27-GDR2-ubuntu-22.04` (linux/amd64, under Rosetta) |
| `cad-tenant-data-mongo` | `docker.io/library/mongo:8` |

No port is published and no cluster is used. Passwords are generated for
each run with `openssl rand`, kept in the script's environment and passed to
containers by variable name (`-e NAME`), so they never appear on a command
line or in the repository. The three administrator passwords are given to the
containers at creation and so sit in those containers' configuration inside
machine `cad` until the containers are removed at the end of the run; the
PgBouncer user list is written to a tmpfs.

SQL Server runs as `linux/amd64` under Rosetta, which Microsoft does not test
or support. If it does not start, Q1-Q10 are printed as `NOT EXERCISED` and
the run goes on with PostgreSQL and MongoDB (design decision TD-D6).

## Prerequisites

- The dedicated Podman machine `cad` is the running machine, with Rosetta
  (`task machine:status` exits 0 without a Rosetta warning).
- `openssl` on the Mac; network access to pull the four images the first time.

## Run

    task ref:tenant-data

About 30 s once the images are in the machine. Set `CAD_KEEP=1` to keep the
containers after the run for inspection; remove them with
`podman --connection cad rm -f` on the four names and
`podman --connection cad pod rm -f cad-tenant-data`.
