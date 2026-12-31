# Charts

Two Helm charts of the tenant control plane (ADR 0006, plan Task 10).

| Chart | What it installs | Example values |
|---|---|---|
| `tenant/` | The platform's part of one tenant. Argo CD renders it once per tenant file, through `reference/gitops/applicationset.yaml`; the product is an Application of its own beside it (`reference/gitops/products-applicationset.yaml`, ADR 0012) | `examples/standard.yaml`, `examples/premium.yaml`, `examples/internal.yaml`, `examples/premium-move.yaml` (copy phase of a tier change): tenant files in the format of `reference/gitops/tenants/README.md` |
| `tenant-manager/` | The service in namespace `control-plane`, with read access to Argo CD `Application` resources, the two AppProjects of tenants and products, the provisioning Jobs and their Pods, namespaces and PersistentVolumes, and the right to start a sync in those two projects. The right to list the Pods of a tenant is in the tenant chart | `examples/proof.yaml`: grace period 0, everything placed on the cluster that Argo CD calls `in-cluster` |

## `tenant/`

The tenant's own fields come only from its file `tenants/<id>.yaml`. Argo CD reads that file as a values file of the tenants repository, at the revision it verified (design D5). The mechanism, which the design left to the builder: a multi-source Application. The chart comes from the platform repository, the tenants repository is a source with `ref: tenants`, and `valueFiles` names `$tenants/tenants/<id>.yaml` first, then the chart's `values.yaml` and `values-cluster.yaml`: the last file wins, so a `platform` block in a tenant file changes nothing (`tests.sh`, "platform override"). Until 2026-12-23 the tenant file came last and could override them. This is from Argo CD's "Multiple Sources for an Application" page at v3.6.4. The ApplicationSet adds `expectedId` and `expectedCluster`, the id and the cluster that its generator read. Everything else is under `platform`, set by the platform. `values-cluster.yaml` (the API server endpoint) is written by the bootstrap into the platform repository.

**A `ref`-only source is not verified.** With the tenants repository as a `ref`-only source, Argo CD v3.6.4 applied an unsigned commit: on 2026-12-07 (assertion A9) a commit not signed by the service set `lifecycle: purge` in `tenants/initech.yaml`, the Application synced it, and the database `tenant_initech` was dropped. The repo-server's code at v3.6.4 (`reposerver/repository/repository.go`, `runManifestGen`) checks out referenced sources for their values files without calling `sourceintegrity.VerifyGit`; only a generated source is verified. The tenants source therefore also has `path: .` with `directory.include: verify-only.none`: Argo CD generates it (it renders nothing, as long as the repository has no `.argocd-source.yaml`, which the Git server refuses: `reference/gitops/bootstrap/git-server/tenants-pre-receive`) and verifies its revision under the AppProject's `strict` policy. Seen on the same day with throwaway Applications on that unsigned head: with the path, `ComparisonError: GIT/GPG: source 2 of 2: Failed verifying revision ... unsigned`; without it, no error. The values file and the verified source resolve `main` separately: a push between the two resolutions could still slip through (not exercised). The ApplicationSet's git generator refuses an unsigned head of the tenants repository by itself (`error generating params from git: ... GIT/GPG: Failed verifying revision ... unsigned`), so no Application is generated from an unsigned file.

`values.schema.json` refuses a tenant file with:

- an invalid id (the rule of CP-D13);
- an unknown environment, tier, class, ring or lifecycle, or no environment or ring;
- any field the format does not have, under `platform` too.

The chart also fails when the id or the cluster is not the one that the Application was made for.

