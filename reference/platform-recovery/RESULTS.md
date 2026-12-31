# Results: recovery of the platform

Everything here ran on the Podman machine `cad`, minikube profile `cad`, on one Mac. Local times. Only what was seen is recorded. **No time in this file supports a recovery target**: there were three small tenants, one node, and the images were on the machine already.

The trial T2, the comparison with living tenants in four disasters, has its own part below ("Trial T2").

## 2026-12-30: with a list of logins

`task ref:platform-recovery`, commit `4a62be9`, 19:17 to 20:09 local time: **exit 0**, 3,120 s; P1 to P3 in 2,353 s. Lowest free disk 3,966 MiB. `ref:platform-recovery-failures` and T2 were not run again.

- **L13, for the first time:** a list of logins and an owner that had left came back with the rebuild. The login had a new password that opened, the old one did not, and `owner` was not in the list again. One tenant with one login.

## 2026-12-27: with OpenBao over TLS, and what a move leaves in it

Local times, each on a profile made new for it.

| What | Commit | Time | Result | Lowest free disk |
|---|---|---|---|---|
| `task ref:platform-recovery` | `168b4e4` | 12:21 to 13:41 | **Failed**: hung in step 15, and was ended by hand after 31 minutes | 4,688 MiB |
| The same | `2eadf28` | 13:50 to 14:39 | **Exit 0**, 2,923 s; P1 to P3, P2f and T3 in 2,164 s | 4,644 MiB |
| `task ref:platform-recovery-failures` | `2eadf28` | 14:39 to 15:19 | **Exit 0**, 2,394 s; F1 to F3 in 1,654 s | 4,974 MiB |
| `t2.sh` (trial T2) | `2eadf28` | 15:23 to 15:42 | **Failed** at F2: the script took a new head line of the list for a tenant's. The list was right | 5,641 MiB |
| The same | `bf13959` | 15:47 to 16:35 | **Exit 0**, 2,889 s, 16 assertions; the watcher looked 1,011 times, and each time it could read the cluster | 5,271 MiB |

- **The certificate of OpenBao comes back without an issuer:** step 9 made it before the start, by the CA in the envelope. The second listener for a new root token has TLS too, and was gone afterwards.
- **P2f, for the first time:** step 9 opened the OpenBao of a hub that one tenant had left and to which another one was moving. The pair of a move whose tenant nobody knows was refused. **The rows of the two tenants were written by hand:** the proof has no second hub.
- **K1, for the first time:** a key in OpenBao whose tenant nobody knows is on the list, and no other; the comparison deleted nothing.
- **K2, for the first time:** names that nobody read are said to be unread, and the list shows no empty answer.

**What hung.** The look at a new archive asks `pg_restore --list` over `kubectl exec`. That program reads only the beginning of the dump. With more than 64 KiB left unread `kubectl exec` never came back: 8 of 8 tries, and 0 of 8 when the rest was read. The dump of OpenBao had passed that size, 72,628 bytes. **So the daily archive of any larger OpenBao or registry would have hung.** Since `2eadf28` the rest is read.

## 2026-12-27: with two Applications for each tenant

Commit `a08799e`, local times, each on a profile made new for it, nobody helped.

| What | Time | Result | Lowest free disk |
|---|---|---|---|
| `task ref:platform-recovery` | 02:09 to 02:56 | **Exit 0**, 2,807 s; P1 to P3 and T3 in 2,052 s | 5,239 MiB |
| `task ref:platform-recovery-failures` | 02:56 to 03:36 | **Exit 0**, 2,426 s; F1 to F3 in 1,687 s | 5,403 MiB |
| `t2.sh` (trial T2) | 03:40 to 04:31 | **Exit 0**, 3,079 s, 15 assertions; the watcher looked 1,130 times, and each time it could read the cluster | 5,713 MiB |

As in the runs below, no tenant of a move was in them.

## 2026-12-25: with one Application for each tenant, on one commit

Commit `edcf920`, on 2026-12-25, after the moves between hubs came into the service and the scripts. Each on a profile made new for it, one after the other, nobody helped. The parts below describe earlier runs of the same assertions, and what they found.

| What | Time | Result | Lowest free disk |
|---|---|---|---|
| `task ref:platform-recovery` | 21:46 to 22:27 | **Exit 0**, 2,510 s; P1 to P3 and T3 in 1,743 s | 5,259 MiB |
| `task ref:platform-recovery-failures` | 22:27 to 23:06 | **Exit 0**, 2,298 s; F1 to F3 in 1,545 s | 5,433 MiB |
| `t2.sh` (trial T2) | 23:10 to 23:52 | **Exit 0**, 2,555 s, 15 assertions; the watcher looked 920 times, and each time it could read the cluster | 5,811 MiB |

