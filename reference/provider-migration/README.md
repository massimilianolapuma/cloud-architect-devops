# Provider migration: a tenant moves between two hubs

The runnable pieces of ADR 0018 (proposed), as far as they are built. **No tenant has moved between two clusters.** What ran, and what failed, is in
`RESULTS.md`.

| Folder | What it is |
|---|---|
| `store/` | The record store of a hub: `init.sh <folder> <hub>` makes a Git repository whose hook, `pre-receive`, only takes new records. It refuses a change, a deletion, a forced push, any other name, and `taken` beside `refused` |
| `move.sh`, `RUNBOOK.md` | The twelve steps of a move for the people who run it. It calls the services, carries files and writes down who said what; it decides nothing that a service has to refuse |
| `stage-a/`, `records.sh` | **Stage A**: two real `tenant-manager` with a registry and a record store each, without a cluster. The Jobs and `kubectl` are stand-ins |
| `jobs/`, `jobs.sh` | **K2 to K4**: the Jobs of a move with the provisioner's real image, two PostgreSQL, two OpenBao with the bootstrap's policies. The cluster is a stand-in |
| `one-hub.sh`, `one-hub/` | **C1, the source half of trial T2**: a tenant is rehearsed, stopped, called off and leaves the real hub `cad`. The other hub is a real service without a cluster. Passed: `RESULTS.md` |
| `one-hub-target.sh` | **C2, the target half of T2 and T3**: a tenant arrives at `cad` with real files, another arrival is refused. Passed: `RESULTS.md` |
| `fit.sh` | Does a second hub fit on the machine? Measures, changes nothing, refuses |
| `down.sh` | Removes the containers, volumes, networks and secrets of this piece, by label and name; with `--images` also its two images |
| `model/` | The rules in a model that tries every order of events for one tenant, and the sequence that breaks the move when one rule is taken away. `model/RESULTS.md` has the figures |

The service that keeps the rules is `reference/control-plane/tenant-manager/`; its records, calls and settings are in
`reference/control-plane/README.md`, "Moves between hubs".

## Commands

| Command | Takes | Needs |
|---|---|---|
| `task provider-migration:check` | About 30 s | Node, Git, OpenSSL, `jq` |
| `task provider-migration:records` | About 3 min: the cases of stage A with registries in memory. It checks that they can run and **is not the proof** | .NET, Node, Git, GnuPG |
| `task ref:provider-migration-records` | 6 to 8 min: stage A with PostgreSQL and record stores in containers | The machine `cad`, its lock |
| `task ref:provider-migration-jobs` | 6 to 7 min, 3 of them one time limit of a Job: K2 to K4 | The machine `cad`, its lock |
| `task ref:provider-migration-source` | About 31 min before the waits for a Pod were added, and since then not run: C1, the source half. The task makes the hub with `CAD_PODS_WAIT_SECONDS=120`: S1 waits that long, and without it 45 min. It deletes the profile, makes it again and leaves it used up | The machine `cad`; .NET, Node, GnuPG |
| `task ref:provider-migration-target` | About 34 min: C2, the target half. The same with the profile | The same, and about 1.5 GB of disk above the floor |
| `task provider-migration:model` | About 25 s, the smaller scenarios | Node |
| `task services:test` | Minutes; plays the sequences of `model/faults.log` against the service | .NET, Git, GnuPG |
| `task services:test:db` | The registry on PostgreSQL | The machine `cad` |

## The cases on one hub, and what each shows

Both scripts work with one Argo CD Application for each tenant and with two (`tenant-<id>` and `tenant-<id>--product`): they look which
ApplicationSets the hub has, and "applied" then means both. Only the helpers were tested so (`scripts.test.mjs`); no run on a cluster had two.

`one-hub.sh` prints behind each PASS what was real and what was a stand-in.

