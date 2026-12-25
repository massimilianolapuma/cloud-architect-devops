# Model of a move between two hubs: results

Run on 2026-12-24 on this Mac, Node 26.15.1, no packages, for revision 3.1. Revisions 3.2 and 3.3 changed no rule of it, so it was not run again. The rules are those of the design of the provider migration, "The departure record". **It says something about the rules, nothing about code or a cluster.** The figures below are of that run; the files were copied here on 2026-12-25, unchanged, and only the smaller scenarios were run again (`task provider-migration:model`).

| Command | What | Log |
|---|---|---|
| `node --max-old-space-size=8000 --stack-size=4000 run.mjs rules` | The rules, 13 scenarios | `rules.log` |
| `... run.mjs faults 0/4` to `3/4`, or `faults 0/1 <rule>` | One rule taken away at a time | `faults.log`, with the sequences |
| `node --stack-size=4000 --test` | The smaller scenarios, one fault, the stated limit: 7 passed then; one test more here, for `faults.log` | |

## With all rules

| Scenario | States | Steps |
|---|---|---|
| orders on both sides, resumes, returns | 134,022 | 634,159 |
| two writes, a copy killed halfway | 120,984 | 534,038 |
| the id used twice, a wrong number typed | 318,848 | 1,137,243 |
| two targets, answers of the wrong hub | 120,968 | 635,148 |
| target lost or thought lost, shut out, recovered | 6,108,696 | 32,194,770 |
| the same, with an offboarding | 70,226 | 317,547 |
| one login, its password changed at the stop | 3,873,310 | 26,575,317 |
| a cluster declared lost at either side | 773,636 | 3,196,236 |
| source restored from any earlier backup | 1,474,008 | 7,752,474 |
| target restored from any earlier backup | 1,503,348 | 7,937,184 |
| both restored | 286,542 | 1,591,129 |
| a new customer during the waves | 6,620 | 30,378 |
| a release between arrival and stop | 8,072 | 37,168 |

**14,799,280 states; every search ended by itself; no violation; no tenant that nobody can open.**

**Correction to revision 3.** Its check "nobody can open the tenant" counted a tenant ordered closed as fine, and an order was always possible, so the check could not fail. Now a tenant must be able to come up with a password that opens, or be purged or offboarded, or wait for the recovery of a lost target, and neither a new order nor a new accident counts as the way out: a lost or cut-off hub, a killed Job, and, since the check of revision 3.1, a cluster declared lost and a registry restored. The corrected check found a dead end (gap 5).

**Properties**: P1 never up in two hubs. P2 a tenant ordered closed opens only by a person. P3 no data of an earlier use of the id or of a purged tenant. P4 never without whole data. P5 no accepted write lost. P6 the last whole copy never deleted, except by an offboarding (not checked where a cluster is lost: there the copy is a backup). P7 no field under the other hub's key. P8 no other build. P9 a person who resumes is shown the order. P10 no product that starts with a password that opens nothing.

## Each rule taken away

