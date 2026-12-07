# Charts

Two Helm charts of the tenant control plane (ADR 0006, plan Task 10).

| Chart | What it installs | Example values |
|---|---|---|
| `tenant/` | One tenant. Argo CD renders it once per tenant file, through `reference/gitops/applicationset.yaml` | `examples/standard.yaml`, `examples/premium.yaml`: tenant files in the format of `reference/gitops/tenants/README.md` |
| `tenant-manager/` | The service in namespace `control-plane`, with a read-only Role on Argo CD `Application` resources | `examples/proof.yaml`: grace period 0, everything placed on cluster `cad` |

## `tenant/`

The tenant's own fields come only from its file `tenants/<id>.yaml`. Argo CD reads that file as a values file of the tenants repository, at the revision it verified (design D5). The mechanism, which the design left to the builder: a multi-source Application. The chart comes from the platform repository, the tenants repository is a second source with `ref: values`, and `valueFiles` names `$values/tenants/<id>.yaml`. This is from Argo CD's "Multiple Sources for an Application" page at v3.6.4. The source-integrity page of the same version says each source of a multi-source Application is checked against the policy that matches its repository. The ApplicationSet adds `expectedId`, taken from the file name. Everything else is under `platform`, set by the platform. `values-cluster.yaml` (the API server endpoint) is written by the bootstrap into the platform repository.

`values.schema.json` refuses a tenant file with:

- an invalid id (the rule of CP-D13);
- an unknown tier, class or lifecycle;
- any field the format does not have.

The chart also fails when the id is not the file name.

| Object | Where | Tier | Sync wave | Protection marks (`Prune=false,Delete=false`) |
|---|---|---|---|---|
| `Namespace` `tenant-<id>` (labels `tenant.cad/id`, `tenant.cad/tier`, Pod Security `restricted`) | cluster | both | 0 | yes |
| `ResourceQuota` (requests only), `LimitRange` (`defaultRequest` only), NetworkPolicies of `reference/isolation/` | `tenant-<id>` | both | 0 | no |
| Egress to the shared cluster on 5432 | `tenant-<id>` | standard | 0 | no |
| Ingress from the CloudNativePG operator (8000, 5432) and from the provisioning Job (5432); egress of the instance to the API server | `tenant-<id>` | premium | 0 | no |
| `Role`/`RoleBinding`: the provisioner may `get` the one Secret holding the tenant role's credential | `data` or `tenant-<id>` | both | 0 | no |
| `Password` generator and `ExternalSecret` `tenant-<id>-db`: the role's password, generated once (`refreshPolicy: CreatedOnce`, `immutable`) | `data` | standard | 1 | yes |
| `DatabaseRole` `tenant_<id>` (`retain`; `delete` at purge; `login: false` while suspended) | `data` | standard | 2 | yes |
| `Database` `tenant_<id>` (`ensure: absent` at purge) | `data` | standard | 3 | yes |
| CloudNativePG `Cluster` `tenant-<id>`, StorageClass `tenant-data-retain`, CONNECT revoked from PUBLIC on `postgres` and `template1`; hibernated while suspended | `tenant-<id>` | premium | 1 | yes |
| `Job` `provision-<id>`, an Argo CD `Sync` hook (`reference/control-plane/provisioning/`); not rendered while suspended | `provisioning` | both | 4 | no (hook) |
| `ServiceAccount` `tenant-secrets`, `SecretStore` `openbao` (the tenant's own OpenBao role), `ExternalSecret` `db-credentials`; not rendered at purge | `tenant-<id>` | both | 0, 5, 6 | no |

With `lifecycle: purge` every mark goes, the `Database` is declared absent and the role's reclaim policy becomes `delete`. The Job removes the tenant's OpenBao objects and verifies each absence (design D9). Removing the file then deletes the Application, and its finalizer deletes the rest. A file removed without a purge deletes the Application and none of the marked objects (A8 of the design, Task 11).

What the chart does not do yet (Task 11 or later): the objects of a tier change (`move`), apart from the egress the move needs; the identity objects of `identity-routing`; Kyverno's `require-limits` policy of ADR 0004. The bootstrap does not install Kyverno.

## `tenant-manager/`

- **Deployment:** one replica, `Recreate`, non-root, read-only root filesystem.
- **Signing key:** an init container imports it from Secret `tenant-manager-gpg` into a GnuPG home on an `emptyDir`.
- **Registry connection string:** assembled from the CloudNativePG Secret `registry-app`, with the absolute host name `registry-rw.control-plane.svc.cluster.local.`.
- **Other Secrets:** `tenant-manager-auth` (token signing key) and `tenant-manager-git` (remote URL with the write credential). `reference/gitops/bootstrap/up.sh` creates both per run; the chart renders no Secret.

## Check

```
task charts:check
```

For each chart and each example values file, the task runs:

1. `helm lint --strict`;
2. `helm template`, then `kubeconform -strict` against Kubernetes 1.37.0 and the CRDs of the pinned CloudNativePG, External Secrets and Argo CD (JSON schemas made by `tools/crd-schemas.mjs`);
3. the behaviour assertions in `tests.sh`;
4. the sum of the memory requests of the render (`tools/chart-memory.mjs`). It fails if any container lacks a CPU or memory request or limit.

It also validates the ApplicationSet and the bootstrap manifests, and checks that every pinned image agrees with `reference/gitops/bootstrap/versions.sh`. It runs in `task verify` and in CI. It needs `helm`, `kubeconform`, `yq`, `node` and network access to download the pinned CRDs and the Kubernetes schemas.
