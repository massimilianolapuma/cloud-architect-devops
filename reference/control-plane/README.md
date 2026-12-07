# Control plane: `tenant-manager`

The service that ADR 0006 decides: it keeps the registry of tenants and writes
each tenant's desired state to the GitOps repository, which Argo CD applies.
This folder grows over plan Tasks 8 to 11. Today it holds the API and the
registry (Task 8), the GitOps writer with its outbox worker (Task 9), and the
provisioning Job `provisioning/` with the image `tenant-manager/Dockerfile`
(Task 10). The Argo CD bootstrap is in `reference/gitops/bootstrap/`; the
charts are in `reference/charts/`. Not built yet: the end-to-end proof
`check.sh` (Task 11).

## `tenant-manager/`

ASP.NET Core minimal API, `net11.0`, registry on PostgreSQL through Npgsql.

| Call | Role | Result |
|---|---|---|
| `POST /tenants` `{ id, displayName, tier }` | `operator` | `202` state `provisioning`; `400` on an invalid id, tier or display name; `409` if the id exists and is not `deleted` |
| `GET /tenants`, `GET /tenants/{id}` | any of the three | `200` with `id`, `displayName`, `tier`, `state`, `generation`; `404` |
| `PUT /tenants/{id}/tier` `{ tier }` | `operator` | `202` state `migrating`; `409` if not `ready` or already on that tier |
| `POST /tenants/{id}/suspension` | `operator`, alone | `202` state `suspended`, to cut access in an incident (CP-D24); `409` from `migrating`, `suspended`, `deleting` or `deleted` |
| `DELETE /tenants/{id}/suspension` | `operator` | `202` state `provisioning`; `409` if not suspended, or if the suspension came from an approved offboarding |
| `DELETE /tenants/{id}` | `offboarder` | `202`: records the offboarding request and changes nothing else |
| `POST /tenants/{id}/offboarding/approval` | `offboarder`, another subject | `202` state `suspended`, or `deleting` with a grace period of 0; `403` for the requester's own subject; `409` without an open request |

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
- **Not in the API yet:**
  - recording the `purge-verified` event (the verification hook of Task 10 writes it);
  - a `class` field (every tenant is `customer`);
  - cancelling an offboarding during the grace period (an operator cannot lift that suspension);
  - the move from `suspended` to `deleting` at the end of the grace period;
  - the transitions to `ready` and `failed`.

## Tests

Two levels:

| Task | What | Where it runs |
|---|---|---|
| `task services:test` | HTTP contract with a fake registry: validation, roles, `401`/`403`, lifecycle rules, outbox entries. The GitOps writer and worker on a bare repository made with `git init --bare` and a GnuPG key generated per test class: signed commits, no-op rewrite, rejected push retried once (twice is an error), refusal on a head unsigned or signed by another key, removal only after a verified purge, crash between push and completion | Mac and CI; part of `task verify` |
| `task services:test:db` | Registry on a real PostgreSQL 17: `409` on a duplicate, two parallel requests for a new id and for a deleted id (one `202`, one `409`, one outbox entry), append-only events, offboarding with two subjects, outbox completion recorded once, the purge lookup. From `POST /tenants` to one signed commit with its SHA in the events | Machine `cad` only; part of `task e2e`, not of `verify` or CI |

`services:test:db` runs `task machine:status` first. It then starts
`cad-control-plane-registry-test`, from `docker.io/library/postgres:17`, in
the Podman connection `cad`, published on `127.0.0.1` on a random port. The
password is generated for the run and passed by variable name. The container
is removed at the end; set `CAD_KEEP=1` to keep it. Without
`TENANT_MANAGER_TEST_DB` the database tests fail, they never skip.

Prerequisites: .NET SDK 11.0.100, `git`, GnuPG (`gpg`); for `services:test:db` also the machine `cad`
running, `openssl`, and network access to pull the image the first time.
