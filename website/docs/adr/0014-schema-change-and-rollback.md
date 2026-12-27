---
doc_type: adr
title: Schema change and rollback, with compatible schemas, native migration tools behind one contract and a gate before data is removed
status: proposed
date: 2026-12-23
deciders: Massimiliano La Puma
---

# ADR 0014: Schema change and rollback, with compatible schemas, native migration tools behind one contract and a gate before data is removed

## Context and Problem Statement

Every tenant has a database of its own on PostgreSQL, SQL Server or MongoDB ([ADR 0005](/adr/0005-tenant-data-isolation-model.md)), and a release reaches the tenants over weeks, so that up to five releases can be in production together ([ADR 0009](/adr/0009-tenant-release-rings-and-version-policy.md)). A migration, the change a release makes to a tenant's database, runs as a plain Job in a wave before the application ([ADR 0012](/adr/0012-packaging-gitops-and-promotion.md)). A program can be put back quickly; data that was removed cannot. The question is which rules, tools and limits let a release be taken back without losing data, for services in .NET, Node.js or TypeScript and Python, and what happens when nothing but a restore is left.

## Decision Drivers

- A release can be taken back without losing data; a loss needs an approval.
- Tenants that are weeks apart do not hold each other back.
- The same rules on three engines, on Azure, Google Cloud and on premises.
- A migration never blocks a tenant, or its suspension, without a limit.
- Little to run for a small team, and a proof on the local test bed at no cloud cost.
- For the tool: coverage of the engines (25), a way back in the free edition (25), safety with two runs or a killed run (20), learning and running (15), licence, upkeep and exit (15). As in [ADR 0003](/adr/0003-agnostic-or-native-per-capability.md), a component needs an open-source licence before it is scored, and a difference of 15 points or less is a tie.

## Considered Options

For the migration tool, which was scored:

- Native tools behind one contract: EF Core, Alembic, migrate-mongo
- Alembic and migrate-mongo only, chosen by engine for every language
- Flyway open source for everything
- Flyway for the relational engines and migrate-mongo for MongoDB
- Liquibase Community for everything: excluded by the licence gate, scored for information only

For the other parts, which were compared in words:

- When a release may run on a database: after a number of days; after the slowest tenant; by the event of the last deployment; by facts kept in the tenant's own database
- A change of shape: three releases with a flag that chooses what is read; four releases without a flag
- Keeping an old release out: one database login per release; one login with a role per release; a record of live processes
- A harmful schema in production: a `down` command, or a corrective migration in a patch build
- Long work: a CronJob in slices; a Job in the same sync; a worker in the application; a Job started by hand
- The gate before a removal: a copy of what is removed; a copy of the tenant's database; a check of the point-in-time window; a backup of the server

## Decision Outcome

Chosen option: "Native tools behind one contract", because it leads the candidates that pass the licence gate of ADR 0003, and because what makes a rollback safe is in none of the tools and has to be written around any of them. **Without that gate Liquibase Community would win, by 20 points.**

A trial on the three engines on 2026-12-23 showed that a record of live processes does not hold for a frozen process, while the rights of the engine do. Then the rules were turned into a program that explored every sequence of actions within stated bounds; it found two more ways to lose data and three dead ends, which this version closes. The decider approved the designs in advance on 2026-12-23, on condition that they rest on best practice and make sense. The single choices were made under that approval while the design was written; the decider can change any line.

