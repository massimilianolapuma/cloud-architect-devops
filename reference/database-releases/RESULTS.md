# Database releases: results

Run on 2026-12-24 on this Mac (arm64) and machine `cad` (Podman 6.1.4, applehv, Rosetta). Only what was seen; what was not run is at the end.

| Part | Versions |
|---|---|
| Engines | PostgreSQL 17 (`postgres:17`), SQL Server 2022 CU27-GDR2 (Developer edition, amd64 under Rosetta), MongoDB 8 (`mongo:8`, a replica set of one member) |
| .NET | SDK 11.0.101, EF Core 11.0.1, Npgsql provider 11.0.0 |
| Python | Alembic 1.20.1, SQLAlchemy 2.1.10, psycopg 3.3.11 |
| TypeScript | Node 26.15.1, migrate-mongo 14.0.7, driver 7.10.1 |
| Cluster | minikube profile `cad`, Kubernetes 1.37.0, the bootstrap's Argo CD, CloudNativePG and External Secrets |

## Commands

| Command | Result |
|---|---|
| `task db-releases:check` | 2026-12-24, exit 0 in 7.3 s: 85 tests, 31 of them of the model, 4 of the rule of the connection (L6) and 7 of the names (L7); its quick mode finds nothing in 8 scenarios and finds the 15 seeded faults |
| The same, with L8 and the correction below | 2026-12-26, 14:05, exit 0 in 7.0 s: 88 tests |
| `task ref:database-releases` | 2026-12-24, exit 0 in 16 min 31 s, builds included: 25 checks of the drivers' TLS and 134 cases, on PostgreSQL 62 (31 for each stack), SQL Server 36, MongoDB 36 |
| `task ref:database-releases -- postgres`, commit `ee626e8` **with the correction taken out by hand** | 2026-12-27, 05:03 to 05:07, exit 201 in 254 s, as expected: 65 of 66 cases passed; the one that failed is .NET, "a login that was shut out can be dropped" |
| `task ref:database-releases`, commit `ee626e8` | 2026-12-27, 05:07 to 05:20, exit 201 in 805 s: 139 passed, 1 failed, on SQL Server. (The log says 141: it still counted two cases that SQL Server and MongoDB do not run.) A fault of the new case, not of the migrator, see E2 |
| The same, commit `03828ff` | 2026-12-27, 05:22 to 05:33, exit 0 in 692 s: 25 checks of the drivers' TLS and 140 cases, on PostgreSQL 66 (33 for each stack), SQL Server 37, MongoDB 37. Lowest free disk 5,055 MiB |
| The two new cases of E3 **with the programs of `1c30b68`, before their correction**, suite of `457ee43` | 2026-12-27, 07:16 to 07:17, 51 s: all 8 failed as expected (two cases, four stacks) |
| `task ref:database-releases`, commit `457ee43` | 2026-12-27, 07:17 to 07:30, exit 0 in 785 s: 25 checks of the drivers' TLS and 148 cases, on PostgreSQL 70 (35 for each stack), SQL Server 39, MongoDB 39. Lowest free disk 4,698 MiB |
| `task ref:database-releases`, commit `ffb90f9`, of the branch without ADR 0014 on the platform | 2026-12-27, 16:44 to 16:58, exit 0 in 832 s: 25 checks of the drivers' TLS and 144 cases, on PostgreSQL 68 (34 for each stack), SQL Server 38, MongoDB 38. New is a new tenant whose list names a second release already: the first run gives rights to its own login only. Before `9cbf942` the .NET migrator would have failed there, by reading and by the offline test L8; that failure was not run on an engine |
| `task ref:database-releases-cluster` | 2026-12-24, exit 0 in 20 min 18 s, 12 PASS (K1 to K3), on a profile made new |
| The same, commit `6295e5a` | 2026-12-25, 11:49 to 12:09, exit 0 in 1227 s, 12 PASS, on a hub with the fence, which let `tenant-gp-*` through while the piece ran; `down.sh` closed it |
| The same, commit `a2cc505` | 2026-12-26, 02:00 to 02:19, exit 0 in 1137 s, 12 PASS; the fence let `tenant-gp-*` through again |
| The same, commit `a08799e` | 2026-12-26 23:48 to 2026-12-27 00:08, exit 0 in 1178 s, 12 PASS, under enforced impersonation; the fence let `tenant-gp-*` through again. Lowest free disk 2,068 MiB |
| The same, commit `03828ff`, Python and then .NET | 2026-12-27, 05:41 to 06:15, exit 201 in 2040 s: Python 12 PASS; .NET 5 PASS and then a fault of the check, which asked the list of EF Core for a column that it does not have |
| `task ref:database-releases-cluster -- dotnet python`, commit `6c0b330` | 2026-12-27, 06:15 to 06:58, exit 0 in 2570 s: **.NET 12 PASS** (1096 s), Python 12 PASS (980 s). Lowest free disk 4,914 MiB |
| `task ref:database-releases-cluster -- dotnet` on the platform itself, commit `fe5c899` | 2026-12-27, 17:34 to 17:52, exit 201 in 1091 s. **A fault of the fence, not of the proof**: it refused the changed Role of a living tenant's first list, because Argo CD merges a Role before it applies it. Corrected (`reference/gitops/fence/README.md`) |
| The same, commit `830262b` | 2026-12-27, 18:30 to 19:04, exit 201 in 2058 s. A fault of the proof: it counted a Pod that was being ended |
| `task ref:database-releases-cluster -- dotnet`, commit `4a62be9`, **on the platform itself, with lists of logins** (L8, L9) | 2026-12-30, 09:49 to 10:37, exit 0 in 2843 s, 16 PASS, on a hub made new. Lowest free disk 3,882 MiB |
| `task ref:database-releases-cluster -- python`, the same commit and form | 2026-12-30, 10:41 to 11:31, exit 0 in 2994 s, 16 PASS, on a hub made new. Lowest free disk 4,010 MiB |
| `task ref:database-releases-cluster-failures`, commit `4a62be9`, Python (L10) | 2026-12-30, 20:13 to 20:31, exit 0 in 1112 s: with five retries, and nobody ending the old sync, the returned file was applied after 379 s. Lowest free disk 4,814 MiB. Before that its one measure had been taken by hand, see K2 |
| `task db-releases:model` | exit 0 in 313.7 s on 2026-12-24: 11 scenarios, each 'complete, nothing found' (5,549 to 6,302,385 states). With one rule off at a time, four show no violation: `listForward`, `withdrawnFirstBack`, `oneWayBack`, `newTenantAlone` |

