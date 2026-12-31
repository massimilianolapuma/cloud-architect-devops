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
productWaits: true            # only while the product of an active tenant is held back
logins: ["1.8", "1.7"]        # only of a tenant whose releases have logins of their own
loginsLeave: ["1.6"]          # only while one of them leaves
loginsRequest: "5f0c9a3e"     # only with `logins`: of which request they are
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
| `move` | `departing`, `departed`, `prepared`, `arriving`, `refused` | The state of a move to another hub: the next section |
| `move` | `standard-to-premium` (copy phase), `standard-to-premium-retire` (retire phase) | Present only in the two middle ones of the four commits of a tier change (design D10; `reference/control-plane/README.md`). The move from `premium` to `standard` is not built: the API answers `409` |
| `productWaits` | `true`, otherwise absent | Only with `lifecycle: "active"`: the product chart renders no Pod and no Job. The next section |
| `logins` | 1 to 4 release numbers `<a>.<b>`, newest first, and last the word `owner`; absent for a tenant without a list, which is the same as `["owner"]` | The logins of the tenant's releases on the shared server (ADR 0014). See "The logins of the releases" |
| `loginsLeave` | 1 to 8 of the same, none of which is in `logins`; otherwise absent | Logins that still exist and are leaving |
| `loginsRequest` | `^[0-9a-f]{8}$`; there exactly when `logins` is | Of which request the two lists are. The tenant chart has it in the name and in a label of the provisioning Job |

### `productWaits`: the product after the platform

Where the product has an Application of its own (`argocd.productsProject` of the chart of `tenant-manager`), its waves
do not wait for those of the tenant chart. So the service opens a tenant in two commits: the first with this field, the
second without it, once the platform's part of the first is seen applied. That holds for an onboarding, a resume, an
accepted move and a stop that is called off. With one Application for each tenant an opening is one commit.

- **A file that closes a tenant never has it**: `suspended`, `purge`, and every word of a move between hubs. Both ways
  in which the service writes a closing file leave it out.
- **Every file of a phase of a tier change has it**, in both layouts, whoever made the row: first alone (tier still
  `standard`, no `move`), then with each of the two words. The first commit is there to find out whether the tenant has
  a product. If it has one, the field goes again and nothing was changed.
- It stands after `lifecycle` or, where there is one, `move`, and before `oldCopy`. It is not in the state digest of the
  Jobs: taking it out starts nothing again in the platform's part.
- A file that is written back says what the row says. After a disaster it is the other way round: the row gets the
  field if the file has it.

Examples: `examples/opening.yaml`, `examples/accepting-waits.yaml`, `reference/charts/tenant/examples/premium-move.yaml`.

### `logins`, `loginsLeave` and `loginsRequest`: the logins of the releases

Each release signs in with a login of its own (ADR 0014). The release writer, with the role `releaser`, or an operator asks for the
list (`PUT /tenants/{id}/logins`); the service writes it. Standard tenants only.

**A hub takes a list only if `logins.enabled` of the chart of `tenant-manager` says so** (`Logins:Enabled`; off by default, and refused without
`argocd.productsProject`). Off, a new list and an arrival with one get `409`. A tenant that has a list is closed, opened, moved out and
purged as any other, and a list that waits is settled. A new hub has it on from the bootstrap, which makes the final layout at once. A hub that is changed
over turns it on last of all: `reference/gitops/split/README.md`, "Days later".

- **Whatever closes a tenant names every login that exists.** A login that no file names is closed by no suspension, and its object
  keeps the Application `OutOfSync`, so that nothing counts as applied. Both ways in which the service writes a closing file keep all three fields.
- **So a login leaves in two files.** The first moves it to `loginsLeave`: it is still there, and the provisioning Job takes its
  right to connect, or refuses because it still has other rights. Only when that file is seen applied, with the Job of this very request (labels
  `tenant.cad/logins` and `tenant.cad/logins-request`), the service writes the second one without `loginsLeave`, and Argo CD removes the login. The list is
  settled once the second file is seen applied too. Until then `loginsWait` is `true` in the API, no other list is asked for by a `releaser`,
  and no stop or rehearsal of a move begins. A list that only adds has one file, and waits in the same way.
- **A Job speaks for one request, never for a list.** Take 1.6 out, let the Job fail after it took the right to connect, and go back: the lists are the old
  ones, but 1.6 cannot connect, and their old completed Job, if it is still there, would say that all is well. So `loginsRequest` is new whenever either list changes, whoever
  changes it: a request, an arrival, a comparison. Only the second file is of the same request as the first, and has the same Job. A list without the field, from an
  older copy, is written as it is, because nothing may stand in the way of closing a tenant; once the tenant is `ready` the
  service gives it a value, and the list waits.
- **The state stays `ready`** all the time: the product runs.
- **A list that cannot be applied** is reported once, by the event `logins-late` and by `loginsLate` in the API: at once if the Job failed, otherwise
  after 30 minutes. It ends in one of two ways. The list is wrong: an operator asks for the right one, also of a tenant
  that is `failed` or `suspended`. The list is right, and a person has taken by hand what stood in its way: the failed Job stays failed under its name,
  so **name the login again, wait until that is settled, then ask again without it**.
- **`owner` leaves once and never comes back.** Of a tenant with a product only an operator takes it out.
- **A return to this hub.** While the old copy is removed (`oldCopy`), the fields are those of the life that left the copy; from
  `arriving` on they are those of the arrival. With `prepared` or `refused` and nothing of the tenant here, there are none.
