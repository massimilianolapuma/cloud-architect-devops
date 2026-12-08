# Control plane: `tenant-manager`

The service that ADR 0006 decides: it keeps the registry of tenants and writes
each tenant's desired state to the GitOps repository, which Argo CD applies.
This folder holds the API and the registry (plan Task 8), the GitOps writer with
its outbox worker (Task 9), the provisioning Job `provisioning/` with the image
`tenant-manager/Dockerfile` (Task 10), and the observer, the reconciler, the tier
change and the end-to-end proof `check.sh` (Task 11). The Argo CD bootstrap is in
`reference/gitops/bootstrap/`; the charts are in `reference/charts/`.

## The proof: `task ref:control-plane`

```
task testbed:down          # the proof needs an empty registry and an empty tenants repository
task ref:control-plane     # bootstrap (idempotent), then check.sh
```

`check.sh` runs the assertions of the design (`.work/control-plane/design.md`,
"Planned runnable piece") in its order: a memory preflight, then A0, A1, A2, A3,
A4, A5, A11, A6, A7, A7b, A8, A9. A failed assertion prints `FAIL:`; anything that
stops the run without being an assertion (a component missing, a Pod `Pending` for
memory, a container `OOMKilled`) prints `SETUP FAILURE:`. Both exit 1. The only time
limit asserted is the 30-minute `failed` deadline; every other duration is
measured and printed under `Measured:` at the end. Results: `RESULTS.md`.

Prerequisites: the machine `cad` running (`task machine:status`), the bootstrap's
tools (`reference/gitops/bootstrap/README.md`), `node`, `shasum`, and network access
for the images `nginxinc/nginx-unprivileged:1.31-alpine` and `curlimages/curl:8.23.0`
(A4). It runs about 30 to 40 minutes. It leaves the profile `cad` running with the
four tenants; `task testbed:down` removes everything.

`purge-volumes.sh <id>` is the explicit volume purge of a premium tenant (design
D9, PC16, CP-D17), run by `check.sh` in A7 once the tenant's namespace is gone: it
deletes the claims left in `tenant-<id>`, then the released PersistentVolumes of
`tenant-data-retain` claimed there, then the directory behind each one on the node
(`minikube -p cad ssh`), and verifies each absence. It refuses a volume whose path is
not under `/tmp/hostpath-provisioner/tenant-<id>/`. On cloud this step belongs to the
provisioning adapter of D8 (not built). tenant-manager does not run it and holds no
right to delete volumes: it only waits until no volume claimed in the namespace is
left before it records the tenant `deleted`.

## `tenant-manager/`

ASP.NET Core minimal API, `net11.0`, registry on PostgreSQL through Npgsql.

| Call | Role | Result |
|---|---|---|
| `POST /tenants` `{ id, displayName, tier }` | `operator` | `202` state `provisioning`; `400` on an invalid id, tier or display name; `409` if the id exists and is not `deleted` |
| `GET /tenants`, `GET /tenants/{id}` | any of the three | `200` with `id`, `displayName`, `tier`, `state`, `generation`; `404` |
| `PUT /tenants/{id}/tier` `{ tier }` | `operator` | `202` state `migrating`, phase `copy`; `409` if not `ready`, already on that tier, or from `premium` to `standard` (not built) |
| `POST /tenants/{id}/suspension` | `operator`, alone | `202` state `suspended`, to cut access in an incident (CP-D24); `409` from `migrating`, `suspended`, `deleting` or `deleted` |
| `DELETE /tenants/{id}/suspension` | `operator` | `202` state `provisioning`; `409` if not suspended, or if the suspension came from an approved offboarding |
| `DELETE /tenants/{id}` | `offboarder` | `202`: records the offboarding request and changes nothing else |
| `POST /tenants/{id}/offboarding/approval` | `offboarder`, another subject | `202` state `suspended`, or `deleting` with a grace period of 0; `403` for the requester's own subject; `409` without an open request |
| `GET /tenants/{id}/events` | any of the three | `200`: every event of the tenant, all generations, oldest first, with `detail` (the evidence of a deletion, the Job that verified a purge, the reason of a failure); `404` |
| `GET /reconciliation` | any of the three | `200`: the reconciler's last report (head, whether the service signed it, files without a registry row, differing tenants, files written back, why nothing was written); `404` before the first round |

No token gives `401`, a token without the role `403`.

