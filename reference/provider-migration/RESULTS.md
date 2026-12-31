# Provider migration: what ran

2026-12-25, on a Mac. **No tenant has moved between two clusters.** Three kinds of runs: the Jobs of a move with real
databases and OpenBao in containers; two real services with stand-ins for the Jobs; and one half of a move at a time on
the real hub `cad`, with the other hub as a service without a cluster.

## 2026-12-31: all four in the whole `task e2e`

Commit `6857e58`, nobody helped (`reference/RESULTS-e2e.md`): `-records` 16 cases, `-jobs` 15 cases, `-source` 18 cases in 2,248 s, `-target` 13 cases in 2,061 s. All passed.

## 2026-12-30: with a list of logins

Local times, nobody helped. The other hub is a service without a cluster, as before. The product works as the owner; the releases in the lists are numbers that no build has.

| Task | Commit | Time | Result | Lowest free disk |
|---|---|---|---|---|
| `task ref:provider-migration-source` | `4a62be9` | 18:08 to 18:39 | **Exit 201**, 1,846 s, at the departure | 3,911 MiB |
| `task ref:provider-migration-target` | `4a62be9` | 18:39 to 19:17 | **Passed**, 2,269 s, 13 cases | 4,294 MiB |
| `task ref:provider-migration-source` | `36f8552` | 21:40 to 22:20 | **Passed**, 2,395 s, 18 cases in 2,161 s | 4,248 MiB |

- **L12, at the source, for the first time:** a list was applied while the product ran. In a stop the Job ended the session of a release's login, and the login was off. At a return the logins of the old copy went with it, and only then the key pair was made.
- **L12, at the target, for the first time:** the login of the release was made closed while the tenant arrived, and signed in 102 s and 112 s after the acceptance was asked for. The login of an old copy, which the arrival did not name, was gone with its objects.
- **The first run** stopped on a mistake of the proof: the variable `RELEASE` was used for two things.

`-jobs` and `-records` were not run again that day.

## 2026-12-27: with OpenBao over TLS, and a move that lasts too long

Local times, nobody helped. The two halves each on a profile made new for them; the other hub is a service without a cluster.

| Task | Commit | Time | Result | Lowest free disk |
|---|---|---|---|---|
| `task ref:provider-migration-jobs` | `0473937` | 07:30 to 07:37 | **Passed**, 394 s, 15 cases | 4,837 MiB |
| `task ref:provider-migration-source` | `168b4e4` | 11:04 to 11:44 | **Passed**, 2,409 s, 15 cases in 2,159 s | 5,624 MiB |
| `task ref:provider-migration-target` | `168b4e4` | 11:44 to 12:21 | **Passed**, 2,204 s, 13 cases in 1,941 s | 5,592 MiB |

- **Every Job of a move checked OpenBao's certificate and name**, in the containers and at each half on `cad`.
- **L1, for the first time:** a move under way for longer than the limit, one minute here, gave one event and one alert. They count from the signature of `arrival`, and after a restart of the service there was still one. The arrival went on.
- **Beside D5, for the first time:** the key that a refused arrival leaves is in the list of names that a comparison reads, and its pair is not. The list came through the role `platform-key-names`.

`task ref:provider-migration-records` was not run again: nothing in it asks OpenBao.

## 2026-12-27: with two Applications for each tenant

Commit `a08799e`, local times, nobody helped. Each half on a profile made new for it; the other hub as before, a service without a cluster; at the target it also has real files, a PostgreSQL and an OpenBao.

| Task | Time | Result | Lowest free disk |
|---|---|---|---|
| `task ref:provider-migration-source` | 00:53 to 01:31 | **Passed**, 2,279 s, 15 cases in 2,037 s | 6,048 MiB |
| `task ref:provider-migration-target` | 01:31 to 02:09 | **Passed**, 2,264 s, 12 cases in 2,004 s | 5,990 MiB |
| `task ref:provider-migration-records` | 04:32 to 04:38 | **Passed**, 369 s | 5,688 MiB |
| `task ref:provider-migration-jobs` | 04:38 to 04:44 | **Passed**, 378 s | 5,473 MiB |

- **At the source**, with a Pod of the tenant left, the Job of the stop waits, names the Pod and ends without a second try; the login was not touched (S1). The wait was set to 120 s here, not the default.
- **At the target** the product starts only after the acceptance (A1, A4, A5).
- The tenants beside the move wrote 8,252 and 7,235 times: none refused, none lost (P5).

## On the cluster `cad`, one hub at a time

A run that failed, or in which somebody helped, is no pass.

