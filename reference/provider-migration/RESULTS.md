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
| Tenant files of a move | `reference/gitops/tenants/examples/`: the writer gives exactly these |

**Not run:** the tests of the registry on PostgreSQL (`MoveDatabaseTests.cs`: the checks of the table, two calls at once);
a move with real Jobs; a reader of the cluster for the service, which does not exist yet (each call that needs one
answers `503`); a store served from a container; a kill of a real service between a record and its row.
