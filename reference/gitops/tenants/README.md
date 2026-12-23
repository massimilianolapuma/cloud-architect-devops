# Tenants repository: file format

The GitOps repository that `tenant-manager` writes and Argo CD reads (ADR 0006).
Nothing here is a tenant: this folder documents the format. In the proof
(plan Task 10) the repository lives on a Git server inside the cluster and is
created empty at every run.

## One file per tenant: `tenants/<id>.yaml`

```yaml
id: "acme"
env: "prod"
generation: 1
tier: "standard"
class: "customer"
cluster: "in-cluster"
ring: "standard"
lifecycle: "active"
move: "standard-to-premium"   # only during a tier change: copy, then retire phase
```

The file holds these fields, in this order, and nothing else. Every string is
quoted.

| Field | Values | Meaning |
|---|---|---|
| `id` | `^[a-z][a-z0-9-]{1,28}[a-z0-9]$`, no `--` | The tenant; namespace `tenant-<id>` |
| `env` | `dev`, `test`, `preprod`, `prod` | The environment (ADR 0012). With `id` and `generation` it joins this file to the tenant's release file, `<env>/releases/<target>/<id>.yaml` |
| `generation` | 1, 2, ... | Raised each time a deleted id is onboarded again |
| `tier` | `standard`, `premium` | The isolation provisioned, not the plan sold (CP-D20) |
| `class` | `customer`, `internal` | Internal units go to their own shared cluster (ADR 0004). Set at onboarding, never changed; `internal` implies ring `internal` and excludes tier `premium` |
| `cluster` | DNS label | The shared cluster or the tenant's own, by its name in Argo CD: the destination of the Application. Chosen from the service's `Placement` settings when the tenant is created, then kept in the registry |
| `ring` | `internal`, `early`, `standard`, `premium` | The release ring (ADR 0009). The release writer reads it; the charts accept it and do not use it. Rules: `reference/control-plane/README.md` |
| `lifecycle` | `active`, `suspended`, `purge` | `suspended`: access cut, data kept. `purge`: the chart ends the role's sessions, removes the protection marks and declares the database absent; never before a suspension has been applied |
| `move` | `standard-to-premium` (copy phase), `standard-to-premium-retire` (retire phase) | Present only during the first two of the three commits of a tier change (design D10; `reference/control-plane/README.md`). The move from `premium` to `standard` is not built: the API answers `409` |

`reference/charts/tenant/examples/` holds four files exactly as the service writes them; a test keeps them so.

Three readers take this file: the generator of the ApplicationSets, the tenant chart and the product
chart. Both charts have a closed schema, so a new field has to be accepted by every product chart in use
before it is written.

The file is a pure function of the tenant's row in the registry: writing it
twice gives the same bytes and no commit.

Branch `main` holds these files and no other. The Git server of the proof refuses anything else
(`reference/gitops/bootstrap/git-server/tenants-pre-receive`), above all `.argocd-source.yaml`.

## Commits

| Message | When |
|---|---|
| `tenant(<id>): onboard` | The file appears |
| `tenant(<id>): change tier to <tier>` | `tier` or `move` changes: three commits for one tier change |
| `tenant(<id>): change ring to <ring>` | `ring` changes alone; with a tier change it is part of that commit |
| `tenant(<id>): suspend` | `lifecycle` becomes `suspended` |
| `tenant(<id>): resume` | `lifecycle` returns from `suspended` to `active` (an operator lifted the suspension) |
| `tenant(<id>): purge` | `lifecycle` becomes `purge` |
| `tenant(<id>): offboard` | The file is removed. Only after a purge verification event, and only from `lifecycle: purge` |
| `tenant(<id>): restore` | The reconciler wrote back the missing or differing file of a live tenant (design D3) |
| `tenant(<id>): update` | Any other change. The API has no call that leads to it yet |

- **Author and signature:** every commit has the author
  `tenant-manager <tenant-manager@cad.local>` and is signed with the service's
  GnuPG key.
- **Head check:** the writer builds only on a head signed with that key. On any
  other head (unsigned, or signed by another key) it writes nothing and
  reports. Argo CD's `sourceIntegrity` in mode `strict`, with that key
  trusted, is the check on the reading side (Task 10).
- **Rejected push:** a push rejected because the remote moved is retried once,
  rebuilding the commit on the new head. A second rejection is an error, and
  the outbox entry stays pending.

Code: `reference/control-plane/tenant-manager/src/TenantManager.Api/GitOps/`.
