# Control plane: `tenant-manager`

The service that ADR 0006 decides: it keeps the registry of tenants and writes
each tenant's desired state to the GitOps repository, which Argo CD applies.
This folder grows over plan Tasks 8 to 11; today it holds the API and the
registry (Task 8). The GitOps writer and its outbox worker (Task 9), the Argo
CD bootstrap and the tenant chart (Task 10) and the end-to-end proof
`check.sh` (Task 11) are not built yet.

## `tenant-manager/`

ASP.NET Core minimal API, `net11.0`, registry on PostgreSQL through Npgsql.

| Call | Role | Result |
|---|---|---|
| `POST /tenants` `{ id, displayName, tier }` | `operator` | `202` state `provisioning`; `400` on an invalid id, tier or display name; `409` if the id exists and is not `deleted` |
| `GET /tenants`, `GET /tenants/{id}` | any of the three | `200` with `id`, `displayName`, `tier`, `state`, `generation`; `404` |
| `PUT /tenants/{id}/tier` `{ tier }` | `operator` | `202` state `migrating`; `409` if not `ready` or already on that tier |
| `DELETE /tenants/{id}` | `offboarder` | `202`: records the offboarding request and changes nothing else |
| `POST /tenants/{id}/offboarding/approval` | `offboarder`, another subject | `202` state `suspended`, or `deleting` with a grace period of 0; `403` for the requester's own subject; `409` without an open request |

No token gives `401`, a token without the role `403`.

- **Identifier:** 3 to 30 characters, `^[a-z][a-z0-9-]{1,28}[a-z0-9]$`, no two consecutive hyphens (CP-D13). The table's `CHECK` repeats the rule.
- **Registry:** `tenants` keeps one row per id for ever. Onboarding is one `INSERT ... ON CONFLICT (id) DO UPDATE ... WHERE state = 'deleted'`. The `409` is the conflict that updates no row, never a read before the insert. Onboarding a deleted id again raises `generation`.
- **Events and outbox:** every accepted change writes, in the same transaction, an event in `tenant_events` and, when the repository must change, one `outbox` entry. A trigger refuses `UPDATE`, `DELETE` and `TRUNCATE` on `tenant_events`. No commit is written inside a request: the worker of Task 9 turns each outbox entry into one commit.
- **Rules:** the lifecycle rules live in `Domain/TenantRules.cs`, shared by the PostgreSQL registry and the fake registry of the tests.
- **`IGitOpsWriter`** (`GitOps/IGitOpsWriter.cs`): only the interface. Suspension and purge are commits of `WriteTenantAsync` with `lifecycle` set. `RemoveTenantAsync` needs a `PurgeVerified`, the id of the verification event.
- **Tokens:** either `Auth:Authority`, the platform's OIDC provider, or `Auth:SigningKey` (base64, 32 bytes or more) with `Auth:Issuer` and `Auth:Audience`, which the proof generates for each run and keeps off disk. Roles come from the `role` claim and the subject from `sub`. How roles arrive from Keycloak (ADR 0007) is not wired yet.
- **Settings:**
  - `ConnectionStrings:Registry` is required: without it the service refuses to serve.
  - `Registry:ApplySchema` applies `Registry/schema.sql` at startup. A migration tool is the database-release topic's choice.
  - `Offboarding:GraceDays` defaults to 30 (CP-D7). The proof sets it to 0.
- **Not in the API yet:**
  - suspension by one `operator` alone (CP-D24);
  - cancelling an offboarding during the grace period;
  - the move from `suspended` to `deleting` at the end of the grace period;
  - the transitions to `ready` and `failed`.

## Tests

Two levels:

| Task | What | Where it runs |
|---|---|---|
| `task services:test` | HTTP contract with a fake registry: validation, roles, `401`/`403`, lifecycle rules, outbox entries | Mac and CI; part of `task verify` |
| `task services:test:db` | Registry on a real PostgreSQL 17: `409` on a duplicate, two parallel requests for a new id and for a deleted id (one `202`, one `409`, one outbox entry), append-only events, offboarding with two subjects | Machine `cad` only; part of `task e2e`, not of `verify` or CI |

`services:test:db` runs `task machine:status` first. It then starts
`cad-control-plane-registry-test`, from `docker.io/library/postgres:17`, in
the Podman connection `cad`, published on `127.0.0.1` on a random port. The
password is generated for the run and passed by variable name. The container
is removed at the end; set `CAD_KEEP=1` to keep it. Without
`TENANT_MANAGER_TEST_DB` the database tests fail, they never skip.

Prerequisites: .NET SDK 11.0.100; for `services:test:db` also the machine `cad`
running, `openssl`, and network access to pull the image the first time.
