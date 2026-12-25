# Provider migration: what ran

2026-12-25, on a Mac. **Nothing here ran on a cluster, and no tenant has moved.** The Jobs of a move ran with real
databases and OpenBao in containers, and the services ran with stand-ins for the Jobs: never the two together.

## On containers of the machine `cad`

Both tasks passed on commit `2fe9732`, and again on `64b0685` after a change of form only. K2 to K4 passed once more on `7572f9a`, with one more kill in the acceptance.

| Task | Last result | Time |
|---|---|---|
| `task ref:provider-migration-jobs` (K2 to K4) | 15 cases passed, `7572f9a` | 374 s |
| `task ref:provider-migration-records` (stage A, K5) | 15 cases passed, `64b0685` | 352 s |

`task services:test:db` passed on `2fe9732`, with 35 tests of the provisioner on PostgreSQL 17.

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

**Not run:** a move with real Jobs that a real service reads; the service's reader of the cluster, which was only tried on answers made for the tests; `fit.sh` on the machine.
