# Restore of one tenant: results

## 2026-12-30: with a login that must be able to leave

| Command | Commit | When | Result | Lowest free disk |
|---|---|---|---|---|
| `task ref:tenant-recovery` | `4a62be9` | 18:03 to 18:08 | **Exit 201** at R7a | 3,910 MiB |
| The same | `36f8552` | 20:39 to 20:59, 1203 s | **Exit 0**: `R1 to R10 passed in 832 s` | 3,172 MiB |

- **L11, for the first time:** a login with rights in the damaged database only. Before step 9 PostgreSQL refused to drop it; after step 9 it could go. The login and its rights were made by hand: this piece has no list of logins, no control plane and no writer, so the way forward after a restore is not shown.
- **The first run** stopped at a mistake of the proof: the Role with which it asks whether the fence is shut lacked the label of its tenant, so another rule of the fence answered.

`task ref:tenant-recovery-failures` was not run again.

## 2026-12-27: with OpenBao over TLS

| Command | Commit | When | Result | Lowest free disk |
|---|---|---|---|---|
| `task ref:tenant-recovery` | `cda7353` | 08:34 to 08:41 | **Exit 201** in the set-up | 5,064 MiB |
| The same | `168b4e4` | 08:42 to 09:19, 2194 s | **Exit 0**: `R1 to R10 passed in 836 s` | 4,001 MiB |

The first run stopped because the values that this piece gives the platform's tenant chart had no CA of OpenBao, and the chart does not render without. `values.test.mjs` renders it with them now, offline. The second run began on the cluster of the first and removed what that had left, so it took longer. `task ref:tenant-recovery-failures` was not run again.

## 2026-12-27: with two Applications for each tenant

Commit `a08799e`, on a bootstrap made new for it.

| Command | When | Result | Lowest free disk |
|---|---|---|---|
| `task ref:tenant-recovery` | 00:16 to 00:34, 1067 s | **Exit 0**: `R1 to R10 passed in 741 s` | 4,455 MiB |
| `task ref:tenant-recovery-failures` | 00:34 to 00:53, 1137 s | **Exit 0**: `F1 to F4 passed in 655 s` | 4,114 MiB |

As below, the fence lets `tenant-rec-*` through, and no tenant that has moved between hubs was restored.

## 2026-12-26: after the moves between hubs came in

Commit `a2cc505`, on a bootstrap made new for it. The provisioner, the tenant chart and the fence had changed since the runs below. Lowest free disk of the machine 3,996 MiB.

| Command | When | Result |
|---|---|---|
| `task ref:tenant-recovery` | 02:26 to 02:44, 1061 s | **Exit 0**: `R1 to R10 passed in 684 s` |
| `task ref:tenant-recovery-failures` | 02:44 to 03:02, 1077 s | **Exit 0**: `F1 to F4 passed in 654 s` |

As below, the fence lets `tenant-rec-*` through, and no tenant that has moved between hubs was restored.

## 2026-12-25: with the CA of the database servers and the fence

Commit `5ed9ea3`, on the bootstrap of the same day.

| Command | When | Result |
|---|---|---|
| `task ref:tenant-recovery` | 11:04 to 11:24, 1190 s | **Exit 0**: `R1 to R10 passed in 752 s` |
| `task ref:tenant-recovery-failures` | 11:24 to 11:41, 1018 s | **Exit 0**: `F1 to F4 passed in 666 s` |

New since the runs below: every Job checks the certificate of its database server, also after F1 has rebuilt the shared server with another CA and after a switch to a new server of a premium tenant. While the piece runs, the fence lets `tenant-rec-*` through. So these runs show nothing of the fence. No tenant that has moved between hubs was restored.

## 2026-12-24

All runs on 2026-12-24, local time (CET), on one Mac. Times are single observations on 60,000 small rows. **None of them supports a recovery target.**

| Command | When | Result |
|---|---|---|
| `task ref:tenant-recovery` | 21:07 to 21:25, 18 min 22 s | **Exit 0**: `R1 to R10 passed in 706 s`, between `up.sh` (211 s) and `down.sh` |
| `task ref:tenant-recovery-failures` | 21:29 to 21:45, 16 min 25 s | **Exit 0**: `F1 to F4 passed in 628 s` |
| `down.sh`, `up.sh`, `check.sh` of a copy with four things broken | 18:19 to 18:38, on the code before the security review | All four seen (below) |
| `task tenant-recovery:check` | Same day | Exit 0: 23 tests, 23 passed |

