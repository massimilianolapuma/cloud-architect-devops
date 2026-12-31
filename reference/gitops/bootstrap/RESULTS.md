# Results: control-plane bootstrap and provisioning Job (plan Task 10)

Date: 2026-12-07. Every result below was seen in this session; nothing is copied from what a command should print.

## 2026-12-30: with the entry of the logins

`task ref:gitops-bootstrap`, each time from a deleted profile, local times: 17:56 to 18:03 at commit `4a62be9`, **exit 0** in 442 s, and 20:32 to 20:39 at `36f8552`, **exit 0** in 443 s. `All 25 bootstrap assertions passed.` both times. New is that the rights in OpenBao are asked for the entry `logins` too, and that `tenant-manager` takes lists of logins. Lowest free disk 5,186 MiB.

## 2026-12-27: OpenBao with TLS only, and the role that lists the names of keys

`task ref:gitops-bootstrap`, local times, each time from a deleted profile (the first and the second after `task ref:isolation`).

| Run | Commit | Result | Lowest free disk |
|---|---|---|---|
| 07:41 to 07:49 | `0473937` | **Exit 201 at B25**, B1 to B24 passed | 5,306 MiB |
| 07:58 to 08:08 | `cda7353` | **Exit 0**, 575 s: `All 25 bootstrap assertions passed.` | 5,262 MiB |
| 08:26 to 08:34 | `cda7353` | **Exit 0**, 524 s, 25 assertions | 6,121 MiB |

The same 25 held on a platform that was rebuilt from its archive, on commit `2eadf28`, with the `curl` that believes OpenBao's CA only (`reference/platform-recovery/RESULTS.md`, P3d).

- **B25, the renewal:** the new certificate was served 95 s and 27 s after it was stored. The Pod and its restarts were the same, OpenBao was open at every look, and `curl` with the CA went on.
- **B25, who is refused:** a request without TLS; `bao` in the Pod with another CA; a store of External Secrets with another CA, which got no value.
- **B17:** the role `platform-key-names` may list the names of the Transit keys, and did; on a key's entry, its use, its export, a tenant's credential and the platform's secrets it has nothing.
- **The failed run** was a mistake of the script. External Secrets refused the certificate (`x509: certificate signed by unknown authority`), but says why only in the log of its controller.
- **The `curl` of macOS** accepts the CAs of the system beside `--cacert`: a public site passed that our CA had not signed. With `OPENSSL_X509_TEA_DISABLE=1` it did not, so `bao_curl` sets it since `c451290`. The runs above were before that.

**Not exercised here:** cert-manager as the issuer, a change of the CA, an installation that goes over from OpenBao without TLS, a certificate that ends by itself.

## 2026-12-26 and 27: two Applications for each tenant

`task ref:gitops-bootstrap`, each time from a deleted profile, local times. B6, B7, B12, B20 and B24 are as they are now for the first time.

| Run | Commit | Result | Lowest free disk |
|---|---|---|---|
| 2026-12-26, before 032d3fc was merged | `ee6f1e8`, `99a643d` | Exit 0 twice, 24 assertions; 397 s and 428 s | 6,270 MiB |
| 2026-12-26, with the corrections of both reviews | `0c1b77e` | **Exit 0**, 397 s: `All 24 bootstrap assertions passed.` | 6,283 MiB |
| 2026-12-26, 22:03 to 22:09, after `task ref:isolation` | `a08799e` | **Exit 0**, 337 s, 24 assertions | 5,371 MiB |
| 2026-12-27, 00:08 to 00:16 | `a08799e` | **Exit 0**, 478 s, 24 assertions | 6,494 MiB |

- **B20:** no living object of a tenant was there, so that the living ones pass was not shown here. `task ref:control-plane` shows it: its tenants were synced under the same fence.
- **B24:** five verbs on eight kinds in the tenant's own namespace and nothing elsewhere; the sample product passes, thirteen other requests do not.

## 2026-12-25: the fence, the CA of the shared server, and what a move to another hub needs

`task ref:gitops-bootstrap` from a deleted profile, local times.

| Run | Commit | Result |
|---|---|---|
| 10:46 to 10:51 | `350f712` | **Exit 1 at B20**: the fence refused the tenant chart's own provisioning Job |
| 10:56 to 11:03 | `a0ed1f4` | Exit 0: `All 23 bootstrap assertions passed.`, then the tests of the provisioning Job; 410 s in all |

