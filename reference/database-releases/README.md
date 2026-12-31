# Database releases: schema change and rollback

The runnable piece of the chapter "Schema change and guaranteed rollback" (ADR 0014). One change of shape, a renamed and retyped column, goes through its four releases on three engines, with rollbacks, crashes and refusals on the way. What was seen, and what was not run, is in `RESULTS.md`.

| Command | What it does | Needs |
|---|---|---|
| `task db-releases:check` | Offline: the rules as a program (quick mode), the class check of the migrations, the rendered charts, the way of the cluster proof with the platform's release writer, the rule of the connection, the names of the logins, the rights that the .NET migrator gives and takes, who gets rights at the end of a run (L1 to L9) | Node, Helm, yq, Git, GnuPG, Python 3, .NET SDK 11 |
| `task db-releases:model` | The rules explored in full mode; 5 to 7 minutes | Node |
| `task ref:database-releases` | E0 to E7 on PostgreSQL, SQL Server and MongoDB, containers only. `-- postgres` runs one engine | Machine `cad` with Rosetta, 3 GB of free disk in it, .NET SDK 11, uv, Node, npm |
| `task ref:database-releases-cluster` | L8 and L9 on the platform, PostgreSQL only: L8 with the Python image and then with the .NET one, L9 on the last. `-- dotnet` or `-- python` runs one | Machine `cad`, `task controlplane:up`, a hub without a living tenant, .NET SDK 11 |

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
| `charts/` | The product chart, as files laid over that of `reference/gitops-promotion/` |
| `suite/` | The cases, the same for every stack; `rules.test.mjs`: the rules that the languages share, offline; `tls-wire.mjs` and `certs.sh`: the connection |
| `cluster/` | The proof on the platform: the image of each stack, the builds with their records, the assertions, the clean-up |

## The proof on the platform

`cluster/` runs on the platform as the bootstrap makes it: the real `tenant-manager`, tenant chart, provisioning Job, projects, fence, External Secrets and release writer. Of its own it brings the two images and the product's charts. **It writes no tenant file, no release file, no login and no mark**: `tenant-manager` is asked, and the pipeline's two commands do the rest, `logins` and `promote` (`reference/gitops-promotion/writer/`). By hand it does two things that belong to a person: it adopts one old database, and it ends one sync.

It needs a hub without a living tenant, because a promotion goes to everybody in an environment, and one that did not have these builds before. If either is not so, the check stops and says it: `task testbed:down`, `task controlplane:up`.

| Case | Shown | Python, `cluster/Dockerfile` | .NET, `cluster/Dockerfile.dotnet` |
|---|---|---|---|
| L8, K1 | The login of a release comes on request, before the release. Forward, one back, forward again; an open session of the old release is ended; **the oldest login leaves with the request for the next one**; the migrator writes the mark on a new tenant | Yes | Yes |
| L8, K1 | The application's sessions use TLS | Yes | Yes |
| L8, K1 | Another CA and another name of the server are refused | Yes | No: the probe is a line of Python. Npgsql with another CA is in E0 |
| L8, K2 | A refused build, `return` without an emergency, and `follow` that leaves the tenant alone | Yes | Yes |
| L8, K3 | A suspension during a backfill, a purge with two offboarders, a second tenant that notices nothing | Yes | Yes |
| L9 | A tenant whose product worked as the owner of the database, line by line; after the owner has left, no emergency brings the old build back | With `-- python` only | Yes |
| L10, `task ref:database-releases-cluster-failures` | How long a returned file waits when nobody ends the sync of the refused build | Yes | With `DR_STACK=dotnet` |

`cluster/run.sh` makes L8 on each image and L9 on the last one: L9 is about the platform and the writer. Between two stacks it deletes the profile and makes the platform again, because an environment keeps the build that it has reached and the writer refuses an older one there. This is what the scripts do; which runs were made is in `RESULTS.md`. `cluster/plan.test.mjs` goes the same way offline, with the real writer and charts, and is part of `task db-releases:check`. SQL Server and MongoDB have no case on the cluster.

## A login that leaves

The platform drops the login of an old release after the migrator has shut it out. PostgreSQL refuses to drop a role that still has a right in a database, on a schema too, so the migrator takes back **everything** that it gave: tables, the one column and the schemas. The platform takes back only the right to connect, which it gave itself. SQL Server, once the login has no open session, and MongoDB drop a login together with its rights, so a right left behind would not show there; the case of E2 also asks each engine what the login still holds.

## The releases

| Release | Shape | Builds |
|---|---|---|
| 1.3 | A product from before the rules: it works as the owner. The plain sample of `reference/gitops-promotion/`, only in L9 | 1.3.1, whose chart does not know the logins; 1.3.2, which does |
| 1.4 | R0. The first release under the rules for a tenant that ran 1.3 | 1.4.1 |
| 1.5 | R0: writes and reads `code` (`"0042"`). A new tenant begins here | 1.5.1 |
| 1.6 | R1: writes both, reads `code`; backfill | 1.6.1; 1.6.2 with a corrective index |
| 1.7 | R2: writes both, reads `number` (`42`) | 1.7.0 without that index; 1.7.1 |
| 1.8 | R3: `number` only | 1.8.1; 1.8.7, the release after a withdrawn 1.7 (shape R2) |
| 1.9 | R4: removes `code` through the gate | 1.9.1 |

## The connection to the database

If you copy one thing, copy this rule; it is the same in `dotnet/Tls.cs`, `python/tls.py`, `typescript/tls.ts` and `gate/pg-copy.sh`. The connection is encrypted, and the server's certificate and host name are verified. Only a server on the same machine may go without the check: the host must be exactly `127.0.0.1`, `::1` or `localhost`, which is what the test containers use. There is no switch to turn the check off. `DR_DB_CA` names a file with the CA to trust, and with it loopback is verified too; without it the CAs of the system count (for Python, the OpenSSL inside the psycopg wheel has none of its own, so name a file in `DR_DB_CA` or `SSL_CERT_FILE`; without one it refuses). SqlClient has no option for a CA file, so there the program stops when `DR_DB_CA` is set: add the CA to the system's trust, or on Linux name it in `SSL_CERT_FILE`. On the cluster the platform's tenant chart delivers the CA's certificate of CloudNativePG as `db-ca`, never its key. A refused certificate ends as a failed connection: 12, or 1 with SQL Server.

## The names of the logins

Every release has a login of its own, `tenant_<id>__r_1_6` in the database and `tenant-<id>--r-1-6` in Kubernetes, with the Secret `tenant-<id>--r-1-6-db`. **The doubled sign is what keeps tenants apart.** An id may end in digits, so the plain form `tenant_acme_1_6` is also the owner of the tenant `acme-1-6`, and one tenant would get the other's credential; an id never has two hyphens in a row. The rule is in the platform's tenant chart and `tenant-manager`, and here in `python/names.py`, `dotnet/Names.cs` and `typescript/names.ts`:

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
