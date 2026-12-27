# tenant-releases: results

Run on 2026-12-10, `task ref:tenant-releases`, from 08:37:51Z to 08:59:48Z, **exit 0**. `check.sh` took 1278 s. Everything below is from that run's output unless a section says otherwise.

## 2026-12-26: under enforced impersonation

`task ref:tenant-releases`, commit `a08799e`, 23:09 to 23:30 local time: **exit 0**, `preflight, E1-E5 passed, E6 recorded, in 1167 s`, 14 assertions. Lowest free disk 4,735 MiB. The hub enforces impersonation for every Application now; the sections below describe the run of 2026-12-10.

## Environment

- Mac, Podman machine `cad` active (`task machine:status`: `project machine "cad" is active`).
- Minikube profile `cad`: node `cad`, Kubernetes v1.37.0, containerd 2.3.4, arm64. The node container's memory limit is 6442 MB.
- Argo CD of the bootstrap (`reference/gitops/bootstrap/`), shared and not installed by this piece:
  - Helm release `argo-cd-10.20.4`.
  - `quay.io/argoproj/argocd:v3.6.4` on argocd-server, repo-server, applicationset-controller, notifications-controller and application-controller, each ready 1/1.
  - The bootstrap sets `timeout.reconciliation: 30s`, and the piece's generator polls every 30 s.
- Image of the piece's workloads: `docker.io/library/busybox:1.38.0@sha256:365a051f12e05767b598e643676f14a450fb678a75ccf2beb0052c95d5c73b83`. This is the linux/arm64/v8 manifest of index `sha256:a46257e06c82ad85242d0d38077d0a52d9896389ca60a1a59d3463db586e5fa4`, resolved from Docker Hub on 2026-12-10.
- Git server: the bootstrap's image `localhost/cad/git-server:0.1.0`, with this piece's own configuration and its repository `releases.git`.
- Other workloads on the cluster during the run: the bootstrap and the control-plane proof's four tenants (`tenant-acme`, `tenant-globex`, `tenant-initech`, `tenant-umbrella`).

## Commands and what they showed

| Command | Result |
|---|---|
| `task machine:status` | `project machine "cad" is active` |
| `down.sh` (first) | nothing to remove: `tenant-releases removed (Argo CD kept)` |
| `up.sh` | Argo CD at its pin; the piece fits in memory; namespaces, Git server and receiver created; commit `3a51575` with release `r1` for every tenant; the three `tr-` entries merged into `argocd-notifications-cm`; AppProject and ApplicationSet created. The five Applications reached Synced and Healthy on `r1`, each with Job `migrate-r1` Complete. Done in 15 s. |
| `check.sh` | Preflight passed. E1 to E5: every assertion and control `PASS`. E6: its finding assertion and its control `PASS`, and the observation recorded. |
| `down.sh` (last) | Removed the three `tr-` entries, the ApplicationSet, the Applications, the AppProject and the six namespaces: `tenant-releases removed (Argo CD kept)`. |

Checked by hand after the run: `argocd-notifications-cm` holds only `context`; `argocd-cmd-params-cm` has no `applicationsetcontroller.enable.progressive.syncs`; the only ApplicationSet is `tenants`; the AppProjects are `default` and `tenants`; no namespace of the piece is left; the four control-plane Applications are Synced and Healthy; the kube context is back on `minikube`.

## Preflight

- Argo CD at its pin with both controllers: see "Environment".
- Memory before `up.sh`: the node container used 3004 MiB of 6442 MiB. The requests of the other pods were 2330 MiB, and the piece's planned requests 104 MiB.
- The repository holds `r1` without failure for all five tenants. Each Application was Synced and Healthy at `3a51575` by a sync operation of that commit, with its `migrate-r1` record (for example `2026-12-10T08:37:59Z tenant tr-int migrates to r1 migration to r1 done`). The rings read from the tenant files were `internal`, `early`, `standard`, `standard` and `premium`.

## E1: a version per tenant, by a commit per wave (T1). PASS

The times below run from the push until the check saw the tenant Synced. The check polls every 3 s and checks the tenants of one commit one after another, so each time is an upper bound.

