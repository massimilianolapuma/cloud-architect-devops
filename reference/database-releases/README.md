# Database releases: schema change and rollback

The runnable piece of the chapter "Schema change and guaranteed rollback" (ADR 0014). One change of shape, a renamed and retyped column, goes through its four releases on three engines, with rollbacks, crashes and refusals on the way. What was seen, and what was not run, is in `RESULTS.md`.

| Command | What it does | Needs |
|---|---|---|
| `task db-releases:check` | Offline: the rules as a program (quick mode), the class check of the migrations, the rendered charts, the release writer, the rule of the connection, the names of the logins, the rights that the .NET migrator gives and takes, who gets rights at the end of a run (L1 to L9) | Node, Helm, yq, GnuPG, Python 3, .NET SDK 11 |
| `task db-releases:model` | The rules explored in full mode; 5 to 7 minutes | Node |
| `task ref:database-releases` | E0 to E7 on PostgreSQL, SQL Server and MongoDB, containers only. `-- postgres` runs one engine | Machine `cad` with Rosetta, 3 GB of free disk in it, .NET SDK 11, uv, Node, npm |
| `task ref:database-releases-cluster` | K1 to K3 through Argo CD, PostgreSQL only, first with the Python image and then with the .NET one. `-- dotnet` or `-- python` runs one | Machine `cad`, `task ref:gitops-bootstrap`, .NET SDK 11 |

`down.sh` and `cluster/down.sh` remove what the tasks made, also after a run that was stopped.

## What is where

| Path | Holds |
|---|---|
| `model/`, `model/rules.md` | The rules as a program. **Whoever changes a rule changes the program first, sees it pass, and then changes the text and the code** |
| `builds.json` | The manifest of every build: release, `previous`, migrations, what it needs |
| `migrations.json` | The class of every migration, `last_used`, whether it holds data |
| `manifest/` | The class check: it may only raise a class |
| `contract/` | The facts that the migrator keeps in the tenant's database |
| `python/`, `dotnet/`, `typescript/` | The migrator, the backfill and the application of each stack: Alembic, EF Core, migrate-mongo |
| `dotnet/sql/` | The SQL that EF Core generates, for the class check. Written by `dotnet Dbrel.dll sql <folder>`; `check.sh` fails when it is not current |
| `gate/` | The copy before a removal, read back and compared |
| `writer/` | What the release writer decides: next build, refused tenant, logins, waves |
| `charts/` | The changes to the tenant chart and the product chart of `reference/gitops-promotion/`, as files laid over them; the delivery of the CA |
| `suite/` | The cases, the same for every stack; `rules.test.mjs`: the rules that the languages share, offline; `tls-wire.mjs` and `certs.sh`: the connection |
| `cluster/` | The stage, the assertions and the clean-up on the cluster; the image of each stack |

## Which image each cluster case runs on

`cluster/run.sh` makes the stage, runs the cases and clears it, once for each image. `DR_STACK` names the image for the single scripts; without it they take the Python one. This is what the scripts do; which runs were made is in `RESULTS.md`.

| Case | Python, `cluster/Dockerfile` | .NET, `cluster/Dockerfile.dotnet` |
|---|---|---|
| K1: moves, an open session ended, rights, the login of 1.5 leaves the server | Yes | Yes |
| K1: the application's sessions use TLS | Yes | Yes |
| K1: another CA and another name of the server are refused | Yes | No: the probe is a line of Python. Npgsql with another CA is in E0 |
| K2: a refused build | Yes | Yes |
| K3: a suspension during a backfill, a purge | Yes | Yes |
| `task ref:database-releases-cluster-failures` | Yes | No |

SQL Server and MongoDB have no case on the cluster.

## A login that leaves

The platform drops the login of an old release after the migrator has shut it out. PostgreSQL refuses to drop a role that still has a right in a database, on a schema too, so the migrator takes back **everything** that it gave: tables, the one column and the schemas. The platform takes back only the right to connect, which it gave itself. SQL Server, once the login has no open session, and MongoDB drop a login together with its rights, so a right left behind would not show there; the case of E2 also asks each engine what the login still holds.

## The releases

| Release | Shape | Builds |
|---|---|---|
| 1.5 | R0: writes and reads `code` (`"0042"`) | 1.5.1 |
| 1.6 | R1: writes both, reads `code`; backfill | 1.6.1; 1.6.2 with a corrective index |
| 1.7 | R2: writes both, reads `number` (`42`) | 1.7.0 without that index; 1.7.1 |
| 1.8 | R3: `number` only | 1.8.1; 1.8.7, the release after a withdrawn 1.7 (shape R2) |
| 1.9 | R4: removes `code` through the gate | 1.9.1 |

## The connection to the database

If you copy one thing, copy this rule; it is the same in `dotnet/Tls.cs`, `python/tls.py`, `typescript/tls.ts` and `gate/pg-copy.sh`. The connection is encrypted, and the server's certificate and host name are verified. Only a server on the same machine may go without the check: the host must be exactly `127.0.0.1`, `::1` or `localhost`, which is what the test containers use. There is no switch to turn the check off. `DR_DB_CA` names a file with the CA to trust, and with it loopback is verified too; without it the CAs of the system count (for Python, the OpenSSL inside the psycopg wheel has none of its own, so name a file in `DR_DB_CA` or `SSL_CERT_FILE`; without one it refuses). SqlClient has no option for a CA file, so there the program stops when `DR_DB_CA` is set: add the CA to the system's trust, or on Linux name it in `SSL_CERT_FILE`. On the cluster the charts deliver the CA's certificate of CloudNativePG, never its key (`cluster/ca.yaml`, `charts/tenant/ca.yaml`). A refused certificate ends as a failed connection: 12, or 1 with SQL Server.

## The names of the logins

Every release has a login of its own, `tenant_<id>__r_1_6` in the database and `tenant-<id>--r-1-6` in Kubernetes, with the Secret `tenant-<id>--r-1-6-db`. **The doubled sign is what keeps tenants apart.** An id may end in digits, so the plain form `tenant_acme_1_6` is also the owner of the tenant `acme-1-6`, and one tenant would get the other's credential; an id never has two hyphens in a row. The rule is in `charts/tenant/logins.yaml`, `python/names.py`, `dotnet/Names.cs` and `typescript/names.ts`:

- a login is recognised by its whole name, never by how it begins, or `tenant_acme` would shut out `tenant_acme_corp`;
- the charts and the release writer refuse an id with two hyphens in a row or over 30 characters;
- a release number is checked whole before it becomes a name: two numbers of four digits at most. With the longest id that gives 50 characters, 53 for the Secret, of the 63 that Kubernetes labels and PostgreSQL allow.

Inside the tenant's own namespace the Secret is `db-1-6`: nobody else is there.

## Exit codes of the migrator

0 done, 10 the migration is wrong, 11 refused and no data changed (if the copy failed, the older release stays shut out), 12 busy: try again. **12 also means that the login of the run's own release does not exist yet**: no login was given rights, and the next run completes once the login is there. The release before may be without a login; that is said and is no error. Anything else is a crash, and a second run is safe.

## Simplifications

- One binary holds every build and `DR_BUILD` picks one. A real image holds the files of its own build only, and its number is compiled in.
- `DR_PAUSE`, `DR_BREAK` and `DR_OUT` exist for the proof: they stop a run at a point or switch a rule off.
- The verb `admin` stands for the platform: it makes the database, the logins and the mark "owner's password changed". On an empty database the migrator writes that mark itself, because no release has worked there as the owner; `unmark` takes it away, as in a database that a person has adopted.
