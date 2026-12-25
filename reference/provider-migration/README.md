# Provider migration: a tenant moves between two hubs

The runnable pieces of ADR 0018 (proposed), as far as they are built. **No tenant has moved on a cluster.** What ran is in
`RESULTS.md`.

| Folder | What it is |
|---|---|
| `store/` | The record store of a hub: `init.sh <folder> <hub>` makes a Git repository whose hook, `pre-receive`, only takes new records. It refuses a change, a deletion, a forced push, any other name, and `taken` beside `refused` |
| `model/` | The rules in a model that tries every order of events for one tenant, and the sequence that breaks the move when one rule is taken away. `model/RESULTS.md` has the figures |

The service that keeps the rules is `reference/control-plane/tenant-manager/`; its records, calls and settings are in
`reference/control-plane/README.md`, "Moves between hubs".

## Commands

| Command | Takes | Needs |
|---|---|---|
| `task provider-migration:check` | About 20 s | Node, Git |
| `task provider-migration:model` | About 25 s, the smaller scenarios | Node |
| `task services:test` | Minutes; plays the sequences of `model/faults.log` against the service | .NET, Git, GnuPG |
| `task services:test:db` | The registry on PostgreSQL | The machine `cad` |

The store is not yet served from a container, and no script runs a move: later pieces.
