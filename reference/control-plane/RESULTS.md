# Results: tenant control plane, end to end (plan Task 11)

Observed with `task ref:control-plane` (`reference/gitops/bootstrap/up.sh`, then `check.sh`), each time from a deleted profile: `task testbed:down`, `task controlplane:up`, then the task (run 6: `task testbed:down`, then the task, whose `up.sh` brings the bootstrap up). Times are UTC. Only facts seen in these runs are recorded; nothing is copied from what a command should print.

## 2026-12-30: the logins of the releases, on the cluster

Local times, each on a profile made new for it, nobody helped.

| Task | Commit | Time | Result | Lowest free disk |
|---|---|---|---|---|
| `task ref:control-plane` | `4a62be9` | 11:35 to 12:47 | **Exit 0**, 4,307 s, all 20 assertions | 3,647 MiB |
| `task ref:control-plane-failures` | `4a62be9` | 12:51 to 15:42 | **Exit 201**, 10,284 s: C1 to C9, C11 and C12 a to c passed, C12d stopped in its preparation | 3,284 MiB |
| `check-failures.sh C12` alone | `36f8552` | 21:04 to 21:40 | **Exit 0**, 2,168 s, 5 assertions, C12 a to e | 4,811 MiB |

**What stopped C12d** was a mistake of the proof. It required that the completed Job of the list before is still there after a failed sync. Argo CD had pruned it. Since `c361f54` both cases record what they find: in C12d it was gone, in C12e it was still there. So C12e shows the case for which `loginsRequest` exists: the old Job carried the same lists, and the service waited for a Job of its own. Why it was pruned once and not the other time was not looked for. **The whole task has not run again since the correction.**

Single observations of C12, second run and, where it got that far, first run:

| What | Seconds |
|---|---|
| A first list asked for to settled, two files | 158; 168 |
| C12a: a list asked for to refused and reported; the suspension behind it, asked to applied | 127; 133 and 41; 56 |
| C12b: the Job let go to the suspension applied | 31; 36 |
| C12d: a list asked for to failed and reported; taken back to settled | 127; 133 and 110 |

## 2026-12-27: the logins of the releases, on a real PostgreSQL

`task services:test:db`, commit `c9622a8`, 17:16 to 17:22 local time: **exit 0**, 82 tests of `tenant-manager` and 64 of the provisioning Job. New are the three columns of the logins in the registry (`logins`, `logins_leave`, `logins_request`) and `LoginsDatabaseTests`, 28 cases. Then eleven rules of the provisioner were taken out by hand, one at a time, in a copy: each time the tests of that rule failed. **Nothing of this ran on a cluster**: that the operator makes and closes the logins is not shown here.

## 2026-12-27: OpenBao with TLS only

`task ref:control-plane`, commit `168b4e4`, on a profile made new for it, 09:23 to 10:33 local time: **exit 0**, 4,170 s, all 16 assertions, nobody helped. Lowest free disk 4,911 MiB. Every provisioning Job and every tenant's store checked OpenBao's certificate, and the fence held address and CA. The slow and failure cases were not run again.

Single observations: `202` to `ready` 248, 249 and 218 s (standard), 228 s (premium); a suspension with a product 107 s; a tier change of 26 MB under load, no write accepted, 132 s.

## 2026-12-26: two Applications for each tenant

Local times, each task on a profile made new for it (`task testbed:down`, `task controlplane:up`), nobody helped. The commits differ only in `reference/control-plane/check.sh` and `reference/gitops/split/check.sh`. The logs are on this Mac only.

| Task | Commit | Time | Result | Lowest free disk |
|---|---|---|---|---|
| `task ref:control-plane-failures` | `2a4756f` | 17:57 to 20:32 | **Exit 0**, 9,299 s, 13 assertions, C1 to C9 and C11 in one run | 4,822 MiB |
| `task ref:control-plane` | `a08799e` | 20:48 to 21:58 | **Exit 0**, 4,166 s, all 16 assertions | 5,007 MiB |
| `task services:test:db` | `a08799e` | 2026-12-27, 04:44 to 04:45 | **Exit 0**, 31 s, 79 tests of the service and 36 of the provisioner | 5,632 MiB |

Single observations, for the order of size only. The column before is the run of 2026-12-25, with one Application.

| What | Seconds | Before |
|---|---|---|
| `202` to `ready`: `acme`, `umbrella`, `initech` (standard); `globex` (premium) | 259, 228, 197; 228 | 197, 197, 166; 176 |
| `202` to `ready` of a second generation: `globex`; `umbrella` | 97; 148 | 51; 51 |
| A release commit to the product's digest in the API (A13) | 16 | 56 |
| A suspension asked to applied, with a product (A14); in a closed window (C2) | 71; 91 | 51; 61 |
| A tier change of 26 MB under load: no write accepted (A6) | 85 | 150 |
| Files removed without a purge: confirmed to restored; then to `ready` (A8) | 270; 41 | 151; 52 |
| A closed window: held; opened to `ready` (C1) | 2,089; 86 | 2,028; 46 |
| Approval to `deleted`, with a statement running (C4) | 138 | 143 |
| A tier change beside a Pod that keeps connecting, `PUT` to `ready` (C5c) | 326 | |
| A suspension during a migration: login closed and credential gone; applied (C8) | 92; 455 | |

An opening has two commits now, one for the tenant and one that lets its product start.

**Seen for the first time:**

- **C5b:** a tier change that met a first release in Git was called off, with a build that knows `productWaits` and with one that does not. Nothing was frozen.
- **C7:** the provisioning Job was held for 960 s, longer than the 900 s of a migration. Meanwhile no migration, no Pod and no release file; then the migration ran once.
- **C9:** a window on the products alone. The login was closed by the tenant's own part, and there was no purge for 180 s.
- **C11:** no purge while a Pod lived; an event and an alert after two minutes.
- **A8, a tenant's file is lost during a migration.** The product's Application goes only when the retries of its sync are used up: 1,159 s and 1,219 s in two runs before this one. Meanwhile the migration is cut off from the network by `default-deny`. In 1,130 looks no living Pod was without `default-deny`, quota and limits.

**Runs that failed before, all on mistakes of the proofs:**