- **Identifier:** 3 to 30 characters, `^[a-z][a-z0-9-]{1,28}[a-z0-9]$`, no two consecutive hyphens (CP-D13). The table's `CHECK` repeats the rule.
- **Registry:** `tenants` keeps one row per id for ever. Onboarding is one `INSERT ... ON CONFLICT (id) DO UPDATE ... WHERE state = 'deleted'`. The `409` is the conflict that updates no row, never a read before the insert. Onboarding a deleted id again raises `generation`.
- **Events and outbox:** every accepted change writes, in the same transaction, an event in `tenant_events` and, when the repository must change, one `outbox` entry. A trigger refuses `UPDATE`, `DELETE` and `TRUNCATE` on `tenant_events`. No commit is written inside a request: the worker of Task 9 turns each outbox entry into one commit.
- **Rules:** the lifecycle rules live in `Domain/TenantRules.cs`, shared by the PostgreSQL registry and the fake registry of the tests.
- **GitOps writer** (`GitOps/GitCliWriter.cs`, Task 9):
  - Writes `tenants/<id>.yaml` with the `git` command line. Git runs with an argument list, never through a shell, isolated from the machine's Git configuration.
  - Every write starts from the remote head, which must be signed with the service's GnuPG key (`GitOps:SigningKey`), and every commit is signed with it.
  - The same file twice gives no commit. A rejected push is retried once on the new head.
  - Suspension and purge are commits of `WriteTenantAsync` with `lifecycle` set. `RemoveTenantAsync` needs a `PurgeVerified`, the id of a `purge-verified` event of that tenant, and removes only a file already in `lifecycle: purge`.
  - Format and commit messages: `reference/gitops/tenants/README.md`.
- **Outbox worker** (`GitOps/OutboxProcessor.cs`):
  - Turns pending entries into commits, oldest first. It builds the file from the tenant's current row, then marks the entry processed and appends a `committed` event with the SHA, in one transaction.
  - A crash between the push and that transaction redoes the entry, which finds the same file and writes no second commit.
  - It runs only when `GitOps:Remote` is set, which also needs `GitOps:WorkDir` and `GitOps:SigningKey`. `Placement:StandardCluster` and `Placement:PremiumCluster` (`{id}` replaced) name the cluster.
- **Tokens:** either `Auth:Authority`, the platform's OIDC provider, or `Auth:SigningKey` (base64, 32 bytes or more) with `Auth:Issuer` and `Auth:Audience`, which the proof generates for each run and keeps off disk. Roles come from the `role` claim and the subject from `sub`. How roles arrive from Keycloak (ADR 0007) is not wired yet.
- **Settings:**
  - `ConnectionStrings:Registry` is required: without it the service refuses to serve.
  - `Registry:ApplySchema` applies `Registry/schema.sql` at startup. A migration tool is the database-release topic's choice.
  - `Offboarding:GraceDays` defaults to 30 (CP-D7). The proof sets it to 0.
- **Observer** (`Observer/`, design D7, D9, D10). Every `Observer:PollSeconds` (10) it
  looks at the tenants in `provisioning`, `migrating`, `failed` and `deleting`:
  - *Applied* means: the Application `tenant-<id>` is `Synced`, `Healthy`, its last
    operation `Succeeded`; and the Job in `provisioning` rendered from the current tenant
    file (labels `tenant.cad/generation`, `tier`, `lifecycle`, `move`; one Job per state,
    `provision-<id>-<digest of the state>`) completed after the Application was created.
    While suspended no Job is rendered.
  - *How it learns the Job's verification without giving the Job a registry
    credential*: the Job exits 0 only when every postcondition it checks holds, and
    Kubernetes records that as the Job's completion. The observer reads the Job, its
    labels and its completion, with a read-only Role. The Job writes nothing about
    itself anywhere. The Jobs are plain resources of the Application, not Argo CD hooks:
    see "Found and fixed" in `RESULTS.md`.
  - `provisioning`, `failed`: applied → `ready`. `migrating` in phase `copy` →
    phase `retire` and one more commit; phase `retire` → no phase and one more commit;
    no phase → `ready`.
  - `failed` at once when the Job of the current state failed, or when a sync that
    finished after the registry changed failed (Argo CD reports `Failed` only once its
    retries are spent); otherwise after `Observer:FailedAfterMinutes` (30, D7, CP-D18;
    for a premium tenant a setting of the proof, Q22) from the change. Not for
    `deleting`.
  - `deleting`: when the purge is applied, it writes the `purge-verified` event (its
    detail names the Job, its uid and completion time, and the revisions), then calls
    `RemoveTenantAsync` with that event and writes `file-removed` with the commit. When
    the Application, the namespace and every PersistentVolume claimed in it are gone,
    it moves the tenant to `deleted` with the event `deleted`, whose detail is the
    evidence record: requester and approver, purge commit, removal commit, the purge
    verification, what was verified absent, the date, and that no backup is
    configured in the proof.
  - Rights: get on Applications in `argocd`, list on Jobs in `provisioning`, get on
    namespaces, list on PersistentVolumes. Nothing it can write on the cluster.