Both `ref:` tasks had also passed twice before: between 17:45 and 18:19, on the code before the security review, and between 19:42 and 20:22, on the code with its first corrections. The figures below are those of the last runs, on the code with all of them.

Environment: macOS 27.3 arm64, Podman machine `cad`, minikube profile `cad` with Kubernetes v1.37.0, the bootstrap's Argo CD v3.6.7, CloudNativePG 1.30.2 and External Secrets v2.15.0, PostgreSQL 17.12. Added by the piece: cert-manager v1.22.0, Barman Cloud plugin v0.16.0, RustFS 1.0.6. Node v26.15.1, Git 2.54.0. At the end of the check the node container used 3.13 of 6.44 GB; free disk went from 9,211 to 7,257 MB and came back to 9,131 after `down.sh`.

## `ref:tenant-recovery`

| Id | Result | Seen |
|---|---|---|
| R1 | PASS | 30 versions of 26 files, all under a COMPLIANCE lock; `backup.info` is written twice. Deleting the version, deleting with bypass, and shortening were refused to both servers' credentials, the reader's and the store's administrator; a delete marker to the first three. A server's credential is refused outside its own folder. Control: without a lock the administrator deletes |
| R2 | PASS | Refused: a step before its time, a question that does not see the damage, a moment without offset, before the tenant existed, before the oldest base backup, or not confirmed |
| R3 | PASS | A wrong moment first: the question is false on its copy, and step 2 again removes that copy. Then the right one, 47 s: rows and checksums of every table as written before the damage |
| R4 | PASS | Neither a tenant's Pod nor a Pod with no rule on its calls reaches the copy. Controls: the copy listens, the tenant's Pod reaches the shared server. One person cannot sign twice. A trigger of the tenant that keeps an erased person stopped step 5 |
| R5 | PASS | Step 8 killed with -9 while the new database was marked `loading`: the second run dropped it and loaded again. Step 9 killed before the commit: nothing had changed. Killed after it: the next run found the name in place. The way back opened the damaged data, a last run the restored ones. One person was erased after step 5 and another after step 8: neither is behind the name that opens. The trigger, the constraint and the setting with which the tenant tried to become an administrator came back with the data and gave it nothing |
| R6 | PASS | A release's login and the tenant's role open the restored data; the damaged database is whole and refuses the tenant; `umbrella`'s credential is refused; the deleted namespace is a new one, made from Git; no copy, volume, Secret or dump is left |
| R7 | PASS | `switch` **through Argo CD**: same server and volume before and after, and it comes back from a restart. Refused while the server held a second tenant's database. A server that does not exist: CloudNativePG refused the chart's object, and no empty server was made. The erased value is in none of 9 files of the new archive (control: in 3 of the old one). The store user made for this recovery read and listed this server's folder only, was refused every write, and was gone after step 14 |
| R8 | PASS | `umbrella` has all it wrote, after the moment too |
| R9 | PASS | The people erased are not in the restored database, nor in any of 7 files sent after step 9, a base backup of the whole server among them (control: in 4 older ones) |
| R10 | Recorded | Below |

| Seconds per step | 1 | 2 | 3 | 4 | 5 | 6 | 7 | 8 | 9 | 10 | 11 | 12 | 13 | 14 |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| `copy` (last run of each step) | 1 | 10 | 48 | 1 | 3 | 1 | 64 | 5 | 6 | 1 | 1 | 77 | 1 | 29 |
| `switch` | 1 | 2 | 47 | 0 | 3 | 0 | 22 | 3 | 58 | 0 | 0 | 71 | 1 | 15 |

Steps 6, 10, 11 and 13 only write down what a person says, so their times mean nothing.

## `ref:tenant-recovery-failures`

| Id | Result | Seen |
|---|---|---|
| F1 | PASS | The shared server deleted and rebuilt from its backups in 100 s, closed to tenants until it was clean. The purged tenant and the erased person **came back with it**; the two lists removed them, the tables were rewritten, then the archive began in a new folder. Neither value is in the new archive (control: both are in the old one) |
| F2 | PASS | A second restore after the first: a row written between them is there, both damaged databases are kept, the first one longer than before |
| F3 | PASS | The server's credential puts a false `backup.info` over a good one, and a reader no longer finds that backup. The locked version is underneath; 25 files copied into a clean bucket gave a recovery equal to the data of the moment |
| F4 | PASS | An object uploaded before the first complete copy is in the second one; the daily copy alone does not have it. The first copy was removed by hand, in place of its expiry |