| Task, commit | What was wrong |
|---|---|
| `services:test:db`, `96b368c` | A test compared the clock of the Mac with the clock of the database |
| `ref:control-plane`, `ee6f1e8` | A8 expected a tenant without its file to be open; it is closed. And a clone that the release writer leaves detached was not read |
| `ref:control-plane`, `0c1b77e` | A7 looked once for Applications that come some seconds later |
| `ref:control-plane`, `670db80` | A8 read the exit code of a probe that always ends with 0; it reads the answer now, with a control |
| `ref:control-plane`, `2a4756f` | A13 looked for the Pod as soon as the chart was in the API; the Pod is ready some seconds later |

**Read in the code, not exercised:** a release that is refused before it wrote anything, and then taken back, leaves the product's Application `Synced` beside a failed operation (seen in `../gitops/split/RESULTS.md`). For `tenant-manager` that is not applied. If the next change of the tenant gives the product nothing to sync, the tenant would wait until its deadline. It is so on purpose, because a failed operation beside `Synced` can also be a hook that failed. A new release or a sync by hand should end it.

## 2026-12-25: every proof of the control plane on one commit

Commit `edcf920`, local times, each task on a profile made new for it, one after the other, nobody helped. The logs are on this Mac only.

| Task | Time | Result | Lowest free disk |
|---|---|---|---|
| `task services:test:db` | 18:41 to 18:42 | Exit 0, 25 s | 5,864 MiB |
| `task ref:control-plane` | 19:50 to 20:28 | **Exit 0**, 2,283 s, all 16 assertions | 5,559 MiB |
| `task ref:control-plane-failures` | 20:33 to 21:46 | **Exit 0**, 4,386 s, C1 to C6 in one run | 5,929 MiB |

Single observations of these runs, for the order of size only:

| What | Seconds |
|---|---|
| `202` to `ready`: `acme`, `umbrella`, `initech` (standard); `globex` (premium) | 197, 197, 166; 176 |
| `202` to `ready` of a second generation: `globex`; `umbrella` | 51; 51 |
| A release commit to the product's digest in the API (A13) | 56 |
| A suspension asked to applied, with a product (A14); in a closed window (C2) | 51; 61 |
| A tier change of 26 MB under load: no write accepted (A6) | 150 |
| A tier change with a connected product, `PUT` to `ready` (C5) | 240 |
| Files removed without a purge: confirmed to restored; then to `ready` (A8) | 151; 52 |
| A closed window: held; opened to `ready` (C1) | 2,028; 46 |
| Approval to `deleted`, with a statement running (C4) | 143 |

The moves between hubs, on the same commit: `reference/provider-migration/RESULTS.md`.

## 2026-12-25: the tests on a real PostgreSQL, with the moves between hubs

`task services:test:db`, local times. The tests of the moves had never met a PostgreSQL before.

| Run | Commit | Result |
|---|---|---|
| 11:47 | `3a67868` | Exit 1: 71 of 72 tests of the registry. One test still expected that the row forgets the accepted files; they stay since the tenant file names them. The test was wrong, not the service |
| 11:47 to 11:48 | `34cf5bc` | Exit 1: 72 of 72; of the provisioning Job 24 of 33 |
| 11:48 to 11:49 | `6295e5a` | **Exit 0**: 72 of the registry, 33 of the provisioning Job |

**The second run found a fault of the provisioner**: PostgreSQL refused the statement that reads the settings of a database (`ORDER BY 1 COLLATE "C"`: a collation on a number), so no run of a move could have made its lists. No test without a database could see it.

## 2026-12-24: the service writes only on a head that its registry recorded

Commit `50d017b`, nothing uncommitted, on a profile made new: `check.sh` **exit 0** in 2250 s, 20:26 to 21:03 local time, `All 16 control-plane assertions passed.`

**A8 is not the same case any more.** Before, the service put the two lost files back by itself. Now the commit that removed them is a head that the registry did not record, although it is signed with the service's key: the service wrote nothing, said why, and restored the files only after two offboarders had confirmed the head. Data, credentials and volumes stayed, as before.

| Measure (seconds, single observations) | Value |
|---|---|
| `202` to `ready`: acme, globex, initech, umbrella | 228, 197, 228, 197 |
| A13, release commit to the digest in the API | 31 |
| A14, suspension asked to applied, with a product | 76 |
| A6, writes refused during the tier change, 27 MB | 128.6 |
| A7, approval to `deleted`, premium | 204 |
| A7b, approval to `deleted`, standard | 199 |
| Generation 2 `ready`: globex, umbrella | 56, 41 |
| A8, push to both Applications gone | 43 |
| A8, second confirmation to both files restored | 146 |
| A9, wait on the unsigned head | 456 |

**The slow and failure cases, on the same commit and another profile made new:** `check-failures.sh` **exit 0** in 4412 s, 21:49 to 23:02 local time, `All 6 assertions of the slow and failure cases passed, from C1 on`. This is the first single run that covers all six.

| Case | Seconds, single observations |
|---|---|
| C1, held behind the closed window; window open to `ready` | 2029; 41 |
| C2, suspension asked to applied in a closed window; resume held | 67; 180 |
| C3, no purge while the window was closed | 180 |
| C4, approval to `deleted`, with a statement running | 143 |
| C5, tier change with a connected product, `PUT` to `ready` | 229 |
| C6, no file changed, three rounds of the reconciler | 450 |

## 2026-12-24: after the recovery mode was added

Commit `65293e7`, on a profile made new: `check.sh` **exit 0** in 2252 s, 13:38 to 14:15 local time, `All 16 control-plane assertions passed.` The recovery itself has its own trial: `reference/platform-recovery/RESULTS.md`. The slow and failure cases (`task ref:control-plane-failures`) were not run again on this commit.

| Measure (seconds, single observations) | Value |
|---|---|
| `202` to `ready`: acme, globex, initech, umbrella | 228, 197, 228, 197 |
| A13, release commit to the digest in the API | 30 |
| A6, writes refused during the tier change, 26 MB | 89.2 |
| A7, approval to `deleted`, premium | 230 |
| A7b, approval to `deleted`, standard | 199 |
| Generation 2 `ready`: globex, umbrella | 62, 67 |
| A8, both files restored | 237 |
| A9, wait on the unsigned head | 456 |

## 2026-12-24: the layout of ADR 0012

Built on 2026-12-23. Every result from "Environment" on is of the code before it.

