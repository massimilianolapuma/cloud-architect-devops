# Control plane: `tenant-manager`

The service that ADR 0006 decides: it keeps the registry of tenants and writes
each tenant's desired state to the GitOps repository, which Argo CD applies.
This folder holds the API and the registry (plan Task 8), the GitOps writer with
its outbox worker (Task 9), the provisioning Job `provisioning/` with the image
`tenant-manager/Dockerfile` (Task 10), and the observer, the reconciler, the tier
change and the end-to-end proof `check.sh` (Task 11). The Argo CD bootstrap is in
`reference/gitops/bootstrap/`; the charts are in `reference/charts/`.

## The proof: `task ref:control-plane`

```
task testbed:down          # the proof needs an empty registry and an empty tenants repository
task ref:control-plane     # bootstrap (idempotent), then check.sh
```

`check.sh` runs the assertions of the design (`.work/control-plane/design.md`,
"Planned runnable piece") and three for the layout of ADR 0012 (A12 environment and
cluster, A13 the product, A14 a suspension asked for and applied): a memory preflight,
then A0, A1, A2, A3, A4, A5, A12, A11, A13, A14, A6, A7, A7b, A8, A9. A failed assertion prints `FAIL:`; anything that
stops the run without being an assertion (a component missing, a Pod `Pending` for
memory, a container `OOMKilled`) prints `SETUP FAILURE:`. Both exit 1. The only time
limit asserted is the 30-minute `failed` deadline; every other duration is
measured and printed under `Measured:` at the end. Results: `RESULTS.md`.

**The logins of the releases** (ADR 0014) have cases of their own in the same assertions, with two tenants beside the
others. Every other tenant has no list, and its cases are as before: they are the control. These parts ran on 2026-12-30 (`RESULTS.md`).

| In | Shown | Control |
|---|---|---|
| A13 | `hooli`, alone in `preprod`: a login asked for as the pipeline does it, seen after two files, there before any release, `ready` at every look; the owner's old password gone; 1.7 and then 1.8 work as their own release | The same promotion while the list waits: passed over, nothing written. `umbrella` has one role |
| A14 | A suspension refuses the owner and both releases, each with the right password; after the resume the same passwords sign in | All three sign in before |
| A7b | The purge leaves no role, object, Secret or OpenBao entry | Roles and entry are there before; `ops-hq` keeps its own |
| A8 | `ops-hq` loses its file: login, password and a right on a table stay, and the file comes back with the same list | `initech`, without a list |

`login_says` in `lib.sh` signs in at the shared server and tells the answer by the server's words: `in`, `closed` (the
password is right, the role may not log in), `wrong password`. An exit code would say the same for all but the first.

Prerequisites: the machine `cad` running (`task machine:status`), the bootstrap's
tools (`reference/gitops/bootstrap/README.md`), `node`, `shasum`, and network access
for the images `nginxinc/nginx-unprivileged:1.31-alpine` and `curlimages/curl:8.23.0`
(A4). It takes about 40 minutes: 2282 s on 2026-12-24 (`RESULTS.md`). It leaves the profile `cad` running with the
five tenants; `task testbed:down` removes everything.

**The slow and the failure cases** are in `check-failures.sh`, `task
ref:control-plane-failures`, which `task e2e` does not run: a tenant held by a closed
window past the 30 minutes (C1), the syncs that the service may start (C2), no purge
before an applied suspension (C3), a statement that outlives its Pod and does not block
the purge (C4), a tier change that is refused or called off because of a product, and one without a product beside a Pod that keeps connecting (C5), another placement setting that moves nobody (C6),
a provisioning Job held for longer than a migration may take (C7), a suspension during a migration (C8), one of the two Applications that hangs (C9), a Pod that does not end before a purge (C11), a list of logins and a suspension (C12). Run it after
`ref:control-plane` or after `controlplane:up`. C1 to C11 passed in one run on 2026-12-26, in
9299 s (`RESULTS.md`). C12 passed on 2026-12-30, in 2168 s, as a run of its own. `check-failures.sh C4`, `C7` and `C12` start there. It
offboards its own tenants (`cpf-*`) and puts back the shared things it changes. `lib.sh`
holds what both scripts use.

C12 is about a login that leaves, on the tenant `cpf-list`, which has no product:

| | Shown | Control |
|---|---|---|
| a | The login has a right, so the Job refuses and says which; nothing has changed. A suspension is applied all the same and closes the owner and both releases. A `releaser` may not correct the list of the closed tenant, an operator may; afterwards the same passwords sign in | All three sign in before, and after the refusal. In b the same request goes through, without the right |
| b | The suspension comes while the Job of the list is held: it waits, as the design accepts, and is applied once the Job has run. The file names the leaving login throughout. After the resume the login leaves | Until the Job is let go everybody still signs in |
| c | The suspension comes right after the second file: the login is dropped although the tenant is closed. Whether Argo CD had seen that file is printed; either is right | The logins that stay open again with the resume |
| d | A list with one login more: its Job gives that login CONNECT and then fails, at its last act. An operator takes the list back. A Job of its own takes the CONNECT before the second file is written, the role goes, and a suspension closes the tenant | Before the list is taken back the new login has its CONNECT. Whether the Job of the list before is still there is recorded: on 2026-12-30 it was gone |
| e | The other way round: the Job of a list with one login less takes that login's CONNECT and its entry in OpenBao, and then fails. An operator takes the list back. It settles only when a Job of its own has given both again | Before the list is taken back that login cannot connect. Whether the Job of the first time is still there is recorded: on 2026-12-30 it was, and it was not taken for the one that was needed |

`purge-volumes.sh <id>` is the explicit volume purge of a premium tenant (design
D9, PC16, CP-D17), run by `check.sh` in A7 once the tenant's namespace is gone: it
deletes the claims left in `tenant-<id>`, then the released PersistentVolumes of
`tenant-data-retain` claimed there, then the directory behind each one on the node
(`minikube -p cad ssh`), and verifies each absence. It refuses a volume whose path is
not under `/tmp/hostpath-provisioner/tenant-<id>/`. On cloud this step belongs to the
provisioning adapter of D8 (not built). tenant-manager does not run it and holds no
right to delete volumes: it only waits until no volume claimed in the namespace is
left before it records the tenant `deleted`.

## `tenant-manager/`

ASP.NET Core minimal API, `net11.0`, registry on PostgreSQL through Npgsql.

