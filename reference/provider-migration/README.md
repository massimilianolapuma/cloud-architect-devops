# Provider migration: a tenant moves between two hubs

The runnable pieces of ADR 0018 (proposed), as far as they are built. **No tenant has moved on a cluster.** What ran is in
`RESULTS.md`.

| Folder | What it is |
|---|---|
| `store/` | The record store of a hub: `init.sh <folder> <hub>` makes a Git repository whose hook, `pre-receive`, only takes new records. It refuses a change, a deletion, a forced push, any other name, and `taken` beside `refused` |
| `move.sh`, `RUNBOOK.md` | The twelve steps of a move for the people who run it. It calls the services, carries files and writes down who said what; it decides nothing that a service has to refuse |
| `stage-a/`, `records.sh` | **Stage A**: two real `tenant-manager` with a registry and a record store each, without a cluster. The Jobs and `kubectl` are stand-ins |
| `jobs/`, `jobs.sh` | **K2 to K4**: the Jobs of a move with the provisioner's real image, two PostgreSQL, two OpenBao with the bootstrap's policies. The cluster is a stand-in |
| `fit.sh` | Does a second hub fit on the machine? Measures, changes nothing, refuses |
| `down.sh` | Removes the containers, volumes, networks and secrets of this piece, by label and name; with `--images` also its two images |
| `model/` | The rules in a model that tries every order of events for one tenant, and the sequence that breaks the move when one rule is taken away. `model/RESULTS.md` has the figures |

The service that keeps the rules is `reference/control-plane/tenant-manager/`; its records, calls and settings are in
`reference/control-plane/README.md`, "Moves between hubs".

## Commands

| Command | Takes | Needs |
|---|---|---|
| `task provider-migration:check` | About 20 s | Node, Git, OpenSSL |
| `task provider-migration:records` | About 3 min: the cases of stage A with registries in memory. It checks that they can run and **is not the proof** | .NET, Node, Git, GnuPG |
| `task ref:provider-migration-records` | 6 to 8 min: stage A with PostgreSQL and record stores in containers | The machine `cad`, its lock |
| `task ref:provider-migration-jobs` | 6 to 7 min, 3 of them one time limit of a Job: K2 to K4 | The machine `cad`, its lock |
| `task provider-migration:model` | About 25 s, the smaller scenarios | Node |
| `task services:test` | Minutes; plays the sequences of `model/faults.log` against the service | .NET, Git, GnuPG |
| `task services:test:db` | The registry on PostgreSQL | The machine `cad` |

## What the proofs do not show

- **One script plays every person**: two operators and two offboarders at each hub. Each acts in runs of their own, with a token file of their own, as in `RUNBOOK.md`; that they are different people is not shown.
- Stage A has no cluster: what a Job says, and that a Pod or a database is gone, comes from a stand-in. The files that it carries are random bytes.
- K2 to K4 have no cluster either: accounts, rights and Pods are a stand-in, so nothing about RBAC, the fence, Argo CD or the operator is shown. OpenBao is reached without TLS. Real sizes and a real product were not tried.