| Commit | Change | Outcome |
|---|---|---|
| `6fd7a89` | `tr-int` to r2 | `tr-int` on r2 (Job `migrate-r2` done), seen 59 s after the push. `tr-early`, `tr-std-a`, `tr-std-b` and `tr-prem` were Synced at `6fd7a89` with no sync operation of it and no `migrate-r2` Job, and stayed on r1. |
| `efc1fb4` | `tr-early` to r2 | `tr-early` on r2, seen 56 s after the push. `tr-std-a`, `tr-std-b` and `tr-prem` stayed on r1. |
| `0b28d3a` | `tr-std-a` and `tr-std-b` to r2 | both on r2, seen 72 s after the push. `tr-prem` stayed on r1. |

The release file per tenant, read as a values file by an Application that the ApplicationSet creates per tenant file, gave each tenant its own version inside one cluster. A commit that touched another tenant's file left a tenant Synced on the new commit with no sync operation.

## E2: a failed migration stops its tenant only (T4). PASS

- Commit `d2892ec` set `tr-std-a` and `tr-std-b` to r3 and asked `tr-std-a`'s Job to fail.
  - `tr-std-b` reached r3, seen 56 s after the push.
  - `tr-std-a`'s operation was `Failed` at `d2892ec`, seen 101 s after the push, after `retries 2` (the retry limit is 2). Its Deployment stayed on r2, and its Job `migrate-r3` was `Failed`. The Job's log: `tenant tr-std-a migrates to r3 migration to r3 failed (asked by the release file)`.
- What Argo CD showed:
  - Operation message: `one or more synchronization tasks completed unsuccessfully (retried 2 times).`
  - Hook: `Job/migrate-r3 PreSync: Failed Job has reached the specified backoff limit`.
  - Condition: `SyncError: Failed last sync attempt to [d2892ec…]: one or more synchronization tasks completed unsuccessfully (retried 2 times).`
  - The Application stayed `OutOfSync` and its health `Healthy`, because the Deployment on r2 was healthy.
  - For the 90 s that followed, nothing changed: no further retry, and the Deployment stayed on r2.
- Second control: commit `59ebe8f` cleared the failure, and `tr-std-a` reached r3, seen 46 s after the push. The new `migrate-r3` ended with `migration to r3 done`.

## E3: a deny window holds a premium tenant (T5). PASS

- Window on AppProject `tenant-releases`: `{"applications":["tr-prem"],"duration":"24h","kind":"deny","manualSync":false,"schedule":"* * * * *","timeZone":"UTC"}`.
- Commit `7bcf308` set `tr-prem` to r2. `tr-prem` showed `7bcf308` as `OutOfSync` 46 s after the push. 120 s later it was still `OutOfSync` at `7bcf308`, with its last operation `Succeeded at 3a51575`, its Deployment on r1 and no `migrate-r2` Job. Argo CD showed no condition on the Application.
- Control: during the window, commit `9428b16` brought `tr-int` to r3, seen 39 s after the push, and `tr-prem` stayed on r1.
- Second control: the window was removed at 08:49:10Z, and `tr-prem` reached r2 at `9428b16` (the head) 63 s later.

## E4: a hold, then a catch-up one release at a time (T6). PASS

- Commit `0a14611` brought `tr-int`, `tr-std-a` and `tr-std-b` to r4. `tr-prem` and `tr-early` were held on r2: Synced at `0a14611`, no sync operation, no `migrate-r3` Job.
- Catch-up of `tr-prem`:
  - Commit `4eb8a80` brought it to r3. Job `migrate-r3` ran from 08:52:00Z to 08:52:03Z, and the Deployment was on r3 before the next commit.
  - Commit `92c27eb` brought it to r4. Job `migrate-r4` ran from 08:52:57Z to 08:52:59Z.
  - So `migrate-r3` finished before `migrate-r4` started. The ReplicaSets of `tenant-tr-prem` by release: `r1,r2,r3,r4`.
