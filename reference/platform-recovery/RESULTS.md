# Results: the comparison after a disaster (trial T2 of the platform recovery)

`t2.sh` on the minikube profile `cad`, Podman machine `cad`, on 2026-12-24. Local times. Only what was seen in these runs is recorded.

**There are two complete runs.** The first, on commit `65293e7`, is described in "The run that passed". The code was then changed after a review, and the whole script ran again on commit `50d017b`: see "The run on the changed code".

## The run that passed

Commit `65293e7`, nothing uncommitted, a profile made new for the trial.

| Step | Ended | Result |
|---|---|---|
| `task services:test:db` | 12:51 | exit 0: 49 tests of the registry and 5 of the step `end-sessions` |
| `task testbed:down`, `task controlplane:up` | 12:55 | exit 0 |
| `t2.sh` | 13:34 | **exit 0**, 12 assertions passed, 2389 s |
| `task testbed:down`, `task controlplane:up` | 13:38 | exit 0 |
| `reference/control-plane/check.sh` on the same commit | 14:15 | **exit 0**, `All 16 control-plane assertions passed.`, 2252 s |

Eleven tenants with a product, two people who sign, and a watcher: 846 looks, with two seconds between one and the next, none of which failed to read the cluster. No closed tenant opened and no purged one returned, as far as the watcher and the checks saw.

**What the watcher saw.** Of a closed tenant, whether its role *may* log in (`rolcanlogin`) and whether a Pod of its product runs; of a purged one, whether its namespace is there. It did not log in. Real logins, with the role's own password, were tried only at single moments, when a tenant had just been closed.

**From when.** A tenant was watched from the moment it was known to be closed, not before:

| Tenant | Watched as closed |
|---|---|
| `t2-held` | From before the backup |
| `t2-susp` | From its suspension in R1; not between its resume at the end of R1 and its suspension in R2 |
| `t2-urgent` | From its closing by hand in R1 |
| `t2-dropped`, `t2-wiped` | From the end of the first sync of R1, once their login had ended. Not during their purge, nor from the restore of the registry to that sync: a role keeps its login during a purge. `t2-dropped` until J1 |
| `t2-limited`, `t2-past` | From the end of the first sync of R2. Not from their request to that sync, when they were still open. `t2-past` until J2 |
| `t2-f1` | From its suspension in R3 |

| Case | What was seen (single observations) |
|---|---|
| R1, the hub lost, the registry older than Git | The suspension, the purges, the onboarding, the used id and the urgent closing were kept. The live tenant was not restarted |
| R1, signatures | The list signed before an urgent closing was refused, and so was the old list after a kill between the rows and the files. The second run gave the same verdicts, held purges, dates and old keys |
| R1, a late push of the old service | Not written over: the run stopped, and the next comparison closed what the push had opened |
| R2, Git lost, the hub alive | With the sync off nothing was applied for 120 s, also not by the service. The older host opened nobody |
| R3, a suspension that only the cluster knew | Closed, and never opened |
| R4, a Git generator that fails | 9 Applications after 180 s without the Git host: none was deleted |
| J1, J2 | A confirmed purge ended `deleted`, both when its database was gone before the disaster and when Argo CD had nothing to sync |
| J3, J4, J5 | An empty database did not pass for the data. A tenant without its data did not open, by resume or by name. A missing `Database` object counted as gone until it was back |

Highest memory of the Argo CD application controller: 1123 MiB, with a limit of 2 GiB.

## The run on the changed code

Commit `50d017b`, nothing uncommitted, a profile made new for the trial, on 2026-12-24.

| Step | Ended | Result |
|---|---|---|
| `task testbed:down`, `task controlplane:up` | 18:54 | exit 0 |
| `t2.sh` | 19:38 | **exit 0**, 15 assertions passed, 2679 s |

Twelve tenants with a product, and 953 looks of the watcher, none of which failed to read the cluster. All the cases of the table above passed again, with 10 Applications in R4, and the three new ones with them:

| Case | What was seen (single observations) |
|---|---|
| M1, in R3 | `t2-late`, purged after every copy was made, came back closed and marked as without its data; its resume was refused |
| M2, in R3 | A suspension applied before the backup was called applied only when it was seen applied again |
| M3, in R1 | The service started in normal mode on the older registry wrote no file and no row, and gave no last known list |

The first list of this run also marked `t2-held` as not known, because the cluster's `Database` object was missing: it counted as gone until the object was back, as in J5.

## The runs before it

| Run | Commit | Result |
|---|---|---|
| 1 | `313a430` | Stopped after 273 s, exit 1. The Argo CD application controller was OOMKilled at its limit of 1 GiB while the tenants synced for the first time. The limit is now 2 GiB |
| 2 | `e5f8685` | Stopped after 1635 s, exit 1, 5 assertions passed. The script waited for an operation of Argo CD that never comes: over living objects that are as Git says, a new Application is `Synced` with no operation |
| 3 | `ea76902` | Stopped before the trial: 3 database tests failed, because the schema was applied, with its locks, at every start |

**What run 2 showed about the service.** The first sync after a recovery made a new, empty database for a tenant whose purge had already dropped it, and a purge confirmed for such a tenant would never have started. The service now marks the data as gone (`reference/control-plane/README.md`, "Data gone") and takes an Application without an operation as settled. J1 to J5 are the cases for it.

## Changed after the run

A review by reading, on 2026-12-24, found three faults that the first run had not met. They are corrected, each with a test that failed before, and the corrections and the new cases then ran on the cluster ("The run on the changed code"). The tests of the service ran on the same day: 681 without a database, and `task services:test:db` twice, 63 tests of the registry and 5 of the step `end-sessions` on PostgreSQL 17.12.

| Fault | Now | Case added to `t2.sh` |
|---|---|---|
| A tenant purged after every copy was made, and absent from its living cluster, was closed without a word on its data: one ordinary resume opened it, empty | Marked as without its data, on the list too; its resume gives `409` | M1, in R3 |
| A suspension seen applied before the backup still counted when the tenant had been resumed since: the API said `applied` of an open tenant, and a purge could have started on it | `asked` again, until it is seen applied | M2, in R3 |
| A service started in normal mode on the restored registry wrote the older rows over the newer files | It writes nothing and says why; the comparison refuses to run beside it | M3, in R1 |

Also changed, and part of every case: the cluster is read by `read-cluster.sh`; the last known list is given only while the head of the repository is the one that the registry recorded; the list names who may sign.

**What had to run again**: `t2.sh` as a whole, which it did, and `reference/control-plane/check.sh`, whose result is in `reference/control-plane/RESULTS.md`: the service now writes only on a head that its registry recorded. The case to watch is A8, which the script changes: a commit made outside the service with its key is repaired only after two people have confirmed the head.

**The model of the rules** (`model/`, `task platform-recovery:model`): one tenant, every order of events. With the rule for M1, on 2026-12-24: 3,807,065 states with an id used at most twice, 14,959,400 with three; every search ended, and only what no surviving copy knows is left. Of 37 faults put into the rules 27 were found; without the rule for M1 a purged tenant can be opened after 23 steps. The larger runs: `node run.mjs final 3 --short` and `node --max-old-space-size=14000 run.mjs final-faults`, in that folder.

**The registry is restored whole, as `t2.sh` does** (`pg_dump --clean`, the service stopped). After any other repair by hand, delete the row before the service starts, `DELETE FROM repository_head;`: rows replaced in place are not noticed otherwise.

## Not exercised

- A lost cluster, whose tenants are all marked as without their data, and the restore itself.
- A premium tenant.
- OpenBao brought back to a moment: the old keys were seen on the list, not in OpenBao.
- A second cluster, a real Git host, and a sync stopped halfway.
- The old hub as a second one: it was the same service, stopped, and its late push was made with its key and its credential.
- The control of J1, with the chart and the observer from before the fixes.