The parts were tried one by one on 2026-12-23, in containers: PostgreSQL 17.12, SQL Server 2022 and MongoDB 8.3, with EF Core 10, Alembic 1.20.1 and migrate-mongo 14.0.7; what was seen is [in the chapter](/03-database-releases/schema-change-and-rollback.mdx#the-trial-of-2026-12-23), and the scripts are not in the repository. **The runnable piece ran on 2026-12-24**: the same cases on the three engines, and PostgreSQL through Argo CD, there with the Python stack, and since 2026-12-27 with the .NET one too (`reference/database-releases/RESULTS.md`; its cases are E0 to E7 and K1 to K3). The platform's own tenant chart and provisioning Job are unchanged, and no managed service was used. The waiting times of a suspension are in `reference/gitops-promotion/RESULTS.md`. Figures marked "proposed" have no source.

- **What is guaranteed, tested and explored.** *Guaranteed by the engine*: only two releases can read or write a tenant's database, the newest that migrated it and the one before. It was seen on PostgreSQL, SQL Server and MongoDB when the older release's sessions were ended (trial, E2). On a SQL Server or a MongoDB shared by several tenants a barrier takes the place of ending the sessions; it held in E1, where one order of events, a MongoDB write that tries again only after the barrier, did not occur. It does not hold for the release before the adoption, which works as the owner until the owner's password is changed. *Tested by the pipeline*: the application goes back **one release**, the schema stays, and nothing stored is lost, because neighbour releases work on what each other wrote. This is the rule Microsoft gives for multitenant databases ([compatible with at least one previous version](https://learn.microsoft.com/azure/architecture/guide/multitenant/approaches/storage-data)) and the effect [DORA describes](https://dora.dev/capabilities/database-change-management/). It is as good as the tests. No flag takes part in it. *Explored by the program*: the rules, for one tenant, one change of shape and one row, with crashes, frozen processes, returns, suspension, withdrawal, change of tier and restore. With the rules of this record it finds nothing, and the 11 scenarios of the full mode each ran to their end (`task db-releases:model`, 2026-12-24, exit 0 in 314 s). It says nothing about the engines, about our code, about giving up a change after its third release, or about a crash inside a change of tier or the provisioning Job.
- **Order.** Schema first, application second. [Microsoft's own practice](https://learn.microsoft.com/devops/operate/achieving-no-downtime-versioned-service-updates) is the reverse and needs one more property, the new application on the old schema (inference).
- **A change of shape takes four releases**: write both and read the old; write both and read the new, refused until a backfill is complete; write only the new; remove the old. **Until the last one the application accepts only values that both shapes hold exactly**, a rule for its authors that no engine enforces. A unique rule on the old column is removed in the third release and put on the new one: one that only ignores empty values refuses a write of the release before after a way back (E4). It is [parallel change](https://martinfowler.com/bliki/ParallelChange.html) with its middle phase split in two (inference). A new value of an existing field is read one release before it is written. An addition takes one release; a removal with no successor takes three.
- **One database login per release.** The migrator owns the database and gives rights to two releases only. Before a schema changes it takes the rights of any older one and ends its sessions; both are needed, because an open transaction can still commit after the rights are gone. Every run does both again for every login outside the pair, because a crash can fall between them. A release that a backfill's final pass has shut out gets its rights back only from its own migrator; the pass takes the migrator's lock, so that the two do not overlap. The logins are made by the platform's tenant chart, from a list in the release file, four at most (by reading, not explored), with the generator, the provisioning Job and OpenBao of today; the release writer takes the old ones out after a move forward that ended well. **So the migrator takes back everything that it gave, the rights on schemas included**: PostgreSQL does not drop a role that still holds one. Until 2026-12-26 the .NET migrator left them, and a login that was shut out could not be dropped; found, corrected, and seen on the engines and on the cluster (E2, K1). A change of tier ends with a run of the migrator, which gives the rights. The application may read the facts below and write none of them but its own start row. On MongoDB nothing ties that row to the login that writes it, so an application could write the start of another release.
- **No right over a whole shared server.** Ending sessions needs `ALTER ANY CONNECTION` on SQL Server and `killAnySession` on MongoDB. On a shared server the migrator uses a barrier instead: a lock with a limit on every table of the tenant on SQL Server, in one transaction with the change of rights; on MongoDB [`collMod`](https://www.mongodb.com/docs/manual/reference/command/collMod/) with a time limit. At its limit SQL Server undoes everything. MongoDB migrates nothing, but the pair and the rights have moved, and the way back to the older release is lost (E1).
- **Facts in the tenant's own database** decide what a build may do: the pair of releases, the list of migrations, the backfills, a mark that each release writes when it starts, and the mark that the owner's password was changed. A build goes forward only if it has every migration of the database, and only from the release before it, once that one has started on this tenant. Forward or back is judged by the recorded pair, never by the log. A restored database brings its facts back, and the next run corrects the rights from them (E5, with a copy of the database taken earlier; not run with a restore to a moment).
- **The first release under these rules changes no shape.** It moves the application to its own login. Then, for each tenant, the owner's password is changed and a mark is written in its database; the migration of a release with a backfill refuses to start without it.
- **Conversions are exact.** A backfill is complete only if each value converts back to the original, others are kept aside and settled by a person, and the release before was shut out during the final pass.
- **A withdrawn release leaves data.** The next one is tested on it. Giving up a change after its third release is a new change in the other direction.
- **Refused is not failed.** A refusal changes no data. In two places it still costs the way back to the older release, which was shut out before: at the gate, on every engine, and at the barrier of a shared MongoDB. The tenant keeps its build and counts as *refused*, not as *held*, which is the word for a tenant that waits for a closed window (ADR 0009). The release writer puts back the last release file whose run ended well, and the others go on. A failure stops the wave, and so does a refusal of the synthetic tenant or of more than one tenant in a group of 10 (proposed). **The returned file is applied only when the sync of the refused build has ended**: that sync keeps the refused build's chart, so its retries fail, also with `retry.refresh: true`, and a suspension waits behind them. Left alone it took about 16 minutes, and 71 seconds with the sync ended by hand (K2, one observation each). Who ends it is open.
- **A suspended tenant is not advanced.** At resume it takes the build it had, or the `previous` of that release if it was withdrawn, then goes forward one release at a time. No release is committed while a change of tier is open. The last rule is built in the platform's release writer since 2026-12-26: it writes nothing for such a tenant.
- **Three classes**: additive, transforming, destructive, with a mark for work whose length depends on the data. The author declares, the reviewer confirms, and a tool may only raise the class. For PostgreSQL [Squawk](https://squawkhq.com/docs/) helps; for SQL Server and MongoDB no free linter was found, so patterns of our own are the net; on SQL Server SqlPackage, which [stops a change that could lose data](https://learn.microsoft.com/sql/tools/sqlpackage/sqlpackage-publish?view=sql-server-ver17), can be a second one. Relaxing a rule is additive; a unique index is not. Removing an index or a rule is destructive, unless the same migration replaces it: dropping the unique index of the old column in the third release and creating one on the new column is transforming, although the release before still writes the old column. A rename, a change of type and a deletion of rows from a table in use are not allowed in one step.
- **Four levels of rollback.**

  | Level | Loses | Decided by |
  |---|---|---|
  | 1. The flag is turned off | Nothing | The product's person on call |
  | 2. The application goes back one release, the schema stays; not twice in a row | Nothing stored | A named operator; approved by the end of the next working day |
  | 3. The schema is corrected forward, by a migration in a patch build | Nothing | The same, with the author of the migration |
  | 4. One tenant is restored to a moment | Everything written after it | The tenant's approver and the release approver, before the act |

- **Down migrations** are proven in the pipeline, up, down and up with data, and are not run in production. Sources disagree: Microsoft's DevOps guidance sees [little value](https://learn.microsoft.com/devops/operate/achieving-no-downtime-versioned-service-updates) in them, another of its guides asks for [a tested rollback script for each change](https://learn.microsoft.com/azure/well-architected/service-guides/azure-horizondb). EF Core's documentation gives the middle way taken here: a down [only when the original values can be rebuilt](https://learn.microsoft.com/ef/core/managing-schemas/migrations/managing), otherwise an explicit failure.
- **The migrator.** For each stack a small program in an image of its own, with [a database identity apart from the application's](https://learn.microsoft.com/ef/core/managing-schemas/migrations/applying), calls the native tool. It adds a lock for each tenant, limits, the checks, the rights and exit codes. **When the application goes back one release, it does not call the tool**, gives the rights and succeeds: Alembic alone stopped with an error there. The trial also set how the tools are called:
  - ***EF Core: never `Migrate(target)`***. With a fix that was already applied, it ran the `Down` of that fix and deleted its data, with exit 0. `Migrate()` without a target is right;
  - *Alembic*: `upgrade heads`, a list of applied migrations of our own, and limits committed before the connection is handed over;
  - *migrate-mongo*: our own lock, and `maxTimeMS` on every operation, which Firestore with MongoDB compatibility [may ignore](https://docs.cloud.google.com/firestore/mongodb-compatibility/docs/behavior-differences): there only the deadline of the Job is left;
  - a migration on two release lines keeps its first identifier; a step outside a transaction checks its own result first, the validity of an index included.
- **Which tool.** EF Core for .NET and Alembic for Python on PostgreSQL and SQL Server; Alembic with plain SQL for Node.js services on those two; migrate-mongo for MongoDB in every language, because [EF Core's MongoDB provider has no migrations](https://www.mongodb.com/docs/entity-framework/current/limitations/). No support path was found for Alembic and migrate-mongo, so by ADR 0003 they pass with a flag: **for regulated tenants a support path is found before production**.
- **Limits** (proposed): 5 s for a lock, 120 s for a statement, 600 s for the Job or 1,800 s when it removes something, two retries for any failure that is not a wrong migration or an unmet condition, and [no new Pod before the old one has ended](https://kubernetes.io/docs/concepts/workloads/controllers/job/). They are set in the migrator's session: [PostgreSQL advises against the server-wide setting](https://www.postgresql.org/docs/17/runtime-config-client.html), and on Azure's flexible server the check for a lost client is [read-only at server level](https://learn.microsoft.com/azure/postgresql/parameters/parameters-connections-authentication-tcp-settings). SQL Server also needs `XACT_ABORT`, because [a timeout leaves the transaction open](https://learn.microsoft.com/sql/relational-databases/errors-events/mssqlserver-3617-database-engine-error?view=sql-server-ver17).
- **Argo CD.** `retry.refresh: true`. In the proof of ADR 0012 a suspension behind a failed sync took 1,089 seconds without it and 100 with it. A repaired migration ran after 42 seconds with it, against 1,186. A suspension then waits about 13 minutes, about 33 with a gate (arithmetic, not measured). Since the product has an Application of its own (ADR 0012) this is the wait of the product's part: the login closes without it, but sessions that are open go on until the Pod ends. **This does not hold after a refusal**: once the returned file is committed the suspension waits behind the failing retries, up to about 16 minutes by the one observation of K2 (inference, not tried), unless somebody ends that sync. Access that has to be cut at once is cut by hand.
- **Waves.** As in ADR 0009, in commits of at most 10 tenants (proposed), with no next commit after a failure.
- **Long work** runs in a CronJob of the product chart: short slices, a saved position, batches of 1,000 rows, below the 5,000 locks at which [SQL Server may lock the table](https://learn.microsoft.com/en-us/troubleshoot/sql/database-engine/performance/resolve-blocking-problems-caused-lock-escalation). A backfill compares values and does not only fill gaps, because an earlier release may have written the old structure alone in between. Before its final pass it shuts the release before out; a return reopens it (explored; E5).
- **The gate.** A removal of anything that holds data needs a copy made by the migration itself, after the last release that writes it was shut out; there is no earlier copy. It is **read back and compared**, in one Job and in this order: shut out, copy, compare, remove. If the copy fails, nothing is removed, but the release before the last one stays shut out (E6). Compared means that every value still in the live object is also in the copy. The copy must survive the loss of the tenant's database and server, is never replaced, and is registered so that a purge finds it. Nothing writes the object any more, so such a copy holds all its values (inference); it is not kept up to date from the third release on. How each service meets this:

  | Service | Copy | Read back |
  |---|---|---|
  | PostgreSQL, self-run and managed | `pg_dump` of the tables | [`pg_restore`](https://www.postgresql.org/docs/17/app-pgrestore.html) into a scratch database |
  | SQL Server, self-run | Copy-only backup | Restored beside. [`RESTORE VERIFYONLY`](https://learn.microsoft.com/sql/t-sql/statements/restore-statements-verifyonly-transact-sql?view=sql-server-ver17) alone does not look at the structure of the data |
  | Azure SQL Database | [A copy on another logical server](https://learn.microsoft.com/azure/azure-sql/database/database-copy?view=azuresql) | Read directly |
  | Azure SQL Managed Instance | Copy-only backup, [not possible with service-managed encryption](https://learn.microsoft.com/azure/azure-sql/managed-instance/transact-sql-tsql-differences-sql-server?view=azuresql); there, [the service's restore](https://learn.microsoft.com/azure/azure-sql/managed-instance/point-in-time-restore?view=azuresql) into another instance | Restored beside, or read there |
  | Cloud SQL for SQL Server | Export of one database, [one at a time per instance](https://docs.cloud.google.com/sql/docs/sqlserver/import-export), with a longer limit | Imported under a new name |
  | MongoDB, self-run and Atlas; Azure DocumentDB (UNVERIFIED during writes) | `mongodump` of the collections | [`mongorestore`](https://www.mongodb.com/docs/database-tools/mongorestore/) under another name |
  | Cosmos DB for MongoDB (RU) | [Restore into a new account](https://learn.microsoft.com/azure/cosmos-db/restore-in-account-continuous-backup-introduction), with continuous backup | Read there |
  | Firestore with MongoDB compatibility | [Export and import, or a clone](https://docs.cloud.google.com/firestore/mongodb-compatibility/docs/pitr) | Read in the new database |

  On Cosmos DB for MongoDB (RU) continuous backup has a price: with it [a unique index cannot be added to an existing collection](https://learn.microsoft.com/azure/cosmos-db/continuous-backup-restore-introduction). An old field with a unique rule then cannot go through the third release; the new shape needs a new collection, or the removal is skipped (inference, not tried).

  Where a service cannot meet it, the removal is recorded as skipped: an unused object costs space only. A backup of the server is not a gate, because it brings every tenant back; nor is a SQL Server database snapshot, which is [not meant for media recovery](https://learn.microsoft.com/en-us/sql/t-sql/statements/restore-statements-transact-sql?view=sql-server-ver16).
- **Restore of one tenant.** Always beside the original, never over it, with the tenant suspended and the damaged database kept; then the release that the restored log names, or its `previous` if it was withdrawn, and forward one release at a time. SQL Server restores [one database to a moment](https://learn.microsoft.com/en-us/sql/relational-databases/backup-restore/restore-a-sql-server-database-to-a-point-in-time-full-recovery-model?view=sql-server-ver16). PostgreSQL recovers [the whole cluster only](https://www.postgresql.org/docs/17/continuous-archiving.html), so one tenant means a new cluster and a copy. For self-run MongoDB, Percona Backup for MongoDB [drops the live database before it restores it](https://docs.percona.com/percona-backup-mongodb/usage/restore-selective.html), so it is used only on [a scratch replica set](https://docs.percona.com/percona-backup-mongodb/features/restore-new-env.html), and the database is copied from there (the chain is an inference). **A restore never replaces a compatible schema, because it loses every later write.** How far back it reaches is a second limit: up to 35 days on several services, 7 by default on most.
- **Patch builds** carry a migration only to correct one, or when the fix cannot exist without it, and **remove nothing that holds data**. They may remove an index or a rule that their own release created and that replaced nothing. A column added by mistake stays, unused, until a normal release; a stricter rule is relaxed.

**How the score reads.** Among the candidates that pass the gate: native tools 350, Alembic with migrate-mongo 315, Flyway with migrate-mongo 255, Flyway 245. Native tools also lead with equal weights, 340 against 300. Twenty of the 35 points rest on a lock that was not found for Alembic; with one, the two would tie, and native tools would still be chosen for the teams' own languages. Liquibase Community, scored for information, has 370. It is under the [Functional Source License](https://www.liquibase.com/blog/liquibase-community-for-the-future-fsl) since 5.0, which allows free use in production but is not an open-source licence under ADR 0003. **The rule on licences decides here, not the quality of the tool**: if the decider changes the rule, this choice reopens.

### Consequences

- Good, because taking a release back needs no change of the database and loses nothing stored.
- Good, because a tenant on hold for weeks is neither broken by a removal nor able to delay it for others.
- Good, because each team writes migrations in the language it already uses, with free tools.
- Good, because the engine, not our code, keeps an old release away from the data, a frozen process included, and the application cannot change the facts that the checks read, the start row on MongoDB excepted.
- Bad, because a change of shape takes four releases, at the earliest 42 days, one release more than the usual three, and code writes two places for 28 of them.
- Bad, because each tenant has three logins instead of one, up to five for a while, the provisioning Job runs at each release, and SQL Server and MongoDB have no operator that makes them.
- Bad, because each engine has its own way to shut a release out, and each tool its own traps: three engines and three tools are a lot for a small team.
- Bad, because a rule for the values an application accepts holds for three releases, and only tests and reviews watch it.
- Bad, because a refused tenant's file does not arrive for about a quarter of an hour unless somebody ends the old sync. The tenant works meanwhile on the build that it had.
- Bad, because a second step back is refused even where it might have worked: the fix is then a patch build.
- Bad, because a resumed tenant first runs an old build, which has to be kept, and is behind for hours or days.
- Bad, because the tool with the highest score is kept out by a licence rule.
- Bad, because three small programs have to be written and kept, and everything but the engine's rights rests on them.
- Bad, because a tool cannot see that code builds a destructive command at run time, nor that an old release replaces a whole record and so erases what the new one stored. Only the test with the neighbour release can, for what it writes.
- Bad, because the [last release of migrate-mongo](https://registry.npmjs.org/migrate-mongo) is a year old, and no support path is documented for it or for Alembic: neither may serve a regulated tenant in production until one is found.
- Bad, because SQL Server Standard has [no online index operations](https://learn.microsoft.com/en-us/sql/sql-server/editions-and-components-of-sql-server-2022?view=sql-server-ver16): a large index needs a window there, and the Developer edition used in tests hides it.
- Bad, because restoring one tenant of a shared PostgreSQL cluster takes time and disk in proportion to all its tenants, and no source gives a figure.
- Bad, because a premium tenant that catches up several releases needs each backfill to end inside its window; if one does not, the next release is refused.
- Bad, because the product's part of a suspension that meets a migration with a gate can wait about half an hour, and one that follows a refusal waits behind the failing retries, unless somebody ends them.
- Bad, because a copy that fails at the gate leaves the tenant with no release to go back to, until the removal has succeeded.
- Bad, because on two managed services for MongoDB the rules do not fit whole: Firestore may ignore the time limits and has no validators, and Cosmos DB (RU) cannot have both the gate and a new unique index on an existing collection.
- Neutral, because ADR 0006, ADR 0009, ADR 0010, ADR 0012 and the tenant chart have to be completed: two application logins, the owner's credential for the migration only, a purge that covers every login and copy; refused, suspended and withdrawn cases; tests of patch builds on newer schemas; `retry.refresh`, the Job's limits, groups of 10 tenants, the release before and the logins to keep in the release file. The order of these changes matters. The exact texts are below, under [Changes this decision asks for](#changes-this-decision-asks-for): those of the records are made, those of the charts and the Job are not.

### Confirmation

**Whoever changes a rule of this record changes the program first**, sees it pass, and then changes the text and the code. The results of 2026-12-24 are in `reference/database-releases/RESULTS.md`.

- `reference/database-releases/model/`, the program that explores the rules: its quick mode, some seconds, is part of `task db-releases:check`; `task db-releases:model`, on request, runs the full mode. Each of its seeded faults has to be found.
- `task db-releases:check` (offline, part of `task verify`): a removal declared as additive, a removal of what the previous release uses, `Migrate(target)`, a MongoDB operation without a limit, and in a patch build a removal of anything but the release's own index or rule are refused, each with a control that passes; the rendered charts have the logins of the release file, up to four, and render as today without a release file; tenants whose ids begin alike share no name; the writer skips a suspended tenant and returns a refused one; the .NET migrator takes back each right that it gives (L8). Passed.
- `task ref:database-releases` (containers, on the three engines), passed, 134 cases on 2026-12-24 and, on 2026-12-27, 140 (commit `03828ff`, exit 0 in 692 s) and 144 (commit `ffb90f9`, exit 0 in 832 s), with a login that was shut out and is then dropped: a server with a certificate of another authority refused; first the barrier on MongoDB; an old release idle, frozen, in a statement, in a transaction and reconnecting, shut out; a second step back refused; a migration on two release lines; every pair of neighbours with writes in between, a deletion and a withdrawn release's data; a complete backfill, a second run of the migrator and a write of the shut-out release; a backfill killed, returned from, and restored half way; an inexact value; a removal without a compared copy; a migration that is killed. A pipeline that tests the neighbours as separate images is still to be built.
- `task ref:database-releases-cluster` (PostgreSQL through Argo CD), passed in 20 min 18 s, with a second tenant whose id ends like a release number: the logins through External Secrets, forward, back and forward again by signed release files, a refused build and the return of its file, a suspension during a backfill, a purge that leaves no login. Again on 2026-12-26 at commit `a08799e`, exit 0 in 1,178 s, 12 of 12. Until then with the image of the Python stack only. **On 2026-12-27 at commit `6c0b330` with both images**: exit 0 in 2,570 s, 12 of 12 with .NET and 12 of 12 with Python. One probe ran on Python alone, a server with another CA or another name; in containers Npgsql refused another CA. Still to run: OpenBao, a change of tier, a purge with registered copies.
- `task ref:database-releases-cluster-failures`, on request: how long a returned file waits when nobody ends the old sync. Not run as a task; measured once by hand.
- Neither built nor exercised: a repaired migration with these charts, a deadline that is reached, a suspension with a long statement, a restore to a moment on SQL Server with its rights given again, a change of primary on MongoDB.
- Review of every pull request with a migration: the declared class, and for a removal the last release that uses the object.
- `task content:lint` passes on this ADR.

## Pros and Cons of the Options

### Native tools behind one contract

- Good, because all three have a way back for free: a target migration in [EF Core](https://learn.microsoft.com/en-us/ef/core/managing-schemas/migrations/applying), a downgrade in [Alembic](https://github.com/sqlalchemy/alembic), `down` in [migrate-mongo](https://github.com/seppevs/migrate-mongo).
- Good, because EF Core takes [a lock on the database](https://learn.microsoft.com/ef/core/managing-schemas/migrations/applying) from version 9.
- Bad, because no lock was found for Alembic, and migrate-mongo's is [off by default](https://github.com/seppevs/migrate-mongo).
- Bad, because there are three formats to check and three programs to keep.

### Alembic and migrate-mongo only

- Good, because there are two tools to know, and both have the MIT licence.
- Bad, because .NET and Node.js teams would write migrations in Python, and neither tool locks by default.

### Liquibase Community for everything

- Good, because one tool covers the three engines, and rollback [to a tag, a date or by count](https://docs.liquibase.com/community/user-guide-5-0-3/what-is-a-rollback) is free.
- Good, because it is active, and its [MongoDB extension](https://github.com/liquibase/liquibase-mongodb) is maintained.
- Good, because it scores highest: a [release note](https://github.com/liquibase/liquibase-mongodb/releases) adds MongoDB 8, and one of its eight change types runs any command.
- Bad, because its licence since 5.0 does not pass the gate of ADR 0003, which excludes it.
- Bad, because automatic rollback [does not cover SQL changelogs](https://docs.liquibase.com/community/user-guide-5-0-3/what-automatic-rollbacks-does-liquibase-support), and policy checks are [in the paid edition](https://www.liquibase.com/community-vs-secure).

### Flyway open source for everything

- Good, because the [open-source project](https://github.com/flyway/flyway) has the Apache 2.0 licence and is active.
- Bad, because undo is [not in the free edition](https://documentation.red-gate.com/fd/feature-summary-165740620.html).
- Bad, because on MongoDB [its history cannot be locked](https://documentation.red-gate.com/fd/flyway-native-connectors-mongodb-271583122.html).

### Flyway for the relational engines and migrate-mongo for MongoDB

- Good, because relational migrations are plain SQL, for every language.
- Bad, because the relational engines have no undo in the free edition.

### When a release may run on a database

- *By facts in the tenant's own database* (chosen). Good, because they are exact for each tenant, are never late, and go back with the data in a restore. Bad, because each release has to write a row when it starts, and a report that reads several tenants' databases is not seen.
- *By the event of the last deployment*. Bad, because an event can be missing or late, and does not name every process.
- *After a number of days*, or *after the slowest tenant*. Bad, because no source supports a number, and one tenant on hold would delay all.

### A change of shape

- *Four releases without a flag* (chosen). Good, because any two neighbours work together whatever a flag says. Bad, because it takes one release more.
- *Three releases with a flag that chooses what is read*. Bad, because a flag lives outside the database: a restore, or a switch at the wrong moment, makes the application read stale or empty values.

### Keeping an old release out

- *One login per release* (chosen). Good, because the engine enforces it, tried on the three engines. Bad, because there are more logins to make, and sessions have to be ended or waited for.
- *One login with a role per release*. Bad, because old code can ask for the newer role, it fails in the .NET pool on SQL Server, and it does not exist on MongoDB.
- *A record of live processes*. Bad, because a process that is frozen between its own check and a write still stored it on the three engines, and on MongoDB the write brought a removed field back.

### A harmful schema in production

- *A corrective migration* (chosen). Good, because ADR 0009 already asks for it, and the history only grows. Bad, because it needs a build.
- *A `down` command*. Good, because it is quicker. Bad, because after the application has gone back, its image does not hold the newer down (inference).

### Long work

- *A CronJob in slices* (chosen). Good, because interruption is its normal case, and Argo CD v3.6.7 reports it [as healthy while it runs](https://github.com/argoproj/argo-cd/blob/v3.6.7/resource_customizations/batch/CronJob/health.lua), so the sync ends.
- *A Job in the same sync*. Bad, because a suspension waits for it.
- *A worker in the application*, or *a Job started by hand*. Bad, because the first ties a single task to the service, and the second leaves no trace in Git.

### The gate before a removal

- *A copy of what is removed* (chosen). Good, because it brings back one tenant's data only, and is small where the engine can copy tables. Bad, because SQL Server and some managed services copy the whole database.
- *A copy of the tenant's database*. Good, because it is simple; used before a catch-up. Bad, because it is larger than a removal needs.
- *A check of the point-in-time window*. Good, because it is cheap. Bad, because the restore is slow and returns every tenant on shared PostgreSQL.
- *A backup of the server*. Bad, because it restores every tenant.

## More Information

- Chapter: [Schema change and guaranteed rollback](/03-database-releases/schema-change-and-rollback.mdx). Contracts and events between services belong to a second topic of that section.
- Related: [ADR 0003](/adr/0003-agnostic-or-native-per-capability.md) (gates and scoring), [ADR 0004](/adr/0004-tenancy-model-and-compute-isolation.md) (the tenant's namespace), [ADR 0005](/adr/0005-tenant-data-isolation-model.md) (a database per tenant), [ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md) (suspension and purge), [ADR 0009](/adr/0009-tenant-release-rings-and-version-policy.md) (rings, withdrawal, backup before a catch-up), [ADR 0010](/adr/0010-trunk-based-release-flow.md) (flags and patch builds), [ADR 0012](/adr/0012-packaging-gitops-and-promotion.md) (the migration as a plain Job).
- Open for the decider: points decided as recommended that the decider may change: a restore that loses data is approved before the act by the tenant's named approver and the release approver, which is also a clause in the contract; the design assumes SQL Server Standard, with large indexes in the weekly window, and which edition is in use is still to be said; who ends the sync of a refused build, and with which right; the changes listed below; what to do for a regulated tenant if no support path for Alembic or migrate-mongo is found; the licence rule; four releases instead of three for a change of shape.
- Revisit when:
  - the licence gate changes, or Liquibase 5.0 becomes Apache 2.0, two years after its release;
  - migrate-mongo has no release by the next yearly review;
  - Argo CD applies a newer file while it retries an older chart: the sync of a refused build then need not be ended by hand;
  - a tenant's contract sets a recovery time that a shared PostgreSQL cluster cannot meet: that tenant gets its own instance;
  - a large table on SQL Server Standard does not fit the window;
  - a product uses the shared tables that ADR 0005 allows as an exception: there are then no waves by tenant.
- UNVERIFIED: a MongoDB write that tries again only after the barrier; what the release writer knows of the recorded pair after a failure or a restore; a database restored to a moment whose rights are given again; the logins' credentials through OpenBao; a premium tenant's owner as a `DatabaseRole`; logins per release on every managed service; whether a session may set PostgreSQL's lost-client check on Azure's flexible server; restore times on every engine; Alembic on SQL Server; how EF Core marks raw SQL that destroys data.

### Changes this decision asks for

**C1 to C16, the texts of the records and of one chapter: made on 2026-12-24.** Each text in the third column was found once in its file and replaced by the one in the fourth. All these records are still `proposed` and the chapter a `draft`, so the decider can overturn any line. C6 and C7 were reworded the same day: they first said "held" for a refused tenant, and C6 that a refusal "changed nothing". Two things that follow from the rows were written as well: in ADR 0009 a wave goes out in commits of at most 10 tenants (C4), and the chapters on tenant releases, the control plane, packaging and branching say the same as their records.

**The texts say what is decided, not what is built.** Of the rows that ask something of the platform only C1 is in place: the sample and the platform's ApplicationSets set `retry.refresh: true`. The release writer, the pipelines, the product chart, the tenant chart and the provisioning Job do not follow C2 to C7, C9 to C12, C15 and C16 yet, or only in part, and the records say so in a sentence of their own next to these texts. C8, C13 and C14 correct a statement and ask nothing. A part of the rules ran in the sample `reference/database-releases/`.

| Id | Where | Text before | Text now |
|---|---|---|---|
| C1 | [ADR 0012](/adr/0012-packaging-gitops-and-promotion.md) | Open for the decider, after the proof: `retry.refresh: true` in the ApplicationSet, which the evidence supports and the runnable piece leaves off; who ends | Set by ADR 0014: `retry.refresh: true` in the ApplicationSet, which the runnable piece turns on. Open for the decider, after the proof: who ends |
| C2 | [ADR 0012](/adr/0012-packaging-gitops-and-promotion.md) | ; whether going back to an earlier build is always an emergency, as the writer has it. | . Set by ADR 0014: going back to an earlier build is an emergency, except to return a refused tenant to the build it runs and to rehearse with the synthetic tenant. |
| C3 | [ADR 0012](/adr/0012-packaging-gitops-and-promotion.md) | The product's migration is a plain Job in a wave after the tenant's objects (O2). | *The same, then:* It has the limits and exit codes of ADR 0014; work whose length depends on the data runs in a CronJob of the product chart. |
| C4 | [ADR 0012](/adr/0012-packaging-gitops-and-promotion.md) | copies it to the tenants of the wave and signs the commit, which names the approver | copies it to the active tenants of the wave, at most 10 in a commit and with no further commit after a failure, and signs each commit, which names the approver |
| C5 | [ADR 0012](/adr/0012-packaging-gitops-and-promotion.md) | before the database steps of ADR 0006. A managed premium instance | before the database steps of ADR 0006. The writer does not advance a tenant that is not active; after a resume, or once a refusal is cleared, it takes the tenant forward one release at a time, and from a withdrawn build it first goes back to that release's `previous`. A managed premium instance |
| C6 | [ADR 0009](/adr/0009-tenant-release-rings-and-version-policy.md) | every migration Job succeeded; | every migration Job succeeded, or the tenant is refused: its migration was refused, its data is unchanged, it runs its earlier build, and a named person has until the next slot to clear the cause (a refusal at the copy before a removal, or at the barrier of a shared MongoDB, also costs the way back to the release before that one); |
| C7 | [ADR 0009](/adr/0009-tenant-release-rings-and-version-policy.md) | each runs the current release, or the candidate once its wave is promoted. | each runs the current release, or the candidate once its wave is promoted. A tenant that was suspended or is refused is behind, is reported and is not counted in the skew; it then goes forward one release at a time. |
| C8 | [ADR 0009](/adr/0009-tenant-release-rings-and-version-policy.md) | as soon as the second step's clean-up runs, and from there | as soon as the second step starts, and from there |
| C9 | [ADR 0009](/adr/0009-tenant-release-rings-and-version-policy.md) | one synthetic tenant in every standard stamp) | one synthetic tenant in every standard stamp, which goes forward, back and forward again before the first wait) |
| C10 | [ADR 0010](/adr/0010-trunk-based-release-flow.md) | Patch builds are cut **newest release first**. | Patch builds are cut **newest release first**, and each is tested on the schema of the newer releases in service (ADR 0014; no pipeline does it yet). |
| C11 | [ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md) | (the `CONNECT` revoke of ADR 0005, key-manager and identity objects) | (the `CONNECT` revoke of ADR 0005, the credentials of the owner and of one application login for each release in the release file, their statement limit and check for a lost client, key-manager and identity objects) |
| C12 | [ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md) | declares the database absent, | ends the sessions of every login of the tenant, declares the database absent, deletes or dates every registered copy, |
| C13 | [Tenant releases](/01-multi-tenant/tenant-releases.mdx) | clean-up comes one release later. | clean-up comes only when the release before no longer uses the object. |
| C14 | [Tenant releases](/01-multi-tenant/tenant-releases.mdx) | as soon as the second step's clean-up runs: from there | as soon as the second step starts: from there |
| C15 | [ADR 0009](/adr/0009-tenant-release-rings-and-version-policy.md) | and its schema stays where its migrations ran. | and its schema stays where its migrations ran. The next release is tested also on data that the withdrawn one has written. |
| C16 | [ADR 0012](/adr/0012-packaging-gitops-and-promotion.md) | The release file repeats version, commit and chart digest, and the writer refuses a mismatch. | *The same, then:* It also names the release before it and the logins to keep, four at most, from which the tenant chart makes the application logins; after a move forward that ended well a later commit leaves only the two of that move. A refused tenant gets back the last file whose run ended with 0, and no release is committed during a change of tier. Every product chart a tenant can go back to accepts these fields one release earlier. |

**The platform's tenant chart and provisioning Job** (`reference/charts/tenant/`, `reference/control-plane/provisioning/`), **T1 to T8: still to be made.**

| Id | What | Change |
|---|---|---|
| T1 | `database-standard.yaml` | For each login of the release file: a generator, an ExternalSecret and a `DatabaseRole` like those of today, named `tenant-<id>--r-<release>`, and `tenant_<id>__r_<release>` in the database (an id may end in digits but never has two hyphens in a row, so no other tenant can have the name), with 20 connections, no protection from pruning and reclaim policy `delete`. The owner's role becomes a member of each. Only at step 4 below its own limit goes from 20 connections to 5, and from 25 to 10 during a purge |
| T2 | `database-premium.yaml` | The same logins on the tenant's own cluster, and one `DatabaseRole` more, which adopts the owner and makes it a member of each (not run) |
| T3 | `secret-delivery.yaml` | The secret of today is for the migration Job only. One ExternalSecret more for each release, with the key `tenants/<id>/db-<release>`. The Secret beside the database is `tenant-<id>--r-<release>-db` |
| T4 | `_helpers.tpl` | The name of the provisioning Job also depends on the logins of the file, so that it runs for a new one |
| T5 | `Provisioner.cs` | A freeze and an end of sessions cover every login of the tenant, not only the owner, recognised by the whole name and never by a prefix. The Job always sets the password that OpenBao holds, ties the SQL Server user to its login again, gives the right to connect and logs in as each release. Once the owner's password is changed, it writes the mark for that in the tenant's database |
| T6 | `database-standard.yaml` | At step 4, for that tenant: a new Secret for the owner, `tenant-<id>-db-owner`. The Job then ends the owner's other sessions |
| T7 | `values.schema.json` | Accepts `release` with its number, `previous` and `logins`, each of which may be missing. Each number is checked whole, at most four digits on each side of the dot |
| T8 | *New* | The certificate of the database server's authority, without its private key, reaches the namespace of each tenant, so that every client checks the server. The sample does it with `cluster/ca.yaml` and `charts/tenant/ca.yaml` |

**The product chart and the event** (`reference/gitops-promotion/`), **P1 and P2: still to be made.** On 2026-12-24 the Job of that chart is still named `migrate-<build>-<attempt>`. The name with the tier and the move is only in the chart that `reference/database-releases/` lays over it. Both may fall away: a tenant with a product cannot change its tier today, and the design of that change takes the product, its Job included, off first ([ADR 0012](/adr/0012-packaging-gitops-and-promotion.md)).

| Id | What | Change |
|---|---|---|
| P1 | `charts/product/templates/migration.yaml` | The name of the migration Job also carries the tier and the move, so that a change of tier runs the migrator again |
| P2 | `manifests/notifications.yaml` | Build and attempt are read from the Job's name before the tier and the move, no longer from its end |

**Open since 2026-12-26: how the list of logins reaches the tenant chart.** Step 2 below was written for one Application. Now the platform's Application reads no release file, and its project does not allow the release repositories, so that an unsigned release commit cannot hold up the platform's part. The list needs another way there, or that separation is given up again. Not designed.

**The order**, because the tenant chart is read from `main` for all tenants at once:

1. The tenant chart and its Job accept the release file, missing or without `previous`, and then render what they render today (the new logins of T1, T2 to T5, T7).
2. The ApplicationSet passes the release file to the tenant chart.
3. The product moves to its own login, with a release that changes no shape (T3, P1, P2).
4. For each tenant, once no build in service uses the owner, the owner's password is changed and its limit goes to 5 (T1, T6).