**The runs on the cluster before 2026-12-27 used the Python image only.** 201 is the exit code of `task` when one of its commands fails.

The engines keep their data in memory, one engine at a time. The programs are processes of the Mac that reach the engine through a published port.

## What was seen

**E0, the connection.** A client encrypts and verifies the certificate and the host's name; only `127.0.0.1`, `::1` and `localhost` may go without, and with a CA file they are verified too.

- *The rule alone (L6, offline).* 3 loopback names and 26 others, look-alikes such as `127.0.0.1.example.com` among them, each with and without a CA file, in the three languages; 6 connections of `gate/pg-copy.sh`.
- *The drivers against a small server of the proof.* The password was given on loopback, and to the right CA. It was not given to an unknown CA, another CA, a certificate for another name, or a server without TLS under a name that is not loopback. The same checks on the code before this rule: 16 of 26 failed, most of them because the client went on to log in (two of the checks have changed since).
- *The engines, with a certificate of a throwaway CA.* PostgreSQL (psycopg, Npgsql) and MongoDB: the right CA is accepted, another CA is refused; so is the same server as `localhost.` without a CA file. SQL Server: the same, but SqlClient takes no CA file, so the client with the CA ran on Linux (`dotnet/runtime:11.0`) with `SSL_CERT_FILE`; there a name that is not in the certificate was refused too.
- A refused certificate exits as a failed connection: 12, and 1 with SQL Server. On the cluster a Job would try again.

**E0 and L7, tenants whose names begin alike.** The login of a release is `tenant_<id>__r_1_6`, and `tenant-<id>--r-1-6` in Kubernetes; it was `tenant_<id>_1_6`, which is also the owner of the tenant `<id>-1-6`.

- *Rendered charts, offline.* Eight tenants, among them `acme`, `acme-1-6`, `acme-1-7`, `acme-corp`, `acme-db-ca`: no object, role of the server or Secret opened by a Role is shared. With the old names 16 were: for `acme-1-6` and for `acme-1-7`, the Secret with the password, its generator, the ExternalSecret, the role in the server, its `DatabaseRole`, the Role, its binding and the right to read the Secret. With the longest id and release number every name fits in 63 characters.
- *The engines, on every stack.* `tenant_acme` moved two releases, shut one out and was made again; `tenant_acme_corp` and `tenant_acme_1_6` kept rights and data, and an open session of each went on writing. The owner of `tenant_acme_1_6` is refused at the door of `tenant_acme`'s database.
- *The same with the old names put back on purpose.* On SQL Server the owner of `tenant_acme_1_6` got into the database of `tenant_acme` and its migration tool ran there with exit 0. On PostgreSQL it got in and was stopped only at a table. MongoDB keeps the users of each database apart, so there the names did not meet; that run ended earlier, at a fault of the client that it uncovered and that is repaired.