**What the first run found, and no offline check could:** the API server of Kubernetes 1.37 writes `manualSelector: false` into every Job, and the policy did not know that field. Every sync of every tenant would have been refused. The offline objects have the field now, and `true` is refused. Beside the runs, each of the 125 different objects that the tenant chart renders in all its states, a move and a rehearsal included, was tried once as Argo CD's controller with `--dry-run=server`: all were admitted but the form of a recovered server, which CloudNativePG refuses as it is meant to.

- **B20:** no living object of a tenant was there yet, so "what is there already passes" was not shown by this run.
- **B21:** the same Pod reaches OpenBao, the shared server, DNS and the API server without the label, and none of them with it.
- **B22, B23:** the certificate without its key; the role `tenant-move` with real sign-ins.

**Not exercised here:** a rehearsal's Application, a run of a move, a volume of the class `move-files`, a deletion by Argo CD.

## 2026-12-24 and 25: OpenBao on PostgreSQL, the service's key in it, and who may do what there (ADR 0017)

`task ref:gitops-bootstrap`, each time from a deleted profile. Local times.

| Run | Commit | Seal | Result |
|---|---|---|---|
| 23:26 to 23:33 | `4cf05ab`, before it was committed | `static` | exit 0: 17 assertions, 6 of 6 tests of the Job; `up.sh` alone 231 s |
| 23:33 to 23:34 | the same profile | `static` | The Pod of OpenBao deleted: the new one waited for its key; `up.sh` gave it, the data was there, 17 assertions |
| 23:49 to 23:57 | `9b93686`, before it was committed | `shares` | exit 0: 18 assertions, 6 of 6; then the Pod deleted, opened again with two shares, 18 assertions |
| 00:00 to 00:43 | `ea8a3cd` | `static` | exit 0: 19 assertions, 6 of 6; then `task services:test:db`, 63 and 5 tests, and `task ref:control-plane`, `All 16 control-plane assertions passed.` in 2101 s |

**Three things were wrong in the first version, and none was found by its own 17 assertions.**

- **The provisioner could give itself any path.** It had always written a policy and a role `tenant-*`, whose content nothing limits. With the service's signing key in the same OpenBao that became a way to sign as `tenant-manager`. Found by reading. Tried before the change on OpenBao 2.7.3, with a control each: a role bound to namespaces `tenant-*` takes `tenant-lab1` and refuses `labother` and `tenantlab`; a policy whose path holds the namespace of the caller opens that path (200) and no other (403); after the namespace was made again, the old token still read the path, so it now lives 120 s instead of 600.
- **`oa-admin` could connect to OpenBao's own database.** The password stood in `PGPASSWORD`, which the driver of the database engine reads too: a connection without any password was accepted (204), one with a wrong password refused (400). B14 now asks for it.
- **TLS to that database was optional** for the time of one commit. B19 now shows it demanded by both sides.

**Seen on the way:** `openbao-db-rw.openbao.svc.cluster.local` without a dot at its end was answered with 127.0.0.1 by a search domain of this network; after its last share OpenBao answered 500 for a moment, so the scripts wait until it serves; `kubectl auth can-i create serviceaccounts/token` asks for a service account *named* token, and `--subresource=token` for the right that was meant.

**Not exercised:** a change of the static key or of the shares, a new password or CA of the database under a running OpenBao, several Pods of OpenBao, a key mounted from a provider's store.

## 2026-12-24: the layout of ADR 0012

Built on 2026-12-23. Every result further down is of the code before it.

`task ref:gitops-bootstrap` ran twice, each time from a deleted profile: at `e0898e5`, exit 0 in 357 s, and at `94a6933`, exit 0 in 347 s. Both ended `All 16 bootstrap assertions passed.`; `up.sh` alone took 198 s in the second. The assertions that changed or are new, as the second run printed them:

- **B6:** `strict` on `tenants.git` with the service's key, and on each release repository with its writer's key and the emergency key; the four keys in `argocd-gpg-keys-cm` and in the repo-server keyring.
- **B7:** two ApplicationSets in the project `tenants`, and the placeholder chart that tenant-manager knows is the one the registry holds. Their condition is recorded, not asserted, because the tenants repository starts empty.
- **B8:** each of the four repositories takes pushes from its own writer and from nobody else.
- **B12:** on Applications, tenant-manager may read, and start a sync of the revisions already compared; nine other patches were refused by the admission policy.
- **B16:** both release repositories refuse seven other files and two other references, with their writer's own credential. That they take release files is shown by A13 of `task ref:control-plane`.