- Control: commit `79e4906` took `tr-early` straight from r2 to r4.
  - Jobs in `tenant-tr-early`: `migrate-r1 migrate-r2 migrate-r4`. There is no `migrate-r3`.
  - ReplicaSets by release: `r1,r2,r4`.
  - Argo CD applied the state of the commit and ran only the migration of the release in it. The stepping on `tr-prem` came from the commits, so a tool that meets T6 has to make the steps itself.

## E5: an event per deployment (T9). PASS

- For the commits of E1 to E4 there were 14 deployments and 14 payloads, exactly one per tenant and commit. Each payload carried the tenant, the release, the commit and the operation's end time.
- Refusal: there was no payload for `tr-std-a` on `d2892ec`, whose Job failed.
- Controls: there was one payload for `tr-std-b` on `d2892ec` and one for `tr-std-a` on `59ebe8f`.
- The trigger is the catalog `on-deployed` of v3.6.4, copied as `tr-on-deployed`. The payload format is the piece's own template.
- The release in the payload is read from the operation's PreSync Job name (`migrate-<release>`), not from the Deployment.

The receiver's log of the whole run, copied before `down.sh` deleted it. It holds no secret.

```text
2026-12-10T08:38:07Z POST {"tenant":"tr-early","release":"r1","commit":"3a515756446bd0ad7c6e03c9c5cd3079b775e47d","finishedAt":"2026-12-10T08:38:06Z"}
2026-12-10T08:38:07Z POST {"tenant":"tr-std-a","release":"r1","commit":"3a515756446bd0ad7c6e03c9c5cd3079b775e47d","finishedAt":"2026-12-10T08:38:07Z"}
2026-12-10T08:38:07Z POST {"tenant":"tr-int","release":"r1","commit":"3a515756446bd0ad7c6e03c9c5cd3079b775e47d","finishedAt":"2026-12-10T08:38:07Z"}
2026-12-10T08:38:07Z POST {"tenant":"tr-prem","release":"r1","commit":"3a515756446bd0ad7c6e03c9c5cd3079b775e47d","finishedAt":"2026-12-10T08:38:07Z"}
2026-12-10T08:38:07Z POST {"tenant":"tr-std-b","release":"r1","commit":"3a515756446bd0ad7c6e03c9c5cd3079b775e47d","finishedAt":"2026-12-10T08:38:07Z"}
2026-12-10T08:39:09Z POST {"tenant":"tr-int","release":"r2","commit":"6fd7a8944e190f67fb994ca8e155523de41d620e","finishedAt":"2026-12-10T08:39:06Z"}
2026-12-10T08:40:04Z POST {"tenant":"tr-early","release":"r2","commit":"efc1fb4ebc686db21f62dc4cc9859e0846236901","finishedAt":"2026-12-10T08:40:04Z"}
2026-12-10T08:41:38Z POST {"tenant":"tr-std-a","release":"r2","commit":"0b28d3a627fc15110b86d34bfb1cacba88897237","finishedAt":"2026-12-10T08:41:38Z"}
2026-12-10T08:41:41Z POST {"tenant":"tr-std-b","release":"r2","commit":"0b28d3a627fc15110b86d34bfb1cacba88897237","finishedAt":"2026-12-10T08:41:38Z"}
2026-12-10T08:42:37Z POST {"tenant":"tr-std-b","release":"r3","commit":"d2892ec31068408e51e5f2a103470fbda4cb1d64","finishedAt":"2026-12-10T08:42:37Z"}
2026-12-10T08:45:42Z POST {"tenant":"tr-std-a","release":"r3","commit":"59ebe8fe2a2bde1088c60422fb9756fd66da0274","finishedAt":"2026-12-10T08:45:39Z"}
2026-12-10T08:49:07Z POST {"tenant":"tr-int","release":"r3","commit":"9428b16e7e8d35b2f311bcb5e0fc94dd23148bb5","finishedAt":"2026-12-10T08:49:07Z"}
2026-12-10T08:50:08Z POST {"tenant":"tr-prem","release":"r2","commit":"9428b16e7e8d35b2f311bcb5e0fc94dd23148bb5","finishedAt":"2026-12-10T08:50:08Z"}
2026-12-10T08:50:38Z POST {"tenant":"tr-std-a","release":"r4","commit":"0a14611ad0fc3c672fe4531f2f2f8b89b8a970ae","finishedAt":"2026-12-10T08:50:38Z"}
2026-12-10T08:50:47Z POST {"tenant":"tr-int","release":"r4","commit":"0a14611ad0fc3c672fe4531f2f2f8b89b8a970ae","finishedAt":"2026-12-10T08:50:47Z"}
2026-12-10T08:51:05Z POST {"tenant":"tr-std-b","release":"r4","commit":"0a14611ad0fc3c672fe4531f2f2f8b89b8a970ae","finishedAt":"2026-12-10T08:51:05Z"}
2026-12-10T08:52:08Z POST {"tenant":"tr-prem","release":"r3","commit":"4eb8a809769f1cd9f94b14b4c2c695a30e5fbef9","finishedAt":"2026-12-10T08:52:08Z"}
2026-12-10T08:53:07Z POST {"tenant":"tr-prem","release":"r4","commit":"92c27ebd4b2dc2507a7368de13d4c9b9dc5a3ed8","finishedAt":"2026-12-10T08:53:04Z"}
2026-12-10T08:53:37Z POST {"tenant":"tr-early","release":"r4","commit":"79e4906daf7861bf58fa7397ec54fa626f330564","finishedAt":"2026-12-10T08:53:37Z"}
2026-12-10T08:55:07Z POST {"tenant":"tr-int","release":"r5","commit":"1361fe6189a8d2a7096a867df287501590c528ac","finishedAt":"2026-12-10T08:55:07Z"}
2026-12-10T08:55:18Z POST {"tenant":"tr-early","release":"r5","commit":"1361fe6189a8d2a7096a867df287501590c528ac","finishedAt":"2026-12-10T08:55:18Z"}
```