| Call | Role | Result |
|---|---|---|
| `POST /tenants` `{ id, displayName, env, tier, class?, ring? }` | `operator` | `202` state `provisioning`; `400` on an invalid id, environment, tier or display name, on a ring that the tenant may not have, and on any other field, `cluster` included; `409` if the id exists and is not `deleted` |
| `GET /tenants`, `GET /tenants/{id}` | any of the four | `200` with the fields below; `404` |
| `PUT /tenants/{id}/tier` `{ tier }` | `operator` | `202` state `migrating`, phase `close`, still with the old tier and ring; `409` if a product is seen, or nobody can tell (a tier change with a product is not built), if not `ready`, if the tenant has `logins`, already on that tier, from `premium` to `standard` (not built), or if that tier is placed on another cluster than the tenant's |
| `PUT /tenants/{id}/ring` `{ ring }` | `operator` | `202`, the state unchanged; `409` with the reason if the tenant may not have that ring, has it already, or is `migrating`, `deleting` or `deleted`; `400` for an unknown ring |
| `PUT /tenants/{id}/logins` `{ logins }` | `releaser`, `operator` | `202`, the state unchanged: the logins that the tenant's releases are to have (ADR 0014; `reference/gitops/tenants/README.md`). A `releaser` reaches only a tenant that is `ready` and whose last list is settled: `403` if it is `failed` or `suspended`, `409` while a list waits. Both get `409` in any other state, in a rehearsal, for a premium tenant and for the list that is there, **and wherever `Logins:Enabled` is off, which is the default** (`logins.enabled` in the chart; the same for an arrival with a list). `owner` is put in by nobody (`409`), and taken out by a `releaser` only where the tenant is seen to have no product and its row knows of no move with one, an arrival, a stop or a rehearsal (`403`). Whether a tenant that never moved once had a product the registry does not know. **The limit**: if its release file was lost, it is seen without a product, and a `releaser` who calls the API directly can still take `owner` out; only the release writer looks into the history of that file. `400` for what is no list |
| `PUT /tenants/{id}/cluster`, `PUT /tenants/{id}/env` | `operator` | `409` with the reason: neither changes after creation; `404` |
| `POST /tenants/{id}/suspension` | `operator`, alone | `202` state `suspended`, to cut access in an incident (CP-D24); `409` from `migrating`, `suspended`, `deleting` or `deleted` |
| `DELETE /tenants/{id}/suspension` | `operator` | `202` state `provisioning`; `409` if not suspended, or if the suspension came from an approved offboarding |
| `DELETE /tenants/{id}` | `offboarder` | `202`: records the offboarding request and changes nothing else |
| `POST /tenants/{id}/offboarding/approval` | `offboarder`, another subject | `202` state `suspended`, also with a grace period of 0, with `purgeAfter`; `403` for the requester's own subject; `409` without an open request |
| `GET /tenants/{id}/events` | any of the four | `200`: every event of the tenant, all generations, oldest first, with `detail` (the evidence of a deletion, the Job that verified a purge, the reason of a failure); `404` |
| `GET /reconciliation` | any of the four | `200`: the reconciler's last report (head, whether the service signed it, files without a registry row, differing tenants, files written back, why nothing was written); `404` before the first round |
| `GET /known-list` | any of the four | `200`: every tenant, the deleted ones too, with generation, state, settings and whether a purge of it `waits`: the last known list of a platform recovery. It carries the hour of now, so it is made only from a registry known to be of now. `503` during a recovery, and while the head of the tenants repository is not the recorded one or cannot be read: keep the list that you have |
| `POST /repository-head/confirmation` `{ head }` | `offboarder`, then another subject | `202` with `confirmed`: the head, by its full SHA, that the service may go on from; see "The recorded head". `409` for any other than the head that is there, for one that the service's key did not sign, and for one that is recorded already |
| `POST /tenants/{id}/held-purge/confirmation` `{ generation }` | `offboarder` | `202`: a purge that waits after a recovery may run, at the later of now and the date that its approval had fixed, or after a whole grace period if no copy knew that date. `409` for another generation, or while a withdrawal is open |
| `POST /tenants/{id}/data-restoration` `{ generation }` | `offboarder` | `202`: records that the data of a tenant marked `dataGone` was restored (ADR 0016). Until then its resume gives `409`, and afterwards too for the person who recorded it, until the tenant was `ready` again |
| `POST /data-restorations` `{ tenants: [{ id, generation }] }` | `offboarder` | `202`: the same for up to 500 tenants in one step, all or none; there is no "all" |
| `DELETE /tenants/{id}/offboarding` | `offboarder`, any | `202`: takes back an offboarding request that nobody has approved. Nothing is deleted by it. A tenant with an open request does not move to another hub |
| `POST /tenants/{id}/held-purge/withdrawal` `{ generation }`, then `.../withdrawal/approval` or `.../withdrawal/refusal` | `offboarder`, then another subject | `202`: withdrawn, an ordinary suspension is left. While it is open no purge starts, also one already confirmed |

No token gives `401`, a token without the role `403`. During a recovery every call but the reads gives `503`.

The calls of a move between hubs are in "Moves between hubs", below.

What a tenant looks like:

| Field | Meaning |
|---|---|
| `id`, `displayName`, `tier`, `generation`, `state` | As before |
| `env` | `dev`, `test`, `preprod` or `prod`: required at creation, then fixed |
| `cluster` | The cluster's name in Argo CD, taken from `Placement` at creation and kept in the registry |
| `class`, `ring` | Customer or internal unit, and the release ring; both below |
| `suspension` | `asked` until the observer has seen the suspension applied, then `applied`; null when the tenant is not suspended |
| `purgeAfter` | When the purge of an approved offboarding may start, if the suspension is applied by then; null for a suspension by an operator |
| `held` | `{ since, reason }` while a closed sync window is what the tenant waits for (TR-D25). The state does not change; `held` is not a failure |
| `productWaits` | `true` while the platform's part of the tenant file has not been seen applied: the product's chart renders no Pod and no Job, and the release writer passes over the tenant. The service sets the field and takes it out by a second commit (`open-product`) |
| `logins`, `loginsWait` | The logins that the tenant is to have, or null for a tenant without a list; `true` while they are asked for and not settled. A login is there when it is in `logins` and `loginsWait` is `false` |
| `loginsLate` | Why the logins still wait, once that was reported; left out otherwise |
| `waitsForPods` | The Pods for which a purge that could begin waits, or null |
| `product` | `{ chart, placeholder, since, overdue, applied }`: the digest of the product chart that Argo CD compared, or of the last sync if it is not `Synced`; null until the observer has seen one. `placeholder`: the tenant has no release file, so no product. `overdue`: it has been `ready` like that for more than 30 minutes; the log warns once. `applied`: its Application is in sync and healthy, nothing runs or has failed, it shows no error, and the chart that it is to have is the one that was compared |

- **Identifier:** 3 to 30 characters, `^[a-z][a-z0-9-]{1,28}[a-z0-9]$`, no two consecutive hyphens (CP-D13). The table's `CHECK` repeats the rule.
- **Registry:** `tenants` keeps one row per id for ever. Onboarding is one `INSERT ... ON CONFLICT (id) DO UPDATE ... WHERE state = 'deleted'`. The `409` is the conflict that updates no row, never a read before the insert. Onboarding a deleted id again raises `generation`.
- **Events and outbox:** every accepted change writes, in the same transaction, an event in `tenant_events` and, when the repository must change, one `outbox` entry. A trigger refuses `UPDATE`, `DELETE` and `TRUNCATE` on `tenant_events`. No commit is written inside a request: the worker of Task 9 turns each outbox entry into one commit.
- **Rules:** the lifecycle rules live in `Domain/TenantRules.cs`, shared by the PostgreSQL registry and the fake registry of the tests.
- **GitOps writer** (`GitOps/GitCliWriter.cs`, Task 9):
  - Writes `tenants/<id>.yaml` with the `git` command line. Git runs with an argument list, never through a shell, isolated from the machine's Git configuration.
  - Every write starts from the remote head, which must be signed with the service's GnuPG key (`GitOps:SigningKey`), and every commit is signed with it.
  - The same file twice gives no commit. A rejected push is retried once on the new head.
  - It writes only on a head that its registry recorded: "The recorded head", below.
  - Suspension and purge are commits of `WriteTenantAsync` with `lifecycle` set. `RemoveTenantAsync` needs a `PurgeVerified`, the id of a `purge-verified` event of that tenant, and removes only a file already in `lifecycle: purge`.
  - Format and commit messages: `reference/gitops/tenants/README.md`.
- **Outbox worker** (`GitOps/OutboxProcessor.cs`):
  - Turns pending entries into commits, oldest first. It builds the file from the tenant's current row, then marks the entry processed and appends a `committed` event with the SHA, in one transaction.
  - A crash between the push and that transaction redoes the entry, which finds the same file and writes no second commit.
  - An entry that is left of a `deleted` tenant writes no file, and is closed with the event `outbox-closed`.
  - It runs only when `GitOps:Remote` is set, which also needs `GitOps:WorkDir` and `GitOps:SigningKey`.