**No tenant of a move was in them.** What the comparison does with the records of a move, the order `never-here`, a file `FOR THE OTHER HUB` and `--move-records store` are shown by the service's tests and by scripts' tests with stand-ins, not on a cluster.

## The proof: P1 to P3 and T3

`task ref:platform-recovery`, commit `5e87465`, nothing uncommitted, a profile made new for it, on 2026-12-25: **exit 0**, from 09:11 to 09:53. The proof itself took 1756 s; the rest is the bootstrap and the first backups. Lowest free disk of the machine 7305 MB. Log: `.work/platform-recovery/build/38-full.log`, on this Mac only.

| Assertion | What was seen |
|---|---|
| P1a, P1b | Three tenants with rows of their own, and a fourth, `gone-pr`, purged after the first archive. After the moment that the rebuild comes back to, `pr-initech` was suspended (so the registry of that moment does not know it, and Git does) `pr-acme` got a new password, and a database that no tenant has was made on the shared server |
| P1c | The archiver's credential could add an archive, not read or remove one. Under a name that was there the store refused a write that asked for a free name, and **took one that did not ask**, as a second version; the first version stays and is the one that a rebuild reads. Eight orders given at the same moment were all in the incident file. Refused, with nothing of the envelopes left open: see "Archives that were refused" |
| T3 | The profile was deleted. The store, a container outside it, answered with the same objects as before |
| P2a | The newest file in the archive was false and was refused; a person named the right one, with a reason |
| P2b | A new cluster, four repositories from the bundles with the head from before the loss, a test push refused, Argo CD with nothing to sync |
| P2c | **The registry and OpenBao came back to one moment from backups made by the Barman Cloud plugin over S3, each into a CloudNativePG `Cluster`.** Before that: a gap larger than accepted was refused, one person with two failures was refused, and the step was killed after the first database. Nobody could begin before a person had called that try dead. An order given while the next try ran was kept, and that try was refused at its end; the one after it ended |
| P2d | A copy of OpenBao with half of its rows from an older backup **opened without an error** and was refused by what the checks read; OpenBao was stopped. The whole copy passed beside the older archive too, which still had the key of `gone-pr`: the registry says that this tenant is deleted. For that case the test put the older archive's list and Transit table in place. Old tokens and the root token were revoked, the second listener was gone. A try that found another try's mark on OpenBao left it running; one that was called dead and had no successor stopped it and closed its envelopes |
| P2e | Exactly the expected list. Refused on a head that moved after the signature, and with the signatures of another list; then written |
| Step 14 | It stopped before the first sync and named the database that no tenant has. A named person ordered its removal, and it was gone |
| P3a | After the first sync every tenant was closed. Two were opened, each after its restore was recorded and by somebody else than who recorded it |
| P3b | Rows and checksums as before the loss. The products' credentials open their databases, the two passwords from before the loss do not. `pr-initech`, suspended in Git only, stayed closed |
| P3c | A tenant suspended and resumed on the rebuilt platform; every commit of `tenants.git` is signed by the key that came back with OpenBao |
| P3d | Step 15 was killed when the registry had its plugin and no base backup; the second try made all three. The servers archive into new folders and the old ones are whole; nothing of the envelopes was open at the end; the 19 assertions of the bootstrap hold on the rebuilt platform |

Time of each step in that run, for the order of size only:

| Step, last try | Seconds | Step, last try | Seconds |
|---|---|---|---|
| 2, the archive | 1 | 10, the charts | 3 |
| 4, a new cluster and its images | 112 | 11, the comparison | 3 |
| 6, the repositories | 10 | 12, the list written | 4 |
| 7, operators and Argo CD | 49 | 14, the first sync | 25 |
| 8, registry and OpenBao | 2 | 15, backups again and a new archive | 449 |
| 9, OpenBao read whole, the service in recovery mode | 49 | | |

**Steps 8 and 14 are short here because an earlier, refused try had already brought the servers back.** Without such a try step 14 took 69 s, and step 8, after one that was killed at its first server, 114 s (`23b5230`).

Most of step 15 is the restart of the servers with the plugin's sidecar, one after the other; the log gives the step's total only. When the same was done on the stage of the run on `23b5230`, the base backup of `openbao-db` ended 210 s after the registry's, and that of `shared` 26 s after `openbao-db`'s: a server with open sessions waits for them, about three minutes, and one without does not.

### Archives that were refused

Each with an honest archive as the control, which opened.

