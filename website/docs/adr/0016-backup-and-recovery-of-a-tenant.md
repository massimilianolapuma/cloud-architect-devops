---
doc_type: adr
title: Backup and recovery of a tenant, always beside the live database, with locked backups and targets that an exercise has measured
status: proposed
date: 2026-12-24
deciders: Massimiliano La Puma
---

# ADR 0016: Backup and recovery of a tenant, always beside the live database, with locked backups and targets that an exercise has measured

## Context and Problem Statement

A standard tenant has a database of its own on a shared PostgreSQL server, a premium tenant a server of its own ([ADR 0005](/adr/0005-tenant-data-isolation-model.md)). Namespaces, configuration and releases are rebuilt from Git ([ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md), [ADR 0012](/adr/0012-packaging-gitops-and-promotion.md)); data are not. [ADR 0014](/adr/0014-schema-change-and-rollback.md) keeps a restore as the last of four levels of rollback, never over the live database, and leaves the way to do it open. The question is how one tenant's data are backed up and brought back, what may be promised about it, who can delete a backup, and how long a deleted tenant stays in one.

## Decision Drivers

- Any moment of a stated window can be reached, and little is lost.
- One tenant comes back without touching the others.
- Neither an operator nor somebody with an operator's rights can delete the backups.
- A deleted tenant's data disappear by a date that can be stated and shown.
- Nothing is promised that an exercise has not measured.
- Little to run for a small team, the same on Azure, Google Cloud and on premises.
- For the way to restore, scored for a standard and for a premium tenant: any moment, little lost (30); supported by the operator or service on every target (20); time and disk for one tenant (20); nothing else has to change (15); little to run (15). As in [ADR 0003](/adr/0003-agnostic-or-native-per-capability.md), a difference of 15 points or less is a tie.

## Considered Options

How one standard tenant is restored, scored:

- Recover the server beside, copy one database back
- Recover the server beside, import into a server of the tenant's own
- pgBackRest, restoring one database
- A nightly dump of each tenant

How one premium tenant is restored, scored:

- Recover to a new server and switch to it
- Recover beside and copy back
- A nightly dump

Compared in words:

- Protection of the backups: a lock that nobody can shorten; a lock that a right can bypass; no right to delete, without a lock
- Place of the backups on cloud: the provider's locked storage in a separate subscription or project; Ceph RGW in the platform's own cluster; the provider's backup product
- The namespace: rebuilt from Git; Velero or a managed form of it
- Volume snapshots as the base backup: offered, or refused
- Copies of tenants' objects: complete every week and new ones daily; complete every day; a mirror

## Decision Outcome

Chosen option: "Recover the server beside, copy one database back" for standard tenants, because it reaches any moment of the window and leaves the tenant on its server, address and tier; and "Recover to a new server and switch to it" for a tenant that had the same server of its own at the moment and has it now, because it needs no copy and has no neighbours to protect.

**The restore of a PostgreSQL tenant is built and ran on the local cluster on 2026-12-24** (`reference/tenant-recovery/`; its cases are marked "seen", with their number). Two trials of the same day came before it, on the lock and on the switch; what only they showed is marked "seen in a trial". The rest has not been run: "Confirmation" names it. The decider approved the designs in advance on 2026-12-23, on condition that they rest on best practice and make sense; the decider can change any line. The coordinator chose the premium act, the place of the recovery, the copies of objects, the use of snapshots and the incident file under that approval. Figures marked "proposed" have no source. Recovery of the platform itself (Git host, CI, state files, secret store, registries, a cluster, a site or a cloud) is the topic of [ADR 0017](/adr/0017-recovery-of-the-platform.md).