- **After a disaster** (`Recovery/`; seen in unit tests and, for the cases of `reference/platform-recovery/RESULTS.md`, on the test bed on 2026-12-24; its ADR is not published yet):
  - `Recovery:Enabled` starts the service without outbox worker, reconciler and observer: it writes nothing to Git, starts no sync and no purge, and its API answers `503` to every change, with `Recovery:Contact`, which the mode requires. It does write its own schema at start.
  - *The recorded head.* **After a restore of the registry, start the service with `Recovery:Enabled`.** If that is forgotten, the service finds a head that its registry did not record, and writes nothing.
    - **The rule:** the service writes, and starts a purge or a sync, only while the head of the tenants repository, read for that write, is the one that its registry recorded (`repository_head`): the head that it last wrote on, or a commit that it was about to push on it. It is the one ordinary writer. Any other head means an older registry, another repository, or somebody else's commit. The log and `blocked` of `GET /reconciliation` name both commits.
    - **The way on:** after a restore, the comparison, whose `recovery apply` records the head at its end. Otherwise two different offboarders look at the head and name it in full: `POST /repository-head/confirmation`. It has to be the head that is there, signed by the service's key; the events `head-confirmation-asked` and `head-confirmed` say who and when. The second call counts within an hour of the first, and not after a push of the service or a restore in between; else it is a new first one. Two people, as for the `seal` of the promotion writer: with an older registry a wrong answer opens every tenant that was closed since its backup.
    - **When a person is needed in ordinary operation:** once at the upgrade of a registry from before this rule, after the last instance of the old version has ended, and again after a rollback to such a version; at an installation on a repository that already has a commit; after any commit by somebody else, also one with the service's key, which until 2026-12-24 the reconciler undid by itself; when the Git host comes back older; and when the registry's database loses its last transactions in a failover. Not at a restart, a crash before or after a push, a push that fails, or a rolling update. An empty registry with an empty repository starts by itself.
    - **Restore the registry whole.** The row holds the numbers that PostgreSQL gave to `tenants` and `tenant_events`. A restore that makes the tables again, as `pg_dump --clean` or a restore of the whole database does, gives them new ones, and the row counts no more; it does not see rows replaced in place, by a data-only restore or by `TRUNCATE` and `COPY`. So a registry is restored whole, and **after any other repair by hand, before the service starts, somebody deletes the row**: `DELETE FROM repository_head;`, so that two people have to confirm the head.
    - **What it cannot see:** a registry brought back with its numbers (a physical restore) together with a repository that is as old, and decisions that left no commit, such as a confirmation or a withdrawal of a purge. Only the comparison asks the clusters: the recovery mode is the rule after every restore, and this one a net under it.
    - The API goes on accepting requests meanwhile. They wait in the outbox.
    - Normal instances hold a lock in the registry's database together; `recovery compare` and `apply` need it alone, and refuse while one runs. An instance on another copy of the database is not seen.
  - `dotnet TenantManager.Api.dll recovery compare` reads the registry, the tenants repository with its history, the last known list, what each living cluster has, and the incident file; it writes a list for people, with every verdict, its reason, the date of each held purge, the old keys, the number of objects that were read of each kind, and who may sign, with their fingerprints. `recovery apply` writes it: it needs detached GnuPG signatures over that file by two different people of `Recovery:Signers`, makes the list again, and goes on only if it is the same byte for byte. Rows first, each only if it is as it was read, with its event; then the files, in one push on the commit that the list names. Each row's event names the keys that signed. After any refusal, or a kill, the way on is a new comparison.
  - *The records of the moves between hubs* are a source like the others, and **always asked for**: `--move-records store` reads the hub's own store with the settings `Moves:*`, `--move-records none:<name>` is a person who says that this hub has taken part in no move. The list that two people sign has that line. An empty registry cannot know it by itself, so nothing is guessed. Refused, because it is about the whole hub: a store that does not answer, or that lacks a head which the registry or the last known list saw, until two people say that it is whole again, and `none` where the settings have a store or any row, file or known list shows a move. **What is about one tenant closes that tenant and never stops the list**: "A doubt closes one tenant", under "Moves between hubs".
  - The records decide before the table. A stored `departure` closes the id at this hub (`departed`), whatever generation the registry, Git, the list or the cluster have, and no opening by name counts; after a purge the row stays `deleted` with the mark that the id has left. With `refused` the tenant is suspended until a person resumes it. At a target: `arriving` and closed, `refused` with its copy still to be seen gone, or, after `taken`, as the table says. A `copied` changes nothing.
  - **What is later is never read from the numbers of other hubs**: a move that was refused may have a higher one than the move after it. A tenant's lives at this hub are counted by this hub's own numbers. Within one life a departure without a `refused` means that the tenant left. A return counts only if the tenant came from where it had gone, by the generations that the records carry. Where the records do not show it, that tenant is in doubt.
  - An order to close that `departure`, `taken` or `refused` carries comes back with the tenant: `suspended` stays a suspension, and an offboarding is a held purge, with its date if the row has it, else with a whole grace period from the confirmation. It comes back also if a person had lifted it since and no copy can show that. The list names the record.
  - The last known list says in `departed` which ids have left. It can only close. A list from before it said so is no "no", and the comparison says that to those who sign.
  - A living cluster is read with `reference/platform-recovery/read-cluster.sh <kube context>`, new for every `compare` and every `apply`. A file that does not say that all five kinds were asked for is refused, because a kind that is missing looks like a tenant that was purged.
  - What a restored row says was *seen applied* is as old as its backup. A suspension keeps it only where its file stays and the living cluster says it too; otherwise it is `asked` again. A `ready` tenant whose file has to be written goes back to `provisioning`.
  - *Keys of nobody.* With `--transit-keys <file>`, which `reference/platform-recovery/read-transit-keys.sh <kube context>` makes, the list names each key
    in OpenBao's Transit that belongs to no tenant and to no move under way, with the reason: a refused arrival, a deleted tenant, a pair whose move has
    ended, an id that no source knows. **It only lists**: a person looks once more and deletes by name. A key whose tenant is undecided or in doubt is
    said to be open. The service has no access to OpenBao; the names come through a role that may list names and read no key.
    Without the option, the list says `KEYS NOT READ`. If tenants that live here have no key in the file, it says that this is not the whole list. The
    end of a refused arrival deletes its pair; the tenant's own key `tenant-<id>` stays, and until 2026-12-27 nothing named it.
  - Otherwise the comparison does not see OpenBao. `--registry-at` and `--openbao-at` say to which moment each was brought back: two known moments that differ are refused; an unknown one is a condition on the list, which names the deleted tenants whose keys may be back.
  - A closing by name in the incident file that does not fit (another generation than the one that wins, or one that nobody knows) blocks the list until a later order names the right one. For a tenant that has moved or is in doubt, `suspend` counts for the id: it closes whichever generation wins.
  - *A lost cluster.* When a person declares a cluster `lost`, every tenant on it is marked `gone` and closed, an active one too: a cluster built new has empty databases under the same names. The list says it of each and gives the count. `POST /data-restorations` `{ tenants: [{ id, generation }] }` (`offboarder`) records up to 500 restores in one step, all or none; there is no "all". A recorded restore answers the loss of that incident, also in a second run; the same cluster lost in another incident marks its tenants again. Not exercised on a cluster.
  - *Who does what after a lost cluster:*

    | Who | Does | May not |
    |---|---|---|
    | The two who compare | Declare the cluster `lost`, make the list, ask, sign it | Sign alone; open by name, in the incident file, a tenant whose restore is recorded |
    | Who restores (ADR 0016) | Brings back the data of each tenant and checks it | |
    | An offboarder | Records the restore, each tenant with its generation: `POST /data-restorations` | Resume those tenants, also with the role `operator`: `409` |
    | An operator, another person | Resumes each tenant, one by one, with a token of their own: the only way to open it | Record a restore |

    Persons are compared by the subject of their token, exactly: it is the same in every token and with every role, and a token whose subject is empty or has space around it is refused. One person with two accounts is two subjects, which only the identity provider can prevent. The rule ends when the observer has seen the tenant `ready` again. Until then no opening by name in the incident file counts, whoever wrote it: the file is written by hand and cannot prove its author. The list says so, and who recorded the restore.
  - *The product after a new hub*: an Application made new over living objects has no sync of its own yet. As soon as it is `Synced` the API shows as `product` the chart that Argo CD compared, with `since` as the time when the Application was made; no sync is needed. While it is not `Synced`, and until its first sync, the API shows no `product` for that tenant and does not report it as overdue (`Observer/ClusterModels.cs`, `ApplicationState.Parse`).
  - *Data gone.* A purge may have dropped the database before it was held, and the first sync makes an empty one again. The row keeps the mark `gone`, or `unknown` when nobody can tell, from the registry, the last known list, or the cluster. A tenant with it is not resumed, nor opened by name. **A tenant that every copy calls active gets it too, and is closed, if its living cluster does not have it, has only leftovers, or shows its database dropped or no longer declared**: it was purged after the last copy, or never applied. A `Database` object that is there and not reported as applied closes nobody; the list has a note. A person who looked answers an `unknown` with the order `data-there` in the incident file; only `data-restoration` answers a `gone`.
  - The rule is in `Recovery/Judgement.cs`. A test compares it on every combination of voices with the number and hash that the design's model gives, and `task platform-recovery:model` compares those with the model itself, `reference/platform-recovery/model/`, about 10 seconds.
  - A *held* purge is a mark in the row (`purge_held_*`, `purge_not_before`). The table's checks refuse any change of state that would lose it.
  - *Known limit*: a tenant suspended while a tier change copied its data keeps its SecretStore, which its move needs. If its OpenBao role is gone after a recovery, its sync does not end. Such a tenant blocks the list until a person decides, and the case was not exercised.
  - `reference/platform-recovery/t2.sh` is the trial. It passed on 2026-12-24 on commit `65293e7`, and again on `50d017b` after the changes that a review asked for; `RESULTS.md` next to it says what each run saw.