| Case | Refused because |
|---|---|
| Yesterday's archive, truly signed, under a newer name | It is signed under its old name |
| One signed by the true key, dated after the loss; one dated tomorrow | Later than the loss; later than now, also when a person names it |
| An honest one, older than the accepted gap | "Are newer ones hidden?" A person took it by name, with a reason |
| Another archive in a second step 2 | The incident file holds the name and the SHA-256 of the first |
| One byte changed; one signed by another key | No good signature by the key on paper |
| With the start of an intrusion in step 1: an archive from after it, a moment after it, the tenants' data at a moment after it, and step 9 | From the time of the intruder; and a new, empty OpenBao is not built. The archive and the moment from before the intrusion were accepted |

## What two reviews by reading found

They found faults that the first runs had not met. Each correction has an offline test; the third column says what the runs above showed of it.

| Fault | Now | On the cluster |
|---|---|---|
| A step wrote back the incident file of its start: an order given meanwhile was lost after its `OK` | Each change is a new numbered object, written only if the number is free. A step ends on the file as it is then, and is refused if what it read has changed. One step runs at a time | Seen |
| A tenant purged between the archive and the loss made a whole copy of OpenBao refused | The registry of the same moment says which keys are missing rightly | Seen |
| A purged tenant whose key is still in OpenBao passed without a word | Refused: a purge empties OpenBao before the registry says deleted. Keys that an earlier recovery left pass by name (`leftover`) | Refused in the torn copy. `leftover` not exercised |
| A try that was called dead could stop the OpenBao of the one that had gone on | OpenBao carries the mark of the try that has it, and that mark decides | Seen, with a mark written by the test in place of a second person |
| A failed upload or a dump cut short could still give an archive's name | Every part is read whole, and the stored archive is read back | The good case only |
| A second try of step 15 passed over a server without a base backup | The completed backup decides | Seen |
| Key folders of OpenBao that another profile needs could be deleted | A folder names its profile and cluster | One profile only |
| A database that no tenant has was not noticed before the first sync | Step 14 stops and names it, also a premium tenant's old copy | Seen, not for a premium tenant |
| The comparison of living Secrets passed when it had read nothing | Each read is checked, and the number compared is printed | F2b |
| The opened envelopes stayed on the computer | They go at the end of step 15, at a refused step 2, when a try was called dead, and with `close` | Seen, except `close` |
| A step taken over on another computer left the store's old secret in the cluster | It is written again while the server is not healthy | Not exercised: one computer |

## What goes wrong when the order is left

`task ref:platform-recovery-failures`, commit `5e87465`, nothing uncommitted, a profile made new for it, on 2026-12-25: **exit 0**, from 09:54 to 10:33. F1 to F3 took 1615 s. Lowest free disk 7408 MB. Log: `.work/platform-recovery/build/39-failures.log`, on this Mac only.

| Assertion | What was seen (one observation each) |
|---|---|
| F1a | The registry came back older than Git and nobody compared. The service refused the head that its registry had not recorded: for 330 s nothing was written and the suspended tenant stayed closed |
| F1b | Two people confirmed that head without a comparison, and **the closed tenant was opened**. This is what step 11 is for |
| F2a | OpenBao came back older and a living cluster read it at once: **the tenant's Secret went back to the old password, and External Secrets reported no error** |
| F2b | In the order of step 14 the newer value was found and written back. External Secrets, reading OpenBao again, left it alone for 150 s |
| F3a | A commit by the stolen key was refused by Argo CD (`signed with unallowed key`) and opened nobody. Until the seal the service wrote nothing either, a suspension included |
| F3b | After a seal by the new key, confirmed by two people, the waiting suspension was written and applied |

F3 replaces one key in a living OpenBao. It is not the new, empty OpenBao that a theft asks for.

## What the runs found

Faults of this piece, corrected before the runs above:

| Seen | Now |
|---|---|
| **No packet passes between two Podman networks on this machine.** The first backup waited for the store without an error | The store joins the profile's network when the cluster needs it. It survived the deletion of the profile in that state, and leaves that network afterwards |
| The store takes the same name a second time, as a new version, unless the client asks that the name be free | The reader takes the first version of a name. The lock keeps it |
| Step 9 refused a good copy: it counted a row of OpenBao's own, `/core/versions/2.7.3`, as a secret's version | Only rows below `/logical/` are counted |
| Step 9 said that the torn OpenBao was stopped while its Pod was still ending | It says so when the Pod is gone |
| The end of a server that still has open sessions takes up to three minutes; the script of F1 waited two | It waits seven |
| Naming a moment also took away the record that somebody had failed the step, so the same person could go on (from the correction below) | A failed try stays on record |
| Whoever took step 15 over at once asked a server for a row while it restarted for its sidecar, and failed | The server is waited for first |
| The second look at who has OpenBao, meant for a new cluster, would also have taken it from another try | It takes only an OpenBao that nobody has; each act looks at the mark |
| The wait for the last log file waited for an empty one, when PostgreSQL had switched by itself a moment before. One whole run stopped on it | It waits for the file that holds the last record |
| An older archive, truly signed, passed under a newer name; the start of an intrusion held for the archive only; a date or a number that cannot be read let everything pass (found by review) | The rules in `rebuild.mjs`, each with a test beside an accepted value, and the live cases above |