**The provisioning Job:** the six cluster tests of `task provisioning:test`, which are part of this task, passed in both runs. One is new: a running statement of a role is ended, nothing of another tenant is, and the step can be run again.

**Memory:** 1850 MiB requested by the running Pods, the chart registry's 32 MiB included; the node container used 2.405 GB of 6.442 GB. The figures further down are without it.

Without a cluster, on 2026-12-23: `task charts:check` (it validates the ApplicationSets, the AppProject and the new manifests against the pinned schemas, and `reference/gitops/tests.sh` asserts on them); `task release-files:check`, 80 passed, 0 failed (it starts the Git server's entrypoint without its web server and pushes to each repository); and the health check of the CloudNativePG `Cluster` in gopher-lua next to Argo CD's own: the same answer in the seven states without hibernation that Argo CD's handles, `Healthy` instead of `Suspended` for a hibernated cluster, `Progressing` while it is on its way.

**Not exercised:** `up.sh` on a profile made before this layout, where it stops on purpose.

## 2026-12-10: profile with audit flags (OA-D27) and the administrative path of operator-access (OA-D26)

Seen in this session; the 2026-12-07 sections below are unchanged and describe the bootstrap before these changes.

**Commands, in order.**

1. `bash reference/testbed/profile.sh` against the profile made by the old bootstrap: exit 1, `SETUP FAILURE: profile cad is running WITHOUT the API-server audit flags (OA-D27).` `It is not restarted here, because it may have workloads. Run: task testbed:down, then this again.`
2. `bash check.sh` with the new B14, against that old bootstrap: B1 to B12 passed, then `FAIL: service account operator-access/operator-access-admin is missing` (exit 1). This is the failing test before the change.
3. `task testbed:down` (the one deletion the user allowed, OA-D28): `Removed all traces of the "cad" cluster.`
4. `task ref:gitops-bootstrap`, first run. `profile.sh` created the profile in two starts. The first was plain. Then `minikube -p cad cp` put the policy into the node at `/etc/ssl/certs/cad-audit-policy.yaml`. The second start, with the flags, printed `apiserver.audit-policy-file=/etc/ssl/certs/cad-audit-policy.yaml` and `apiserver.audit-log-path=-` under "Preparing Kubernetes v1.37.0 on containerd 2.3.4". The API server then ran with `--audit-log-path=-` and `--audit-policy-file=/etc/ssl/certs/cad-audit-policy.yaml`; policy sha256 `439ce56e65f2bb9bc20890a8f7952d9a2d4ca5143408bbb8cb577d52af5fba09`. **Nothing was written under `~/.minikube/files`:** the way that stays inside profile `cad` worked. The builder stopped this run before OpenBao was initialised, to apply a correction to `oa-admin` from the controller; OpenBao had been installed and not initialised.
5. `task ref:gitops-bootstrap`, second run, with the narrowed `oa-admin`: up.sh exit 0; B14 failed because of a bug in the test (it used the port-forward of B12, HTTP 404); fixed, then `bash check.sh`: all 14 passed. In this run the piece's policies had been written with `control_group = { ... }`. OpenBao accepted them without error and did not hold any request; the documented syntax is a block, `control_group { ... }`. The root token was already revoked, so they could not be rewritten.
6. `kubectl --context cad -n openbao delete pod openbao-0`. The pod came back with a new `emptyDir`, so OpenBao was uninitialised. No profile was deleted.
7. `task ref:gitops-bootstrap`, third run, 01:41 to 01:43: **exit 0**. `profile cad is running with the audit flags; not restarted`. OpenBao initialised again; the init branch printed the five `oa-userpass` users with their policies, `audit device to-file/ type file file_path /openbao/audit/audit.log` and `audit device to-stdout/ type file file_path stdout` (**both audit devices from the server configuration; none was enabled through the API**), and `initialised, unsealed and configured; root token revoked`. B1 to B14 passed (`All 14 bootstrap assertions passed.`); provisioning tests `Total tests: 5`, `Passed: 5`.

**B14 as run** (third run): `operator-access-admin: database connections and roles, Kubernetes roles, user passwords; read on oa- policies, mounts and identities; every policy write, policy attachment, alias, auth method and mount refused (403)`, `provisioner: denied on every oa- object tried`. Each refusal was a real request answered 403. The positive control, setting the password of `oa-outsider`, was answered 204.

**Memory after the bootstrap (B13, third run):** node container `2.549GB / 6.442GB` (podman stats); sum of memory requests of running pods 1754 MiB; the Kubernetes node reports capacity and allocatable `16324240Ki`, which is the machine's memory and not the 6 GiB limit of the profile; machine `cad` `free -m`: total 15941, available 12392.

**What `oa-admin` still reaches**, and the provisioner's reach observed while building it: see `README.md`, "The administrative path of `reference/operator-access`". In short: its holder can sign in as every `oa-` user, the approver included, so the two-person control of the proof does not hold against it. It runs any SQL that the engine's users run on the operator-access cluster. It defines Kubernetes roles that are bounded by OpenBao's service account. It hashes values with the audit key. The provisioner can write `tenant-*` policies of any content and bind them to its own service account. That was not exercised.

**Not exercised live (2026-12-10):** `reference/testbed/smoke.sh` and `reference/isolation/up.sh` with the new helper (only the bootstrap created the profile); the `Stopped` branch of `profile.sh` (start of an existing, stopped profile); `task ref:control-plane` on the new bootstrap (left to `task e2e`, OA-D28).

## 2026-12-10, later: the notifications controller is on

`values/argocd.yaml` now sets `notifications.enabled: true`, one replica, requests 10m / 64Mi and limits 250m / 128Mi. The tenant-releases proof (ADR 0009) shares this Argo CD and its preflight asks for the notifications controller, which the bootstrap had left off; the controller is given no service, template or subscription here. Changed by the controller of the session before that proof was built.

`task ref:gitops-bootstrap` was run once on the profile already up (created that night by the changed `up.sh`, with the four tenants of run 7 of the control-plane proof on it): the Helm release `argocd` was upgraded in place, `up.sh` printed `bootstrap done in 31 s`, and the task exited 0: `All 14 bootstrap assertions passed.`, with `argocd/Deployment/argocd-notifications-controller: 1/1` under B1 and B2 covering its container; provisioning tests `Total tests: 5`, `Passed: 5`. Not a clean run: the profile was not deleted first. B13 as printed:

```
==> B13 memory after the bootstrap (recorded, not asserted)
  node capacity memory: 16324240Ki, allocatable: 16324240Ki
  Allocated resources:
    (Total limits may be over 100 percent, i.e., overcommitted.)
    Resource           Requests      Limits
    --------           --------      ------
    cpu                1820m (30%)   8200m (136%)
    memory             2330Mi (14%)  3914Mi (24%)
    ephemeral-storage  0 (0%)        0 (0%)
    hugepages-1Gi      0 (0%)        0 (0%)
    hugepages-2Mi      0 (0%)        0 (0%)
    hugepages-32Mi     0 (0%)        0 (0%)
    hugepages-64Ki     0 (0%)        0 (0%)
  sum of memory requests of running pods (all namespaces): 2330 MiB
  minikube node container (podman stats):
  cad 3.105GB / 6.442GB
  machine cad (free -m):
                 total        used        free      shared  buff/cache   available
  Mem:           15941        4052         723         148       11563       11889
  Swap:              0           0           0
PASS B13: memory recorded
```

The sections below were not rewritten for this run.

## Environment

- **Podman machine:** `cad` (applehv, Rosetta, 6 CPUs, 16384 MiB), Podman 6.1.4. `task machine:status` printed `project machine "cad" is active` before each container or cluster command.
- **Cluster:** minikube v1.39.0, profile `cad`, created by `up.sh`:
  - podman driver (rootless: `MINIKUBE_ROOTLESS=true`), containerd 2.3.4, Kubernetes v1.37.0, Calico;
  - flags `--memory=6g --cpus=4`, the same as `reference/isolation/up.sh` and `reference/testbed/smoke.sh`.
- **Kube context:** `minikube` before and after every run. `up.sh` restores it after `minikube start -p cad`.
- **Mac:** kubectl client v1.37.3, helm v4.3.2, kubeconform v0.8.0 (installed with `brew install kubeconform` for this task), yq v4.54.3, .NET SDK 11.0.100, git 2.54.0, Node 26.14.0.

## Versions pinned (`versions.sh`) and observed running (B3)

| Component | Pinned | Observed |
|---|---|---|
| Argo CD | v3.6.4, chart `argo-cd` 10.20.4 | `quay.io/argoproj/argocd:v3.6.4` |
| CloudNativePG operator | 1.30.2, chart `cloudnative-pg` 0.29.2 | `ghcr.io/cloudnative-pg/cloudnative-pg:1.30.2` |
| PostgreSQL (registry, shared, premium tenants) | `ghcr.io/cloudnative-pg/postgresql:17.12-minimal-trixie` | `server_version 17.12 (Debian 17.12-1.pgdg13+1)` |
| OpenBao | v2.7.3, chart `openbao` 0.30.8 | `quay.io/openbao/openbao:2.7.3`, `version 2.7.3, storage pebbledb` |
| External Secrets | v2.15.0, chart 2.15.0 | `ghcr.io/external-secrets/external-secrets:v2.15.0` |
| Git server (built in the cluster) | `docker.io/library/alpine:3.24.4` + `git`, `git-daemon`, `lighttpd`, `lighttpd-mod_auth` | build log: `git version 2.54.1`, `lighttpd/1.4.85` |
| tenant-manager, tenant-provisioner (built in the cluster) | `mcr.microsoft.com/dotnet/sdk:11.0.100-alpine3.24` → `aspnet:11.0.0-alpine3.24` / `runtime:11.0.0-alpine3.24` | build log: `git version 2.54.1`, `gpg (GnuPG) 2.4.9` in the tenant-manager image |

The Alpine packages are not pinned to a version: the build installs what Alpine 3.24 serves on the day, and the build log above records it.

## `task charts:check` (in `task verify`, 2026-12-07)

Exit 0. From the output:

```
Summary: 16 resources found in 1 file - Valid: 16, Invalid: 0, Errors: 0, Skipped: 0      (tenant/premium)
Summary: 17 resources found in 1 file - Valid: 17, Invalid: 0, Errors: 0, Skipped: 0      (tenant/standard)
tenant chart: all assertions passed
Summary: 5 resources found in 1 file - Valid: 5, Invalid: 0, Errors: 0, Skipped: 0        (tenant-manager/proof)
tenant-manager chart: all assertions passed
Summary: 17 resources found in 7 files - Valid: 17, Invalid: 0, Errors: 0, Skipped: 0     (ApplicationSet, bootstrap manifests)
Sum of memory requests per render (PC18):
  memory requests (tenant/premium): 352 MiB (369098752 bytes)
  memory requests (tenant/standard): 96 MiB (100663296 bytes)
  memory requests (tenant-manager/proof): 128 MiB (134217728 bytes)
charts:check OK
```

What the per-tenant sums count:

- **Standard (96 MiB):** the provisioning Job only. The tenant's database is inside the shared cluster, already counted by the bootstrap.
- **Premium (352 MiB):** the Job and the tenant's own PostgreSQL instance (256 MiB).
- **Not counted:** CloudNativePG's `initdb` pod, which runs before the instance and ends.

## Clean runs: `task testbed:down`, then `task ref:gitops-bootstrap`

Run twice from a deleted profile, both on 2026-12-07.

| | Run 1 | Run 2 |
|---|---|---|
| Exit code | 0 | 0 |
| `up.sh` | `bootstrap done in 150 s` | `bootstrap done in 156 s` |
| Whole task (cluster, bootstrap, assertions, Job tests) | not timed | 22:17:55 to 22:22:57 |
| Service key generated for the run | `F635DAC6C4F64F06` | `A91E4C28D133B94C` |
| `check.sh` | `All 13 bootstrap assertions passed.` | `All 13 bootstrap assertions passed.` |
| Job tests | `Total tests: 3`, `Passed: 3` | `Total tests: 3`, `Passed: 3` |

Raw tail of run 2:

```
PASS B1: Argo CD, CloudNativePG (operator, registry, shared), OpenBao, External Secrets, git server and tenant-manager ready, one replica each
PASS B2: requests and limits on every container of the running pods in: argocd cnpg-system external-secrets openbao gitops control-plane data provisioning
PASS B3: images match versions.sh
PASS B4: OpenBao initialised and unsealed, not dev mode, pebbledb on emptyDir
PASS B5: kubernetes auth works; the provisioner's rights stop at tenant-* objects
PASS B6: AppProject tenants: strict, key A91E4C28D133B94C, in argocd-gpg-keys-cm and in the repo-server keyring; argocd not a destination
PASS B7: ApplicationSet tenants present (its condition is recorded, not asserted: the tenants repository starts empty)
PASS B8: reads anonymous, pushes to tenants.git refused without tenant-manager's credential
PASS B9: an unsigned commit of tenants.git is refused by source integrity; probe branch and Application removed
PASS B10: REVOKE CONNECT ... FROM PUBLIC holds on postgres, template1 and the initdb database of both clusters
PASS B11: tenant-data-retain: Retain, provisioner k8s.io/minikube-hostpath (the default StorageClass's)
PASS B12: tenant-manager: 401 without a token; read-only on Applications in argocd, nothing else there
PASS B13: memory recorded
All 13 bootstrap assertions passed.
  Passed TenantProvisioner.Tests.ClusterTests.Deprovision_WhileDatabaseExists_FailsVerification [6 s]
  Passed TenantProvisioner.Tests.ClusterTests.Provision_AfterDeprovision_StartsEmpty [1 m 3 s]
  Passed TenantProvisioner.Tests.ClusterTests.Provision_Twice_SecondIsNoOp [1 m 1 s]
Test Run Successful.
Total tests: 3
     Passed: 3
exit=0
```

Details printed by the assertions, the same in both runs except where noted:

- **B7, ApplicationSet:** `ErrorOccurred: True: error generating params from git: error retrieving Git files: rpc error: code = Internal desc = unable to resolve git revision : failed to list refs: remote repository is empty`, and `Applications: 0`. The tenants repository is created empty. In the smoke run below, the generator produced Applications once tenant-manager had written its first commits; the condition itself was not read again.
- **B8, Git server:** `tenants.git refs: 0`. Anonymous push and push as another user both answered `401`.
- **B9, source integrity:**
  - run 1: `ComparisonError: GIT/GPG: Failed verifying revision 10d013658e8d... by 'probe <probe@cad.local>': unsigned (key_id=)`, sync status `OutOfSync`;
  - run 2: the same message for revision `9cbbaa5d79b8...`.
- **B10, CONNECT:**
  - `data/shared-1`: no database grants CONNECT to PUBLIC (`app,postgres,template1`);
  - `control-plane/registry-1`: the same (`postgres,registry,template1`).
- **API server endpoint** written into the platform repository: `192.168.49.2:8443`.

## Memory after the bootstrap (B13)

| | Run 1 | Run 2 |
|---|---|---|
| Node capacity and allocatable (`kubectl get node`) | `16324240Ki` / `16324240Ki` | `16324240Ki` / `16324240Ki` |
| Requests / limits on the node (`kubectl describe node`) | cpu `1610m` / `6950m`, memory `1754Mi` / `3274Mi` | cpu `1610m` / `6950m`, memory `1754Mi` / `3274Mi` |
| Node container `cad` (`podman stats`) | `2.243GB / 6.442GB` | `2.219GB / 6.442GB` |
| Machine `cad` (`free -m`) | total 15941, used 3254, available 12686 | total 15941, used 3244, available 12697 |

Observed, and it matters for Task 11's preflight: with the rootless podman driver the node reports the machine's memory as allocatable (16324240Ki, about 15.6 GiB), not the node container's limit of 6.442 GB. Kubernetes therefore schedules against 15.6 GiB, and a shortage below that would not leave a Pod `Pending`.

The piece fits the 6 GiB node:

- after the bootstrap: 2.2 GB of 6.4 GB used, 1754 MiB requested;
- after the smoke run (one standard tenant and one premium tenant, below): `2.432GB / 6.442GB`, and requests of 2010 MiB.

The node was not made larger, so CP-D21 did not apply. `reference/isolation/up.sh`, `reference/testbed/smoke.sh` and `task ref:isolation` were not changed or run.

## Exploratory run through the whole chain (not an assertion of Task 11)

Run once on the bootstrap of 2026-12-07 at 22:03, before the clean runs, to check that the pieces fit together. Service key `A2921DB3879C5970`. The profile was deleted afterwards.

| Step | Observed |
|---|---|
| `POST /tenants` `smoke-std` (`standard`) and `smoke-prem` (`premium`), `operator` token | `202`, `"state":"provisioning","generation":1` for each |
| tenant-manager log | `outbox: 2 entries committed` |
| Applications | `tenant-smoke-std` and `tenant-smoke-prem` created at 22:05:04 |
| Job `provision-smoke-std` | First attempts failed (bug 4 below). After the fix: `changed: database tenant_smoke_std: REVOKE CONNECT FROM PUBLIC; policy tenant-smoke-std; kubernetes role tenant-smoke-std; transit key tenant-smoke-std; credential secret/tenants/smoke-std/db`, then `verified: ... opens with the tenant's credential; PUBLIC has no CONNECT; role tenant_smoke_std cannot open database postgres (42501); OpenBao: ... as declared` |
| Job `provision-smoke-prem` | The same, for `tenant_smoke_prem` on the tenant's own cluster |
| Applications at 22:06:46 | both `sync=Synced health=Healthy op=Succeeded`, `successfully synced (all tasks run)` |
| Tenant namespaces | `SecretStore openbao`: `Valid`, `ReadWrite`, `True`. `ExternalSecret db-credentials`: `SecretSynced`, `True`. Secret `db-credentials` owned by `ExternalSecret/db-credentials`, keys `dbname,host,password,port,username` |
| Connection with the delivered Secret, from a restricted Pod in each tenant namespace (`sslmode=require`) | `tenant_smoke_std\|tenant_smoke_std` and `tenant_smoke_prem\|tenant_smoke_prem` |
| Premium cluster under the tenant guardrails (PC10) | `tenant-smoke-prem` reached `Cluster in healthy state` in the namespace with `pod-security.kubernetes.io/enforce: restricted`, the quota, the LimitRange and default-deny NetworkPolicies. Pod `tenant-smoke-prem-1` with `runAsNonRoot: true`, `seccompProfile RuntimeDefault`, requests `100m/256Mi`, limits `500m/256Mi`. Quota used `{"pods":"1","requests.cpu":"100m","requests.memory":"256Mi"}`. No `FailedCreate` event |
| Offboarding of both (`DELETE` by `off-1`, approval by `off-2`, grace 0) | `202`, then `"state":"deleting"` |
| Purge sync, finished by 22:10:23 | Database `tenant-smoke-std` `ensure: absent`; DatabaseRole reclaim `delete`; no protection marks left |
| Job, deprovision of `smoke-std` | `changed: credential ... deleted, all versions; kubernetes role ... deleted; policy ... deleted; transit key ... deleted`. `verified: OpenBao: ... absent; database absent: tenant_smoke_std (3D000)` |
| Job, deprovision of `smoke-prem` | The same OpenBao deletions and absences |
| `tenants.git` history (`git log --format='%h %G? %GK %an'`) | 4 commits, each `U A2921DB3879C5970 tenant-manager <tenant-manager@cad.local>`: `tenant(smoke-std): onboard`, `tenant(smoke-prem): onboard`, `tenant(smoke-std): purge`, `tenant(smoke-prem): purge` |

The files were not removed: removal needs a `purge-verified` event in the registry, which nothing writes yet (Task 11). PC10 did not stop the work: CloudNativePG ran under ADR 0004's guardrails in the tenant namespace.

## Found and fixed during the build

1. **lighttpd's auth module was missing in the Git server image.** The first `up.sh` on a fresh profile stopped: the Git server crash-looped with `dlopen() failed for: /usr/lib/lighttpd/mod_auth.so`. Alpine ships the module in `lighttpd-mod_auth`. The Dockerfile now installs it and checks that the file exists.
2. **The registry's own database granted CONNECT to PUBLIC.** B10 (then numbered B9) failed with `databases open to PUBLIC on control-plane/registry-1: expected '', got 'registry'`. `manifests/postgres.yaml` now revokes it at `initdb`. Both clean runs pass B10.
3. **The Mac's TLS refuses CloudNativePG's PostgreSQL.** The first Job test run failed with `Interop+AppleCrypto+SslException : bad protocol version`. The shared cluster has `ssl_min_protocol_version = TLSv1.3` (`SHOW`, observed). The cluster tests on the Mac now connect without TLS, through the port-forward. The in-cluster Job always uses TLS (`SslMode=Require`): the smoke run above went through it.
4. **The Job loaded the cluster CA with an API that expects a private key.** In the cluster: `CryptographicException: The key contents do not contain a PEM, the content is malformed, or the key does not match the certificate`. Fixed with a test first (`LoadCa_ReadsEveryCertificateOfAPemBundleWithoutAKey`) and `X509Certificate2Collection.ImportFromPemFile`.

5. **Port-forwards outlived the scripts.** After the clean runs, seven `kubectl ... port-forward` processes were still running. `pf_start` recorded the PID of the subshell running the `kc` function, not of `kubectl`. `lib.sh` now starts `kubectl` directly. The seven processes, all started by this work, were killed. After the fix, each of these exited 0 and left `port-forwards left: 0`:
   - `check.sh`: `All 13 bootstrap assertions passed.`;
   - `task provisioning:test`: `Total tests: 3`, `Passed: 3`;
   - an idempotent `task controlplane:up` on the running bootstrap: `profile cad is running; not restarted`, the three Secrets `exists; kept`, `OpenBao is initialised and unsealed; configuration kept`, `platform repository unchanged`, `bootstrap done in 24 s`.

   The two clean runs above ran before this fix.

## State left behind

The profile `cad` is left running and healthy after the idempotent rerun: 21 Pods `Running`, 1 `Completed`, no tenant. The kube context is `minikube`.

## Rerun of 2026-12-22 in `task e2e`

`task e2e` ran this piece with **Argo CD v3.6.7, chart 10.20.13** (the table of pinned versions above records the earlier v3.6.4): `All 14 bootstrap assertions passed.`, provisioning tests 5 of 5. The memory limit of the application controller is 1 GiB, raised from 512 MiB after it was OOMKilled the same day. The whole run, its environment and the earlier runs of that day are in `reference/RESULTS-phase-1.md`.

## Run of 2026-12-23: what a signed commit can reach

`task ref:gitops-bootstrap` on a profile created that morning, Argo CD v3.6.7: exit 0, `All 15 bootstrap assertions passed.` New is **B15**: with `tenant-manager`'s own credential, `main` of `tenants.git` refused `.argocd-source.yaml`, `.argocd-source-tenant-acme.yaml`, `tenants/.argocd-source.yaml`, `planted.yaml`, `tenants/sub/x.yaml` and a symbolic link `tenants/link.yaml`; the references did not change, and the hook accepted a commit with a tenant file only.

Why it exists, seen the same morning with a throwaway project and key: an Application with the source `path: .` and `directory.include: verify-only.none` rendered nothing; after a signed commit that added `.argocd-source.yaml` with another `include`, Argo CD applied the ConfigMap that the same commit held.

Two attempts before this run failed: the DNS of the Podman machine did not answer AAAA queries, so no image was built, and `minikube image build` exits 0 all the same. `up.sh` now stops when an image is missing. For this run a second name server was added by hand to `/etc/resolv.conf` of the node; the cause in the machine was not removed.

**Later the same day**, on the same profile with its four tenants: the hook had looked at `main` only, so a tag called `main` was accepted. It now refuses every reference but `main` and the branch of B9. `task ref:gitops-bootstrap`: exit 0, 15 assertions; B15 also refused `refs/tags/main`, `refs/heads/refs/heads/main`, `refs/heads/other` and `refs/remotes/origin/main`. Whether Argo CD would have read such a tag was not tried.

## Not exercised live

- **Task 11 assertions:** A0 to A11 of the design; the observer that moves a tenant to `ready` or `failed`; the reconciler; the `purge-verified` event and the removal of a tenant file; the tier change and its data move.
- **The 30-minute `failed` deadline.** Nothing measures time from `202` to `ready`. The 79 seconds from `POST` to Application in the smoke run came with an ApplicationSet in error on an empty repository, and are not a measurement.
- **The explicit deletion of a premium tenant's volumes:** claims, released PersistentVolumes of `tenant-data-retain`, the directory on the node.
- **A premium tenant after the file is removed:** the CloudNativePG cluster deleted, the volume left `Released`.
- **OpenBao:**
  - a restart of the OpenBao pod: by design it then stays sealed, since the unseal key has gone;
  - the audit device: declared in the server configuration and enabled at start, but its output was not inspected.
- **Platform components left out:**
  - External Secrets' admission webhook and certificate controller (not installed);
  - Kyverno and ADR 0004's `require-limits` policy (not installed by this bootstrap).
- **TLS verification:** of PostgreSQL's certificate by the Job and by tenant-manager (encryption only, CA not distributed).
- **Platform layout:** a separate management cluster (CP-D4), and anything on AKS, GKE or Rancher.
- **Scale beyond two tenants.**