- **Moves between hubs** (`Moves/`, `Domain/TenantRules.Moves.cs`; ADR 0018, proposed). Built: the signed records, the store, the
  rules, the API, and the reading of the records after a recovery. The reader of the cluster
  (`KubernetesMoveCluster`) runs with the observer; without it every step that needs a Job's result answers `503`. It ran on the cluster `cad`
  in both halves of a move (`reference/provider-migration/RESULTS.md`), with one hub real at a time. See "Moves between hubs" below.
- **Row version:** a trigger raises `tenants.version` at every update. The observer and a recovery write only on the version they read. The outbox worker and the reconciler push a file only while its row is at the version it was made from, and hold the row meanwhile: a request for that tenant waits for the push, at most 20 s, so a closing always lands after an older opening.
- **The password in `GitOps:Remote`** reaches `git` as a header in its environment. The address without it is what arguments and clones hold.
- **Class** (`Domain/Tenant.cs`, `TenantClasses`): `customer`, the default, or `internal`. Set at onboarding by the same role, in the event `onboard`, and never changed: no call does. An internal tenant is in the ring `internal` and in no other. `internal` with tier `premium` is refused, at onboarding and as a tier change: ADR 0009 has one internal stamp, "the internal units' cluster", shared, and dedicated clusters for premium customers only, each updated in a window after everybody else.
- **Release ring** (`Domain/Tenant.cs`, `Rings`; ADR 0009). Kept in the registry and written in the tenant file, where the release writer reads it.
  - Default: `internal` for an internal unit, `premium` for tier `premium`, otherwise `standard`.
  - A standard customer may ask for `early`. Refused: a ring later than the default, so `premium` without a dedicated cluster; `internal` for a customer; and any earlier ring for a premium tenant. ADR 0009 does not name that last case in its rule on rings, but it leaves no room for it: "a premium tenant never receives a build still in rollout", and `early` is "standard tenants that opted in".
  - An operator changes it; the event `change-ring` holds who, when, `from` and `to`. What the tenant runs does not change: the next release follows the new ring.
  - A tier change sets the default of the new tier, unless the tenant's ring is an earlier one that the new tier allows. From standard to premium none is, so `early` ends there.
  - Rows of an older registry get the default of their tier when the schema is applied, without a setting: it follows from what they hold.
- **Placement:** `Placement:StandardCluster` and `Placement:PremiumCluster` (`{id}` replaced) name the cluster of a **new** tenant. The file is made from the tenant's row alone, so another setting rewrites no file and moves nobody. Until 2026-12-23 it moved every tenant of the tier.
- **Tokens:** either `Auth:Authority`, the platform's OIDC provider, or `Auth:SigningKey` (base64, 32 bytes or more) with `Auth:Issuer` and `Auth:Audience`, which the proof generates for each run and keeps off disk. Roles come from the `role` claim and the subject from `sub`. How roles arrive from Keycloak (ADR 0007) is not wired yet.
- **Settings:**
  - `ConnectionStrings:Registry` is required: without it the service refuses to serve.
  - `Registry:ApplySchema` applies `Registry/schema.sql` at startup, unless the table `registry_schema` says that this very text was the last one applied and the tables still have the shape that it left, which an older dump restored over them does not: then the start takes no lock on the other tables. An upgrade locks `tenants`, `outbox` and `tenant_events` for its duration; with an older instance still running, it waits for that one's push, at most 20 s, and other requests wait with it. A migration tool is the database-release topic's choice.
  - `Registry:Migration:Env`, `:StandardCluster` and `:PremiumCluster` (`{id}` replaced): the environment and the cluster of the rows of a registry made before these were stored. They have no default. With such rows and without them the service does not start, and names the setting; the schema change is rolled back. Give the cluster that the tenants' files name today: another one would move them. After the start every file differs from its row, because it gains `env` and `ring`: the reconciler writes them back and the tenants go through `provisioning` again.
  - `Offboarding:GraceDays` defaults to 30 (CP-D7). The proof sets it to 0. It counts from the approval, which fixes the date: a later change of the setting does not move it.