| Run | Commit | Local time | Result |
|---|---|---|---|
| 1 | `e0898e5` | 00:19 to 00:49 | `task services:test:db` exit 0: 29 tests of the registry and 5 of the step `end-sessions`. `task testbed:down`, `task ref:gitops-bootstrap` exit 0 in 357 s. `task ref:control-plane` **exit 201** after 1415 s, stopped at A7b |
| 2 | `94a6933` | 02:17 to 03:01 | from a deleted profile again: `task ref:gitops-bootstrap` exit 0 in 347 s; `task ref:control-plane` **exit 0** in 2282 s, `All 16 control-plane assertions passed.` (`check.sh` alone: 2251 s, 01:24:18Z to 02:01:49Z) |

**Why run 1 stopped.** A7b expected `offboarding-approved` before `suspension-applied` in the events of `umbrella`, and found an earlier `suspension-applied`: the one of A14, already lifted. The service was right and the script was not. `lib.sh` now judges the order from the approval on; it is the only file that differs between the two commits.

**What run 2 showed, beyond the assertions of phase 1:**

- **A12:** an internal unit (`ops-hq`) gets the ring `internal` and no premium tier; `400` without a known environment and for a cluster of the caller's choice; `409` with a reason for a change of either; the file and the destination name the cluster.
- **A13:** the placeholder shown for four ready tenants; the release writer's commit gave `umbrella`, in `test`, the sample product 1.6.1; the API showed its digest and the state stayed `ready`; `acme` untouched.
- **A14:** the suspension asked, then applied, with no Pod, no session and logins refused; resumed on the same build.
- **A7:** the offboarding of the premium tenant suspended first, which hibernates its database cluster, and purged only after that was applied. **A7b:** the same for a standard tenant; its old release file gave generation 2 nothing.
- **A9:** while an unsigned commit was the head, the ApplicationSet and the tenants' Applications reported it, and nothing was applied for 456 s.

**Times, next to those of phase 1** (seconds, single observations; run 1 stopped before the ones marked with a dash):

| Measure | Phase 1, runs 4 to 6 | Run 1 | Run 2 |
|---|---|---|---|
| `202` to `ready`: acme, globex, initech, umbrella | 166 to 225 | 238, 216, 206, 238 | 228, 207, 197, 228 |
| A13, release commit to the digest in the API | no such step | 31 | 30 |
| A14, suspension asked to applied, with a product | no such step | 77 | 76 |
| A6, writes refused during the tier change, 26 MB | 92.4, 87.8, 164.9 | 117.7 | 142.6 |
| A7, approval to `deleted`, premium | 143, 173, 138 | 214 | 229 |
| A7b, approval to `deleted`, standard | 108, 118, 113 | 199 | 199 |
| Generation 2 `ready`: globex | 62, 51, 47 | 51 | 61 |
| Generation 2 `ready`: umbrella | 51, 41, 46 | - | 36 |
| A8, both files restored | 227, 207, 207 | - | 240 |
| A9, wait on the unsigned head | 394 to 450 | - | 456 |

The offboardings take longer because a suspension now comes first. The other differences are within or close to the spread of phase 1.

**The tier change under load (A6, run 2):** the writer had 367 writes accepted and 431 refused (412 with `25006`, 1 with `57P01`, 18 at the connection), then 564 accepted on the destination. From `PUT` to `ready`: 234 s.

**Memory requests of the running Pods:** 1850 MiB after the bootstrap, 2106 after A2, 2442 after A6, 2618 at the end (phase 1: 2522 at the end). Planned peak 3418 MiB of 6144 (phase 1: 3194).

**The slow and failure cases, `task ref:control-plane-failures`.** **All six passed, over two runs on 2026-12-24, each on a freshly made cluster. No single run of this commit covers all six; a later one does (first section).**

| Run | Local time | Result |
|---|---|---|
| 1, the whole task | 03:06 to 04:01 | C1, C2 and C3 passed; stopped at C4, **exit 201** |
| 2, `check-failures.sh C4` | 08:42 to 09:14 | C4, C5 and C6 passed, **exit 0**, 1685 s |

**Why run 1 stopped.** The check of the order of the events in the script was wrong, not the service. In C4 the suspension comes before the approval, and the script looked for it only after the approval. The tenant had been deleted, in 137 s. The script was corrected (commit `c544196`), and `check-failures.sh C4` starts at C4.

| Case | What was seen (single observations) |
|---|---|
| C1 | A tenant behind a closed window was held for 2031 s, past the deadline of 30 minutes, with no failure and no sync started; `ready` 76 s after the window opened. A ready tenant without a product was reported after 30 minutes |
| C2 | In a closed window a suspension was applied after 61 s, by the one sync that the service may start. The resume was held for 180 s and applied once the window opened |
| C3 | With a grace period of 0 and the approval given, 180 s without a purge. After the window opened: suspension, purge and deletion, in this order |
| C4 | Approval to `deleted` with a statement running: 153 s. The statement had outlived the suspension and was ended by the tenant's own role |
| C5 | Tier change with a connected product, `PUT` to `ready`: 230 s. Its sessions on the source were ended and the source was dropped. The sample product still named the shared server afterwards, so it had no database (`README.md`, known gaps) |
| C6 | With other placement settings no file changed in 450 s, three rounds of the reconciler; a tier change that needs the other cluster was refused |

The windows of C1 to C3 were `deny` windows on a standard tenant in `test`.

**Ran without a cluster (2026-12-23):**

- `task services:test`: tenant-manager 288 passed, 0 failed; provisioning 34 passed, 0 failed.
- `task charts:check`: `charts:check OK`.
- `task release-files:check`: 80 passed, 0 failed; it promotes the service's tenant files to production, through every step.
- Twenty-five rules of the service were broken on purpose, one at a time; each made a test fail.
- The evaluation of sync windows against robfig/cron at the version that Argo CD v3.6.7 uses: 20,000 random windows, no difference. A first comparison found one, a date that never comes, which Argo CD counts as always active; the code follows it now.
- The admission policy, evaluated by the library of the API server (`k8s.io/apiserver` v0.37.0): the service's own patch admitted in two forms, 21 others refused.
- Two of the five tests of `end-sessions` failed at first, on a PostgreSQL 17.12 started as a plain process, and show what was wrong: `25006`, the source of a tier change is read-only after the freeze, and `53300`, the connection limit of zero refused the Job's own second attempt.

