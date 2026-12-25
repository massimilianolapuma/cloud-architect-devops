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
| Sources of different ages after a disaster | `MoveWitnessTests.cs`: twelve moves, every moment of registry, Git, record store and last known list against each other, or lost; the cluster of now or lost; an opening by name: 155,250 combinations, of which 99,290 stop. None opened a tenant that the newest source knew to be at the other hub, none led to a refusal that deletes an accepted copy, and none gave a purge that nobody had ordered. After each signed list the service writes again, and a second comparison changes nothing. Each stop becomes a list with the records that the other hub has and those that the registry kept. It knows only what a source holds: what happened after the newest of them nobody can tell |
| Tenant files of a move | `reference/gitops/tenants/examples/`: the writer gives exactly these |

**Not run:** the tests of the registry on PostgreSQL (`MoveDatabaseTests.cs`: the checks of the table, two calls at once);
a move with real Jobs; the service's reader of the cluster, which was only tried on answers made for the tests; a store served from a container; a kill of a real service between a record and its row.