- **`loginsLeave` alone** is never written: the chart takes it for the list of the owner, and gives its Jobs no label. A comparison after a
  disaster reads the same, and writes both fields.
- **After a disaster** the file has the say. A login that only the living cluster knows goes into `loginsLeave`; `owner` is never added to a list.
  **Every list gets a new `loginsRequest`, and waits, also where row and file agree**: a later request, and what its Job did, may be lost. The value comes from the name
  of the incident, the tenant and the lists, so a comparison that is repeated before the service works again writes the same files. It costs one Job for each tenant with a list.
  Once the service has worked in between, what leaves may be gone or a request may have come: then the same incident gives another value, row and file are written
  again, and one more Job runs, which does no harm.

They stand after `lifecycle`, `move` and `productWaits`, and before `oldCopy`, one line each, a space after every comma. Examples: `examples-logins/`, byte for byte
what the service writes.

### Fields of a move to another hub

The one written form, for the service that writes it, both charts and the release writer. Standard tenants only.
The fields come after `lifecycle`, `move`, `productWaits`, `logins`, `loginsLeave` and `loginsRequest`, in the order of this table; the maps are JSON on one line, with a space after
`:` and `,`. `examples/` has one file for each state. **Both test suites read those files**: the service's, that
it writes them byte for byte, and the charts', that they render what the state asks for.

| Field | Present | Meaning |
|---|---|---|
| `move: "departing"` | Source | The product is at zero; the Job of mode `out` runs. The database role is left exactly as it was |
| `move: "departed"` | Source | No Job, no login; the data stay until the ordinary purge |
| `move: "prepared"` | Target, before `arrival` is signed | Nothing of the tenant but the account `tenant-<id>` and the Job of mode `pair`, which makes the key pair |
| `move: "arriving"` | Target | The tenant without its product. The Job of mode `in` runs once `rehearsal` or `copied` is there |
| `move: "refused"` | Target | No product, no login. With `oldCopy`: its database is being removed. **Without `oldCopy` and `arrivalChart` there is none**: then there is nothing but the Job that deletes the key pair |
| `oldCopy: true` | Target, with `prepared`: the tenant left this hub earlier, and its old copy is not seen gone yet. With `refused`: that copy, or the database that the refused arrival had, is not seen gone yet | The chart removes the database and the credential of the old copy, as a purge does, and renders nothing else; the Transit key stays. `stop`, the number of the last stop here, has to be in the file with `prepared`: its entry in OpenBao goes too. A refused arrival that was never here before has the stop whose files came, or none. The service takes the field out when the Job has reported and the objects are seen gone; **only then the key pair is made**, or deleted if the arrival was refused. A refused arrival then loses `arrivalChart` too, or the chart would make an empty database again |
| `stop: 123456789` | With `departing`; **stays afterwards** | The number of the last stop, from the clock. After a call-off the provisioning Job needs it to take the password of that stop back |
| `arrival: {"generation": 5, "publicKey": "<base64>"}` | Source: with `departing` and in a rehearsal | From the signed `arrival`: the generation that the tenant gets at the target, which names the key pair, and its public key (RSA 4096, in one line without the PEM frame) |
| `arrivalChart: "sha256:..."` | With `arriving` and after it; **stays for the life of this generation** | The digest of the product chart that the tenant runs at the source. The first release file has it |
| `copied: {"result": "<sha256>", "generation": 3, "stop": 123456789}` | With `arriving`; **stays after the acceptance**, for the life of this generation | From the signed `copied` of a stop: the hash of the result line of the source's Job, the source's generation, the number of the stop. The provisioning Job of an accepted tenant opens the database only if its mark names this result |
| `accepting: true` | From the acceptance until the service has seen the provisioning Job of the acceptance succeed; for a tenant accepted while closed, until that Job of its first resume | Keeps the folder of the move, read-only, for that Job. Taken out, the folder goes |
| `rehearsal: {"stop": 123450000}` | Source, tenant active and in no move | A rehearsal, with its number |
| `rehearsal: {"result": ..., "generation": 3, "stop": ...}` | Target, with `arriving` | The other half, from the `copied` of the rehearsal: the same three values. If `copied` is there too, only `copied` counts |
| `encryptedColumns: "schema.table.column,..."` | Both sides, if there are any | The columns encrypted with the tenant's key, as declared at step 1 |

**A file that closes a tenant always renders.** Every order (suspension, offboarding, stop, refusal) takes
`rehearsal` out in the same commit; if it were left there, the charts ignore it for a tenant that is not active.
With `lifecycle: "suspended"` no field of a move is missed: the Job that needs it is left out. `purge` goes with
`departed` and `refused`; with `departing`, `prepared` and `arriving` it is refused, because the move ends first.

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
| `tenant(<id>): change tier to <tier>` | `tier` or `move` changes: the last three of the four commits of a tier change |
| `tenant(<id>): close-product` | `productWaits` appears alone: the first commit of a tier change |
| `tenant(<id>): open-product` | `productWaits` goes alone: the second commit of an opening, or a tier change that is called off |
| `tenant(<id>): change ring to <ring>` | `ring` changes alone; with a tier change it is part of that commit |
| `tenant(<id>): change logins` | `logins` or `loginsLeave` changes alone: both files of a change of the logins |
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