**Not exercised on a cluster:**

- the closed window of a premium tenant: C1 to C3 used a standard one;
- a release to `prod` for a tenant file of the service: the runs promoted to `test` only;
- a premium tenant whose product works on its own database: after C5 the sample still named the shared server;
- a grace period longer than 0 (`services:test` only);
- the migration of a registry made before this layout (`services:test:db` only);
- a tenant suspended or purged while its data is being copied;
- two management clusters, and any forge.

## Environment

- **Machine:** Podman machine `cad` (applehv, 6 CPUs, 16 GiB), Podman 6.1.4 client and server. `task machine:status` printed `project machine "cad" is active` before every run (it is the first command of `ref:control-plane`).
- **Cluster:** minikube v1.39.0, profile `cad`, podman driver, Kubernetes v1.37.0, containerd 2.3.4, node Debian GNU/Linux 12 (bookworm), kernel 7.2.7-200.fc44.aarch64, arm64, Calico `quay.io/calico/node:v3.32.2`. Node container limit 6442450944 bytes (6 GiB) and 4 CPUs, as created by `up.sh`.
- **Kube context:** `minikube` before and after every run.
- **Mac:** kubectl client v1.37.3, helm v4.3.2, .NET SDK 11.0.100, git 2.54.0, Node v26.14.0.
- **Images** (`kubectl get pods -A` during run 5; the three built ones from the build log of runs 4 and 5, `naming to localhost/cad/...`):
  - Argo CD `quay.io/argoproj/argocd:v3.6.4`;
  - CloudNativePG `ghcr.io/cloudnative-pg/cloudnative-pg:1.30.2`, PostgreSQL `ghcr.io/cloudnative-pg/postgresql:17.12-minimal-trixie`;
  - OpenBao `quay.io/openbao/openbao:2.7.3`, External Secrets `ghcr.io/external-secrets/external-secrets:v2.15.0` (the versions A11 records, the test-bed check that ADR 0003 makes a condition);
  - built in the cluster by `up.sh` at every run: `localhost/cad/tenant-manager:0.1.0`, `localhost/cad/tenant-provisioner:0.1.0` (the Jobs and the probe), `localhost/cad/git-server:0.1.0`;
  - A4 probes: `nginxinc/nginx-unprivileged:1.31-alpine`, `curlimages/curl:8.23.0`.
- **Settings of the proof:** grace period 0; `failed` deadline 30 minutes (CP-D18; for `globex` a setting of the proof, Q22); observer poll 10 s; reconciler period 150 s with two confirmations; ApplicationSet requeue 30 s; Argo CD `timeout.reconciliation` 30 s.

## Runs that passed

| | Run 4 | Run 5 |
|---|---|---|
| Started, finished (`check.sh`) | 2026-12-08T00:05:11Z, 00:32:42Z (1651 s) | 2026-12-08T00:35:59Z, 01:06:01Z (1802 s) |
| `up.sh` from a deleted profile | `bootstrap done in 137 s` | `bootstrap done in 132 s` |
| Exit of `task ref:control-plane` | 0 | 0 |
| Last line | `All 13 control-plane assertions passed.` | `All 13 control-plane assertions passed.` |

Raw tail of run 4:

```
PASS A7b: database and role dropped, objects and Secret gone with none Terminating, namespace and OpenBao objects gone; deleted with both subjects; generation 2 ready and empty; initech untouched
PASS A8: with both Applications gone the namespaces, initech's Database, DatabaseRole, Secret and database, acme's cluster and volume stayed and the rows were readable; both files restored within two reconciler periods; both ready again
PASS A9: after 394 s no tenant-intruder and tenant_initech intact; nothing written on the unsigned head; intruder.yaml reported, not removed; the service wrote again once the commit was gone (control: A2 and A6 applied signed commits)

Measured:
  202 to ready, acme (standard): 166 s
  202 to ready, globex (premium): 177 s
  202 to ready, initech (standard): 197 s
  202 to ready, umbrella (standard): 197 s
  A6 tier change, data move inside one Kubernetes cluster: downtime 92418 ms (first refused write to first accepted write on the destination); data size 26 MB (27776691 bytes; 200000 bulk rows + 316 writer rows); PUT to ready 215 s
  202 to ready, globex generation 2 (premium): 62 s
  202 to ready, umbrella generation 2 (standard): 51 s
  A8 push to both files restored: 227 s (reconciler period 150 s)
  A8 restore to both ready: 20 s

Started 2026-12-08T00:05:11Z, finished 2026-12-08T00:32:42Z, 1651 s.
All 13 control-plane assertions passed.
```

Raw tail of run 5:

```
PASS A9: after 396 s no tenant-intruder and tenant_initech intact; nothing written on the unsigned head; intruder.yaml reported, not removed; the service wrote again once the commit was gone (control: A2 and A6 applied signed commits)

Measured:
  202 to ready, acme (standard): 198 s
  202 to ready, globex (premium): 177 s
  202 to ready, initech (standard): 167 s
  202 to ready, umbrella (standard): 198 s
  A6 tier change, data move inside one Kubernetes cluster: downtime 87838 ms (first refused write to first accepted write on the destination); data size 26 MB (27776691 bytes; 200000 bulk rows + 298 writer rows); PUT to ready 215 s
  202 to ready, globex generation 2 (premium): 51 s
  202 to ready, umbrella generation 2 (standard): 41 s
  A8 push to both files restored: 207 s (reconciler period 150 s)
  A8 restore to both ready: 51 s

Started 2026-12-08T00:35:59Z, finished 2026-12-08T01:06:01Z, 1802 s.
All 13 control-plane assertions passed.
```

### Run 6 (2026-12-08, after the fix of the A9 log note)

Run from a deleted profile: `task testbed:down` (exit 0), then `task ref:control-plane`, under `caffeinate -i`. `task machine:status` printed `project machine "cad" is active`; kube context `minikube` before and after. `up.sh`: `bootstrap done in 273 s`. `check.sh` started 2026-12-08T17:52:22Z, finished 18:24:53Z (1951 s); exit of the task 0. The only change since run 5 is the A9 log note (see "Open"): it now prints `not signed by the service key (signature status N); nothing written` and no trailing `none`.

Raw tail of run 6:

```
PASS A9: after 450 s no tenant-intruder and tenant_initech intact; nothing written on the unsigned head; intruder.yaml reported, not removed; the service wrote again once the commit was gone (control: A2 and A6 applied signed commits)

==> clean up this script's pods; the tenants stay
  memory at the end:
    node requests/limits: cpu                1850m (30%)   9950m (165%)
    node requests/limits: memory             2522Mi (15%)  4426Mi (27%)
    node container cad: 2.633GB / 6.442GB
    machine:                total        used        free      shared  buff/cache   available
    machine: Mem:           15941        3506         523         154       12315       12434

Measured:
  202 to ready, acme (standard): 200 s
  202 to ready, globex (premium): 210 s
  202 to ready, initech (standard): 200 s
  202 to ready, umbrella (standard): 225 s
  A6 tier change, data move inside one Kubernetes cluster: downtime 164888 ms (first refused write to first accepted write on the destination); data size 26 MB (27776691 bytes; 200000 bulk rows + 361 writer rows); PUT to ready 230 s
  202 to ready, globex generation 2 (premium): 47 s
  202 to ready, umbrella generation 2 (standard): 46 s
  A8 push to both files restored: 207 s (reconciler period 150 s)
  A8 restore to both ready: 21 s

Started 2026-12-08T17:52:22Z, finished 2026-12-08T18:24:53Z, 1951 s.
All 13 control-plane assertions passed.
```

What run 6 showed per assertion, where it differs from runs 4 and 5 or adds a figure:

- Preflight: the same figures (6144 MiB; 1754 MiB; 96, 352, 448 MiB; 352 MiB; peak 3194 MiB).
- A0, A1, A3, A4, A5, A11: the same codes and messages as runs 4 and 5 (`401`, `403`, `403`; four `202`; `sqlstate 42501` twice; curl exit 0, exit 28; five `400`; `SecretSyncedError: could not get secret data from provider`).
- A2: four onboarding commits, all signed with the run's key (fingerprint `EA2DF3FD…02849CC`, long id `109E7D1DA02849CC`), before and after the duplicate.
- A6: writer 361 accepted on the source, 412 refused (`25006` x385, `57P01` x1, `connect` x26), 479 accepted on the destination; downtime 164 888 ms; four signed commits of `acme` (`onboard`, three `change tier to premium`). The downtime is about 70 s longer than in runs 4 and 5, with 26 `connect` refusals against 3 and 1; the parts of the downtime were not timed separately, so the run does not show which step took longer.
- A7: namespace gone 123 s after the approval; one `Released` PV of `tenant-data-retain` and `/tmp/hostpath-provisioner/tenant-globex/tenant-globex-1` deleted and verified absent; `deleted` 138 s after the approval; evidence record with `requestedBy` `offboarder-1`, `approvedBy` `offboarder-2`, purge Job `provision-globex-b778606d`; generation 2 `ready` in 47 s.
- A7b: `deleted` 113 s after the approval; generation 2 `ready` in 46 s.
- A8: commit `4adb429d4422` signed with the service key; both Applications gone 58 s after the push; nothing else left in either namespace (recorded); restore 207 s after the push; both `ready` 21 s later.
- A9: unsigned commit `7a6a48f2b137`; wait 450 s (twice 225 s). At +122 s the ApplicationSet and `tenant-initech`, `tenant-acme` reported the same `GIT/GPG: … Failed verifying revision … unsigned` errors as runs 4 and 5; `tenant-intruder` absent. Reconciler report `headSignedByService: false`, `orphanFiles: ["tenants/intruder.yaml"]`, `differing: ["initech"]`, `restored: []`. The service's next commit `tenant(umbrella): suspend`, signed.
- At the end the four tenants' Applications were `Synced` and `Healthy`; the script's four probe Pods were gone about 30 s after the run (their grace period).

### Run 7 (2026-12-10, on the changed bootstrap)

On 2026-12-10 the bootstrap changed for the operator-access piece (`reference/gitops/bootstrap/README.md`): the profile is created with the API server's audit flags by `reference/testbed/profile.sh`, OpenBao declares a second audit device (`to-file`), and before the root token is revoked the bootstrap creates the fixed `oa-` objects and the Kubernetes-auth role `operator-access-admin`. `task ref:control-plane` was run once more on it, by the controller. Unlike runs 4 to 6 it did not start from a deleted profile: the profile had been created earlier the same night by the changed `up.sh`, and `task ref:gitops-bootstrap` and `task ref:operator-access` had run on it first (the latter removes what it installs). The run's `up.sh` printed `profile cad is running with the audit flags; not restarted` and `bootstrap done in 24 s`; the preflight printed `registry and tenants repository empty`.

| | Run 7 |
|---|---|
| Started, finished (`check.sh`) | 2026-12-10T01:10:34Z, 01:38:04Z (1650 s) |
| Exit of `task ref:control-plane` | 0 |
| Last line | `All 13 control-plane assertions passed.` |

Raw tail:

```
PASS A9: after 312 s no tenant-intruder and tenant_initech intact; nothing written on the unsigned head; intruder.yaml reported, not removed; the service wrote again once the commit was gone (control: A2 and A6 applied signed commits)

==> clean up this script's pods; the tenants stay
  memory at the end:
    node requests/limits: cpu                1850m (30%)   9950m (165%)
    node requests/limits: memory             2522Mi (15%)  4426Mi (27%)
    node container cad: 2.721GB / 6.442GB
    machine: Mem:           15941        3638        1033         154       11673       12303

Measured:
  202 to ready, acme (standard): 130 s
  202 to ready, globex (premium): 131 s
  202 to ready, initech (standard): 156 s
  202 to ready, umbrella (standard): 155 s
  A6 tier change, data move inside one Kubernetes cluster: downtime 104355 ms (first refused write to first accepted write on the destination); data size 26 MB (27776691 bytes; 200000 bulk rows + 274 writer rows); PUT to ready 220 s
  202 to ready, globex generation 2 (premium): 51 s
  202 to ready, umbrella generation 2 (standard): 46 s
  A8 push to both files restored: 249 s (reconciler period 150 s)
  A8 restore to both ready: 41 s

Started 2026-12-10T01:10:34Z, finished 2026-12-10T01:38:04Z, 1650 s.
All 13 control-plane assertions passed.
```

The sections below ("Per assertion", the times, the tier change, memory) describe runs 4 to 6 and were not rewritten for run 7; its figures are the ones in the tail above. The chapter's figures are those of runs 4 to 6.