**L8, the rights that the .NET migrator gives and takes**, offline: it reads the SQL and runs none.

- Until 2026-12-26 the migrator gave `USAGE` on the schemas `app` and `release` and did not take it back. The test failed on that code for PostgreSQL ("SCHEMA app", "SCHEMA release") and passed for SQL Server, which is given no right on a schema. After the correction in `dotnet/Rights.cs` both pass.
- That PostgreSQL then drops the login is in E2 and K1.

**E1, the barrier of a shared server** (the owner has no right on the server).

| | SQL Server | MongoDB |
|---|---|---|
| Behind an open transaction, and behind a running statement | It waits; what they commit is there before it returns; the next write is refused | The same |
| At its limit | Pair, rights and lock are one transaction: **everything is undone**, exit 11 | Nothing is migrated, exit 11, **but the pair and the rights have moved**: the tenant has lost the way back to the older release |
| A second write of the open transaction while the migrator waits | Two outcomes seen: the old release is chosen as deadlock victim (1205) and stores nothing; or it waits until the migrator gives up, and both its writes are stored | Refused. **The refusal does not end the transaction**: the next run is refused too until it ends |
| A write that is trying again after a conflict | - | 20 rounds: stored 20 times, **never after the barrier had returned**, in the order of the server's own log. Without the barrier: 3 of 3 after it. In all 20 rounds the write came first, so the other order was not seen |

While the barrier waits, SQL Server also blocks whoever reads the pair.

**E2 to E7**, the same cases on Alembic with PostgreSQL, EF Core with PostgreSQL, EF Core with SQL Server and migrate-mongo with MongoDB.

- *E2.* An older release that was idle, frozen, in a statement, in a transaction, or connected again stored nothing. With the rights taken and the sessions left, one write got through. Every write of the application to a fact of the migrator was refused; its own start row was accepted. A process with the credential of another release stops (exit 3).
- *E2, a login that leaves (2026-12-27).* Without the correction the .NET stack failed on PostgreSQL: `2BP01`, the role "cannot be dropped because some objects depend on it", and it still held "schema app, schema release"; Alembic passed. With it, the login of 1.5 held nothing and was dropped on all four stacks. The control, the login of 1.6 with its rights: PostgreSQL refused it; **SQL Server and MongoDB dropped it all the same**, so there only what the login holds is the proof. SQL Server refuses while the login has an open session (15434): that failed the first run, whose control had left the application of 1.6 connected.
- *E2, the command `serve`, which the Pods run*, on the two PostgreSQL stacks: a write every second and exit 0 on SIGTERM.
- *E3.* Refused with nothing changed: a build that lacks a migration of the database, a way back to a build with a migration of its own, a skipped release, R3 when R2 never started, R1 before the owner's password was changed. A withdrawn release: back to its `previous`, forward to the release after, every row read. A migration that breaks on the data ends with 10; the release before keeps working, and after a repair the next run completes.
- *E3, the own login is missing (2026-12-27).* The run ends with 12 and gives nothing: on a new tenant; on a move forward, where the release before went on writing; on a way back to a release that was shut out, where nothing changed at all. With the login made, the next run ended with 0. Before the correction the first of the three, the new tenant, ended with 0 and an application without rights, on all four stacks; the case stops there, so the other two were not seen failing.
- *E3, an empty database (2026-12-27).* The migrator writes the mark of the owner true, so 1.6.2 after a first 1.6.1 was accepted. Before the correction it was refused with 11, on all four stacks. Since then the suite does not set the mark by hand; the case of the owner's password takes it away first.
- *E4.* Every value was read by both neighbours over the four releases, with a way back, a deletion and a new status in between. The three broken variants fail as expected.
- *E5.* Killed, resumed, met by a return to R0, with a frozen R0, with an inexact value, restored to its middle: no value missed. A backfill that only fills gaps leaves the older value.
- *E6.* No removal without a compared copy of the same run; a copy that lacks a value is not recorded; a deleted copy is noticed; the values were read back from the copy after the removal.
- *E7.* Killed after the rights, while it waited for a lock, and in a first run: the second run completed. On PostgreSQL the killed index build left an **invalid index**, which the second run replaced. A second migrator exits 12. With a limit of 1 s and two tries the migrator gave up after 3.5 to 3.7 s (MongoDB, with 5 s: 11.2 s), and the release before kept working. Alone, going back: EF Core and migrate-mongo do nothing, Alembic ends with an error.