- **Tier change** (design D10, from `standard` to `premium` only): three commits,
  each waiting for the observer.
  1. `move: "standard-to-premium"` (phase `copy`): the source stays as it was, with its
     marks; a Job `freeze-<id>-<digest>` (wave 4) makes new sessions of the tenant's database read-only
     and ends the role's other sessions; the tenant's own CloudNativePG cluster is
     created by importing the database (`initdb.import`, type `microservice`) from the
     frozen source with the credential delivered to the namespace; the provisioning
     Job compares every table's row count on source and destination, then writes the
     new cluster's credential to OpenBao. External Secrets delivers it within its
     refresh interval (1 minute).
  2. `move: "standard-to-premium-retire"` (phase `retire`): the source objects lose
     their marks, the database is declared absent and the role's reclaim policy becomes
     `delete`; the Job verifies the source database is gone (SQLSTATE 3D000).
  3. No `move`: the source objects are no longer rendered and are pruned; the role is
     dropped. The observer then sets `ready`.
  The rollback window between cutover and retirement is 0 in the proof.
  The freeze stops well-behaved writers: a client that sets
  `default_transaction_read_only` off in its own session could still write.
- **Reconciler** (`GitOps/TenantReconciler.cs`, design D3). Every
  `Reconciler:PeriodSeconds` (150 in the proof) it reads the head of the tenants
  repository in a clone of its own and compares it with the registry:
  - a tenant in `provisioning`, `ready`, `migrating`, `suspended` or `failed`, with no
    outbox entry pending, whose file is missing or differs gets the file written back
    (commit `tenant(<id>): restore`), once the same difference was seen in
    `Reconciler:Confirmations` (2) rounds in a row; a `ready` or `failed` tenant goes
    back to `provisioning`, so the observer must see it applied again;
  - it never removes a file and never purges; a file without a live registry row is
    reported (`GET /reconciliation`, and a warning in the log);
  - on a head not signed with the service's key it writes nothing and reports the head.
  - The design proposes a 30-second period. The proof uses 150 seconds and two
    confirmations, so the restore comes 150 to 300 seconds after a loss. A8 needs that:
    it must see the Applications of the removed files deleted before the files come
    back. With 45 seconds (run of 2026-12-07) the restore came 54 s after the push,
    while Argo CD was still deleting the Applications. Argo CD started the deletion
    40 s after the push and removed one sync wave about every 5 s. The restore still
    falls within two periods. In production a shorter period limits what such a
    deletion removes: the objects without protection marks (NetworkPolicies, quota,
    `SecretStore`) are gone until the file is back.
- **Not in the API yet:**
  - a `class` field (every tenant is `customer`);
  - cancelling an offboarding during the grace period (an operator cannot lift that suspension);
  - the move from `suspended` to `deleting` at the end of the grace period;
  - the move from `premium` to `standard`;
  - a deadline for `deleting`;
  - Argo CD's notification webhooks as a faster signal for the observer (D7).

## Tests

Two levels:

| Task | What | Where it runs |
|---|---|---|
| `task services:test` | HTTP contract with a fake registry: validation, roles, `401`/`403`, lifecycle rules, outbox entries, events, the reconciliation report. The GitOps writer and worker on a bare repository made with `git init --bare` and a GnuPG key generated per test class: signed commits, no-op rewrite, rejected push retried once (twice is an error), refusal on a head unsigned or signed by another key, removal only after a verified purge, crash between push and completion, restore. The observer against a fake cluster (readiness, the Job of another tenant file, the deadline, the phases of a tier change, purge verification and deletion evidence); the Application and Job parsing; the reconciler and the repository reader on a bare repository | Mac and CI; part of `task verify` |
| `task services:test:db` | Registry on a real PostgreSQL 17: `409` on a duplicate, two parallel requests for a new id and for a deleted id (one `202`, one `409`, one outbox entry), append-only events, offboarding with two subjects, outbox completion recorded once, the purge lookup. From `POST /tenants` to one signed commit with its SHA in the events. The observer's transitions: applied only to the row as read, the move phase, re-onboarding clears it, events with detail, tenants with a pending outbox entry | Machine `cad` only; part of `task e2e`, not of `verify` or CI |

`services:test:db` runs `task machine:status` first. It then starts
`cad-control-plane-registry-test`, from `docker.io/library/postgres:17`, in
the Podman connection `cad`, published on `127.0.0.1` on a random port. The
password is generated for the run and passed by variable name. The container
is removed at the end; set `CAD_KEEP=1` to keep it. Without
`TENANT_MANAGER_TEST_DB` the database tests fail, they never skip.

Prerequisites: .NET SDK 11.0.100, `git`, GnuPG (`gpg`); for `services:test:db` also the machine `cad`
running, `openssl`, and network access to pull the image the first time.