## The checks broken on purpose

In a scratch copy, one run in which a failed assertion is printed and the run goes on:

| Taken out | What failed |
|---|---|
| The rule on who may call the copy | R4, by the Pod with no rule of its own. The tenant's Pod was still stopped, by its own namespace's rules: that half of R4 does not test the closed place |
| Closing the damaged database | R6 |
| The rewrite of the tables (`VACUUM FULL`) | R7 and R9: the value was in the new base backup, in two files each time |

Not broken on purpose: the lock, the marks of step 9, the lists of F1.

## Found while building

- **A server moved by `switch` stopped obeying the operator.** It still named the store it had been recovered from. When step 14 removed that store, the plugin stopped the operator's work on this server: a purge waited on "Hibernation is in progress" until `down.sh` gave up after 300 s, the Pod could not mount its Secrets any more, and the phase still said "Cluster in healthy state". Now step 9 takes the reference away, step 14 refuses to go on if it is there, and R7 restarts the server.
- **A tenant file with a wrong server name cuts the server of today off.** The empty server is refused, but the network rules come first, so they selected the name that did not exist until the file was corrected. `restore.sh` checks the server before it writes the file; the chart alone cannot.
- **After a switch the tenant's credential named the old server for up to a minute**, the refresh interval of External Secrets. Step 12 now waits for it.
- The date on which the copy has to be deleted stayed on the server that had become the live one. Step 9 removes it.
- The certificate authority of the store needs `basicConstraints` and a key identifier, or Python 3.13 refuses it.

The runs before 17:45 stopped at these errors, or were pieces of the check run by hand. They are not counted above.

## Found by the security review, 2026-12-24

- **The tenant's own code could become an administrator of the shared server.** The question, the erasures, the comparison and the load ran in an administrator's session, the load with `pg_restore --role`. On a throwaway `postgres:17.12`, a check constraint that calls `set_config('role', 'none', false)` made the tenant's role a superuser during such a load. With the temporary login of `as_tenant` (`lib.sh`), the same load, a delete trigger and the comparison gave it nothing. `check.sh` now sets this trap on the copy, and it passed on the cluster (R4, R5). That the old way gives in was seen on the throwaway container only: the old code was not run against the trap on the cluster.
- **A setting of the tenant's database was turned into SQL by text tools.** A value with a line feed broke the statement in two. The values now travel as data, and the server builds the statements.

The review of the commit found three more, all corrected before the runs above:

- **An erasure between step 5 and step 7 came back.** The copy was cleaned while the tenant was still open. Step 8 now cleans it again after the suspension, and step 9 compares the list once more.
- **A `DELETE` that erases nothing passed.** A trigger that returns `NULL` keeps the row and the count is 0, which is what a second run was expected to say. The rows are now looked for after the `DELETE`, with PostgreSQL's own functions only: an operator `=` of the tenant's cannot answer in their place.
- **For a switch, a credential that reads every tenant's backups and objects lay in the tenant's namespace.** Each recovery now has a user of its own. The first version of that user still listed the names of every file in the bucket; it now lists its own folder only.

## Trials before this piece

Two trials of the same morning tested the lock, a store that forbids replacing, the plugin's clean-up, and the rename under the operator's eyes. They are trials with their own scripts, not runs of these tasks.

## Not exercised live

- Ceph RGW; any cloud service and its lock; a lock of 32 days, its end, and the store's lifecycle; the hold.
- A recovery cluster: the copy was in a closed namespace of the same cluster, whose administrators reach everything.
- `tenant-manager` with the field `databaseServer`, which it does not know; the approvals; the migrator; a release; the list for each receiver of events. In steps 6, 10, 11 and 13 the script writes down names and decisions and checks nothing behind them.
- `recovery_check` with a row a minute; the Jobs that delete copies and damaged databases on their date; the weekly rewrite and its lock on a table in use.
- The way back of a `switch`; a refused restore from step 6 to step 14 on the cluster (the rule is tested offline); a tenant that changed tier since the moment.
- Real sizes; more than one instance; SQL Server and MongoDB; volume snapshots; backups of OpenBao.