- **Observer** (`Observer/`, design D7, D9, D10; ADR 0012). Every `Observer:PollSeconds` (10) it
  looks at the tenants in `provisioning`, `migrating`, `failed`, `suspended` and `deleting`, at a `ready` one whose logins wait, and at
  the product of every tenant:
  - *Two Applications*, `tenant-<id>` for the platform's part and `tenant-<id>--product` for the product's
    (`Observer:ProductsProject`; empty, there is one for both). Every rule below asks for both, and one that is not there is
    pending. One step asks for the platform's part alone: `product-opened`, after which the file loses `productWaits`.
    With it empty and `Logins:Enabled` on the service does not start: nobody could close a tenant with logins.
  - *Applied* means: the Application is `Synced` and `Healthy`, shows no `ComparisonError` and no `InvalidSpecError` (a commit
    whose signature is refused leaves `Synced` as it was), the tenant's file at the commit that it compared is exactly the
    expected one, and no operation is asked for, runs or has failed. None at all is fine: over living objects that are as Git says, a
    new Application has nothing to do. And the Job in `provisioning` rendered from the current tenant
    file (labels `tenant.cad/generation`, `tier`, `lifecycle`, `move` and, with a list, `logins` and `logins-request`; one Job per state,
    `provision-<id>-<digest of the state>`) completed after the Application was created.
    While suspended no Job is rendered.
  - *A list of logins* that waits (`ready`): asked of the platform's part alone. Applied, the service writes the second file, which
    names no login that leaves, and once that is applied too the event `logins-settled`. A failed Job, or 30 minutes, gives `logins-late` once.
    After a recovery of the platform every list waits. A suspended tenant with one is not stopped for a move (`409`) until it was resumed once; its
    suspension and its purge go on. That is accepted on purpose.
  - *A suspension is applied* when both Applications are settled in the same way, **and** the tenant's file at the commit that Argo CD compared
    (`status.sync.revisions`, the source with `ref: tenants`) is the suspended one. Without the last
    part the state before the suspension would pass: the Application stays `Synced` until Argo CD
    has read the commit. The service reads that file from its own clone. It then writes the event
    `suspension-applied`. After 30 minutes without it, it writes `suspension-late` once and the
    tenant stays `suspended`: `failed` would write its file back as active. **Applied does not say**
    that every Pod has ended (a terminating Pod does not count for the health of its Deployment) nor
    that no statement still runs in the database.
  - *Purge* (`suspended` with a `purgeAfter`): once the suspension is applied and the date has come,
    also when the date is that of the approval, **and no Pod is left in the tenant's namespace**, the tenant goes to
    `deleting` with the event `purge-started`, and the outbox writes the purge. A namespace that ends takes its network
    policies away without waiting for Pods. If a Pod stays, or the list cannot be read, nothing starts; after
    `Observer:PurgePodsLateMinutes` (30) the event `purge-waits-for-pods` and an `ALERT` in the log say so, once. There is no
    switch to go on: a person ends the Pod.
  - *Held*: see "A closed window".
  - *How it learns the Job's verification without giving the Job a registry
    credential*: the Job exits 0 only when every postcondition it checks holds, and
    Kubernetes records that as the Job's completion. The observer reads the Job, its
    labels and its completion, with a read-only Role. The Job writes nothing about
    itself anywhere. The Jobs are plain resources of the Application, not Argo CD hooks:
    see "Found and fixed" in `RESULTS.md`.
  - `provisioning`, `failed`: applied → `ready`. `migrating` in phase `close` → `copy`, or the call-off; in phase `copy` →
    phase `retire` and one more commit; phase `retire` → no phase and one more commit;
    no phase → `ready`.
  - `failed` at once when the Job of the current state failed, or when a sync that
    finished after the registry changed failed (Argo CD reports `Failed` only once its
    retries are spent); otherwise after `Observer:FailedAfterMinutes` (30, D7, CP-D18;
    for a premium tenant a setting of the proof, Q22) from the change. Not for `suspended` or
    `deleting`, and not while the tenant is held: the 30 minutes start again when the window opens.
  - `deleting`: when the purge is applied, it writes the `purge-verified` event (its
    detail names the Job, its uid and completion time, and the revisions), then calls
    `RemoveTenantAsync` with that event and writes `file-removed` with the commit. When
    both Applications, the namespace and every PersistentVolume claimed in it are gone,
    it moves the tenant to `deleted` with the event `deleted`, whose detail is the
    evidence record: requester and approver, purge commit, removal commit, the purge
    verification, what was verified absent, the date, and that no backup is
    configured in the proof.
    What is still there after `Observer:DeletionLateMinutes` (30) is reported once, `deletion-late`: a deletion waits for the
    retries of a failed sync, 16 minutes were seen. The same event, with a `reason`, reports a purge that is not applied that long after `purge-started`.
  - Rights: get, list and watch on Applications and get on the AppProjects `tenants` and `products` in `argocd`, list
    on Jobs in `provisioning`, list on Pods in each tenant's namespace (bound by the tenant chart), get on namespaces, list on PersistentVolumes; and one write, below.
- **A closed window** (`Observer/SyncWindows.cs`; TR-D25). *How the service learns of it*: it reads the
  sync windows of both AppProjects and evaluates them. They have to match both Applications of a tenant alike, so a window names
  `tenant-<id>` and `tenant-<id>--product` in both projects. Where they do not, the closed one holds a tenant that is being opened, but a
  release runs whenever the product's is open: the log names each such tenant once, and `held` says nothing of it. The Application does not say it: in Argo CD
  v3.6.7 the controller only logs "Sync prevented by sync window" and leaves the Application
  `OutOfSync` without a condition (`controller/appcontroller.go`). The evaluation follows that version's
  code (deny before allow, `manualSync`, time zones, the matching rules, robfig/cron schedules); 20,000
  random windows gave the same answer as the Go library. A pattern with `[` or `{`, which it does not
  read, or a window that is not valid is an error in the log, never an open window. The exception: a
  sync that had already begun when the window closed does show it, in the message of its operation.
  A tenant that has something to apply behind a closed window, in one Application or both, is held.
- **The sync that the service starts** (`Observer/LimitedSync.cs`, `KubernetesSyncStarter.cs`; PG-D11).
  In a closed window whose `manualSync` is true, for a tenant that is being suspended or purged, and
  for nothing else. The limit is the function `LimitedSync.For`, the only way to make the request: it
  answers for these two states only, and only if the file that Argo CD has compared is the suspended or
  purged one, because a sync also applies a release that waits, which is harmless only while no
  workload and no migration is rendered. The sync names the compared revisions and does not refresh them
  on a retry. Each of the two Applications that needs one gets its own. The test `AResume_ATierChange_AndARelease_NeverStartASync` fails if any other state
  passes. The event `sync-started` records reason, window and revisions. It cannot help when another
  sync of the tenant began before the window closed: that one waits for the window, and so does the
  suspension.

  **What the right to start a sync allows** to whoever takes over the service or its token:

  | | Alone (`patch` on Applications) | With the admission policy of the chart |
  |---|---|---|
  | Applications concerned | Every one in the namespace `argocd`, of every project | Those of the projects `tenants` and `products` |
  | What can be changed | Everything: source, project, destination, status, finalizers. In practice, any object that any project allows | Only `operation`, when none is waiting |
  | Which sync | Any revision, any manifest given inline | A sync of the revisions that Argo CD has compared, with the Application's own options |
  | When, and for whom | Any time, any tenant | **The same: any time, any tenant.** A waiting release can be applied outside its window, with its migration |

  The last row is what no policy can take away, because the API server does not know which tenant is
  being suspended. That limit is in the service's code. The policy is
  `ValidatingAdmissionPolicy` `tenant-manager-start-sync`; if it were removed, the first column holds.
  The service could already do more with its other credential: it writes the tenants' signed files.
- **Tier change** (design D10, from `standard` to `premium` only), of a tenant **without a product**: four commits,
  each waiting for the observer.
  0. `productWaits: true` (phase `close`): the door is shut first, and only then the service looks whether a product is
     behind it. It goes on when both Applications are applied at the placeholder chart, compared later than the commit by
     more than Argo CD keeps what it read (`observer.closeSettleSeconds`). Another chart, a failed sync or 30 minutes end the
     change here (event `tier-change-called-off`): nothing was frozen, and tier and ring never changed. The field stays in the file until step 3.
  1. `move: "standard-to-premium"` (phase `copy`): the source stays as it was, with its
     marks; a Job `freeze-<id>-<digest>` (wave 4) makes new sessions of the tenant's database read-only
     and ends the role's other sessions; the tenant's own CloudNativePG cluster is
     created by importing the database (`initdb.import`, type `microservice`) from the
     frozen source with the credential delivered to the namespace; the provisioning
     Job compares every table's row count on source and destination, then writes the
     new cluster's credential to OpenBao. External Secrets delivers it within its
     refresh interval (1 minute).
  2. `move: "standard-to-premium-retire"` (phase `retire`): the source objects lose
     their marks, a Job closes the source database and ends its sessions, the database is declared absent and the role's reclaim policy becomes
     `delete`; the Job verifies the source database is gone (SQLSTATE 3D000).
  3. No `move`: the source objects are no longer rendered and are pruned; the role is
     dropped. The observer then sets `ready`.
  The rollback window between cutover and retirement is 0 in the proof.
  The freeze stops well-behaved writers: a client that sets
  `default_transaction_read_only` off in its own session could still write.