**K1 to K3**, PostgreSQL through Argo CD, times from the commit to a healthy tenant.

- *The .NET image (2026-12-27).* The same cases, but for the probe with another CA and another name. The login of 1.5 left the server 63 s after the commit that took it out (Python in the same run: 37 s). Forward to 1.7: 44 s; one release back: 62 s; forward again: 46 s. The returned file: 58 s. The suspension during the backfill: 50 s. After the purge nothing was left 44 s after the tenant's file.
- *The connection, on the Python image.* The Jobs and the application verify the server's certificate with the CA of CloudNativePG, which the charts deliver; the application's session was encrypted. The same Pod with the CA of the cluster's other PostgreSQL server was refused ("certificate verify failed"), and so was the right CA with the server's address instead of its name ("does not match host name").
- *Two tenants side by side*, `gp-dr` and `gp-dr-1-5`. Each has its own roles and rights, and the Kubernetes API lets each read its own Secrets and none of the other's. After every move and the purge of the first, the second had the same Pod, password, roles and rights.
- *K1.* Forward to 1.7: 44 s; one release back: 50 s; forward again: 47 s (one run; 44 to 70 s in the runs of the day). An open session of 1.5 was ended ("terminating connection due to administrator command"). Taken out of the file, the login of 1.5 left the server with no new run of the migrator.
- *K2.* Exit 11 at once and in one Pod; the running Pod stayed, and came back on its build after a restart. **The returned file is not applied while the sync of the refused build is being tried again**: that sync keeps the refused build's chart and reads the newest files, which name another chart, so all ten retries fail, with `retry.refresh: true`. Left alone, the Job of the returned file appeared about 16 minutes after the commit (one observation, by hand). With that sync ended by hand it took 71 s (54 to 71 s in the runs of the day). The next release was then accepted without a new start.
- *K3.* A suspension during a backfill was applied after 88 s (88 to 119 s in the runs of the day); the backfill stayed open, went on after the resume and completed. After the purge the four roles stayed until the tenant's file was removed; 32 s later no role, database or Secret was left.

## What this asks of the design

1. **A returned file needs the sync of the refused build to be ended** (as `argocd app terminate-op` does), or the tenant waits for all the retries.
2. **An old column that was unique**: a unique rule that only ignores empty values is not enough. R3 leaves the old value in a row whose new value changes; when another row takes that value, R2 is refused after a way back. Here R3 removes the old rule and adds one on the new column.
3. **MongoDB at the limit of the barrier**: exit 11 does not mean "nothing changed" there.
4. **MongoDB cannot tie the start row to the login that writes it.** An application could write the start mark of another release. PostgreSQL does it with a right on one column, SQL Server with a check.
5. The attempt number must not reach the workload: in a first version every returned file started a new Pod.

## The trial of 2026-12-23

It came before this piece and tried single parts, in containers, one engine at a time. Its scripts and logs are not in this repository, so it cannot be repeated from here.

Versions: PostgreSQL 17.12, SQL Server 2022 CU27-GDR (Developer edition, under Rosetta), MongoDB 8.3.17; EF Core 10.0.16, Alembic 1.20.1, migrate-mongo 14.0.7 with driver 7.10.1.

