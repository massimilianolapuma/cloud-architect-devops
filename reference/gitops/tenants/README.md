# Tenants repository: file format

The GitOps repository that `tenant-manager` writes and Argo CD reads (ADR 0006).
Nothing here is a tenant: this folder documents the format. In the proof
(plan Task 10) the repository lives on a Git server inside the cluster and is
created empty at every run.

## One file per tenant: `tenants/<id>.yaml`

```yaml
id: "acme"
generation: 1
tier: "standard"
class: "customer"
cluster: "cad"
lifecycle: "active"
move: "standard-to-premium"   # only during a tier change
```

The file holds these fields, in this order, and nothing else. Every string is
quoted.

| Field | Values | Meaning |
|---|---|---|
| `id` | `^[a-z][a-z0-9-]{1,28}[a-z0-9]$`, no `--` | The tenant; namespace `tenant-<id>` |
| `generation` | 1, 2, ... | Raised each time a deleted id is onboarded again |
| `tier` | `standard`, `premium` | The isolation provisioned, not the plan sold (CP-D20) |
| `class` | `customer`, `internal` | Internal units go to their own shared cluster (ADR 0004). The API does not take it yet: always `customer` |
| `cluster` | DNS label | The shared cluster or the tenant's own, from the service's `Placement` settings |
| `lifecycle` | `active`, `suspended`, `purge` | `suspended`: access cut, data kept. `purge`: the chart removes the protection marks and declares the database absent |
| `move` | `standard-to-premium`, `premium-to-standard` | Present only while the registry state is `migrating` |

The file is a pure function of the tenant's row in the registry: writing it
twice gives the same bytes and no commit.

## Commits

| Message | When |
|---|---|
| `tenant(<id>): onboard` | The file appears |
| `tenant(<id>): change tier to <tier>` | `tier` or `move` changes |
| `tenant(<id>): suspend` | `lifecycle` becomes `suspended` |
| `tenant(<id>): resume` | `lifecycle` returns from `suspended` to `active` (an operator lifted the suspension) |
| `tenant(<id>): purge` | `lifecycle` becomes `purge` |
| `tenant(<id>): offboard` | The file is removed. Only after a purge verification event, and only from `lifecycle: purge` |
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