- **Reconciler** (`GitOps/TenantReconciler.cs`, design D3). Every
  `Reconciler:PeriodSeconds` (150 in the proof) it reads the head of the tenants
  repository in a clone of its own and compares it with the registry:
  - a tenant in `provisioning`, `ready`, `migrating`, `suspended` or `failed`, with no
    outbox entry pending, whose file is missing or differs gets the file written back
    (commit `tenant(<id>): restore`), once the same difference was seen in
    `Reconciler:Confirmations` (2) rounds in a row; a `ready` or `failed` tenant goes
    back to `provisioning`, so the observer must see it applied again;
  - it never removes a file and never purges; a file without a live registry row is
    reported (`GET /reconciliation`, and a warning in the log);
  - on a head not signed with the service's key, or not recorded by the registry ("The recorded head", above),
    it writes nothing and reports the head. So a file that somebody removed or changed in a commit of their own
    comes back only after two people have confirmed that head.
  - The design proposes a 30-second period. The proof uses 150 seconds and two
    confirmations, so the restore comes at least two rounds after a loss, and after the confirmation. A8 needs that:
    it must see the Applications of the removed files deleted before the files come
    back. With 45 seconds (run of 2026-12-07) the restore came 54 s after the push,
    while Argo CD was still deleting the Applications. Argo CD started the deletion
    40 s after the push and removed one sync wave about every 5 s. The restore still
    falls within two periods. In production a shorter period limits what such a
    deletion removes: the objects without protection marks (NetworkPolicies, quota,
    `SecretStore`) are gone until the file is back.
- **Who ends the sessions before a purge.** A statement that is running when its Pod ends runs on, and
  one is enough to block `DROP DATABASE` (measured, `reference/gitops-promotion/RESULTS.md`). At purge
  the tenant chart renders a Job `end-sessions-<id>-<digest>` between the role and the database; also in the retire phase of a tier change, for the source. It sets timeouts of a millisecond on the database, so that a new session does not last, and ends the role's sessions; the role can set the timeouts aside for its own next session, so a Job killed at any point is finished by the next attempt. It holds
  the smallest right that does it: the tenant role's own credential, which the provisioner may
  already read, because the role owns the database and PostgreSQL lets it end its own sessions and nobody else's. The
  alternative, a role with `pg_signal_backend`, reaches every tenant of the server. tenant-manager gets
  no database right. The role may log in again from the start of the purge, for this Job and the last
  one; the workload stays at zero. A suspension alone does not end a running statement: refusing the
  login lets an open connection go on, writes included.
  A tenant suspended in the retire phase of a tier change, which is also how its offboarding begins, keeps
  its source database until the resume or the purge, because the Job needs a login; the purge drops
  both databases and its last Job verifies that the source is gone.
- **Known gaps with this layout:**
  - Internal tenants go to the cluster of the standard tier: `Placement` has no setting of its own for the
    internal stamp. The synthetic tenant of ADR 0009 can be made as an internal tenant, but nothing
    tells it from an internal unit or gives it its behaviour.
  - `early` is not checked against the two conditions of TR-D21, never a regulated tenant and at most 10%
    of a stamp: the record does not hold the first, and the second is not built.
  - **A tier change of a tenant with a product is refused.** Until the split it ended with the product at a server whose database was
    gone. Changing the tier with a product is a piece of its own (ADR 0012).
  - The sample product connects to the shared database only, so it does not serve a premium tenant.
  - An offboarding approved before `purgeAfter` existed is never purged: a person has to look at it.
  - A purge has no deadline.
- **Not in the API yet:**
  - cancelling an offboarding during the grace period (an operator cannot lift that suspension);
  - the move from `premium` to `standard`;
  - a deadline for `deleting`;
  - Argo CD's notification webhooks as a faster signal for the observer (D7).

## Moves between hubs

Two hubs that never talk give a tenant from one to the other with small signed files that a person carries. What must not
happen is refused by the services, for whoever calls them. Off unless `Moves:Hub` is set; **do not set it before the tenant
chart, the product charts and the release writer know the fields of `reference/gitops/tenants/README.md`**.

**The records.** One text of `name: value` lines, then one armored GnuPG signature. A line that is missing, unknown, doubled or
in another place refuses the whole file. `<generation>` is always the target's.

| Record | Signed by | Name in the store | Says also |
|---|---|---|---|
| `arrival` | Target | `<id>/<generation>/arrival` | `build`, `key` |
| `copied` | Source | `<id>/<generation>/copied-<stop>`, `copied-rehearsal-<n>` | `left`, `made-in`, `result`. It gives no right: it names the files that the target may open |
| `departure` | Source | `<id>/<generation>/departure` | `left`, `tier`, `class`, `ring`, `build`, `lists`, `result` |
| `taken` | Target | `<id>/<generation>/taken` | `departure`: the hash of the departure's text |
| `refused` | Target, or two people with the emergency key | `<id>/<generation>/refused` | `departure`, or `none`; by two people also `shut-out-by`, `shut-out-by-second`, `shut-out-proof` |
| List of ids | The hub that stops onboarding | `_ids/<number>` | Every id of its registry, deleted ones included |

`result` is the hash of the one line that the Job at the source ends with (`move-result/1 ...`). It has to name lists, sealed
fields **and dump**, each once. The erasures of the source travel in the sealed file, so the same hash covers them; a line may name them too.

**The calls** (`operator`, unless it says otherwise). Each step may be called again: it goes on where it stopped.

| Call | At | What it does |
|---|---|---|
| `POST /tenants/{id}/move/arrival` | Target | Gives the generation. Every field is required: `from`, `sourceGeneration`, `build`, `displayName`, `env`, `tier`, `class`, `ring`, `encryptedColumns` (a list of `schema.table.column`, empty if there are none). After a recovery the same call says the columns again, which no record has |
| `POST /tenants/{id}/move/arrival/record` `{ publicKey? }` | Target | Takes the public key from the Job that made the pair, then signs and stores `arrival`. A key in the call is only compared |
| `POST /tenants/{id}/move/rehearsal` `{ generation, encryptedColumns }`, `DELETE` | Source | Begins and ends a rehearsal, for the stored `arrival` of that generation. The state does not change. Only a tenant that is `ready` |
| `POST /tenants/{id}/move/stop` `{ generation, encryptedColumns }`, `DELETE` | Source | Stops the tenant for the stored `arrival` of that generation, whose key the Job seals for; calls that off |
| `POST /tenants/{id}/move/copied` `{ to, generation, stop }` or `{ ..., rehearsal }` | Source | Signs which files the Job of that very stop or rehearsal made |
| `POST /tenants/{id}/move/departure` `{ to, generation }` | Source | Signs `departure`. From here only `refused` brings the tenant back |
| `POST /tenants/{id}/move/acceptance` | Target | Accepts, stores `taken`, and only then opens. **No way back but a second move** |
| `POST /tenants/{id}/move/refusal` | Target | Gives the tenant back, once its copy and key pair are seen gone |
| `POST /tenants/{id}/move/return` | Source | Takes it back with the stored `refused`: suspended, until a person resumes it |
| `POST /move-records` `{ record }` | Both | Takes a file from the other hub: stored first, then acted on. Only one that this hub waits for |
| `GET /move-records/{id}/{generation}/{record}` | Both, any role | The signed file, to carry |
| `POST /tenants/{id}/move/arrival/agreement` `{ from, sourceGeneration }`, called twice | The hub that it left, two `offboarder`s | Two people agree to one arrival back, whose preparation removes the copy that is still here. They are told that it is lost even if the return is refused |
| `GET /tenants/{id}/move/highest-generation` | Source, any role | The highest generation that this hub has used or seen for the id, whoever gave it. The target gives it as `sourceGeneration`: the source takes no `arrival` that is not above it |
| `GET /tenants/{id}/move/jobs` | Both, any role | The Jobs of the tenant's moves, and why one of them refused. Only shown: the service tries nothing again. A refused acceptance leaves the product off |
| `POST /id-lists` `{ to }`, `POST /id-lists/received` `{ record }`, `GET /id-lists/{number}` | Both | Hands the right to onboard to the other hub |