| What was tried | Result | Again in the piece |
|---|---|---|
| Rights taken, sessions left alive, on the three engines | A running statement and an open transaction that only commits are still stored. With the sessions ended too, nothing was | E2 |
| The login disabled, on PostgreSQL and SQL Server | An open connection goes on writing | No |
| A second write refused in an open transaction on SQL Server, `XACT_ABORT` at its default | The first write is still committed | No |
| One login with a role for each release | Old code can ask for the newer role, and its write is stored | No |
| A record of live processes, with a process frozen between its check and its write | The write is stored on the three engines | No |
| EF Core, `Migrate(target)` with a later fix already applied, on SQL Server and PostgreSQL | It ran the fix's `Down`: column and value gone, exit 0 | Only refused by the class check |
| EF Core, a fix added again on the newer model with a new identifier | "Column specified more than once". It passed with the first identifier put back | No |
| EF Core, limits set on a closed connection | Lost: it waited 7.6 s, until the blocker ended | No |
| Alembic, `upgrade head` with two heads | An error | Only refused by the class check |
| Alembic, limits not committed before the connection is handed over | No table and no list afterwards, and the run said that it had succeeded | No |
| migrate-mongo, two runs at once with its lock on | Both ran; the entry was in the list twice | No |
| migrate-mongo, a limit for the whole client | No effect; `maxTimeMS` on each operation works | No |
| PostgreSQL, a migrator killed during a statement | The lock on the second connection was free at once; the statement ran on for 7.2 s, and at most 0.5 s with `client_connection_check_interval` at 1 s | No |
| PostgreSQL, `CREATE INDEX CONCURRENTLY IF NOT EXISTS` over an invalid index | Exit 0, and the index is still invalid | The right way, in E7 |
| MongoDB, an index build or a `collMod` waiting behind an open transaction | Writes to other documents of the collection are blocked | No |

## Rules broken on purpose

- The rule of the connection, 4 breaks: a prefix instead of the exact name, in each language and in `gate/pg-copy.sh`. All noticed.
- Offline, 12 breaks: 11 noticed at once. The twelfth, an Alembic file that skipped a statement, was not; the check was extended and now refuses it.
- Migrator, on Alembic with PostgreSQL, 11 breaks: 9 noticed. **Not noticed**: "complete" without asking that the final pass found no difference. In that pass the older release is already out and each difference is corrected, so no case depends on the rule. **No verdict**: a final pass that does not shut the older release out; the run did not end in 200 s and was not followed further.

## Limits of this proof

- One binary holds every build, and the releases of one stack share their code. The neighbours are not images by digest.
- The migrations of EF Core are written by hand, on a context without entities; no model snapshot is compared.
- "Restore" is a copy of the database taken earlier (`TEMPLATE`, a copy-only backup, the collections), with every right removed. It is not a point-in-time restore.
- The gate runs as `sa` on SQL Server; on PostgreSQL and MongoDB with a backup login. The store is a folder of the Mac.
- On the cluster the files are decided by `writer/` and signed with the writer's test key by the check itself: approvals and evidence of the real writer are not in the way. The mark "owner's password changed" is written by the check.
- The charts are those of `reference/gitops-promotion/` with files laid over them. That was the form until 2026-12-27; since then the proof uses the platform's own tenant chart, provisioning Job and writer.

## Not exercised live

- **On the .NET image**: another CA and another name of the server from a Pod, and the failures task. In containers Npgsql refused another CA (E0).
- **A CA in the trust store of the system**, SqlClient with a CA on macOS or Windows, and a renewal of CloudNativePG's CA while a tenant runs.
- **`gate/pg-copy.sh` with a server that is not loopback**: only what it hands to `psql` and `pg_dump` was looked at. Its container in the chart got the address of the server (`PGHOST` and the other names that these tools read) after the cluster run: a chart test covers it, no run does.
- **OpenBao in K1**: the piece's chart delivers the Secrets with External Secrets from the database's namespace.
- **A change of tier (K3)**, and so the owner of a premium tenant as a `DatabaseRole`.
- **R3, R4 and the gate on the cluster**, and a purge with registered copies.
- **The list "Failures, on request"** except the returned file: a repaired migration with `retry.refresh: true`, a migration longer than its deadline, a suspension with a long statement, SQL Server with a login made again after a restore, MongoDB with three members and a change of primary. No task exists for them.
- **The proof on the platform with SQL Server or MongoDB**, or with a premium tenant. The runs of 2026-12-30 (L8, L9, L10) are on PostgreSQL and the standard tier. The runs on the cluster before them, in the table above, are of the proof before: a stage of its own, with a tenant chart, a writer and tenant files of this piece, which are gone.
- **Of the engines, since the run of commit `457ee43`**: the case of E3 "a new tenant whose list names a second release already", with its correction for .NET (the schema `app` is not named before it exists), and 1.4 as the `previous` of 1.5.1.
- **A missing own login on the cluster**: the platform makes the login before the release, so no case there meets it.
- Exit 12 with a retry by Kubernetes; the writer's waves on a cluster; the deadline of 1,800 s.
- Any cloud or managed service; RKE2; SQL Server Standard; Alembic on SQL Server; large tables; forges and approvals.