- **Targets.** The objectives to start from are proposed: 15 minutes of data lost at most (RPO) for the database in every tier, 24 hours for objects if their store is lost, and a tenant back within 8 hours (standard), 4 hours (premium) or the next working day (internal units). NIST [gives no figure to copy](https://nvlpubs.nist.gov/nistpubs/Legacy/SP/nistspecialpublication800-34r1.pdf); the business signs them. **An objective becomes a promise only when an exercise has measured it**, and the business signs with the measured time beside it, because Microsoft says that what is not tested for recovery [should not have a guaranteed SLA](https://learn.microsoft.com/azure/well-architected/reliability/metrics). The promise is twice the longest time of the last two exercises (proposed). The clock does not count the wait for the tenant's own approver.
- **What is backed up.** Every CloudNativePG server that holds tenants has a daily base backup and a continuous archive of its log through the [Barman Cloud plugin](https://cloudnative-pg.io/plugin-barman-cloud/docs/object_stores/), since built-in support [is removed in 1.32](https://cloudnative-pg.io/docs/1.30/backup/). The operator states [an RPO of 5 minutes or less](https://cloudnative-pg.io/docs/1.30/backup/). A row written each minute in a small database shows, after a recovery, how much was really lost. Objects keep their old versions for 35 days. **A complete copy of them goes to the backup account every week, and the new ones every day**: with new ones only, the copy of an object still in use would expire. An object older than the first complete copy was in the second one and not in the daily one (seen, F4). That is five complete copies at a time; the tool is not chosen. Passwords are made again. A tenant's own encryption key comes back only with OpenBao's backup.
- **Two acts, both beside the live database.** PostgreSQL restores [an entire server, not a subset](https://www.postgresql.org/docs/17/continuous-archiving.html), and CloudNativePG [always into a new cluster](https://cloudnative-pg.io/docs/1.30/recovery/); Microsoft describes [the copy back](https://learn.microsoft.com/azure/architecture/guide/multitenant/service/postgresql) for tenants on a shared server, and the managed services [restore to a new server](https://learn.microsoft.com/azure/postgresql/backup-restore/concepts-backup-restore). The runbook has fourteen steps, each with what the person sees when it went well. In short:
  1. An incident file is opened, and the custodian holds the last good backup so that it does not expire while people decide.
  2. The moment is given with its offset and read back in UTC and local time. **The script computes the act** from the tenant's server then and now; a tenant that changed tier since always gets the copy.
  3. The server is recovered beside and checked, also with one question that is false on the damaged data. **Erasures and purges made since the moment are then applied on that copy, before it is dumped and before a new server archives anything.** They are applied again after the suspension, because the tenant is open until then, and after each `DELETE` the rows are looked for again (seen, R4, R5). The recovery reads the store with a user of its own, for that server's folder only, which is removed at the end (seen, R7). A `DELETE`, even with a plain `VACUUM`, left the value in the store (seen in a trial; without the rewrite R7 and R9 failed). On a server that will archive, the tables touched are therefore rewritten with `VACUUM FULL`, analysed, `pg_statistic` rewritten too, a checkpoint is made and the log file closed, and only then the archive starts. The stated days hold only because of that.
  4. The tenant's approver and the release approver sign. The recovery starts before they do; only what follows loses data. The tenant is suspended. If the damage goes on, a standard tenant is suspended at once, a premium one after step 2 at the earliest: its suspension puts its server to sleep, and steps 1 and 2 read it (an early suspension was not run).
  5. *Copy*: the database goes through an encrypted dump file to a new name on the server of today, closed to `PUBLIC` before it is loaded, through a temporary login that is a member of the tenant's owner role only, so that the tenant's own code never runs in an administrator's session (seen, R5), and is compared by row counts and checksums. Then the tenant's name is given to the database marked restored; done twice, or killed and repeated, it ends the same (seen, R5). *Switch*: the field `databaseServer` of the tenant file is pointed at the recovered server, and Argo CD takes it over (seen, R7). The tenant chart has the field; `tenant-manager` does not know it, and until it does every act in an installation is the copy. It is set only after the server exists, is healthy and holds this tenant alone. For an unknown server the chart renders an object that CloudNativePG refuses, so no empty server is made (seen, R7); the network rules select the wrong name until the file is corrected, so the script checks first. The recovered server then has to forget the store it came from: while it named it, the removal of that store stopped the operator's work on the server, which still said it was healthy (seen while building).
  6. Objects are compared with the database, and the list per receiver of [ADR 0015](/adr/0015-service-contracts-and-events.md) is made, from every damaged database that covers the lost time, and signed before the opening.
  7. A person puts back the release that the restored database names, as ADR 0014 says, and resumes the tenant; the migrator gives the rights. Before that, while the tenant is suspended, an operator asks the control plane for the logins of the two releases that the restored database names; without them the migrator refuses, and nothing starts. The release then goes forward again one step at a time. The script takes the rights of the releases' logins out of the damaged database, because a login with rights anywhere cannot be dropped, and that database stays for 30 days. The control plane and the release writer have this since 2026-12-27. On the cluster only the last part ran, on 2026-12-30: with rights in the damaged database a login could not be dropped before step 9, and could after it. The logins asked for in the control plane after a restore, and the way forward, have not run. The damaged database is closed and kept for 30 days (proposed). The way back to it, for a copy, is a command only until step 10 is started (seen before that, R5); later it is work by hand.
- **One file per incident** carries the restore: tenant, moment, act, names of the databases, approvals, readers, signed decisions, the state after each step. Every step reads it, refuses if the state is not the one it expects, and can be run again. A second person goes on from it, and a second restore starts from the first file. It is a file in the evidence store and a few checks, not a service.
- **No short way for a few rows.** They are read from the cleaned copy and put in as an ordinary reviewed correction, without a restore.
- **Where the recovery runs.** In a closed namespace of the same cluster, because the copy of a shared server holds all its tenants. **For a server with a tenant under DORA, in a separate cluster**: EIOPA reads article 12(3) as systems ["not directly connected with the main one"](https://www.eiopa.europa.eu/qa-regulation/questions-and-answers-database/dora038-2991_en). A premium server is recovered next to its workload, and under DORA a second time in that cluster for the checks. The legal reading is open. The copy names its readers and is deleted after 72 hours (proposed).
- **Volume snapshots** may serve as a faster base for a large premium server, in addition to the locked copy: they still need the log archive and [have no retention policy](https://cloudnative-pg.io/docs/1.30/backup/). They are refused on shared servers.
- **If a shared server is lost**, it is recovered to the latest moment, with [a path of its own in the store](https://cloudnative-pg.io/docs/1.30/recovery/), **closed to every tenant**, cleaned, backed up, and then opened tenant by tenant. A purged tenant and an erased person came back with the server and were removed before the archive began (seen, F1, where the network was opened for all tenants at once).
- **Backups that cannot be deleted.** They are in an account that the operators do not administer: on premises on a Ceph other than the one that holds the tenants' data, on cloud in the provider's storage, in [a subscription](https://learn.microsoft.com/azure/architecture/security/ransomware-resilient-backup-architecture/) or [project](https://docs.cloud.google.com/backup-disaster-recovery/docs/concepts/best-practices-ransomware) of its own. **The account is in another region or site than the data, and the servers write to it directly**, without a copy made by the provider; the platform's own databases (tenant registry, OpenBao, Keycloak) are backed up there in the same way ([ADR 0017](/adr/0017-recovery-of-the-platform.md), decided). On the local cluster registry and OpenBao came back from such a store outside it (P2c in `reference/platform-recovery/RESULTS.md`); another region, another site and Keycloak were not tried. The store's lifecycle deletes, not the database server, as the plugin's documentation [recommends](https://cloudnative-pg.io/plugin-barman-cloud/docs/object_stores/). A backup custodian, who holds no operator role, administers the account, like the evidence custodian of [ADR 0008](/adr/0008-operator-access-to-tenant-data.md). The custodian reads older versions (`s3:GetObjectVersion`) only after an attack, with a second person, because a writer can lay a false file over a good one (seen, F3: the locked version stays whole underneath). An administrator of the account can still *hide* a backup behind a delete marker, [which the lock does not stop](https://docs.aws.amazon.com/AmazonS3/latest/userguide/object-lock-managing.html), and not destroy it; that was refused to the servers and the reader (seen, R1), and not tried as the administrator, who may do it. Each file is locked for 32 days. The server gets no right to delete: with one it can hide its whole history (seen in a trial).
- **Alerts** look at the last backup's success, at the archiving condition and at the age of the last good backup, never at the cluster's phase or the plugin's failure metric: both stayed quiet while backups failed (seen in a trial). A server without an archive also reports that archiving works, so the last step of a restore looks into the store itself.
- **The kind of lock, per target.** Barman 3.20.1, which the plugin [pins](https://raw.githubusercontent.com/cloudnative-pg/plugin-barman-cloud/v0.16.0/containers/sidecar-requirements.txt), writes `backup.info` twice under one name ([its source](https://pypi.org/project/barman/3.20.1/); seen, R1). On RustFS, with a compliance lock that keeps versions, a credential that cannot delete and our own key, backup and recovery worked (seen, R1 and R3); on a stand-in store that forbids replacing, base backups failed and a log file sent twice stopped the archive (seen in a trial).

  | | On premises, Ceph RGW | Azure Blob Storage | Google Cloud Storage |
  |---|---|---|---|
  | Lock | [Compliance mode](https://ceph.io/en/news/blog/2025/rgw-deep-dive-3/), by the bucket's rule | [Version-level](https://learn.microsoft.com/azure/storage/blobs/immutable-version-level-worm-policies), locked; container-level is refused | [A locked date on each object](https://docs.cloud.google.com/storage/docs/object-lock), set by our Job; [Bucket Lock](https://docs.cloud.google.com/storage/docs/bucket-lock) is refused |
  | Server's credential | Cannot delete | A role of our own that cannot delete, not [the one in Microsoft's guide](https://learn.microsoft.com/azure/aks/create-postgresql-ha) | Can delete until our Job has run; soft delete covers that time. The Job locks a log file only after a later one has been archived; not tried there |
  | Key | Ours, sent with each request; the custodian's copies are outside the platform | Key Vault; [a key backup opens only in the same subscription and geography](https://learn.microsoft.com/azure/key-vault/general/backup) | Cloud KMS; no copy outside |
  | A deleted tenant is gone after | 36 days | 36 days | 43 days, because [soft delete](https://docs.cloud.google.com/storage/docs/soft-delete) adds 7 |

  **What only a cloud account can show is not promised**: both cloud columns.
- **The window** is 30 days. The 2 further days of the lock keep the base backup that the oldest moment needs. A file is gone by day 35 (proposed), a provider's soft delete on top.
- **The window does not hold over a move to another provider** ([ADR 0018](/adr/0018-moving-between-providers.md), proposed). It begins again with the first backup at the target. The backups at the source reach back before the move, but no built way restores them into the target: that would need the source's store, its OpenBao with the tenant's old key and a cluster there, and the erasures made since. The tenant is told before it agrees to the move.
- **The key.** If it is lost, the backups are [unrecoverable for ever](https://cloudnative-pg.io/plugin-barman-cloud/docs/object_stores/), and a lock [does not protect from that](https://docs.aws.amazon.com/AmazonS3/latest/userguide/object-lock-managing.html). On premises OpenBao holds it for daily use, the custodian holds it in another account than the backups and in a sealed copy. The newest base backup and log file are opened with that copy every day, on a small recovery cluster that the operators do not administer; its administrators can read backups and key together, so they are two named people. The custodian may be one of them (proposed): the design then needs at least two people who are not operators (inference). With the envelopes of ADR 0017 that ends: the custodian holds one, and an administrator of the recovery cluster may hold none. On cloud, loss of the whole backup subscription or project is not covered. The recovery cluster also runs the Job that makes the platform's daily archive ([ADR 0017](/adr/0017-recovery-of-the-platform.md)): decided, not built there. In the runs the archive was made from the living servers.
- **Deletion after a purge.** The second date of ADR 0006 is stated per service, for the slowest one used, and confirmed by a listing of whatever can still contain the tenant, old versions, soft-deleted objects and recovered copies included. A hold moves it. A purge drops the damaged databases first.
- **Erasure of a person on a live server.** The days count from the rewrite of the table, not from the `DELETE`: PostgreSQL [does not remove the old row at once](https://www.postgresql.org/docs/17/routine-vacuuming.html), and a plain `VACUUM` [only makes its space available for re-use](https://www.postgresql.org/docs/17/sql-vacuum.html). That the value then goes on into the backups is shown by our trial alone. A weekly Job (proposed, not built) rewrites the tables touched **in every database of the tenant on that server, and first applies the erasures to the damaged databases that a restore keeps**. With it an erased person is gone at the latest 43 days after the erasure, 50 on Google Cloud. Without that second part somebody erased the day after a restore stays in the daily backups of the damaged database, and is gone only about 66 days after the restore, 73 on Google Cloud (arithmetic); so neither figure is stated to anybody before the Job runs. The rewrite closes the table while it runs and needs space for a second copy; a table too large for that is divided, or has a longer date in the contract.
- **Backups and the law.** Nobody can shorten these periods. Whether they are lawful is not settled: the European Data Protection Board writes that editing backups ["might not always be advisable"](https://www.edpb.europa.eu/system/files/2026-02/edpb_cef-report_2025_right-to-erasure_en.pdf), depending on settings and risks, and that erasures then have to be tracked and applied to restored systems; it gives no number of days, and more guidance may follow. So erasures, of rows and of objects, are listed outside the tenant's database too, for 55 days: longer than the longest copy. For the same reason **no copy older than the window is kept**. This is technical support, not legal advice.
- **No Velero for tenants.** It saves [Kubernetes objects](https://velero.io/docs/main/how-velero-works/) that Git already holds. Its file backup [is not of one moment and uses a common, static encryption key](https://velero.io/docs/main/file-system-backup/), and proper support of object lock is [an open request](https://github.com/velero-io/velero/issues/8686). Microsoft suggests a cluster backup [for state that Git does not capture](https://learn.microsoft.com/azure/architecture/reference-architectures/containers/aks/baseline-aks).
- **Exercises.** An automatic test recovers the real backup of each shared server every week, and of each premium server every two weeks, on the recovery cluster, always to the last hour and every second time also to a random moment. People restore a synthetic tenant every quarter, once a year at night (proposed; Microsoft's benchmark suggests [quarterly for critical systems](https://learn.microsoft.com/security/benchmark/azure/mcsb-v2-backup-recovery), DORA asks for [a yearly test at least](https://eur-lex.europa.eu/legal-content/EN/TXT/?uri=CELEX:32022R2554)). A test that did not run has failed. A failure suspends the promise.
- **The runbook** is in the repository, next to the scripts it calls, and people on call hold an offline copy.

**What is not promised.** An undeletable recovery to a moment on a managed database: on Azure's flexible server the lock is [a preview](https://learn.microsoft.com/azure/postgresql/backup-restore/concepts-backup-restore), and whether Cloud SQL's vault covers the logs is UNVERIFIED. What Azure has today is a [weekly vaulted backup](https://learn.microsoft.com/azure/backup/backup-azure-database-postgresql-flex-support-matrix) in [a vault that can be locked](https://learn.microsoft.com/azure/backup/backup-azure-immutable-vault-concept): for servers up to 1 TB, whole server only, restored as files. It is no way back to a moment, so it is left out as the act and may be added for a premium tenant that must have an undeletable copy; its [version 2](https://learn.microsoft.com/azure/backup/backup-azure-postgresql-flex-server-elastic-cluster-v2-overview), daily, is in preview. Protection from the administrators of the storage itself. A clean backup when damage, or an attacker, is older than 30 days. The 30 days on Cloud SQL Enterprise, which keeps [7 at most](https://docs.cloud.google.com/sql/docs/postgres/backup-recovery/configure-pitr), and on Firestore, [7 too](https://docs.cloud.google.com/firestore/mongodb-compatibility/docs/pitr).

**How the score reads.** *Standard*: copy back 385, own server 365, pgBackRest 335, nightly dump 290. The lead is 20 points, because the operator supports the recovery and not the copy. If time weighed 40 and loss 10, the dump would win, 370 to 325. *Premium*: switch 435, copy back 355, nightly dump 290; with the same change 415, 295 and 370, so the switch still wins. Weights and scores are the author's proposal.

### Consequences

- Good, because one runbook of fourteen steps serves both tiers, and a step that failed can be run again by somebody else (seen, R5).
- Good, because an operator's mistake, or a stolen operator's credential, cannot delete the history on premises; on cloud a trial has to show it.
- Good, because the date on which a deleted tenant is gone can be stated and shown.
- Good, because the recovery starts at once at night, while the approvers are being reached.
- Bad, because restoring one standard tenant takes time and disk in proportion to all the tenants of its server.
- Bad, because a recovered server is a second copy of every tenant's data, for up to 72 hours, and break-glass has to last 12 hours instead of the four of ADR 0008.
- Bad, because a wrong lock period cannot be corrected before it ends.
- Bad, because a deleted tenant stays in the backups for up to 36 days and an erased person up to 43, on Google Cloud 43 and 50, and longer under a hold; for the erased person only once the weekly Job runs, on the kept damaged databases too.
- Bad, because erasures need tables rewritten under an exclusive lock every week; the time is not measured.
- Bad, because the separation needs a second storage and at least two people who are not operators, the custodian and a second administrator of the recovery cluster, which a small team may not have; without them the protection from an operator is not real.
- Bad, because the control plane lacks two things: knowledge of the field that names a premium tenant's server, which the tenant chart now has, and a state with the product stopped and the database awake, needed for the list before an opening and for a backup every 3 weeks in a long suspension.
- Bad, because complete weekly copies take five times the storage of the objects.
- Bad, because each target needs a small recovery cluster, for the tests and for regulated tenants.
- Bad, because damage found after 30 days has no copy to come back from.
- Bad, because the field `databaseServer` has to be accepted by every product chart in use before a tenant file carries it: a chart that refuses it stops the product's Application, which then changes nothing, and the tenant does not become `ready`. The sample product chart accepts it since 2026-12-24.
- Bad, because the script of the piece opens a tenant with one commit, the platform's part and the product at once (step 12). A tenant of `tenant-manager` has two Applications and needs two commits, the platform first ([ADR 0012](/adr/0012-packaging-gitops-and-promotion.md)), so in an installation the service has to do that step. No restore of such a tenant has run.
- Neutral, because this record asks for changes to ADR 0003, ADR 0005, ADR 0006, ADR 0008, ADR 0014 and ADR 0015. Only the row of the custodian, X4c, is made; the texts are below, under [Changes this decision asks for](#changes-this-decision-asks-for).

### Confirmation

- Two trials, run on 2026-12-24 on the machine `cad`: the lock (a cycle of backup and recovery without the right to delete, a file sent twice, the second copy of the key) and the switch (load and renaming killed and repeated; a recovered server taken over by the tenant chart, with `kubectl apply` in place of Argo CD).
- `task tenant-recovery:check` (offline, part of `task verify`), 2026-12-24, exit 0, 23 tests: the rules of the incident file, the moment, copy or switch, names, erasures.
- `task ref:tenant-recovery` (on the machine `cad`), 2026-12-24, exit 0 in 18 min 22 s, R1 to R10: two standard tenants and a premium one; locked backups that neither a server's credential nor the store's administrator can delete or shorten (hiding one behind a delete marker was not tried as the administrator); damage; both acts to a moment, with counts and checksums written before; steps 8 and 9 killed and taken over; the switch through Argo CD; the neighbour untouched; the namespace back from Git; an erased value in none of the new files.
- `task ref:tenant-recovery-failures` (on request), 2026-12-24, exit 0 in 16 min 25 s, F1 to F4: a lost server with a purged tenant that did not return; a second restore after a first; a false backup over a good name; an object that outlives its first copy.
- Both again on 2026-12-27 at commit `a08799e`, with the tenant chart of the split: exit 0 in 1,067 s and in 1,137 s. The tenants of the piece have one Application and no product.
- **No time of these runs supports a target**: they are single observations on at most 60,000 small rows. The store was RustFS with a lock of one day.
- `task charts:check`, 2026-12-24, exit 0. Two runs earlier that day ended with exit 201, because the sample product chart refused `databaseServer`; its schema now accepts the field.
- Not built or not run: Ceph RGW and every cloud service; the hold; the recovery cluster and the automatic test; the comparison of objects, the list per receiver and the release as steps of the script; the Jobs that delete copies and damaged databases; the weekly rewrite; the way back of a switch; SQL Server and MongoDB; volume snapshots; real sizes.
- In production, the automatic test and the quarterly exercise, with their records in the evidence store of [ADR 0013](/adr/0013-pipelines-and-software-supply-chain.md).
- Before a bucket is locked: an attempt to delete, overwrite and shorten on a throwaway bucket, on Ceph RGW above all.
- `task content:lint` passes on this ADR.

## Pros and Cons of the Options

### Recover the server beside, copy one database back

- Good, because it reaches any moment of the window and is never over the live database.
- Good, because operator and plugin support the recovery, and the copy uses PostgreSQL's own tools.
- Bad, because the whole server is recovered for one tenant.

### Recover the server beside, import into a server of the tenant's own

- Good, because CloudNativePG [imports one database into a new cluster](https://cloudnative-pg.io/docs/1.30/database_import/) by declaration.
- Bad, because the tenant ends on another server, which is a change of tier.

### pgBackRest, restoring one database

- Good, because the other databases [are restored as empty files](https://pgbackrest.org/command.html), which saves disk.
- Bad, because the Barman plugin is [the only officially supported one for the log archive](https://cloudnative-pg.io/docs/1.30/wal_archiving/).

### A nightly dump of each tenant

- Good, because the time depends on one tenant only, and the format is portable.
- Bad, because up to a day is lost, and CloudNativePG calls dumps [not suitable for business continuity](https://cloudnative-pg.io/docs/1.30/backup/).

### Recover to a new server and switch to it

- Good, because it is the native way of the operator and of the managed services, and needs no copy.
- Good, because the damaged server stays whole beside it.
- Bad, because the address changes, the control plane does not know the field for it yet, and on a managed service network, high availability and alerts [have to be set again](https://learn.microsoft.com/azure/postgresql/backup-restore/concepts-backup-restore).

### Recover beside and copy back

- Good, because the address stays. It is the fallback until the control plane knows the field.
- Bad, because it adds a dump and a load in the tier with the shortest objective, and a hibernated server has to be woken.

### A nightly dump

- Good and bad as for a standard tenant.

### Protection of the backups

- *A lock that nobody can shorten* (chosen). Good, because nobody can lift it through the storage's interface. Bad, because nobody can correct it either.
- *A lock that a right can bypass*. Good, because a mistake can be corrected. Bad, because [whoever holds one right can bypass it](https://ceph.io/en/news/blog/2025/rgw-deep-dive-3/).
- *No right to delete, without a lock*. Bad, because an administrator can grant the right (inference).

### Place of the backups on cloud

- *The provider's locked storage, apart* (chosen). Good, because it does not share the platform's fate, and ADR 0013 took the same way for evidence. Bad, because the plugin on a lock of Azure or Google Cloud is UNVERIFIED, and it is one more exception to ADR 0003.
- *Ceph RGW in the platform's own cluster*. Good, because it is the same everywhere. Bad, because it is lost with the cluster it should protect.
- *The provider's backup product*. Good, because its vault can be locked. Bad, because [on Google Cloud](https://docs.cloud.google.com/backup-disaster-recovery/docs/concepts/backup-dr) PostgreSQL on Kubernetes is not among its workloads, and on Azure the same is an inference. For Azure's flexible server it exists, but [weekly and restored as files](https://learn.microsoft.com/azure/backup/backup-azure-database-postgresql-flex-support-matrix): up to a week is lost. It may be added for a premium tenant, not take the place of the recovery to a moment.

### The namespace

- *Rebuilt from Git* (chosen). Good, because it is the mechanism of every day, so it is always tested. Bad, because it brings back no data.
- *Velero or a managed form of it*. Good, because it covers volumes and objects that are not in Git. Bad, because tenants should have neither.

### Volume snapshots as the base backup

- *Offered for a large premium server* (chosen). Good, because the base comes back faster. Bad, because a Job has to delete them.
- *Refused everywhere*. Good, because there is less to run. Bad, because it leaves no direct remedy for a slow large server.

### Copies of tenants' objects

- *Complete every week, new ones daily* (chosen). Good, because an object in use never expires and every file has the same lock. Bad, because it costs five complete copies.
- *Complete every day*. Bad, because it takes seven times the storage of the weekly one.
- *A mirror whose files expire once deleted at the source*. Good, because it is the cheapest. Bad, because the lock ends while the object lives. It is the fallback for a very large store.

## More Information

- Chapter: [Backup and recovery of a tenant](/04-business-continuity/tenant-recovery.mdx).
- Related: [ADR 0003](/adr/0003-agnostic-or-native-per-capability.md) (Ceph RGW, OpenBao), [ADR 0005](/adr/0005-tenant-data-isolation-model.md) (a database per tenant), [ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md) (suspension, purge, the two dates), [ADR 0008](/adr/0008-operator-access-to-tenant-data.md) (break-glass, custodian), [ADR 0009](/adr/0009-tenant-release-rings-and-version-policy.md) (tenants per stamp), [ADR 0012](/adr/0012-packaging-gitops-and-promotion.md) (release files), [ADR 0013](/adr/0013-pipelines-and-software-supply-chain.md) (the evidence store), [ADR 0014](/adr/0014-schema-change-and-rollback.md) (the levels of rollback, the order of a restore), [ADR 0015](/adr/0015-service-contracts-and-events.md) (the list for each receiver).
- Open for the decider: the objectives and the window, to be signed by the business; the legal reading of DORA's article 12(3) and the cost of the recovery clusters; an offline or third copy; whether premium tenants on Azure get the weekly vaulted backup in addition; the days of a purge and of an erasure, with the data protection officer; the row for restores under ADR 0008's break-glass; who the custodian is, and who administers the recovery cluster; Enterprise Plus or AlloyDB for premium tenants on Google Cloud.
- Revisit when:
  - an exercise shows that a shared server cannot meet the objective (fewer tenants on it, or premium);
  - a premium server exceeds its objective (volume snapshots);
  - a weekly complete copy of the objects no longer ends in a day (the mirror);
  - the lock fails on Ceph RGW or in a cloud account;
  - a product keeps data on a volume outside a database and object storage (Velero);
  - the lock for flexible server becomes generally available, or the EDPB sets a period for backups.
- UNVERIFIED: the lock on Ceph RGW, against its own administrators above all, and on Azure and Google Cloud; the end of a 32-day lock and the store's lifecycle; the hold; the time of a rewrite, and erasure on other engines; the copies of objects; restore times at real size on every engine and service; OpenBao restored from its PostgreSQL backup outside the local cluster, where it came back whole on 2026-12-25 (`reference/platform-recovery/RESULTS.md`); what is left when a managed server is deleted; SQL Server backups on a locked bucket.

### Changes this decision asks for

**X1 to X6 are proposals.** Only X4c was made, on 2026-12-25, together with what [ADR 0017](/adr/0017-recovery-of-the-platform.md) asks. The column "State" says what exists today. Each text in the third column was found once in its file on 2026-12-24. The decider can take or leave each row.

| Id | Where | Text now | Text proposed | State |
|---|---|---|---|---|
| X1 | [ADR 0003](/adr/0003-agnostic-or-native-per-capability.md) | except the release evidence of a forge on cloud, which goes to that provider's locked storage | except, on cloud, the release evidence of a forge and the backups of tenants (ADR 0016), which go to that provider's locked storage | Not made |
| X2 | [ADR 0005](/adr/0005-tenant-data-isolation-model.md) | a restore of one database on its own is not documented in the research (unverified), so restoring one tenant | PostgreSQL's log archive restores a whole server and not one database of it (ADR 0016), so restoring one tenant | Not made |
| X3a | [ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md) | more fields in the tenant file (`generation`, `class`, `cluster`, `lifecycle`, `move`) | more fields in the tenant file (`generation`, `class`, `cluster`, `lifecycle`, `move`, and `databaseServer`, the server of a premium tenant after a recovery, set only when it exists and is healthy, ADR 0016) | **Made in the tenant chart** (`reference/charts/tenant`), off by default. The sample product chart accepts the field. Not made in the record or in `tenant-manager` |
| X3b | [ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md) | A suspension is one commit for both Applications, in no order: the workload goes to zero in every tier, and the login closes without waiting for it. (new wording since 2026-12-26, [ADR 0012](/adr/0012-packaging-gitops-and-promotion.md)) | *The same, then:* A second form of it leaves a premium tenant's database awake, for the steps of a restore, the list before an opening, and a backup every 3 weeks in a long suspension (ADR 0016). | Not made |
| X3c | [ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md) | and when the last backup that holds it expires, because | and when the last backup that holds it expires (for the slowest service used; a hold moves the date, and a listing confirms it, ADR 0016), because | Not made |
| X3d | [ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md) | ends the sessions of every login of the tenant, declares the database absent | ends the sessions of every login of the tenant, drops the databases that a restore kept as damaged, declares the database absent | Not made |
| X4a | [ADR 0008](/adr/0008-operator-access-to-tenant-data.md) | a window of four hours per use, | a window of four hours per use (12 for the restore of a tenant, as below), | Not made |
| X4b | [ADR 0008](/adr/0008-operator-access-to-tenant-data.md) | *Nothing: a new row under "Break-glass"* | *Restore of a tenant (ADR 0016).* Superuser on the recovered copy and on the server of today, for the people named in the incident file; the product's owner at the tenant-support level. 12 hours, renewed once by the second holder; it ends at step 14. The custodian and the tenant are told at once; every other tenant of the server afterwards: that a copy existed, how long, and who could read it | Not made |
| X4c | [ADR 0008](/adr/0008-operator-access-to-tenant-data.md) | *Nothing: a new role* | The backup custodian administers the backup account, can lengthen a lock and not shorten it, and holds no operator role (ADR 0016) | **Made in the record** on 2026-12-25; no custodian is named and no account exists |
| X5 | [ADR 0014](/adr/0014-schema-change-and-rollback.md) | Always beside the original, never over it, with the tenant suspended and the damaged database kept; | Always beside the original, never over it. The recovery starts at once; the two approvals come before anything is lost, and the tenant is suspended after them, or at once if the damage goes on (a premium tenant only after the moment is chosen, while a suspension puts its database to sleep). The damaged database is kept for 30 days (ADR 0016); | Not made |
| X6 | [ADR 0015](/adr/0015-service-contracts-and-events.md) | and with the outbox of the damaged database, which ADR 0014 keeps, as a second source. | and with the outbox of every damaged database of the tenant that covers the lost time as a second source. The erasures made since the moment are applied to all of them first, from the list of ADR 0016. | Not made |

What they mean for the platform, not built: buckets and credentials for the backups at onboarding, the weekly Job that applies erasures to the kept damaged databases and rewrites the tables with erasures, and the Jobs that delete recovered copies and damaged databases on their date.
