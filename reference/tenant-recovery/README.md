# Restore of one tenant

The runnable piece of the chapter "Backup and recovery of a tenant" (ADR 0016). Two standard tenants share a PostgreSQL server, a premium one has its own. Backups go to a store under a lock that nobody can shorten. One tenant is brought back to a moment, always beside the live database: by copying its database back (`copy`), or by moving it to the recovered server (`switch`). What was seen, and what was not run, is in `RESULTS.md`. The steps for a person are in `RUNBOOK.md`.

| Command | What it does | Needs |
|---|---|---|
| `task tenant-recovery:check` | Offline: the rules of the incident file, of the moment, of `copy` or `switch`, of names and of erasures | Node |
| `task ref:tenant-recovery` | R1 to R10 | Machine `cad`, the bootstrap (`task ref:gitops-bootstrap`), 3 GB of free disk in the node; Node, Git, GnuPG, OpenSSL, `jq`, `yq` |
| `task ref:tenant-recovery-failures` | On request: a lost shared server with a purged tenant (F1), two restores of one tenant (F2), a false backup (F3), an object older than its first copy (F4) | The same |

## What is where

| Path | Holds |
|---|---|
| `restore.sh` | `restore.sh <incident> <step>`: one step of the runbook. It reads the incident file, refuses if the state is not the one it expects, and ends with a line that begins with `OK` |
| `incident.mjs` | The rules, without a cluster: order of the steps, who takes over, the moment with its offset, `copy` or `switch`, names, the SQL of the erasures |
| `restore-sh.test.mjs` | What step 9 does with the rights of the releases' logins, without a database |
| `sql/name.sql` | "The tenant's name belongs to the database marked `restored`": a target, not an exchange |
| `sql/sums.sql` | Rows and checksum of every table |
| `lib.sh` | A recovered server, the erasures, the rewrite of the tables, the store's objects for the plugin |
| `s3.py` | The store, as each of its users; it runs in a Pod |
| `up.sh`, `check.sh`, `failures.sh`, `proof.sh`, `down.sh` | The stage, the assertions, the clean-up |

The tenant chart (`reference/charts/tenant`) has two optional parts for this, both off by default: the field `databaseServer` of the tenant file, and `platform.backup`.

## What stands for something else

| Here | In an installation |
|---|---|
| RustFS in the same cluster, bucket lock of 1 day | A Ceph of its own, or the provider's storage in another account; 32 days |
| The Pod `s3`, which holds every credential and key | Each role its own; the keys with the servers and the custodian |
| The namespace `rec-copy`, closed by a network policy | The recovery cluster |
| The piece's own Git server and key, and commits by `restore.sh` | `tenant-manager`, after its approvals. **It does not know the field `databaseServer`**, and would write its file back without it |
| Tenants of this piece have one Application and no product | A tenant of `tenant-manager` has two. Steps 7, 9 and 12 wait for both (`whyNotApplied`, tested without a cluster; **no restore of such a tenant has run**). In step 12 `tenant-manager` opens it, the platform's part first and the product by a second commit; `restore.sh` would open both at once |
| Names given with `--signed`, `--owner`, `--accepted-by` | A system that knows who approved. The script writes the names down and does not verify them |
| A release's login and rights, given by hand; no list of logins in the tenant file | The tenant chart makes the login that the tenant file names, the migrator gives the rights (ADR 0014). `restore.sh` keeps both lists of the file as they are; an operator asks for the list of the restored database (`RUNBOOK.md`) |
| `recovery_check` filled by the proof | One row a minute |
| `kubectl exec` as the administrator | The elevated access of ADR 0008 |

## A tenant that has moved

`restore.sh` reads every form of the tenant file (`reference/gitops/tenants/README.md`), maps included, and changes one line of it: everything else stays byte for byte. So a tenant that arrived from another hub can be restored here, back to its acceptance and not before. It refuses with the reason, in step 2 and at every later commit, while the tenant changes its tier, moves (`move`), or is being accepted (`accepting`). `incident.test.mjs` runs over all example files; **no restore of such a tenant has run on a cluster**.

While this piece is on the cluster the fence around tenants' Applications (`reference/gitops/fence`) lets `tenant-rec-*` through: `up.sh` opens it, `down.sh` closes it, also when it stops halfway. **For the premium tenant `check.sh` shuts it again in R7a and R7**, with the values of this piece's archive in it: a tenant that changes its server goes through the fence as in an installation. The two standard tenants have a shared server of the piece's own, which the fence does not know.

## Before you copy it

- **Not built**: the hold (step 1), the comparison of objects (step 10), the list for each receiver (step 11), the release (step 12), the Jobs that delete a copy after 72 hours and a damaged database after 30 days (only the dates are written), the way back of a switch, a restore of a whole server as steps of `restore.sh`.
- Two people must not run steps of one incident at the same time: the file shows who started a step, it does not lock it.
- `sql/sums.sql` reads each table into one string: over 1 GB of text a table needs another comparison.
- The erasure list knows tables in the schema `public`, one column and one value a line. A line that comes after step 9 is the product's own work.
- The server's credential to the store lies in the tenant's namespace, because its server does. So does, for a switch, the one of the recovery: `s3.py lend` makes it for one server's folder, read only, and `take-back` removes it. The server's own credential can still list the names of every file in the bucket, not read them: before a first archive Barman asks for the bucket as a whole, which a rule on the folder refuses.
- Every product chart in use has to accept `databaseServer` before a tenant file carries it.

`up.sh` installs cert-manager and the Barman Cloud plugin if they are not there, and `down.sh` removes them only then. Both keep out of the bootstrap's own tenants, databases and repositories. If `down.sh` says `NOT PURGED`, that tenant's entries in OpenBao may stay until `task testbed:down`.