`409`: refused, with the reason. `503`: the store, the cluster or the head of the tenants repository cannot be read, so nothing was decided.

- **A move of more than a day is reported**, at both hubs, once: the event `move-late` and an `ALERT` in the log after `Observer:MoveLateMinutes`
  (1,440), and `move.underWaySince` and `move.late` in the API. It is only a report: nothing is called off, and nobody is closed.
  - *Under way*: from the preparation, the stop or the rehearsal until nothing of the move is at this hub: called off, answered (source), or its files
    gone after the acceptance or the refusal (target). A tenant accepted while it was closed counts until its first resume: its files are here until then.
  - *Since when*: the hour inside the signature of `arrival`. It is the first record of a move, the same file in both stores, and is never written anew;
    a `copied` is made again with every stop. So a restart, or a registry from a backup, does not set the time back. The records' text has no hour, and
    the event names what was counted (`countedFrom`). Before the key pair is made nothing is signed: then it is the registry's own event.
  - The hour is that of the hub that signed. *Limits*: a registry that lost the event says it once more. A tenant in doubt, or a hub that stops, has its own alert and not this one.
- **An order to close** is written down in every state. In `departing`, `prepared` and `arriving` it is accepted, and the move carries it.
  Where the tenant is at the other hub the answer is `409` and names that hub; the API shows it as `move.notInForce`, and the event kind ends
  in `-not-in-force`. An offboarding at a hub whose tenant was taken is of the copy that is left there, and the answer says so.
- **What does not move.** A tenant is not stopped for a move while this hub knows something that no record carries: data gone or unknown, a
  restore that nobody else has confirmed by a resume, an open offboarding request, a purge that waits or has a date, a change of tier.
- **An order ends a rehearsal** in the same decision. The tenant file of a closed tenant never has one.
- **A return** needs the name of the database that is still here. If two offboarders agreed to that very arrival, its preparation removes the
  old database and its credential, and `arrival` is signed only when both are seen gone. This hub's Transit key of the tenant stays, and so do
  the backups that it opens. Nothing else ends a grace period early: the ordinary purge waits its days, then deletes the key too. If the
  return is refused, the tenant is `departed` again, with its old purge date and without the copy.
- **What a Job said** is read with the service's own account: `list` on Jobs and Pods in `provisioning`, `get` on the Application. A Job counts
  only with Argo CD's tracking id of `tenant-<id>` (of `tenant-<id>--rehearsal` for the source's half of a rehearsal), and its result only from the one Pod of that very Job that
  succeeded: one whole line of JSON in the termination message. Missing, cut, with an unknown field, of another generation or stop, or from a Job that
  failed: no result. The observer reads the provisioning Jobs by the same rule. *Limit*: whoever may make Jobs in `provisioning` can write the
  annotation too; only the right to do so and the fence keep them out.
- **A return, step by step:** the file says `prepared` and `oldCopy: true` until the Job that removes the old copy has succeeded and Argo CD is
  synced and healthy at that very file. The observer takes the field out, and only then the key pair is made. A preparation that is given up before is `refused` with the same field, and the removal goes on. **Any refused arrival that had a database already has it removed in the same way** (D5d): `oldCopy: true` beside `refused` and `arrivalChart`; once it is seen gone the file has neither, and only then the key pair is deleted and `refused` is signed.
- **After the acceptance** the tenant file says `accepting` until the provisioning Job of the acceptance is seen to succeed; for a tenant
  accepted while closed that is at its first resume. A Job that failed or refused leaves the field, and `move/jobs` shows why. Until then the
  tenant is not stopped for another move.
- **The target accepts with two results** of its Jobs for this very stop: `in`, equal lists and every field open; `erasures`, every erasure
  of the source is on the list of this hub. Both name the same `source` and the same file of erasures, by its hash.
- **The emergency refusal** is put into the target's store **first**, by hand, and brought to the source only if that store took it: a store
  that has `taken` refuses it.
- **Numbers that another hub or a person chooses** are bounded, because a number is stored for good and the next one has to be above it. A
  generation is at most 1,001 above the highest that the source knows, and a typed `sourceGeneration` at most 1,000 above the highest at the
  target. *If a target is really that far ahead*, the source refuses its `arrival` and stores nothing. Then two people read
  `highest-generation` and the events of the id at both hubs. A mistake of the target cannot be taken back there: the tenant goes to another
  hub, or waits. If the number is right, `MaxStep` is raised for this case in a reviewed change of the code at both hubs, and put back
  after the move. That the target has such a number is no reason by itself. The number of a stop counts for one arrival only: after a bad one
  the target refuses the arrival and prepares another.
- **The records are a third witness before every write.** Registry and Git can come back together from before a departure; then their heads agree.
  So the service compares its rows with the record store at every call that writes, before every push, and in every round of the observer.
- **A doubt closes one tenant, never the hub.** A row that is behind the records, a record that a row knows and the store lacks, records that contradict
  each other, or a file in the store that cannot be believed: that tenant is *in doubt*. The API answers `409` for it, with the reason and the way out; no file of
  it is written, no sync, purge, refusal or removal of an old copy is started. Every other tenant goes on. `GET /tenants/{id}` shows a doubt that a
  comparison has written, in `move.doubt`.
- **The whole hub stops** (`503`) only for what is about the whole: a head of the tenants repository that this registry did not record, a record store that was never
  read and does not answer, one that lacks the head that this registry saw last, or a list of ids in it that cannot be believed. Then nobody knows whose record is
  gone. Two people end it: they confirm the head, or say in a recovery that the store is whole. The three calls that are about **every** id, the list of ids for the other hub,
  the last known list and a new tenant, wait also while any row is behind its records: that registry came back from an older copy, and the ids that it lost show nowhere. An id with records and no row counts as that, whatever else is wrong with its records, and the list of ids names every id that the records know.
  An id of which only a record is left gets a row at the comparison: suspended, its data not known.
- **An order to close always passes**, `POST /tenants/{id}/suspension`, also for a tenant in doubt and while the hub stops. The file that is there is written with
  `lifecycle: suspended` and without a rehearsal, whatever else waits for this tenant; the rest waits. It is written also on a head that the registry does not know, and does not make it
  a known one. **It is never refused because it cannot take effect yet**: Git away, a head without the service's signature, or no file of the tenant there. Row, event and outbox entry are written, `202` says in `note` that
  the order is not in force yet, why, and how to close by hand meanwhile; it goes out by itself once the file can be written. For an id without a row, while the hub or that id is in doubt, the order is written down for the id, and closes the tenant when a comparison finds it, whether or not it ever moved; the list names an id that no source knows. The comparison counts the order for the id, not for a generation.
  A hub without `Moves:Hub` is not concerned, unless its registry has a row of a move or has
  seen a store. *Limit*: if the settings are gone too, and the registry is from before the first move, nothing tells it. *And* Argo CD applies a file
  that came back whatever the service says: it stays off until the comparison is written (runbook of the platform recovery).
- **Whether something was done is read from the thing itself, never from a trace of something else**: an event from the events, a mark from the row, a
  record from the store. So a call that was killed anywhere, or comes again, does what is still missing and nothing twice.
- **The order that a refusal carries** marks a source that is stopped for that very arrival. Any other refusal, an old one that is shown again too,
  changes no row: event `refused-with-order`, an alert, and the answer says that the order is not in force here.
- **A record that is lost here** comes back from the other hub: `GET /move-records/{id}/{generation}/{record}` there, then
  `recovery add-record <file>...` here. Only the signature counts. A record that this hub signed
  and never handed over is in no other hub: the registry keeps every signed file of its own (`move_papers`). A comparison writes none of them: its list names
  what the store lacks, and the writing of the signed list puts it back. `taken` never: only the other hub can tell whether a `refused` for it exists. If one does, it is
  brought here, and the arrival ends, also for a row that was accepted: its copy is deleted with everything that was written here since. If the head
  of the store is not the one that others saw, two people say by name that it is whole again, and that no signed file is on its way with a person: `--move-records "store:<name> and <name>"`.