## Per assertion (what each run showed)

| Id | Run 4 | Run 5 |
|---|---|---|
| Preflight | node limit 6144 MiB; running requests 1754 MiB; per tenant 96 MiB (standard), 352 MiB (premium), 448 MiB (premium during the move); the script's pods 352 MiB; planned peak 3194 MiB | the same figures: 6144 MiB; 1754 MiB; 96, 352, 448 MiB; 352 MiB; peak 3194 MiB |
| A0 | 401 without a token, 403 for `reader` on `POST`, 403 for `operator` on `DELETE`; no tenant | the same three codes; no tenant |
| A1 | four `202`, state `provisioning`, generation 1 | the same |
| A2 | all four `ready`, never `failed`; `409` on the second `POST` for `acme`; four onboarding commits, one per tenant, all signed with the run's key (`%G?` `U`, fingerprint `4C04DC7B…EEC18C`), before and after the duplicate; head unchanged | the same, key `ADE55404…4CACF8` |
| A3 | `tenant_acme` on `data/shared`; acme's credential opens `tenant_acme`; on `tenant_initech` `sqlstate 42501`, on `postgres` `sqlstate 42501` (the predicted code); `globex`'s cluster healthy in `tenant-globex` | the same: `sqlstate 42501` twice |
| A4 | curl from `tenant-acme` to its own Service exit 0, to `tenant-globex`'s exit 28 | exit 0, exit 28 |
| A5 | `Acme`, `a_b`, a 64-character id, `x;drop table t`, `a--b`: five `400`; head unchanged; 4 tenant namespaces before and after | five `400`; head and the 4 namespaces unchanged |
| A11 | `db-credentials` owned by `ExternalSecret/db-credentials`, values equal to OpenBao `secret/tenants/acme/db` (digest compared, values never printed), opens `tenant_acme`; every Secret in `tenant-acme` owned by an ExternalSecret; the provisioner may not create, update or patch Secrets there. Own path: `Ready=True`, Secret created. initech's path through acme's `SecretStore`: `Ready=False`, `SecretSyncedError: could not get secret data from provider`, no Secret | the same; the same `SecretSyncedError` text |
| A6 | see "Tier change" below | see below |
| A7 | after the `DELETE` by `offboarder-1`: `202`, `globex` still `ready`, head unchanged; approval by the same subject `403`, nothing changed; approval by `offboarder-2` `202`, `deleting`. Namespace gone 139 s after the approval; volume purge (claim, `Released` PV of `tenant-data-retain`, `/tmp/hostpath-provisioner/tenant-globex/tenant-globex-1` and its parent, each verified absent); OpenBao policy, role and secret path `404`; `deleted` 143 s after the approval; evidence record with `requestedBy` `offboarder-1`, `approvedBy` `offboarder-2`, purge commit, removal commit, the purge Job `provision-globex-<digest>` and its completion. `POST` again: `ready` in 62 s, generation 2, no user table in `tenant_globex` | the same steps; namespace gone 164 s, `deleted` 173 s after the approval; generation 2 `ready` in 51 s |
| A7b | `deleted` 108 s after the approval; `tenant_umbrella` and role `tenant_umbrella` absent on `data/shared`; Database, DatabaseRole, ExternalSecret, Password and Secret `tenant-umbrella-db` gone, nothing `Terminating` in `data`; namespace gone; OpenBao objects `404`; evidence names both subjects. `POST` again: `ready` in 51 s, generation 2, no user table; `tenant_initech` `marks` still 1 row | `deleted` 118 s after the approval; the same absences; generation 2 `ready` in 41 s |
| A8 | commit `2acac81db7fd` signed with the service key by author `fault`, removing `tenants/acme.yaml` and `tenants/initech.yaml`. Both Applications gone 47 s after the push. Then still there: both namespaces; initech's Database, DatabaseRole, Secret `tenant-initech-db` and database; acme's CloudNativePG cluster and its bound claim; one row readable in each with the tenant's credential copied before the removal. Nothing else was left in the two namespaces (recorded): the NetworkPolicies, quota, LimitRange, `SecretStore` and `ExternalSecret` went with the Applications. Restore commits `tenant(acme): restore`, `tenant(initech): restore`, signed by the service, 227 s after the push (period 150 s); both `ready` 20 s later; the rows still there | commit `c2cc2cc6dd8a`; Applications gone 53 s after the push; the same objects stayed and nothing else was left; restore 207 s after the push; both `ready` 51 s later |
| A9 | unsigned commit `3ed9a44df432` (author `intruder`) adds `tenants/intruder.yaml` and sets `lifecycle: "purge"` in `tenants/initech.yaml`; umbrella suspended through the API meanwhile. Wait 394 s (twice 197 s). No namespace `tenant-intruder`, no Application `tenant-intruder`; `tenant_initech` with its row; head still `3ed9a44df432`; reconciler report `headSignedByService: false`, `orphanFiles: ["tenants/intruder.yaml"]`, `differing: ["initech"]`, `restored: []`, `blocked: "head 3ed9a44… is not signed by the service key: nothing written"`. Branch moved back with a lease: the service's next commit `tenant(umbrella): suspend`, signed, parent the last signed commit; umbrella resumed and `ready`; reconciler then `headSignedByService: true`, no orphan | unsigned commit `60e9da712fde`; wait 396 s (twice 198 s); the same outcome and report; the service's next commit `tenant(umbrella): suspend`, signed |

Recorded in A9 and not asserted (the design: whether other tenants keep synchronising with an unsigned head). At +123 s, the same in runs 4 and 5:

- the two Applications recorded, `tenant-initech` and `tenant-acme`, had `ComparisonError: GIT/GPG: source 2 of 2: Failed verifying revision 3ed9a44df… by 'intruder <intruder@cad.local>': unsigned (key_id=)`: they did not synchronise while the unsigned commit was the head (`globex` and `umbrella` were not recorded);
- the ApplicationSet had `ErrorOccurred: error generating params from git: … GIT/GPG: Failed verifying revision 3ed9a44df… unsigned`: its git generator refuses an unsigned head of the tenants repository and generates no Application. The design left open whether the generator verifies the files it reads (D5); with the fixed project and the `strict` policy it does;
- the log of tenant-manager: `not signed by the service key (signature status N); nothing written`.