## E6: RollingSync on a failure (RG2). Observation, with one assertion and one control

### Set-up

- `applicationsetcontroller.enable.progressive.syncs` was absent before the run. It was saved as `<absent>`, set to `"true"`, and the ApplicationSet controller was restarted.
- The strategy has one step per ring, in order `internal`, `early`, `standard` (`maxUpdate: 1`), `premium`.

### Assertion (finding onprem F10): PASS

- Before the strategy, each of the five Applications had `syncPolicy.automated {"prune":true,"selfHeal":false}`.
- With the strategy, each had `{"enabled":false,"prune":true,"selfHeal":false}`. Argo CD v3.6.4 keeps the block and sets `enabled: false`; it does not remove the block (`disableAutomatedSync` in `applicationset/progressivesync/progressive_sync.go` at v3.6.4).
- Recorded, not asserted: the 4 Applications of other pieces kept automated sync on (4 of 4), both before the strategy and with it.

### Observation

Commit `1361fe6` set r5 for `tr-int`, `tr-early` and `tr-std-b`, and r5 with a failing Job for `tr-std-a`. `tr-prem` was not changed. The check watched every 10 s until nothing changed for 120 s, which ended 340 s after the commit.

What happened, in order:

| Time after the commit | What happened |
|---|---|
| +22 s to +54 s | The Applications became `OutOfSync` one by one, and the ApplicationSet set each to `Waiting`. |
| +75 s | Step 1: `tr-int` became `Pending` and its sync started. At +86 s it was on r5 and `Healthy` in its step. |
| +86 s | Step 2: `tr-early` became `Pending` and its sync started. At +96 s it was on r5 and `Healthy` in its step. |
| +96 s | Step 3, `maxUpdate: 1`: `tr-std-a` was picked, became `Pending`, then `Progressing` (+150 s). Its operation ran with retries and ended `Failed` at `1361fe6` (+213 s, `retries 2`). Its Deployment stayed on r4, and its Job `migrate-r5` was `Failed`. |
| from +22 s to the end | `tr-std-b` stayed `Waiting` (`Application has pending changes, setting status to Waiting`): `OutOfSync` at `1361fe6`, last operation at `0a14611`, Deployment on r4, no `migrate-r5` Job. |
| to the end | `tr-std-a` stayed `Progressing` in step 3 (`Application resource became Progressing, updating status from Pending to Progressing`) until the end of the observation. Its operation had failed and its health was `Healthy`. |
| to the end | Step 4: `tr-prem` stayed `Healthy` in its step, with nothing to sync (no change for it). |
| to the end | Earlier steps were not touched: `tr-int` and `tr-early` stayed on r5, Synced and Healthy. Nothing was rolled back. |