| Task | Commit | Result | What it found |
|---|---|---|---|
| `task ref:provider-migration-source` | `74299b0` | **Failed**, exit 201, 764 s, at the third case (M3) | A fault of the script: it took the last line feed of a signed record away, and the service refused the record. Corrected in `464e93f` |
| The same cases one after another by hand, on the cluster of that run | not one commit | No result that counts | The script did not wait for the last wave of a stop; it prepared a return with a build that the tenant no longer ran |
| `task ref:provider-migration-source` | `dc4c171` | **Failed**, exit 201, 2,363 s, at P5; **helped by hand twice** before | Two faults that would have held up a real move, below; and one of the script, which counted the finished Pod of a migration |
| `task services:test:db` | `dc4c171` | Passed, 40 s | The two new queries for an id without a row, for the first time on a PostgreSQL |
| `task services:test:db` | `20c5d87` | Passed, 35 s | With the settings of the session, below |
| `task ref:provider-migration-source` | `20c5d87` | **Passed**, 1,871 s with the new profile, 14 cases in 1,608 s; nobody helped | Both corrections below, on the cluster: the Job's Pod was deleted twice with `--force --grace-period=0` |
| `task ref:provider-migration-target` | begun on `57e7d3e` | **Failed**, exit 201, 1,022 s, after five cases (M1, M4, D5, A1, A2) | A fault of the script: two files of one name |
| `task ref:provider-migration-target` | `97f0ae2` | **Passed**, 1,197 s with the new profile, 10 cases in 927 s; nobody helped | Nothing. Step 8's question about a first backup found the end of the load and the server, and no backup, for there is no store for one |
| `task ref:provider-migration-target`, with a return that is accepted (A6) and the end of the other side (P9) | `51adcdc` | **Failed**, exit 201, 1,876 s, in P9 | A6 passed. A fault of the script: it asked OpenBao to open 1,001 fields in one request, and OpenBao takes about a thousand strings |
| `task services:test:db` | `edcf920` | Passed, 25 s | |
| **`task ref:provider-migration-source`** | `edcf920` | **Passed**, 1,846 s, 14 cases; nobody helped | |
| **`task ref:provider-migration-target`** | `edcf920` | **Passed**, 2,022 s, 12 cases; nobody helped | |

The last three are commit `edcf920`, and `task verify` ended with exit 0 on it. In P9 the source was a service, a record store,
a PostgreSQL and an OpenBao in containers, **not a cluster**. Its server has the same host name as the one at `cad`, so a host
left behind would not show by its name; its password, CA, keys and the address of its service would.

1. **A Job that was killed with its Pod held the move up.** Its session stayed at the server, and the lock of the move with it, because PostgreSQL asks a silent client only after two hours. The tenant was stopped all that time, and the next Pod waited without a word. Now each session of a move asks the server to look after 15 s of silence, and the server gives a dead one up after about 30 s (`6841055`). The next Job does not end the holder of the lock itself: it cannot tell a dead Job from one that still works.
2. **A tenant that came back never got its key pair.** Its file `prepared` does not name the namespace, which `Prune=false` keeps. Argo CD showed the Application OutOfSync for ever, and `tenant-manager` waited for Synced, as it should. Now the chart marks the namespace `IgnoreExtraneous`, and the fence takes that one annotation, on a namespace only (`534b543`).

**Run again since the change for two Applications:** see the two dated parts at the top; both scripts changed after the runs above. New in the first half: the wait of `out` for the Pods (S1, S4) and a stop that is called off twice (S2); in the second: the order at the acceptance (A5). The helpers with one and with two Applications have offline tests only (`scripts.test.mjs`).

## On containers of the machine `cad`

Both tasks passed on commit `2fe9732`, and again on `64b0685` after a change of form only. K2 to K4 passed once more on `7572f9a`, with one more kill in the acceptance. The last runs are on `da3f684`, which differs from `edcf920`, the commit of the cluster runs, only in texts, `CODEOWNERS` and stage A's own test. Lowest free disk 5,532 MiB.

| Task | Last result | Time |
|---|---|---|
| `task ref:provider-migration-jobs` (K2 to K4) | 15 cases passed, exit 0, `da3f684` | 374 s |
| `task ref:provider-migration-records` (stage A, K5) | 15 cases passed, exit 0, `da3f684` | 378 s |

`task services:test:db` passed on `2fe9732`, with 35 tests of the provisioner on PostgreSQL 17.

**Case R of stage A was stale between `64b0685` and `60b9d02`**: it expected that one tenant in doubt stops the whole hub (`503`). The service
closes that tenant only (`409`, with the way out), and the test now also shows that another tenant is suspended and resumed as always. A **new** id is still
refused with `503` while a row is behind its records: ids may be missing that show nowhere. When R failed it also made the case of the list of ids fail; now it cleans up.