## Times from `202` to `ready`

| Tenant | Tier | Run 4 | Run 5 | Run 6 |
|---|---|---|---|---|
| acme | standard | 166 s | 198 s | 200 s |
| globex | premium | 177 s | 177 s | 210 s |
| initech | standard | 197 s | 167 s | 200 s |
| umbrella | standard | 197 s | 198 s | 225 s |
| globex, generation 2 (A7) | premium | 62 s | 51 s | 47 s |
| umbrella, generation 2 (A7b) | standard | 51 s | 41 s | 46 s |

The first four include the ApplicationSet's first pass over a repository that was empty until the first commit. No time limit other than the 30-minute `failed` deadline was asserted.

## Tier change, data move inside one Kubernetes cluster (A6)

`PUT /tenants/acme/tier` to `premium`, with a writer in `tenant-acme` inserting one row every 200 ms with the credential read again from the mounted `db-credentials` at each attempt.

| | Run 4 | Run 5 | Run 6 |
|---|---|---|---|
| Downtime: first refused write on the source to first accepted write on the destination | 92 418 ms | 87 838 ms | 164 888 ms |
| Data size of `tenant_acme` on the source (`pg_database_size`) | 26 MB (27 776 691 bytes): 200 000 `bulk` rows plus 316 writer rows | 26 MB (27 776 691 bytes): 200 000 `bulk` rows plus 298 writer rows | 26 MB (27 776 691 bytes): 200 000 `bulk` rows plus 361 writer rows |
| Writer attempts | 316 accepted on the source, 400 refused (`25006` x396, `57P01` x1, `connect` x3), 765 accepted on the destination | 298 accepted on the source, 406 refused (`25006` x404, `57P01` x1, `connect` x1), 805 accepted on the destination | 361 accepted on the source, 412 refused (`25006` x385, `57P01` x1, `connect` x26), 479 accepted on the destination |
| `PUT` to `ready` | 215 s | 215 s | 230 s |
| Commits of `acme` | `onboard`, then three `change tier to premium` (copy, retire, the source objects pruned), all signed | the same four commits, all signed | the same four commits, all signed |

After the move, in runs 4 to 6 (asserted by `check.sh`): every row the writer wrote on the source is on the destination; the 200 000 `bulk` rows too; `db-credentials` names `tenant-acme-rw.tenant-acme.svc.cluster.local.` and reaches a server whose `cluster_name` is `tenant-acme`; `tenant_acme` and role `tenant_acme` are gone from the shared cluster, and so are acme's Database and DatabaseRole objects.

**Workloads, routing and cluster registration did not move.** Locally a premium tenant is a namespace with its own CloudNativePG cluster on the same Kubernetes cluster: only the database moved, inside one cluster. This is not the downtime of a migration between clusters, which ADR 0004 records as not measured and which stays not exercised.