## The runs before

| Task | Commit | Result |
|---|---|---|
| `ref:platform-recovery` | `23b5230` | exit 0, 02:43 to 03:22 on 2026-12-25: the first whole run, before the reviews |
| `ref:platform-recovery-failures` | `f11c402` | exit 0, 04:01 to 04:42 on 2026-12-25 |
| `ref:platform-recovery` | `ea050eb` | Stopped after 30 minutes, exit 1, in P2d: the test wanted what the rule does not say, and it showed the second look described above |
| `ref:gitops-bootstrap`, OpenBao opened by shares | `78177a1` | exit 0, 19 assertions, 08:18 to 08:25 on 2026-12-25. The commits after it change nothing of the bootstrap |

## Not exercised

- **After an intrusion**: a new, empty OpenBao with every secret replaced is not built, so step 9 is refused. Step 14 with a choice for the tenants' data was tried as a rule, not on a cluster; every rebuild here took the newest.
- Any cloud: the cluster's identity (step 5), a provider's secret store, a store at a provider.
- Step 3, the old hub shut out, and step 13, Keycloak.
- A key left by an earlier recovery (`leftover`); a try called dead on another computer: everything ran on one.
- A second cluster, and a rebuild with a stamp that lives through all steps. F2 shows the order for its secrets only.
- An image key replaced while a Pod runs.
- Premium tenants, moves, Rancher, RKE2, Ceph, a real Git host, DNS, real sizes.
- OpenBao opened by shares, in a rebuild: the bootstrap ran so, the rebuild with the static key. Several Pods of OpenBao.
- The envelopes and the people: files in one folder, one person on both sides. The lock of the store was one day.
- The archive was made from the living servers, not from servers recovered from the newest backup.

## Trial T2: the comparison after a disaster

`t2.sh` on the minikube profile `cad`, Podman machine `cad`, on 2026-12-24. Local times. Only what was seen in these runs is recorded.

**There are four complete runs.** The latest is on commit `edcf920` (first part of this file). The one before is on commit `16f1508`, on 2026-12-25, on a profile made new for it: **exit 0**, 15 assertions passed, 2588 s, with 902 looks of the watcher, none of which failed to read the cluster. OpenBao was then already on PostgreSQL, and the tenants had one common role in it. Its log: `.work/platform-recovery/rerun/t2.log`, on this Mac only. The first, on commit `65293e7`, is described in "The run that passed". The code was then changed after a review, and the whole script ran again on commit `50d017b`: see "The run on the changed code".

### The run that passed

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

### The run on the changed code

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

### The runs before it

| Run | Commit | Result |
|---|---|---|
| 1 | `313a430` | Stopped after 273 s, exit 1. The Argo CD application controller was OOMKilled at its limit of 1 GiB while the tenants synced for the first time. The limit is now 2 GiB |
| 2 | `e5f8685` | Stopped after 1635 s, exit 1, 5 assertions passed. The script waited for an operation of Argo CD that never comes: over living objects that are as Git says, a new Application is `Synced` with no operation |
| 3 | `ea76902` | Stopped before the trial: 3 database tests failed, because the schema was applied, with its locks, at every start |

**What run 2 showed about the service.** The first sync after a recovery made a new, empty database for a tenant whose purge had already dropped it, and a purge confirmed for such a tenant would never have started. The service now marks the data as gone (`reference/control-plane/README.md`, "Data gone") and takes an Application without an operation as settled. J1 to J5 are the cases for it.

### Changed after the run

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

### Not exercised

- A lost cluster, whose tenants are all marked as without their data, and the restore itself.
- A premium tenant.
- OpenBao brought back to a moment: the old keys were seen on the list, not in OpenBao.
- A second cluster, a real Git host, and a sync stopped halfway.
- The old hub as a second one: it was the same service, stopped, and its late push was made with its key and its credential.
- The control of J1, with the chart and the observer from before the fixes.
