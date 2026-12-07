# Provisioning Job: `tenant-provisioner`

The idempotent Job of the tenant chart, for what no Kubernetes resource declares (plan Task 10, design D6 step 4, PC2, PC14). .NET (`net11.0`) like `tenant-manager`; image `localhost/cad/tenant-provisioner:0.1.0`, built in the cluster by the bootstrap.

## What it does

The chart renders it as an Argo CD `Sync` hook in sync wave 4, in namespace `provisioning`, with service account `provisioner`. It runs at every sync of the tenant's Application and reads before it writes, so a second run changes nothing.

**`--mode provision`** (`lifecycle: active`):

1. Reads the tenant role's credential through the Kubernetes API. That is the only Secret the chart's per-tenant `Role` lets it read: `data/tenant-<id>-db` for a standard tenant, `tenant-<id>/tenant-<id>-app` for a premium one.
2. Connects to the tenant database as that role, its owner. If `PUBLIC` holds `CONNECT`, runs `REVOKE CONNECT ON DATABASE ... FROM PUBLIC`. PostgreSQL builds the statement with `format('%I')`, so the name is never concatenated.
3. Logs in to OpenBao with Kubernetes auth (role `provisioner`) and writes, only where they differ:
   - the policy `tenant-<id>`: read on `secret/data/tenants/<id>/*`, nothing else;
   - the Kubernetes-auth role `tenant-<id>`, bound to service account `tenant-secrets` in namespace `tenant-<id>` (CP-D19);
   - the transit key `tenant-<id>`;
   - the credential (`username`, `password`, `host`, `port`, `dbname`) at `secret/data/tenants/<id>/db`. The tenant's `ExternalSecret` delivers it to the namespace through its own `SecretStore`. The Job copies no Secret.
4. Verifies the postconditions and exits non-zero if one fails:
   - the database opens with the tenant's credential;
   - `PUBLIC` has no `CONNECT`;
   - the role cannot open `postgres` (SQLSTATE 42501);
   - policy, role, key and credential are as declared.

**`--mode deprovision`** (`lifecycle: purge`):

1. Deletes the credential (all versions, through its metadata), the role, the policy and the transit key. The transit key gets `deletion_allowed` first.
2. Verifies each absence.
3. For a standard tenant, verifies that the database is gone: the tenant's own role gets SQLSTATE 3D000 for it. A premium tenant's database goes with its own cluster when the file is removed. That is checked by the volume purge step of Task 11, not here.

The report lists what changed and what was verified. It never contains a password or a token.

## Tests

| Command | What | Where |
|---|---|---|
| `task services:test` (second command) | Arguments, identifier rule, derived names, the exact text of the tenant policy (`Category!=Cluster`) | Mac and CI, in `task verify` |
| `task provisioning:test` | `Provision_Twice_SecondIsNoOp`, `Provision_AfterDeprovision_StartsEmpty`, `Deprovision_WhileDatabaseExists_FailsVerification` (`Category=Cluster`) | Machine `cad` only, after `task controlplane:up`; part of `task ref:gitops-bootstrap` and `task e2e` |

The cluster tests create the tenant's role and database the way the chart does: a `basic-auth` Secret, a `DatabaseRole` and a `Database` in namespace `data`, applied with `kubectl --context cad`. Each test uses a fresh id `jt<6 hex>` and removes what it made.

`test-cluster.sh` gives the tests:

- port-forwards to `data/shared-rw` and `openbao/openbao`;
- a 30-minute token of the Job's own service account, held in the shell's environment.

Without these the tests fail; they never skip.

## Known limits

- **TLS to PostgreSQL:** the Job encrypts (`SslMode=Require`) but does not verify the server certificate. The cluster CA is not distributed to it.
- **The provisioner's reach in OpenBao:** it can write any `tenant-*` policy and role. A compromised provisioner could therefore grant itself more. That is the price of a Job that creates policies. The ADR's answer (one identity per step) is not refined further in the proof.
- **Identity objects:** the Keycloak objects of `identity-routing` are not built.
