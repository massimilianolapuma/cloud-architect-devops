# Rules of revision 5: the reference for the program that explores every sequence

From `design.md` and its annexes, 2026-12-24. A rule is changed in the program first, then here, then in the text and the code. What stays open is at the end. R0 to R4 are the releases of one change of shape. `prev(r)` is the `previous` in the manifest of r. A build is a release and a patch number; the login belongs to the release, so patches of one release share it.

## State

**Tenant database** (a restore rewinds all of it together)

- `pair` = (N, prev(N)): the newest release that migrated it and the one before. A new tenant's pair is its first release alone. The floor is prev(N).
- `rights[login]` = none or full, on tables. The owner always has every right.
- `list`: applied migrations. `log`: runs in order (release, build, attempt, result). `started[r]`: r has started on this tenant at least once; never cleared. `owner_mark`: the owner's password was changed.
- `bf` = open(position), final or complete. `unsettled`: values that did not convert back.
- `shut`: R0, if a final pass has shut it out. `copy` = none or made.
- `new`: true until the first run ends well.
- For each row: `old`, `new` (or absent) and the last committed value the user meant.

**Server and stores** (a restore of one database does not rewind them)

- `exists[login]`, `password[login]`, sessions of each login, transactions open in each session.
- OpenBao: `secret[login]`. On SQL Server and in a contained user the password or the tie to the login can be the database's own.