| Object | Where | Tier | Sync wave | Protection marks (`Prune=false,Delete=false`) |
|---|---|---|---|---|
| `Namespace` `tenant-<id>` (labels `tenant.cad/id`, `tenant.cad/env`, `tenant.cad/tier`, Pod Security `restricted`) | cluster | both | -2: before everything else | yes |
| `ServiceAccount` `product-deployer`, without a token in any Pod: whom Argo CD writes the product's Application as. `RoleBinding` `product-deployer` to the ClusterRole `tenant-product-deployer`, and `tenant-manager-pods` to `tenant-pods-reader`, so that the service sees the last Pod before a purge (`reference/gitops/bootstrap/manifests/tenant-access.yaml`) | `tenant-<id>` | both | -1 | yes, also at a purge |
| `ResourceQuota` (requests only), `LimitRange` (`defaultRequest` only), NetworkPolicy `default-deny` | `tenant-<id>` | both | 0 | yes: they outlive the Application, because the product's can end later |
| The other NetworkPolicies of `reference/isolation/` | `tenant-<id>` | both | 0 | no |
| Egress to the shared cluster on 5432 | `tenant-<id>` | standard | 0 | no |
| Ingress from the CloudNativePG operator (8000, 5432) and from the provisioning Job (5432); egress of the instance to the API server | `tenant-<id>` | premium | 0 | no |
| `Role`/`RoleBinding`: the provisioner may `get` the one Secret holding the tenant role's credential | `data` or `tenant-<id>` | both | 0 | no |
| `Password` generator and `ExternalSecret` `tenant-<id>-db`: the role's password, generated once (`refreshPolicy: CreatedOnce`, `immutable`) | `data` | standard | 1 | yes |
| `DatabaseRole` `tenant_<id>` (`retain`; `delete` at purge; `login: false` while suspended; 20 connections, 25 before a drop) | `data` | standard | 2 | yes |
| `Job` `end-sessions-<id>-<digest>`, at purge, and on the source in the retire phase: sets timeouts on the database that end new sessions at once, and ends those of the tenant's role, with the role's own credential, because a running statement blocks the drop (`reference/control-plane/README.md`, "Who ends the sessions") | `provisioning` | standard | 3 | no |
| `Database` `tenant_<id>` (`ensure: absent` at purge) | `data` | standard | 3 (4 when it is dropped) | yes |
| CloudNativePG `Cluster` `tenant-<id>`, StorageClass `tenant-data-retain`, CONNECT revoked from PUBLIC on `postgres` and `template1`; hibernated while suspended and at purge | `tenant-<id>` | premium | 1 | yes |
| `Job` `provision-<id>-<digest>` (`reference/control-plane/provisioning/`), labelled with the tenant file's `generation`, `tier`, `lifecycle` and `move`, named after a digest of them: one Job per state, the old one pruned. A plain resource, not an Argo CD hook (see `reference/control-plane/RESULTS.md`). Not rendered while suspended | `provisioning` | both | 4 (6 in the copy phase, 5 when a database is dropped) | no |
| `ServiceAccount` `tenant-secrets`, `SecretStore` `openbao` (the tenant's own OpenBao role), `ExternalSecret` `db-credentials`. The last two only for an active tenant, and in the copy phase of a tier change, which imports with the credential; none at purge | `tenant-<id>` | both | 0, 5, 6 | no |

With `lifecycle: purge` every mark goes but those of `product-deployer` and the two RoleBindings, which the namespace takes along, the `Database` is declared absent and the role's reclaim policy becomes `delete`. The Job removes the tenant's OpenBao objects and verifies each absence (design D9). Removing the file then deletes the Application, and its finalizer deletes the rest. A file removed without a purge deletes the Application and none of the marked objects (A8 of the design, Task 11).

**Tier change from standard to premium** (design D10; `move` in the tenant file, `reference/control-plane/README.md`):

| `move` | Source objects in `data` (Database, DatabaseRole, password) | Tenant's own `Cluster` | Other objects |
|---|---|---|---|
| `standard-to-premium` (copy) | as for a standard tenant, with their marks | wave 5, `initdb.import` (type `microservice`) of `tenant_<id>` from the external cluster `source` (the shared cluster, user `tenant_<id>`, password from the delivered `db-credentials`) | Job `freeze-<id>-<digest>` in wave 4; provisioning Job in wave 6 with `--move-phase copy`; a second Role lets the provisioner read the source's Secret; egress to the shared cluster kept |
| `standard-to-premium-retire` (retire) | no marks, sessions ended, Database `ensure: absent`, role reclaim `delete` | wave 1, as for any premium tenant | Job with `--move-phase retire`; no egress to the shared cluster |
| none, tier `premium` | not rendered: pruned, the role dropped | wave 1 | |

With a `move` and a `lifecycle` that is not `active`, no freeze is rendered; suspended in the retire phase, the source objects are kept as for a standard tenant until the resume or the purge, which drops them.

A tenant file with a `move` and tier `standard`, or with `move: premium-to-standard`, is refused: only the move from standard to premium is built. The ApplicationSet tells Argo CD to ignore the Cluster's `spec.bootstrap` and `spec.externalClusters` after creation (`RespectIgnoreDifferences`), so a migrated tenant's cluster is never asked to change how it was bootstrapped.

**Move to another hub** (design of `04-business-continuity/provider-migration`; the fields are in `reference/gitops/tenants/README.md`, an example for each state beside it; standard tenants only). Checked by rendering; no cluster has run it.

| State | Product and delivered credential | Login of the role | Account `tenant-<id>` in `provisioning` | Jobs |
|---|---|---|---|---|
| `departing` | off | open: the role is as it was, or the operator would set the old password again | yes | `provision` with the number of the stop; `move-<id>--out-<stop>` |
| `departed` | off | closed | no | none |
| `prepared` | no namespace, database, login or Secret at all | none | yes | `move-<id>--pair-<generation>` |
| `prepared` or `refused`, with `oldCopy` | no namespace, no Secret in one | open, to end its own sessions, as at a purge | no | `end-sessions` and `provision` in mode `deprovision` with `--keep-key true`; the database of the old copy is dropped, its credential and the entry of its last stop go |
| `arriving` | off | open, for the Job | yes | `provision`; with `copied`, `move-<id>--in-<generation>-<digest>` and `move-<id>--erasures-<number>`; with `rehearsal` alone, the same as `move-<id>--rehearsal-in-...` |
| `refused`, once that is gone | no namespace, database, login or Secret at all | none | no | `provision` in mode `end-move`, without a login: it deletes the pair |
| accepted (`arrivalChart`, no `move`) | as `lifecycle` says | as `lifecycle` says | no | `provision`, which ends the load before the product may start; if the tenant is suspended, at its first resume |
| `rehearsal`, source | unchanged | unchanged | yes | `move-<id>--rehearsal-<number>`, in a second Application |

- *Where it loads*: into the empty `tenant_<id>` that the arriving tenant has, a rehearsal too. There is no second database, no key of a copy and no closed namespace, and the product does not run on a copy.
- *The acceptance*: the provisioning Job gets the accepted result, `--source-result`, `--source-stop` and `--source-generation`, from `copied`, which stays in the file. With `accepting: true` in the file it also gets the folder of the move, read-only. Without that field, once the acceptance has been reported, the folder goes and the Job runs once more without it.
- *The folder of a move*, `/move`: for each run one claim `move-<id>--<run>-<number>` (`out`, `in`, `rehearsal`, `rehearsal-in`) and the Pod `carry-<id>--<run>-<number>`, both in wave 3, both in `provisioning`. `carry` only waits: no token, no Secret, no other volume, and no network by its label `tenant.cad/network: none` and the bootstrap's policy `no-network`. The Jobs prefer the node of `carry`, for a volume of one node. The class is `platform.provisioning.moveVolume.storageClass`; it has to delete the volume with its claim, because the lists of erasures are personal data.
- *The run `erasures`* has no account of its own, no token, no login, no CA and no network: the folder, and what was accepted.
- **Who may use `carry`** (X4, ADR 0008) is not in this chart: the name of a person does not belong in a tenant's file, and Argo CD must not give rights to people. Whoever runs the move makes, for this one Pod and its time, a Role in `provisioning` with `get` on `pods` and `create` on `pods/exec`, both with `resourceNames: [carry-<id>--<run>-<number>]`, and a RoleBinding to the persons of the move file; and deletes both when the run has ended. The proof does it with two invented users and `kubectl --as`, and shows that the same user is refused the next Pod and every Job.
- *Memory and room* of a Job of a move are `platform.provisioning.moveResources` and `moveScratch`: proposals, not measured.
- *The rehearsal at the source* is the Application `tenant-<id>--rehearsal` (`reference/gitops/rehearsals.yaml`), from this chart with `platform.part=rehearsal`: a sync waits for its Jobs, and would hold back a suspension.
- *A file that closes a tenant always renders*: `rehearsal` is ignored where it does not belong, and a suspended tenant misses no field of a move.
- *The account* may list the Pods of its tenant's namespace (Role `move-tenant-<id>`) and is bound, beside the provisioner, to the Role that opens the one Secret with the tenant's login. In OpenBao it takes the role `tenant-move` of the bootstrap (`reference/gitops/bootstrap/openbao/tenant-move.hcl`).
- *The run `out`* first waits until no Pod of the tenant is left, at most `platform.provisioning.podsWaitSeconds` (2700, and never more). If one is, it ends with exit code 12, nothing was changed, and no further try begins. Its deadline is 17,100 s: that wait and the four hours of its work.
- *The Jobs of a move* are in wave 8, `erasures` in 9. At the acceptance account, Pod and Jobs are pruned before this Application counts as applied, and the product waits for that (`productWaits`). They have the label `tenant.cad/mode`; those of a stop also `tenant.cad/stop`, those of a rehearsal `tenant.cad/rehearsal` instead. A Job that has to run again is deleted, and Argo CD makes it again. The digest in a name is of what came from the source, because a Job cannot be changed.
- *What Argo CD may apply for a tenant* is fixed at the API server too: `reference/gitops/fence`. A change of this chart changes that policy.

**OpenBao over TLS.** Whatever signs in to OpenBao checks its certificate and name first. Three values under `platform.openbao`, set by the platform for each cluster; the chart does not render without them: `address`, which has to begin with `https://`; `caSecret`, a Secret in `provisioning` with `ca.crt` only, for the Jobs (`--openbao-ca-file /openbao-ca/ca.crt`); `caBundle`, the same certificate in base64, for the tenant's SecretStore. A SecretStore reads a CA only from its own namespace, so a reference would need an object and a right in each. The Jobs got new names with this too, so each provisioning Job runs once more.

**The CA of the database servers.** Every Job that connects checks who its server is; otherwise an impostor could answer "this database does not exist" before the sign-in. `platform.sharedDatabase.caSecret` names a Secret in `provisioning` that holds `ca.crt` of the shared server and nothing else. It is required. The bootstrap makes the Secret (`manifests/shared-ca.yaml`) and writes its name into the values of the cluster.

| Job | `--db-ca-file /db-ca/ca.crt` | `--source-db-ca-file /source-db-ca/ca.crt` |
|---|---|---|
| `provision`, `deprovision`, standard tenant; the modes of a move | shared server | |
| the same, premium tenant | its own server | in a tier change: shared server |
| `freeze`, `end-sessions` | shared server, which in a tier change is the source | |

- CloudNativePG keeps the certificate in the Secret `<server>-ca` beside the CA's private key, so no Job mounts that one. For a premium tenant the chart makes a copy, `ca-<server>` in `provisioning`, through External Secrets (`templates/premium-ca.yaml`), with a reader that may get that one Secret. It is in wave 2, after the server (wave 1) and before the Job (wave 4); in the copy phase of a tier change 6, after the server (5) and with the Job (6), whose Pod waits for it.
- The copies are read again every hour. A Job that starts after a renewal with a new key, and before that, refuses the server and is tried again.
- The provisioning Jobs got new names with this change, so each runs once more.

What the chart does not do yet: the identity objects of `identity-routing`; Kyverno's `require-limits` policy of ADR 0004. The bootstrap does not install Kyverno.

## `tenant-manager/`

- **Deployment:** one replica, `Recreate`, non-root, read-only root filesystem.
- **Signing key:** an init container imports it from Secret `tenant-manager-gpg` into a GnuPG home on an `emptyDir`.
- **Registry connection string:** assembled from the CloudNativePG Secret `registry-app`, with the absolute host name `registry-rw.control-plane.svc.cluster.local.`.
- **Other Secrets:** `tenant-manager-auth` (token signing key) and `tenant-manager-git` (remote URL with the write credential). `reference/gitops/bootstrap/up.sh` creates both per run; the chart renders no Secret.
- **Observer and reconciler:** `observer.*` (enabled, the 30-minute `failed` deadline, poll 10 s, `placeholderChart`, the digest that the ApplicationSets give to a tenant without a release file) and `reconciler.*` (period 150 s in the proof, two confirmations). RBAC, read: get, list and watch on Applications and get on the AppProject `tenants` in `argocd`; list on Jobs and, for the result of a move, on Pods in `provisioning`; get on namespaces and list on PersistentVolumes (a ClusterRole).
- **One write:** `patch` on Applications, to start a sync for a suspension or a purge in a closed window (PG-D11). RBAC cannot say less, so the chart also installs the `ValidatingAdmissionPolicy` `tenant-manager-start-sync`, for this service account only: it leaves the start of a sync of the revisions that Argo CD has compared. What is left to whoever takes over the service: `reference/control-plane/README.md`, "What the right to start a sync allows". `tests.sh` checks that `patch` is the only write verb of the chart. It needs Kubernetes 1.30 or later.
- **Old registry:** `registry.migration.*`, only for rows without an environment and a cluster.

## Check

```
task charts:check
```

For each chart and each example values file, and the tenant files of a move in `reference/gitops/tenants/examples/`, the task runs:

1. `helm lint --strict`;
2. `helm template`, then `kubeconform -strict` against Kubernetes 1.37.0 and the CRDs of the pinned CloudNativePG, External Secrets and Argo CD (JSON schemas made by `tools/crd-schemas.mjs`);
3. the behaviour assertions in `tests.sh`;
4. the sum of the memory requests of the render (`tools/chart-memory.mjs`). It fails if any container lacks a CPU or memory request or limit.

It also checks the ApplicationSets and the AppProject (`reference/gitops/tests.sh`: the fixed project, the five values taken from the generator, a verified source for every repository of files, the kinds that both charts need), validates them and the bootstrap manifests, and checks that every pinned image agrees with `reference/gitops/bootstrap/versions.sh`. It runs in `task verify` and in CI. It needs `helm`, `kubeconform`, `yq`, `node` and network access to download the pinned CRDs and the Kubernetes schemas.
