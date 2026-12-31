# gitops-promotion: results

## 2026-12-30, after the logins of the releases came in

`task ref:gitops-promotion`, commit `4a62be9`, 16:52 to 17:55 local time, **exit 0**: `G1 to G11 passed, in 3675 s`. Lowest free disk 4,278 MiB. The chart of this piece has no list of logins. New is that a Pod that is being ended is no longer counted.

## With two Applications for each tenant

`task ref:gitops-promotion`, commit `a08799e`, 2026-12-26 22:09 to 23:09 local time, **exit 0**: `G1 to G11 passed, in 3538 s`, 26 assertions. Lowest free disk 4,789 MiB. This piece keeps its own chart, with product and tenant in one Application. New is that its syncs run under enforced impersonation. As before, the fence let `tenant-gp-*` through.

## On a hub with the fence

The latest run is on commit `a2cc505`, after the moves between hubs came into the provisioner, the tenant chart and the fence: `task ref:gitops-promotion`, 2026-12-26 00:47 to 01:48 local time, **exit 0**, `G1 to G11 passed, in 3534 s`, 26 assertions. As in the run below, the fence let `tenant-gp-*` through.

`task ref:gitops-promotion`, commit `7f385b6`, 2026-12-25 13:28 to 14:30 local time, **exit 0**: `gitops-promotion: G1 to G11 passed, in 3675 s`. The fence around tenants' Applications let `tenant-gp-*` through while the piece ran, because it has a tenant chart of its own, and `down.sh` closed it. So the run shows nothing of the fence.

## Second run, with the settings that are recommended now

`task ref:gitops-promotion`, 2026-12-23 23:05 to 2026-12-24 00:19 local time, **exit 0**: `gitops-promotion: G1 to G11 passed, in 4126 s`. 26 assertions passed. It ran with the fixes of the security review (below), with `retry.refresh: true` from the start, and without the slow cases of G5, which are now `task ref:gitops-promotion-failures`. That second task ran on 2026-12-24, with its own section below.

| Wait | First run, `retry.refresh` off | Second run, on |
|---|---|---|
| Data repaired and attempt raised, until the tenant runs the new build | 1186 s | **42 s** |
| A suspension behind an unsigned commit, after the seal | 805 s | **98 s** |
| The whole check | 10154 s, slow cases and hook included | 4126 s |

One observation for each. Node container at the end: 4.276 GB of 6.442 GB, with the other pieces of phase 1 on the profile. The disk of the machine was almost full during the run (about 500 MB free).

## The slow cases of G5, as a task of their own

`task ref:gitops-promotion-failures`, 2026-12-24, 15:05 to 16:55 local time, commit `531effe`: **exit 0** in 6581 s, 4 assertions passed and 10 observations recorded. An earlier start was stopped by hand after 7 minutes, to free the cluster, and gave no result.

| Wait | First run | This run |
|---|---|---|
| Suspension committed after 3 retries of a failed sync, Job | 1089 s | 1095 s |
| The same, with `retry.refresh: true` | 100 s | 99 s |
| The same, with the hook | 1020 s | 1020 s |
| Data repaired and attempt raised, until the new build runs, Job, `retry.refresh` off | 1186 s | 1189 s |
| The same, with the hook | 90 s | 28 s |
| Suspension committed at the start of a migration of 240 s, Job | 260 s | 264 s |
| The same, with the hook | 285 s | 285 s |

The two cases against the hook were seen again: 420 s after a resume, and 420 s after a lost tenant file came back, the tenant did not run. After the resume the hook had failed with `role "tenant_gp_beta" is not permitted to log in`. An attempt raised on a tenant that is in sync does nothing with a hook, because Argo CD does not compare hooks.

## First run

Run of 2026-12-23, `task ref:gitops-promotion`, 17:49:59Z to 20:41:17Z, **exit 0**: `gitops-promotion: G1 to G11 passed in 10154 s`. It started from `down.sh`, on the profile `cad` that the bootstrap had made that morning. Everything below is from that run unless a line says "earlier run": those are runs of the same day that stopped before the end. All times are single observations on one Mac, polled every 3 s, not targets.

## Environment