In short: with `maxUpdate: 1`, the failed tenant held the rest of its step. The second tenant of the step was never synced, and the failure did not move to a state that released the step within 340 s. Nothing showed that the next step would be blocked, because `tr-prem` had nothing to sync. Whether a later step with pending changes would wait is therefore not observed.

### Control: PASS

The strategy was removed, the entry restored to `<absent>`, and the controller restarted. The five Applications got `syncPolicy.automated {"prune":true,"selfHeal":false}` back.

## Memory

| When | Node container (podman stats) | Sum of requests, all pods | Requests of the piece | Machine `cad` (`free -m`) |
|---|---|---|---|---|
| after `up.sh` | 3.083 GB of 6.442 GB | 2394 MiB | 64 MiB | used 3980, available 11960 of 15941 MiB |
| after the preflight | 3.09 GB of 6.442 GB | 2394 MiB | 64 MiB | used 4002, available 11939 of 15941 MiB |
| at the end of `check.sh` | 3.043 GB of 6.442 GB | 2402 MiB | 72 MiB | used 3950, available 11991 of 15941 MiB |

No Pod was `Pending` for resources and no container was `OOMKilled`: `guard_pods` ran at every wait.

## Earlier runs on the same day (development, not the record above)

1. `check.sh` alone, after `up.sh`. E1 to E5 passed. E6 failed on its F10 assertion: `5 of the five Applications still have automated sync`. The cause was in the check, not in Argo CD: the jq test `(.automated.enabled // true)` reads `enabled: false` as absent. It was corrected to `.enabled != false`, after reading `disableAutomatedSync` in the v3.6.4 source.
2. `task ref:tenant-releases`: exit 0. A line labelled "before the strategy" was printed after the strategy had been applied. The label was moved and a recorded line was added for the other pieces' Applications. The run above is the one after these two changes.

## Rerun of 2026-12-22 in `task e2e`

`task e2e` ran this piece with **Argo CD v3.6.7**: preflight and E1-E5 passed, E6 recorded, in 1206 s. E5: 14 deployments, 14 payloads. E6 gave the same picture as on v3.6.4: automated sync off on the five Applications; the failed tenant stayed `Progressing` with its operation `Failed` after 2 retries, and the second tenant of its step was still `Waiting`, not synced, 338 s after the commit. The whole run, its environment and the earlier runs of that day are in `reference/RESULTS-phase-1.md`.

## Not exercised live

- The promotion tool, its waits counted from "synced and healthy", the Monday slot, the 14-day floor and the gate of D8. The script made the commits itself (T2, T3, T11).
- The limits on skipped windows, the deadline, a tenant's approval and the notices (T7, MR8, MR9, D9). Also patch builds and critical fixes (T8, T12), and the schema left by a withdrawn candidate (MR11b).
- Real migrations on PostgreSQL, SQL Server or MongoDB, their duration, and the backup before a catch-up (TR-D17). The migration here is a stub Job.
- Dedicated clusters and waves across clusters: `tr-prem` is a namespace on the shared node. Also not exercised: the management cluster of ADR 0006, signed commits and source integrity on the release repository, and the interplay with `tenant-manager` and its `failed` deadline (Q22).
- Scale: five Applications, not hundreds (RG14).
- Argo CD on AKS, GKE and RKE2 (T10, RG3). Also Fleet Manager, GKE rollout sequencing, Cloud Deploy, KubeFleet, Rancher Fleet, system-upgrade-controller, the providers' maintenance windows and channels, and managed database windows.
- E6: what a later RollingSync step with pending changes does after a failure in an earlier step, because the premium step had nothing to sync; and what happens after more than 340 s.