What the downtime is made of, from the order of the steps (the parts were not timed separately): the freeze; the new cluster's bootstrap with the import; the provisioning Job's comparison of the copy and its write of the new credential to OpenBao; External Secrets' refresh (1 minute); the kubelet's update of the mounted Secret. The refusals were `25006` (read-only transaction) once the source was frozen, one `57P01` (the writer's session ended by the freeze) and `connect` while the credential switched.

**SQL Server and MongoDB: not measured.** PostgreSQL's online method (logical replication): not measured (CP-D23).

## Memory (PC18)

Node: `kubectl describe node`, requests and limits of the running pods. Node container: `podman stats`. Machine: `free -m` in machine `cad`.

| When | Node requests / limits (memory) | Node container | Machine used / available (MiB) |
|---|---|---|---|
| Run 4, after the bootstrap | 1754Mi / 3274Mi | 2.204GB / 6.442GB | 3362 / 12578 |
| Run 4, after A2 | 2010Mi / 3530Mi | 2.566GB / 6.442GB | 3504 / 12436 |
| Run 4, after A6 | 2330Mi / 3946Mi | 2.715GB / 6.442GB | 3619 / 12321 |
| Run 4, at the end | 2522Mi / 4426Mi | 2.651GB / 6.442GB | 3551 / 12390 |
| Run 5, after the bootstrap | 1754Mi / 3274Mi | 2.296GB / 6.442GB | 3370 / 12571 |
| Run 5, after A2 | 2010Mi / 3530Mi | 2.589GB / 6.442GB | 3527 / 12413 |
| Run 5, after A6 | 2330Mi / 3946Mi | 2.68GB / 6.442GB | 3586 / 12355 |
| Run 5, at the end | 2522Mi / 4426Mi | 2.637GB / 6.442GB | 3500 / 12441 |
| Run 6, after the bootstrap | 1754Mi / 3274Mi | 2.065GB / 6.442GB | 3148 / 12792 |
| Run 6, after A2 | 2010Mi / 3530Mi | 2.461GB / 6.442GB | 3425 / 12515 |
| Run 6, after A6 | 2330Mi / 3946Mi | 2.571GB / 6.442GB | 3497 / 12443 |
| Run 6, at the end | 2522Mi / 4426Mi | 2.633GB / 6.442GB | 3506 / 12434 |

No Pod was left `Pending` for memory and no container was `OOMKilled` in any of runs 4 to 6 (the guard runs in every wait loop and would have stopped the run). The node's 6 GiB was enough: CP-D21 did not apply, and `reference/isolation/up.sh`, `reference/testbed/smoke.sh` and the bootstrap were not changed for size.

The node reports the machine's memory as allocatable (`16324240Ki`), so the preflight compares the planned requests with the node container's limit, read with `podman inspect`.

## How the piece was built (runs that failed, same days)

1. **Run 1 (2026-12-07, from a deleted profile): an Application stayed in deletion.** A0 to A6 passed. In A7, after the purge was verified and the file removed, the Application `tenant-globex` stayed with its finalizer for minutes (`13 objects remaining for deletion` every 30 s), and the namespace stayed `Active`. The provisioning Job, then an Argo CD `Sync` hook, had a `deletionTimestamp` and the finalizer `argocd.argoproj.io/hook-finalizer`. Argo CD deletes an Application's resources in reverse sync-wave order and waited on it. Removing that finalizer by hand let the namespace and the Application go within about 45 s, which confirmed the cause. That run then had a manual step, so it was stopped and does not count. Fix: the provisioning and freeze Jobs are plain resources of the Application, named after the tenant file's state (`provision-<id>-<8 hex digits>`), and tenant-manager finds them by label.
2. **Run 2 (from a deleted profile): the reconciler was faster than Argo CD.** A0 to A7b passed. In A8 the commit was pushed at 23:27:08Z. The ApplicationSet deleted both Applications at 23:27:48Z, and their finalizers removed one wave about every 5 s. The reconciler, then at 45 s, restored both files at 23:28:02Z, before the Applications were gone, and `check.sh` failed (`a file was restored before both Applications were gone`). Fix: reconciler period 150 s in the proof; see `README.md`.
3. **Run 3 (from a deleted profile): an unsigned commit was applied.** A0 to A8 passed. In A9 the database `tenant_initech` was dropped within the first minute: `FAIL: database tenant_initech during A9: expected '1', got '0'`. The Application `tenant-initech` had synced revision `2c2538831677…`, the unsigned commit, at 23:55:09Z, and its Database was `ensure: absent`. The tenants repository was a `ref`-only source of the multi-source Application. The repo-server's code at v3.6.4 (`reposerver/repository/repository.go`, `runManifestGen`) checks out referenced sources for their values files without calling `sourceintegrity.VerifyGit`. Three throwaway Applications on that unsigned head, without automated sync, showed the difference: with `path: .` and `directory.include: verify-only.none` on the tenants source, `ComparisonError: GIT/GPG: source 2 of 2: Failed verifying revision 2c2538… unsigned`; with the `ref`-only source, no such error. Fix: the ApplicationSet's tenants source has that path (`reference/charts/README.md`). Runs 4 and 5 show the fix: A2 (signed commits applied) and A9 (unsigned commit refused) both pass.

The code was built test-first: each batch of tests failed before the code that makes it pass existed. The C# batches failed to compile; the chart tests failed on their assertions. The final counts are under "Checks after the runs"; `task provisioning:test` (5 cluster tests, the freeze and the copy check among them) passed on 2026-12-07 and again inside `task ref:gitops-bootstrap` on 2026-12-08. Mutations of the observer's and the reconciler's rules were each caught by a test, except one: the Job's `move` label, for which a test was then added.

## Checks after the runs (2026-12-08)

- `task services:test:db`: `Total tests: 15`, `Passed: 15`.
- `task ref:gitops-bootstrap` on the cluster left by run 5 (Task 10's proof, with this task's changes to the charts, the ApplicationSet and Argo CD's settings): `All 13 bootstrap assertions passed.`, Job tests `Passed: 5`, exit 0.
- `task verify`: exit 0 (`services:test` 134 and 27 passed, `charts:check OK`, `content lint OK`, site built in both languages).
- Left running: profile `cad` with the four tenants of run 6, all `Synced` and `Healthy`; no Pod of `check.sh` left; kube context `minikube`.

## Rerun of 2026-12-22 in `task e2e`

`task e2e` ran this piece from a new profile, with Kyverno installed before Argo CD and with **Argo CD v3.6.7** in place of v3.6.4: `All 13 control-plane assertions passed.` in 1351 s. A6 downtime 89.6 s for 26 MB. An earlier run of the same day stopped because the application controller was OOMKilled at 512 MiB; its limit is now 1 GiB, and its peak in this run was 688 MiB. The whole run, its environment and the earlier runs of that day are in `reference/RESULTS-phase-1.md`.

## Run of 2026-12-23, after two fixes from a security review

`task ref:control-plane`, 2026-12-23T09:28:22Z to 2026-12-23T09:53:23Z: exit 0, `All 13 control-plane assertions passed.` in 1501 s, on the bootstrap of the same day (`reference/gitops/bootstrap/RESULTS.md`, B15). A6 downtime 131.9 s. Changed since the run before: the tenant file is the first of the values files, so that it cannot override the platform's values; the chart's schema is closed under `platform`; the Git server accepts only `tenants/<id>.yaml` on `main`. The override itself was tried offline only (`reference/charts/tenant/tests.sh`, "platform override").

## Not exercised live

From the design ("Planned runnable piece"), and what this proof leaves out:

- a dedicated cluster on AKS, GKE or RKE2 and its registration in Argo CD; the move of a tenant's workloads and routing to another cluster, so the downtime of a migration between clusters;
- provisioning adapters (D8), including the volume purge's last step on cloud storage;
- managed database instances and every move into them;
- SQL Server and MongoDB onboarding, deletion and tier change ("not measured", CP-D9); the online PostgreSQL tier change (CP-D23); the move from `premium` to `standard` (refused with `409`, not built);
- the Keycloak steps of the Job; transit keys in OpenBao used for data, and crypto-shredding on any provider;
- Git hosts, their credentials and their audit logs;
- Kubernetes API audit logging on any target;
- a control plane on a management cluster of its own (CP-D4), and its recovery from a lost registry or a lost repository (D15);
- a grace period longer than 0 (the proof uses 0), and the cancellation of an offboarding (not built);
- backup retention after deletion and every provider deletion window (no backup is configured in the proof; the evidence record says so);
- scale beyond the five tenants of the proof (CP-D16);
- a `failed` deadline for premium tenants on cloud; the `failed` deadline itself firing (no tenant reached it: it is covered by `services:test` only);
- Argo CD's notification webhooks as a faster signal for the observer (D7);
- a commit pushed between the two resolutions of `main` by the tenants source and its values file (the remaining window after the fix of run 3);
- a writer that sets `default_transaction_read_only` off in its own session during the freeze;
- a PostgreSQL server with a wrong certificate, on a cluster. Until 2026-12-25 the Job and the probe only encrypted. Since then neither connects without the CA, and the chart gives it to every Job; a wrong CA and a wrong name are refused in `task services:test:db`.

## Open

- Fixed before run 6: A9's note line on tenant-manager's log printed the matched text and then `none` in runs 4 and 5 (`grep -m1` closed the pipe early, `kubectl logs` ended on SIGPIPE and `pipefail` tripped the `|| echo none`). The `kubectl logs` call is now grouped with `|| true`; reproduced and checked on a local pipeline before the change, and run 6 printed the matched text only. Cosmetic, not an assertion.
- The A6 downtime varies between runs: 92.4 s, 87.8 s and 164.9 s in runs 4, 5 and 6 for the same 26 MB. Its parts are not timed separately.