- macOS 27.3 arm64; Podman machine `cad`; minikube profile `cad`, Kubernetes v1.37.0, containerd 2.3.4.
- Argo CD v3.6.7 (chart 10.20.13), repositories read every 30 s; both ApplicationSets poll every 20 s. Retry of a sync: 10 times, pauses from 10 s to 2 min, as in `reference/gitops/applicationset.yaml`.
- CloudNativePG 1.30.2, PostgreSQL 17.12, External Secrets v2.15.0, all of the bootstrap. Registry `registry:3.0.0`.
- Git 2.54.0, GnuPG 2.5.24, Helm v4.3.3, Node v26.15.1.
- Memory: the piece asks for 216 MiB at most by its own sum (the design's target was 200), 72 MiB at the end of the run. Node container at the end: 2.861 GB of 6.442 GB.

## Without a cluster

`task release-files:check`, 20:42Z, exit 0: 56 tests, 56 passed, 0 skipped, 77 s. F1 to F9 of the design, each refusal with a control, and 12 tests of the Git server's rule.

The checks were broken on purpose: 14 were taken out of the writer one at a time. Twelve removals made a test fail at once. Two did not, because the test passed for another reason (forbidden kind, chart check of `adopt`); the two tests were corrected and then failed as they should.

**Changed after the cluster run, the same evening**, from a security review of the commit. Four tests were added and seen failing before the fix; `task release-files:check`: 60 tests, 60 passed. The second run above was made after them and exited 0.

- `follow` brought a premium tenant a build whose emergency was still pending, overdue or refused. It now takes no build that was refused or is overdue, and for a premium tenant none that still waits for a decision. A lost file comes back as it was, never as an earlier build.
- The checks on a chart's objects read the text, so the same YAML in another form passed: a namespace, a hook, or a workload left on. They now read the objects through `yq`, and refuse what readers may take differently: anchors, merge keys, tags that are not plain, keys given twice.
- A trailer over several lines in an unsigned commit could pass for a trusted commit in the writer's own reading of the log, and so choose what `seal` restores. Records now end with NUL and trailers are unfolded. Argo CD does its own check and was not involved.

Known and unchanged: the platform repository, which holds the tenant chart, is not signed (ADR 0012). A project cannot separate the two charts either, since one Application holds both: the kinds a product chart may hold are checked by the writer only.

## On the cluster

| Id | Result | Seen |
|---|---|---|
| G1 | PASS | One signed commit moved `gp-acme` from 1.6.1 to 1.6.2 in 44 s. `gp-beta` had compared the commit and kept chart, objects, Pod and last sync. `gp-new`, without a release file, was on the placeholder, Synced and Healthy |
| G1a | PASS | Digest fixed in the template: the file moved nobody, and the chart refused it ("names another chart"). One edit of the template moved both tenants |
| G1b | PASS | An unsigned commit: in 240 s nobody moved and nobody fell to the placeholder. The ApplicationSet reported the error; **the Application showed no condition in those 240 s** |
| G1c | PASS | A signed release file without its tenant: no Application |
| G1d | PASS | A signed file of another generation removed the product of a running tenant. `follow` repaired it: 41 s |
| G2 | PASS | The chart digest and the image digest that ran in TEST are those that started in PROD |
| G3 | PASS | A signed suspension waited while a release commit was unsigned (100 s observed). A seal by another key changed nothing in 240 s. The writer refused to go on before `seal` and before `adopt`, and after `adopt` made its next promotion |
| G4 | PASS, **with a limit, below** | A workload with 20 sessions, idle between short statements: no Pod, no session, a new login refused (`not permitted to log in`), the same 45 s later. Resuming brought the same build and the 20 sessions back |
| G5 | PASS | A failed migration Job: `gp-new` went to 1.6.3, `gp-beta` kept the same Pod of 1.6.2. The raised attempt completed the release |
| G6 | PASS | Suspension, then purge: the database was dropped, 50 s after the commit. The id came back as generation 2 with its old release file in place: placeholder, and still so after 45 s |
| G7 | PASS | Lost tenant file: workload, guardrails and credential gone in 19 s, database kept, `follow` wrote nothing. After the restore the same build ran after 60 s; its migration ran once more |
| G8 | PASS | A `deny` window held a release and a suspension (90 s). A manual sync applied both: chart 1.6.3, no workload, no migration. After the resume, a manual sync in the closed window ran the waiting release with its migration |
| G9 | PASS | 11 deployments asserted, one event each, with build, attempt, chart digest and release commit; none for the failed one |
| G10 | PASS | 3 replicas set by hand were 1 again in 22 s. A tenant whose cluster is registered but not allowed by the project was not deployed |
| G11 | PASS | Seven signed pushes with another file were refused. A tenant file and a release file with keys of the product chart's own values changed nothing, for a chart taken by digest |

## Recorded, with no expected outcome

**How long a suspension or a repair waits.** A sync that is being retried keeps the commits it started with, and Argo CD starts no other meanwhile (its log: "Skipping auto-sync: another operation is in progress"). A newer commit waits until the retries are used up.

| Case | Plain Job | `PreSync` hook |
|---|---|---|
| Suspension committed at the start of a migration of 240 s | 260 s | 285 s |
| Suspension committed after 3 retries of a failed sync | **1089 s** | 1020 s |
| The same, with `retry.refresh: true` in the ApplicationSet | **100 s** | not run |
| Data repaired and attempt raised, until the tenant runs the new build | 1186 s | 90 s, by a retry of attempt 1 |
| Suspension after the seal of an unsigned head | **805 s** (1268 s after its commit) | not run |

In the last row the ApplicationSet was well again 33 s after the seal (earlier run, 817 s); the rest was the old sync using up its retries.

**A suspension does not end a statement that is running (G4).** PostgreSQL notices that a client is gone when it next talks to it. A `pg_sleep` started in the Pod was still running 60 s after the Pod had ended, with the role already refusing logins. A second one, with `client_connection_check_interval` at 5 s in its session, had ended. An administrator ended the first with `pg_terminate_backend`. So "workload to zero, which ends its sessions" holds for sessions between statements, not for a long statement, which can also be a write.

**The same statement blocks a purge.** Earlier runs, with a workload of long statements: `DROP DATABASE` failed with "is being accessed by other users", and the purge waited until the sessions were ended by hand. CloudNativePG tried again after growing pauses (87 s, then 169 s). In the final run a purge was committed while a Pod with 20 idle sessions was still ending: the database was dropped after 48 s, but the sessions had ended after 42 s, before the change reached the `Database` object. A drop during the end of a Pod was therefore not seen in this run.

**Manual scale to zero with a refused source (G3).** Not reverted in 120 s.

**The hook, to check the reason of PG-D10 (build 1.7.0).**
- *Lost tenant file*: 420 s after the file came back the tenant did not run. The hook's Pod waited for `secret "db-credentials" not found`, which the same sync would have created later. The inference of the design is confirmed.
- *Resume after a suspension*: 420 s later the tenant did not run either. The hook ran before the role was allowed to log in again: `role "tenant_gp_beta" is not permitted to log in`. This was not foreseen in the design.
- *A raised attempt on a tenant in sync* started nothing: a hook is not part of the comparison.
- *For the hook*: its retries run the migration again by themselves; a plain Job that failed stays failed until the attempt is raised.
- Its Job keeps a finalizer that held two namespaces in `Terminating` (earlier run); `down.sh` takes it off.

**Other facts.**
- An Application made again sends its event again: `gp-acme` after its lost file, `gp-new` as generation 2. A receiver has to accept duplicates.
- An Application whose cluster is refused by the project was not deleted 60 s after its tenant file had gone; its finalizer was removed by hand.
- A tenant file with a key that the product chart does not know (here `platform`) stops the product's updates: the chart's schema is closed, and both charts read the same file. The running Pod stays.
- Without a dot at the end of the registry's host name, a search domain of the local network answered `127.0.0.1` (earlier run). `oci://<host>.:5000/...` works in Argo CD.

## Differences from the design

- `approve`, a command more than the five modes: it writes the later decision on an emergency.
- The writer gives a build that a tenant already had the **next** attempt, so that build and attempt name one deployment, one Job and one event. The design raises the attempt only after a failed migration.
- "Going back" to an earlier build needs `--emergency`. The design names no rule.
- G4 with a running statement, and G5 with `retry.refresh`, are additions.
- In G11 the order of the value files is shown for the product chart. The tenant chart's own values were not tried: the product chart refuses that file first.
- Some states were set past the writer, with its own key, because it refuses them: G1a, G1c, G1d, G11, and the changes that start the hook again in G5.

## How it was built

Tests first. Each of these was seen failing before its fix: the tests of the writer and of the Git rule before the code existed; the next attempt of a build that comes back; a signed but malformed file in the history, which stopped every later promotion (found by the cluster run). `check.sh` stopped several times: on faults of its own, and on the running statement of G4, after which its workload was changed from long statements to idle sessions and the long statement became a recorded case. With bash 3.2, an unset variable ended a script with status 0 because of its exit trap; `finish` in `lib.sh` now turns that into a failure.

## Not exercised live

- `tenant-manager` and the real tenant chart are not in this piece: a script and a stand-in chart do their part. They ran with this layout on 2026-12-24 in `task ref:control-plane` (`reference/control-plane/RESULTS.md`): a product promoted to a tenant in `test`, its digest in the API, a suspension seen as applied, a purge only after it, and the refusal of a change of `cluster`. A tenant held by a closed window and a sync started by the service ran the same day, in `task ref:control-plane-failures` (same file).
- Forges: approvals and their hand-over to the job, the refusal of unsigned pushes, rules on file paths. The approval records of the proof are written by the script.
- Reading a hub from outside it, several hubs or clusters, a tenant that changes cluster. One Argo CD stood for two hubs.
- DEV, `snapshot`, premium windows in the writer, the emergency path and the offline release with two people: only in the tests without a cluster. PREPROD does not exist in the proof.
- The weekly slot, the waits, the gate on the hub's state, the train, holds: not built.
- Hibernation, managed instances, SQL Server, MongoDB, real migrations.
- A registry with TLS or credentials, Harbor, signatures of charts and images, air-gapped transfer, OpenBao bootstrap.
- AKS, GKE, RKE2, any cloud. Scale and load.