| Case | Shows, on the real hub | Stand-in |
|---|---|---|
| M1 to M3 | The settings of moves in the chart; four tenants with a product; an `arrival` comes in, and the tenant does not notice | The other hub's key pair |
| R1 | A suspension during a rehearsal is in force before the rehearsal has ended (D2a), and takes it along | |
| R2 | The files of a working tenant, signed; a rehearsal gives no right to depart or to accept (T4) | The other hub loads nothing |
| T3.2, T3.4 | The right of a move is one tenant's, beside a living tenant whose name begins the same; who may make its account or token | An administrator asks for the token |
| S1 | A Pod that is left: the Job waits once, ends with 12 and makes no files; no second try, and the login was never touched | |
| S4 | A Pod that still works when the stop begins: the Job waits, and the login opens; then the login closes. What the Pod wrote is in the files | The Pod is made by the script, with the tenant's own login. It is not a migration of the product |
| S3 | A session that is left: no files. The Job killed twice; the operator started again and made to look twice does not put the old password back | |
| S2, T3.3 | Called off after that wait, and again while the Job runs with the password changed: password, product and data as before; account, sign-in and token end | |
| D1 | Departed: no product, login, Job, folder or volume; not new here again; the writer of releases does not wake it | The other hub's loading and lists |
| D2 | The copy is purged by two people, with the old password | |
| D3 | A return needs two offboarders; the old copy is dropped with its own password before a pair is made; given up, the tenant is departed again (D5, D5c) | The other hub |
| P5 | `mv-umbrella` writes from the beginning to the end: confirmed writes that are lost, and refused ones, are counted; the neighbour is as it was, with the same Pods | |
| T3.11 | Each use of the right in OpenBao's audit log, without a value | |

`one-hub-target.sh` is the other half, C2: `cad` is the target. The files are real: made by the provisioner's image from a second
PostgreSQL and a second OpenBao, in containers. The stand-in is the cluster of the other hub.

| Case | Shows, on the real hub |
|---|---|
| M4 | After the signed list of ids only the other hub onboards |
| D5 | A refused arrival that had a database: database, credential and pair are gone before `refused` is signed; its own key and an empty namespace stay (D5d) |
| L1, **written on 2026-12-27, not run yet** | A move under way for longer than the limit (one minute here) is reported once, counted from the signature of `arrival`, also after a restart of the service. Beside D5: the key that a refused arrival leaves is in the list of names that a comparison reads; that the comparison calls it nobody's is K1 of `reference/platform-recovery/t2.sh`, not run yet either |
| A1 | Prepared: an account and the Job of the pair, nothing else. Arriving: an empty database, no credential, and no product although the writer of releases runs (T2) |
| A2 | A rehearsal with real files: opened, loaded, compared, emptied; it gives no right to accept (T3: 1, 7) |
| A3 | The files of a rehearsal in the place of a stop are refused before anything is loaded (T3: 7) |
| A4 | Loaded beside living tenants: rows, sequence and large object equal at both servers, 1,001 fields under the key of `cad`, still no product (T2, T3: 1) |
| A5 | Accepted: the product starts only then, after account, Jobs and the Pod `carry` are gone; the folder goes after `ready`; mark, pair, account, folder and volume are gone (T3: 6) |
| A6 | A tenant that had left `cad` comes back and is accepted: its old copy goes first. What it brings was made new at the other side, because no Job there loaded what had left `cad` |
| P5, T3.11 | As in the first half |
| P9, as far as it goes with a stand-in | The other side is stopped and removed for good: service, record store, PostgreSQL, OpenBao. Then the database server and the product at `cad` start again: the tenant writes, its rows are the source's, all 1,001 fields open, and no address, key or credential of the source is in its file, namespace, Secrets, OpenBao or database. **The source was containers, not a cluster.** Its name and hashes stay in the signed records and in the registry, on purpose |

**Shown on containers only** (K3, K4): a late `out` and a late `in` (T3: 5, 9), the server's log (8), kills at each step of the load.
**Shown by neither**: `move.sh` with two persons on a cluster, a first backup at the target.

## What the proofs do not show

- **One script plays every person**: two operators and two offboarders at each hub. Each acts in runs of their own, with a token file of their own, as in `RUNBOOK.md`; that they are different people is not shown.
- Stage A has no cluster: what a Job says, and that a Pod or a database is gone, comes from a stand-in. The files that it carries are random bytes.
- K2 to K4 have no cluster either: accounts, rights and Pods are a stand-in, so nothing about RBAC, the fence, Argo CD or the operator is shown. The runs in `RESULTS.md` reached OpenBao without TLS; since then every client checks its certificate, which has not run yet. Real sizes and a real product were not tried.