**K2 to K4.** The provisioner's image from its own Dockerfile, `pg_dump` 17.12, two PostgreSQL with TLS and different defaults, two
OpenBao 2.7.3 with the policies of the bootstrap. A tenant with 200,000 rows, 1,001 encrypted fields, a large object of 1.5 MB, `dblink`,
and code of its own that tries to become an administrator.

| Seen | |
|---|---|
| OAEP with SHA-256 | OpenBao opens what is sealed for the public half; the private half is not exported |
| The right of a move | Works for its own tenant's key; 15 other requests get 403, among them the key and the entry of `tenant-acme-move`, policies, roles, an exportable key, an entry that is not there |
| The password | Killed before and after it is stored, after it is set, and before and after the entry goes: one known password always opens. Called off while `out` runs: the old one opens at the end. A late `out` makes nothing |
| A session or a Pod that stays | No result; for the session after 3 minutes |
| A wrong certificate or name | Refused, and "the database is absent" is believed only from the right server |
| Only what is signed | A changed byte in each file, the files of an older stop, a rehearsal as a stop and the reverse: refused, and nothing in the database changed |
| The load | Killed: no table is left. Its lock lost: the Job fails. The tenant's code got no right, and a neighbour's rows stayed |
| The lists | One changed character, a sequence, one byte of the large object, an encrypted value and a field under the source's key are found; another physical order is no difference |
| The acceptance | Refused with a row missing. Killed before and after the key pair goes it stays closed, and the next Job ends it. A late `in` whose lock session was ended empties nothing, with a product that has written since |
| Logs | Only the tenant's role worked in its database at the target. The audit log names role, account and key of each use; no field, password, token or erased person is in it or in the Jobs' logs |

**Stage A.** Two real `tenant-manager`, two PostgreSQL, two record stores over HTTP with their hook, real signatures. The twelve steps
of `move.sh`, every way out of them, the kills at each write to the store, a lost target with and without `taken`, a registry put back to before the
move, and the comparison of ADR 0017 that calls the tenant `DEPARTED`. One script played every person.

**What the containers found**, and no test before had seen:

1. OpenBao refused to make the key pair (403): the program also sent `exportable: false`, and the policy allows the type only. Every move would have stopped at its first Job. The program now sends the type and still checks the pair.
2. An empty database with `dblink` counted as not empty, so nothing could be loaded: the composite type of an extension has a row in `pg_class` that does not belong to it.

The other corrections were of the proofs themselves: the stand-in for the token review did not name the audience, and some expected texts were wrong.

**Run again on 2026-12-27** (at the top): K2 to K4 now begin the case `password` with a Pod that is left, exit code 12 and the password as it was.

**Not shown there:** accounts and rights of a real cluster, the fence, Argo CD, the operator; TLS to OpenBao (X10); a real product; real sizes.

## Without a machine

| What | Result |
|---|---|
| Model, all rules | See `model/RESULTS.md` |
| Record store and its hook (`task provider-migration:check`) | Every case of `store/store.test.mjs`, with a real Git |
| Service (`task services:test`) | Two services on two stores, signatures by a real GnuPG; one test with two Git repositories and their hook |
| Sequences of `model/faults.log` against the service | Each stops at the step where the service keeps the rule. Those of the one login's password are the Job's, and are not played |
| Random orders | `MoveOrdersTests.cs`: 12 seeds, three hubs that all know each other, restores of a registry with the whole comparison |
| Sources of different ages after a disaster | `MoveWitnessTests.cs`: twelve moves, the disaster at every moment of each, with the other hub's store as it is then; every earlier moment of registry, Git, record store and last known list against each other, or lost; the cluster of then or lost; an opening by name, and a suspension given before the comparison: 381,956 combinations. None opened a tenant that the newest source knew to be at the other hub, none led to a refusal that deletes an accepted copy, and none gave a purge that nobody had ordered. No list stopped, no order to close was lost, and nothing was deleted for a tenant in doubt. After each signed list the service writes for every tenant that is not in doubt, and a second comparison changes nothing. Nobody could accept an arrival that a source saw refused, and no list began a removal. Each doubt ended with the records that the other hub had at that moment, or with two people after that hub had turned away, or taken, what might still be on its way. It knows only what a source holds: what happened after the newest of them nobody can tell |
| Tenant files of a move | `reference/gitops/tenants/examples/`: the writer gives exactly these |

**Not run:** a move between two clusters; `move.sh` on a cluster; a first backup at the target, which its step 8 asks for: there is no store for backups in these trials, so only the question itself is asked there; `fit.sh` on the machine.