- **What the comparison makes of the witnesses**, each older, lost or of now. `MoveWitnessTests.cs` plays twelve moves, lets the disaster come at every moment of each, and tries every
  combination; *in doubt* means: on the list with `DOUBT`, written as closed, with nothing of it deleted, and the list goes on.

  | The tenant | Store has it | Store lacks it, and another witness knows it | Nobody knows it |
  |---|---|---|---|
  | Left | `departed`, whatever the others say | In doubt: row, file `departed`, list `departed`, or a later life anywhere | The table of the platform recovery: nobody can tell |
  | Came | It lives here; the table decides | In doubt: it lives in a generation that was arriving, or has a chart of another hub, without `taken`. **Never taken for an arrival, whose refusal deletes the data** | In doubt, if its cluster has the generation |
  | Came back | The later record counts | In doubt, as for *Came* | As for *Came* |
  | Was refused | `refused`, or `departed` again with its old purge date | In doubt: a file `refused` with a chart, without the `arrival` | As for *Came* |

- **How a doubt ends**, and nothing else ends it. *Its record comes back* from the other hub, or from this registry. *Or two people say that the other hub has none, and that none is on its way*: each gives the
  order `no-move` with their own name for the tenant and the generation that the list says. That is a statement about now, and a signed file may still be in somebody's pocket. So it is enough only where a file that comes late does no harm:

  | Missing | Late, it could | So |
  |---|---|---|
  | `departure` of this hub | be accepted there, while the tenant is opened here again | The other hub **refuses that arrival first**, and its `refused` is brought here. Every arrival there that waits for a departure needs one. Then `no-move`; the late file is turned away |
  | `taken` of this hub | meet a `refused` that comes late there, and the tenant is open at both | `no-move` ends nothing yet: the writing of the list hands out a signed `taken`, `<list>.<id>-<generation>-taken`. **The other hub takes it**, and the file comes back from there with `add-record`. If that hub turns it away, it has a `refused`: that comes here, and the arrival ends |
  | `refused` of this hub | be used there, while the arrival is accepted here | This hub refuses again, and never accepts. A file or a list that says `refused` is such a witness, unless the row itself still waits to store it |
  | `arrival` of this hub | stop the tenant at the source, which waits for a hub that gave the arrival up | Nobody opens anything. The arrival is given up here, held if a cluster has something of it. The source ends it with the emergency refusal |
  | `copied` | name files | It gives no right |

  *Only a cluster has the generation*: `no-move` says besides that the other hub has never used or seen the id. If it has, and has no `arrival` of it, two people order `never-here`: the generation is given up, and held.
  *Nothing but a file in the store that cannot be believed speaks of an id*: two people order `never-here` for generation 1. The id is barred for ever, and nobody else waits for it. For any other tenant a file in the store that cannot be believed has no way by name: the store is made again
  with the records of the other hub, and two people say that it is whole. In every case a person resumes the tenant afterwards.
- **What is kept meanwhile.** The row keeps every reason, the names of the missing records too (`hub_move.Doubt`), and so does the last known list, because the witness itself may be gone by then.
- **No list and no order to close begins a removal.** For a tenant in doubt the comparison writes the file closed and without `oldCopy`, its stop, a rehearsal, and the words `prepared` and `refused`. For the others it leaves `oldCopy` out, unless the file has it already: the reconciler
  writes it once the service is back to normal. An order to close in normal mode takes `oldCopy` and a rehearsal out, and leaves the rest, because that file may be the only witness.

- **After a recovery** the records are the witness: "After a disaster", above. An id whose record says that it left, or is arriving, is not
  onboarded either, whatever the registry says.
- **The numbers of stops and rehearsals** come from the clock (seconds since 2026-01-01), and are always above the last. So a registry that
  was brought back never gives a number twice, and the lists of a stop that it forgot never count again.
- **Two hubs at a time.** `Moves:Peers` has one entry; the service does not start with two. The next pair begins when everything with the first
  hub is closed. Then that hub goes to `Moves:Former:<n>`, with `ClosedBy`: two names. The service looks too: it refuses a move or a list with
  the new hub while an arrival with a former one has no answer, or while its full list of ids, and with it the right to onboard, is not here.
  The next list that this hub signs has the ids of both. Of a former hub only an answer is still taken.
- **Settings:** `Moves:Hub`, `Moves:Peers:0:Name` and `:Fingerprint`, `Moves:Former:<n>:Name`, `:Fingerprint` and `:ClosedBy:<n>`,
  `Moves:OnboardsFirst` (the same value at both hubs; for a later pair the hub that has the right then),
  `Moves:EmergencyKey`, `Moves:StoreRemote`, `Moves:StoreWorkDir`; `Moves:SigningKey` and `Moves:GnupgHome` are those of `GitOps` if not set.
  A peer's key never goes where Argo CD looks for the key of commits.
- **The store** is a Git repository with a hook that only takes new records: `reference/provider-migration/store/`.

## Tests

Two levels:

| Task | What | Where it runs |
|---|---|---|
| `task services:test` | HTTP contract with a fake registry: validation, roles, `401`/`403`, lifecycle rules, outbox entries, events, the reconciliation report. The GitOps writer and worker on a bare repository made with `git init --bare` and a GnuPG key generated per test class: signed commits, no-op rewrite, rejected push retried once (twice is an error), refusal on a head unsigned or signed by another key, removal only after a verified purge, crash between push and completion, restore. The observer against a fake cluster (readiness, the Job of another tenant file, the deadline, the phases of a tier change, a suspension asked and applied, the order of suspension, grace period and purge, a tenant held by a window, which sync may start, the product, the release ring and its refusals, the example tenant files against the service's own output, purge verification and deletion evidence); the request that starts a sync; the evaluation of sync windows; the Application and Job parsing; the reconciler and the repository reader on a bare repository. The comparison with the records of the moves: every row of annex H, and each copy that is lost, older or newer. The moves between hubs: records with real signatures, the store with its real hook, the rules in every state, two services over HTTP with a stand-in cluster, and the sequences of the model of `reference/provider-migration/model/` | Mac and CI; part of `task verify` |
| `task services:test:db` | The Job step that ends a tenant's sessions: a running statement, a frozen database, an attempt killed halfway, a product that keeps connecting, a database already gone. Registry on a real PostgreSQL 17: the values given to the rows of an old registry, class and ring, an applied suspension written only on the suspension it was seen for, held and its end, the purge date; `409` on a duplicate, two parallel requests for a new id and for a deleted id (one `202`, one `409`, one outbox entry), append-only events, offboarding with two subjects, outbox completion recorded once, the purge lookup. From `POST /tenants` to one signed commit with its SHA in the events. The observer's transitions: applied only to the row as read, the move phase, re-onboarding clears it, events with detail, tenants with a pending outbox entry. The registry of a move (`Moves/MoveDatabaseTests.cs`) | Machine `cad` only; part of `task e2e`, not of `verify` or CI |

`services:test:db` runs `task machine:status` first. It then starts
`cad-control-plane-registry-test`, from `docker.io/library/postgres:17`, in
the Podman connection `cad`, published on `127.0.0.1` on a random port. The
password is generated for the run and passed by variable name. The container
is removed at the end; set `CAD_KEEP=1` to keep it. Without
`TENANT_MANAGER_TEST_DB` the database tests fail, they never skip.

Prerequisites: .NET SDK 11.0.100, `git`, GnuPG (`gpg`); for `services:test:db` also the machine `cad`
running, `openssl`, and network access to pull the image the first time.