| Rule | Taken away | Steps | Scenario |
|---|---|---|---|
| the target accepts only with a departure | P6 the last whole copy deleted | 11 | orders on both sides, resumes, returns |
| the departure is for the generation in the row | P6 the last whole copy deleted | 27 | orders on both sides, resumes, returns |
| papers count only between the hubs they name | P1 up in two hubs | 19 | two targets, answers of the wrong hub |
| the list in the departure equals the list of the loaded data | P6 the last whole copy deleted | 14 | orders on both sides, resumes, returns |
| encrypted fields are compared by their plaintext | no tenant can ever be accepted |  | orders on both sides, resumes, returns |
| every encrypted field opens with the target's key | P7 opened with fields under the other hub's key | 12 | orders on both sides, resumes, returns |
| `arrival` is in the target's store before anything is made for the tenant | P1 up in two hubs, P7 opened with fields under the other hub's key | 6 | target lost or thought lost, shut out, recovered |
| the build in the departure is the one in the row | P8 opened with another build | 14 | a release between arrival and stop |
| `taken` is in the target's store before the product starts or a purge runs | P6 the last whole copy deleted | 17 | target lost or thought lost, shut out, recovered |
| `refused` only from arriving, never after acceptance | P3 data of an earlier or purged tenant opened | 17 | orders on both sides, resumes, returns |
| the answer to one move is in the store before the next move of that tenant begins | nobody can open the tenant any more | 9 | orders on both sides, resumes, returns |
| an id on the source's list is refused as new | P1 up in two hubs | 3 | the id used twice, a wrong number typed |
| no arrival over a living tenant | P6 the last whole copy deleted | 7 | orders on both sides, resumes, returns |
| the list is made only with 0 Pods and 0 sessions | P1 up in two hubs | 11 | orders on both sides, resumes, returns |
| a resume throws the list away | P1 up in two hubs | 16 | orders on both sides, resumes, returns |
| no departure without a list of this stop | P1 up in two hubs | 10 | orders on both sides, resumes, returns |
| no departure without the target's signed arrival | nobody can open the tenant any more | 9 | the same, with an offboarding |
| the target's generation is above the source's | P6 the last whole copy deleted | 27 | orders on both sides, resumes, returns |
| a departed tenant comes back only with `refused` | P3 data of an earlier or purged tenant opened | 16 | orders on both sides, resumes, returns |
| the source purges a departed tenant only with `taken` | P6 the last whole copy deleted | 8 | orders on both sides, resumes, returns |
| a departed id is never onboarded as new | P3 data of an earlier or purged tenant opened | 15 | the id used twice, a wrong number typed |
| signing the list closes onboarding at the source | P1 up in two hubs | 5 | a new customer during the waves |
| no departure of a tenant that is being offboarded | **not noticed** |  | all |
| the new password is stored before it is set | nobody can open the tenant any more | 5 | one login, its password changed at the stop |
| the old password is set back before the product starts or a purge runs | P10 started with a password that opens nothing | 7 | one login, its password changed at the stop |
| the stored one is deleted only after that | nobody can open the tenant any more | 8 | one login, its password changed at the stop |
| a Job of a stop that is over can store and set no password any more | P10 the password changed under a product that is up | 5 | one login, its password changed at the stop |
| no departure of a tenant marked "data gone" | P5 an accepted write was lost | 13 | a cluster declared lost at either side |
| no resume of a tenant marked "data gone" before a restore is recorded | P5 an accepted write was lost | 3 | a cluster declared lost at either side |
| `departure` carries the mark | P2 a tenant ordered closed was opened | 14 | orders on both sides, resumes, returns |
| the target adds the mark of its own row | P2 a tenant ordered closed was opened | 14 | orders on both sides, resumes, returns |
| `refused` carries the mark | P9 a person resumed without being shown the order | 12 | orders on both sides, resumes, returns |
| the source adds the mark of its own row on a return | P9 a person resumed without being shown the order | 12 | orders on both sides, resumes, returns |
| a recovered hub marks every tenant that was not active as closed | P9 a person resumed without being shown the order | 15 | target lost or thought lost, shut out, recovered |
| a paper is in the signer's store before it leaves | P1 up in two hubs, P7 opened with fields under the other hub's key | 7 | target lost or thought lost, shut out, recovered |
| a paper is in the receiver's store before it acts | **not noticed** |  | all |
| a recovered hub reads the papers in its store | P1 up in two hubs, P7 opened with fields under the other hub's key | 7 | target lost or thought lost, shut out, recovered |
| ... also those of moves that ended | P7 opened with fields under the other hub's key | 14 | target lost or thought lost, shut out, recovered |
| a recovered hub leaves the tenant suspended until a person resumes it | P2 a tenant ordered closed was opened | 27 | target lost or thought lost, shut out, recovered |
| the target reads its store before it accepts and before it stores `taken`: a `refused` ends the arrival | P1 up in two hubs | 21 | target lost or thought lost, shut out, recovered |
| the emergency key signs only after the target is shut out | P1 up in two hubs | 19 | target lost or thought lost, shut out, recovered |
| ... and only if the target's store has no `taken` | P1 up in two hubs | 20 | target lost or thought lost, shut out, recovered |
| ... for one generation | P1 up in two hubs | 28 | target lost or thought lost, shut out, recovered |
| ... and that refusal goes into the store of both hubs | P1 up in two hubs | 21 | target lost or thought lost, shut out, recovered |

**42 of 44 were noticed.** For the 2 others every search ended by itself, none at the state limit:

- *No departure of a tenant that is being offboarded.* The mark travels, so the offboarding goes on at the target. Kept so that the evidence of one deletion stays in one hub.
- *The receiver stores before it acts.* The signer's copy, and what the receiver signed itself, are enough **as long as no store is lost**, and the model never loses one. Kept as the second copy.

Dead ends were looked for with a rule taken away too, except in the scenarios with a restored registry and in the large one with a lost target.

## Gaps that it found, or that were found while it was built

1. A person could open the half copy of a target whose registry was older than the arrival: `arrival` is stored before anything is made.
2. A purge could run before `taken` was stored.
3. An order to a moving tenant was lost with the registry: a recovered hub marks every tenant that was not active as closed.
4. A target only thought lost could still accept: it is shut out before its store is read, the refusal goes into both stores, and **the target reads its store before it accepts**.
5. A new arrival prepared before the refusal of the former one was stored left the source departed for ever: **the answer to one move is stored before the next begins**.
6. A tenant whose cluster was declared lost has an empty database under its name. Moved like that, its lists are equal at both sides and it opens empty at the target, **without the mark "data gone"**: no departure while the mark is there.

## The limit that no rule removes

The departure is signed and handed out; a suspension is ordered **at the source only**; the target, which cannot know, accepts and opens. `rules.log` prints the sequence.

## Bounds

- One id, two hubs (three in one scenario). Two or three generations; two uses of the id; one accepted write, two in one scenario. The scenarios with a loss or a restore take one kind of order at a time.
- One restore for each registry, both with two generations only; one lost cluster at each side. A store is never lost and never lies. The scenarios are not combined: no changed password together with a lost registry, for example.
- The return of a hub that was shut out **with its registry whole** is allowed, although the text forbids it: the rules hold without that prohibition.
- The password: the Job can be killed between any two steps, and may still run when the move is called off. OpenBao is not lost, and the operator does not put the old password back.
- Assumed from platform recovery: the cluster of a recovered hub tells generation and closed or not; a finished purge is known; an order that was accepted and not yet applied is lost with the registry (limit 1 there). A recorded restore brings back the last write.
- Signatures and Job results are not forged; persons do not mistake a name. A commit and its sync, and storing `arrival` at the source, are one step. Lists of a rehearsal, reverse replication, DNS, the rights in OpenBao and a restore from the source's backups are not in it.
- States are remembered by their MD5 (128 bits), not whole.
