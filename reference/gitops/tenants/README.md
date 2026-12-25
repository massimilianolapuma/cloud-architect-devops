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

The file holds these fields, in this order, and nothing else, except during and after a move to another hub.
Every string is quoted.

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
| `move` | `departing`, `departed`, `prepared`, `arriving`, `refused` | The state of a move to another hub: the next section |

### Fields of a move to another hub

A standard tenant only. The fields come after `move`, in the order `stop`, `arrival`, `arrivalChart`, `copied`,
`rehearsal`, `encryptedColumns`. `examples/` has the file of every state, exactly as `tenant-manager` writes it: a
test of the service keeps them so, and the tests of the tenant chart read the same folder. Nothing writes these
fields before `Moves:Hub` is set.

| Field | Present | Meaning |
|---|---|---|
| `move: "departing"` | Source | The product is at zero; the Job of mode `out` runs. The database role is left exactly as it was |
| `move: "departed"` | Source | No Job, no login; the data stay until the ordinary purge |
| `move: "prepared"` | Target, before `arrival` is signed | Nothing of the tenant but the account `tenant-<id>` and the Job of mode `pair`, which makes the key pair |
| `move: "arriving"` | Target | The tenant without its product. The Job of mode `in` runs once `copied` is there |
| `move: "refused"` | Target | No product, no login. Without `arrivalChart`: the arrival was only prepared, and nothing of the tenant was made |
| `stop: 2` | With `departing`; **stays afterwards** | The number of the last stop. After a call-off the provisioning Job needs it to take the password of that stop back |
| `arrival: {"generation": 5, "publicKey": "<base64>"}` | Source: with `departing` and in a rehearsal | From the signed `arrival`: the generation that the tenant gets at the target, which names the key pair, and its public key (RSA 4096, in one line without the PEM frame) |
| `arrivalChart: "sha256:..."` | With `arriving`; **stays after the acceptance**, for the life of this generation | The digest of the product chart that the tenant runs at the source. The first release file has it |
| `copied: {"result": "<sha256>", "generation": 7, "stop": 2}` | With `arriving`; **stays after the acceptance**, for the life of this generation | From the signed `copied`: the hash of the result line of the source's Job, the source's generation, the number of the stop. The acceptance names with it the load that it accepts, and for a tenant accepted while closed that is at its first resume |
| `rehearsal: {"stop": 1}` | Source, tenant active and without a move | A rehearsal, with its number |
| `rehearsal: {"result": ..., "generation": 7, "stop": 1}` | Target, with `arriving` | The other half: the same three values as `copied`, of the rehearsal. The chart takes neither in place of the other, and refuses the same result in both |
| `encryptedColumns: "schema.table.column,..."` | Both sides, if there are any | The columns encrypted with the tenant's key, as declared at step 1 |

The maps are written as JSON on one line, which the reader of the release writer takes. With the mark *closed*,
`lifecycle` is `suspended` in any of these states, but not in a rehearsal at the source. `purge` goes with
`departed` and `refused`, not with the others.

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
| `tenant(<id>): move <state>` | A move between hubs enters `departing`, `departed`, `prepared`, `arriving` or `refused` |
| `tenant(<id>): move ended` | The tenant is in no such state any more: called off, taken back, or accepted here |
| `tenant(<id>): offboard` | The file is removed. Only after a purge verification event, and only from `lifecycle: purge` |
| `tenant(<id>): restore` | The reconciler wrote back the missing or differing file of a live tenant (design D3) |
| `tenant(<id>): update` | Any other change: the files that an arrival may open, and a rehearsal that begins or ends |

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
