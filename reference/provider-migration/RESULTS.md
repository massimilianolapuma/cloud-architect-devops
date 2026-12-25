# Provider migration: what ran

2026-12-25, on a Mac. **Nothing here ran on a cluster, no tenant has moved, and no database was used.** The Jobs of a
move are stand-ins in every test of the service.

| What | Result |
|---|---|
| Model, all rules | See `model/RESULTS.md` |
| Record store and its hook (`task provider-migration:check`) | Every case of `store/store.test.mjs`, with a real Git |
| Service (`task services:test`) | Two services on two stores, signatures by a real GnuPG; one test with two Git repositories and their hook |
| Sequences of `model/faults.log` against the service | Each stops at the step where the service keeps the rule. Those of the one login's password are the Job's, and are not played |
| Random orders | `MoveOrdersTests.cs`: 12 seeds, three hubs that all know each other, restores of a registry with the whole comparison |
| Sources of different ages after a disaster | `MoveWitnessTests.cs`: twelve moves, the disaster at every moment of each, with the other hub's store as it is then; every earlier moment of registry, Git, record store and last known list against each other, or lost; the cluster of then or lost; an opening by name, and a suspension given before the comparison: 381,956 combinations. None opened a tenant that the newest source knew to be at the other hub, none led to a refusal that deletes an accepted copy, and none gave a purge that nobody had ordered. No list stopped, no order to close was lost, and nothing was deleted for a tenant in doubt. After each signed list the service writes for every tenant that is not in doubt, and a second comparison changes nothing. Each doubt ended with the records that the other hub had at that moment, or with two people. It knows only what a source holds: what happened after the newest of them nobody can tell |
| Tenant files of a move | `reference/gitops/tenants/examples/`: the writer gives exactly these |

**Not run:** the tests of the registry on PostgreSQL (`MoveDatabaseTests.cs`: the checks of the table, two calls at once);
a move with real Jobs; the service's reader of the cluster, which was only tried on answers made for the tests; a store served from a container; a kill of a real service between a record and its row.