**Process**: release, login, frozen or not, session or none, open transaction or none.
**Commit** (the tenant's release file): build, attempt, `previous`, `logins` (four at most). **Tenant file**: active, suspended or purge; tier; move.
**Outside**: `withdrawn[r]`; `owner_changed` (the owner's password was changed after the adoption).

## What each release writes and reads

| | Writes | Reads | Its migration |
|---|---|---|---|
| R0 | old | old | - |
| R1 | old and new, one transaction | old | adds new, empty |
| R2 | old and new, one transaction | new | none; needs `bf` = complete |
| R3 | new | new | old may be empty |
| R4 | new | new | removes old |

**From R1 until R4 a release accepts only a value that both shapes hold exactly.** R4 accepts any value that `new` holds.

## Actions and their conditions

1. **Commit release r.** The tenant is active, and no change of tier is open. Forward: r is one release after the one it runs, the step before is healthy, r is not withdrawn. Back: r is the release before the one in the file, and the file's run has ended with 0, or was a move forward that did not. A second way back is not committed before the first has run. `logins` := those of the last file and of (r, prev(r)); a fifth is not committed.
2. **Provisioning Job** (before the migrator, for each new list of logins): creates missing logins, always sets the password that OpenBao holds, ties the user to the login on SQL Server, gives the right to connect, logs in as each release, writes `owner_mark` if the owner's password was changed. It gives no right on tables.
3. **Take logins out**: a later commit, after a move *forward* that ended with 0, when the tenant is healthy. Only the two of that move stay. A login of `pair` that does not exist gets no rights and is not an error.
4. **Migrator of build b, release r.** Not while suspended. One at a time (a lock). A crash is possible after every step; the next run starts again at 4a.
   - 4a. *Direction.* Back: b is lower than the newest build recorded with `pair`, never the one in `log`. Otherwise forward, a second run of the same build included.
   - 4b. *Checks.* Forward: `list` is contained in b's; the last run in `log` is of r, or it is of prev(r) and `started[prev(r)]`. If r is R1 or later: `owner_mark`. If b needs a backfill: `bf` is complete. Back: r is in `pair`; b's migrations are all in `list`. If a check fails: exit 11, nothing changed.
   - 4c. *Back only*, in this order: if r writes only `old`, `bf` := open(0); r leaves `shut`; `rights[r]` := full; log; exit 0. The tool is not called.
   - 4d. *Forward*: in one transaction `pair` := (r, prev(r)); `rights` := none for every login outside `pair`. On MongoDB two steps: `pair`, then `rights`. A crash between them is made good by the next run.
   - 4e. End the sessions of every login outside `pair`; their open transactions are lost. On a shared server instead: a barrier on every table of the tenant, also when nothing is migrated; it waits for their open transactions, with a limit; at the limit exit 11, and on SQL Server all of 4d is undone.
   - 4f. *If something is removed*: copy, then compare. Every live value is in the copy; the copy is still there. A copy that fails is not recorded, and the next run makes a new one; exit 11; `pair` stays, the way back to prev(prev(r)) is lost.
   - 4g. The migrations, each one whole or not at all; on MongoDB and outside a transaction, step by step, each step checking its own result.
   - 4h. `rights` := full for the logins of `pair` that exist and are not in `shut`. Then log, exit 0. `new` := false, and every backfill of the chain := complete.
   - 4d and 4e run at every forward run, whatever `pair` already says.
   - If `new`: no backfill, start or copy is asked.
5. **Exit 11**: the writer puts back the last file whose run ended with 0, with the next attempt. Any other failure stops the wave; the file stays until a person acts.
6. **Start** of a process of r: `exists`, right password, not suspended, the migrator of its file ended with 0. It sets `started[r]`. Its image and its login name the same release. A process that restarts under an older file needs no new run of the migrator.
7. **Freeze, wake, stop**: always possible. A frozen process keeps session and transaction until they are ended. It may connect again after waking, if its login still accepts it.
8. **Read or write** by a process: needs a session and `rights[login]` = full at each statement. A statement already running, or a transaction that only commits, still succeeds after the rights are gone, unless its session was ended or the barrier waited for it.
9. **Backfill slice** (R1's chart, owner's identity): the last run in `log` is of its release; `bf` is open or final. It reads and writes `bf` in the transaction of its batch and locks the rows. new := convert(old) where they differ; a value that does not convert back is kept aside and added to `unsettled`.
   - *Final pass*: R0 joins `shut` and `rights[R0]` := none; its sessions are ended (or the barrier); `bf` := final. The first and the last of these steps take the migrator's lock.
   - *Complete*: the pass found no difference, `unsettled` is empty, `rights[R0]` is none, `bf` is still final. Otherwise `bf` := open(0), R0 stays shut out, and the next run goes on.
   - *Settle a value*: a person; always possible.
10. *Taken out: the early copy.*
11. **Suspend**: every process stops, every login is switched off, no migrator, slice or commit. Open transactions of frozen processes: a suspension does not end their sessions.
12. **Resume**: the build in the file. If it is withdrawn, first its `previous`, as a step back. Then forward one release at a time.
13. **Withdraw r**: `withdrawn[r]`; the tenants on it go back to prev(r). The next release s has prev(s) = the current release. Migrations of r stay in every later list.
14. **Restore to an earlier moment**: suspended; the damaged database is kept; the database comes back with its own facts; a person puts back the file of the release that `log` names, or of its `previous` if withdrawn, with the logins of the restored `pair` and the one in use; action 2; only then is the application let in; then forward one at a time.
15. **Change of tier**: writes on the source are frozen for every login; the database is copied with its facts, without rights; action 2 on the new server; then the migrator runs again, because its name carries tier and move. No release is committed meanwhile.
16. **Patch build** of release r: tested with its neighbours; may add, relax, or remove an index or a rule that r created. Never removes what holds data. A forward run, with the lists of 4b.
17. **Adoption.** The release L before the first one under the rules has no login: it is the owner. The first release changes no shape. Then, for the tenant: once it is healthy, `owner_changed` := true and the owner's other sessions end. The provisioning Job writes `owner_mark`; the migrator of R1 and its backfill refuse without it. For a premium tenant the same, through a `DatabaseRole` that adopts the owner.
18. **New tenant**: an empty database, `new` = true, the whole chain in one run. `pair` := its first release alone; the release before gets no rights.

## Properties, in every reachable state

- **P1.** No committed write of a live release disappears, and none is overwritten by an older value. Checked on what the release that serves reads. A restore is the one exception: it loses the writes after the moment, and only those.
- **P2.** At most two releases can write: every login with rights, or with a transaction that can still commit, belongs to `pair`. Between 4d and 4e, and before `owner_changed`, this is false by design; no migration (4g) and no "complete" (9) may happen while it is.
- **P3.** From every state of a tenant that is not at purge, written actions lead to a state in which some build serves. Actions of a person count only if they are listed here: settle a value, resume, withdraw, commit, restore.
- **P4.** `old` is removed only with a copy made after the last write to it.
- **Progress.** From every state in which the releases can start, the tenant can still reach R4.

## Still open

1. How the writer learns `pair`: it knows only its own signed files and the deployment events. The list of four covers this by reading; the program does not count logins.
2. `write refused, trying again after a conflict` on a shared MongoDB: for the engines (E1), not for the program.

## Where the program has it

The program in `model/` follows this revision (`scenarios.mjs`: `CHANGES` and `TAKEN_OUT`).

| Rule here | In the program |
|---|---|
| `started`, never cleared (4b) | `startedEver`, in place of `returnCountsStart` |
| The other four changes, on by default | `returnLastGood`, `exactInput`, `finalTakesLock`, `markInMigrator` |
| No closing by R2; no early copy, no mark on the copy | `closedByR2`, `copyOutOfDate`, `earlyCopyShuts`: off in every run |
| One way back at a time (1) | `oneWayBack`: kept. Nothing was found without it in the 11 scenarios of the full mode, which all end. Without it, two of the larger scenarios (`run.mjs big`: everything about life with one frozen process, on `tx` and on `mongo`) stop at the limit of 60 million states; with it they end |

Not in it yet: the count of logins, a crash inside a change of tier or the provisioning Job, giving up after R3, two tenants.
