# Provisioning Job: `tenant-provisioner`

The idempotent Job of the tenant chart, for what no Kubernetes resource declares (plan Task 10, design D6 step 4, PC2, PC14). .NET (`net11.0`) like `tenant-manager`; image `localhost/cad/tenant-provisioner:0.1.0`, built in the cluster by the bootstrap.

## What it does

The chart renders it as a Job in sync wave 4 of the tenant's Application, in namespace `provisioning`, with service account `provisioner`, named `provision-<id>-<digest>` after the tenant file's state: it runs once per state, and a new state (generation, tier, lifecycle or move) is a new Job. Until 2026-12-07 it was an Argo CD `Sync` hook run at every sync; a hook's finalizer then kept a removed tenant's Application in deletion (`reference/control-plane/RESULTS.md`). It reads before it writes, so a second run changes nothing.

**`--mode provision`** (`lifecycle: active`):

1. Reads the tenant role's credential through the Kubernetes API. That is the only Secret the chart's per-tenant `Role` lets it read: `data/tenant-<id>-db` for a standard tenant, `tenant-<id>/tenant-<id>-app` for a premium one.
2. Connects to the tenant database as that role, its owner. If `PUBLIC` holds `CONNECT`, runs `REVOKE CONNECT ON DATABASE ... FROM PUBLIC`. PostgreSQL builds the statement with `format('%I')`, so the name is never concatenated.
3. Logs in to OpenBao with Kubernetes auth (role `provisioner`) and writes, only where they differ:
   - the transit key `tenant-<id>`;
   - the credential (`username`, `password`, `host`, `port`, `dbname`) at `secret/data/tenants/tenant-<id>/db`. The tenant's `ExternalSecret` delivers it to the namespace through its own `SecretStore`. The Job copies no Secret.

   It writes no policy and no role: one policy and one role, made by the bootstrap, serve every tenant, and take the path from the namespace that signs in (`reference/gitops/bootstrap/README.md`, "Who may do what in OpenBao"). Until 2026-12-24 the Job wrote a pair for each tenant, and with that right it could have written any: a name limits nothing of what is in a policy.
4. Verifies the postconditions and exits non-zero if one fails:
   - the database opens with the tenant's credential;
   - `PUBLIC` has no `CONNECT`;
   - the role cannot open `postgres` (SQLSTATE 42501);
   - key and credential are as declared.

**`--mode deprovision`** (`lifecycle: purge`):

1. Deletes the credential (all versions, through its metadata) and the transit key. The transit key gets `deletion_allowed` first.
2. Verifies each absence.
3. For a standard tenant, and for the source of a tier change that a purge cut short, verifies that the database is gone: the tenant's own role gets SQLSTATE 3D000 for it. A premium tenant's database goes with its own cluster when the file is removed; its retained volumes are deleted by `reference/control-plane/purge-volumes.sh`, not here.

**`--mode end-sessions`** (`lifecycle: purge`, standard tier, and the retire phase of a tier change, on the source), Job `end-sessions-<id>-<digest>`, wave 3, after the role and before the database: with the role's own credential, sets on the database `idle_session_timeout`, `idle_in_transaction_session_timeout` and `statement_timeout` to one millisecond, which its owner may do, ends every other session of that role (`pg_terminate_backend`), repeats until none is left, and fails after 3 minutes. Its own session starts with options that set those timeouts aside and lift the read-only default of a frozen source, so an attempt killed at any point is finished by the next. A connection limit of zero, tried first, locked the next attempt out. A running statement outlives its Pod and blocks `DROP DATABASE` (`reference/gitops-promotion/RESULTS.md`). PostgreSQL lets a role end its own sessions and an owner set the defaults of its own database, so the Job needs no right that the provisioner does not have already, and it cannot touch another tenant's. A database that is already gone (SQLSTATE 3D000) has nothing to end.

**During a tier change from standard to premium** (design D10; chart values `move`):

- **`--mode freeze`**, Job `freeze-<id>-<digest>`, wave 4 of the copy phase: with the source's credential (`data/tenant-<id>-db`), as the database's owner, `ALTER DATABASE ... SET default_transaction_read_only = on` (built by the server with `format('%I')`), then ends the role's other sessions on that database. Verifies that a new session is read-only. Idempotent. It stops well-behaved writers; a client that sets the parameter off in its own session could still write.
- **`--move-phase copy`** (with `--source-credential-secret`, `--source-db-host`), wave 6: before anything else, checks that the source is frozen and that every table outside the system schemas has the same row count on the source and on the tenant's new cluster. Only then does it provision the new cluster as above, which writes the new credential to OpenBao: that is the cutover of the credential.
- **`--move-phase retire`**: provisions as above (no change), then verifies that the source database is gone (SQLSTATE 3D000, waiting up to 3 minutes).

**Labels:** every Job carries `tenant.cad/generation`, `tenant.cad/tier`, `tenant.cad/lifecycle` and `tenant.cad/move` (or `none`) from the tenant file it was rendered from. tenant-manager reads them, with the Job's completion, to know that the Job of the current state succeeded. The Job reports nothing to the registry and holds no registry credential.

The report lists what changed and what was verified. It never contains a password or a token.

## The probe (`tenant-provisioner probe`)

A test tool in the same image, for `reference/control-plane/check.sh`. It runs in a Pod of a tenant's namespace with a credential Secret mounted (one file per key: `host`, `port`, `username`, `password`, `dbname`) and never prints the password.

| Command | Prints |
|---|---|
| `probe connect --credential-dir D --db NAME` (each command also needs `--db-ca-file F`) | `ok`, or `sqlstate XXXXX` (psql prints no SQLSTATE for a refused connection) |
| `probe exec --credential-dir D --db NAME --sql SQL` | the first column of the first row of the last result set with rows, or `sqlstate XXXXX` |
| `probe write-loop --credential-dir D --interval-ms N` | the writer of A6: creates `writes(seq, at, host)` once, then one `INSERT` per interval with the credential read again from the files; one line per attempt, `ok <seq> <unix ms> <host>` or `err <seq> <unix ms> <host> <sqlstate or connect>` |

## Who answers as the database

One place decides it for the Job, the probe and `pg_dump`: `DbTls`. **No mode connects without the CA of the server**: `--db-ca-file` always, and `--source-db-ca-file` whenever a source is named (another server, with another CA).

- **The certificate and its name** are checked (`verify-full`) before anything is sent.
- **SCRAM with channel binding**, and no other way to sign in: the server also proves that it knows the verifier of this password, bound to that certificate. Channel binding alone is not enough in Npgsql 11.0.0: it still gave the password in clear to a server that asked for it, and took one that let everybody in. So `Require Auth=ScramSHA256` is set too, and for `pg_dump` `PGREQUIREAUTH=scram-sha-256` beside `PGCHANNELBINDING=require`.
- **A CA file that cannot be used is an error**, also one that holds a private key.
- **The name.** CloudNativePG's certificate holds `<service>.<namespace>`: `shared-rw.data`, or `<server>-rw.tenant-<id>` for a premium tenant. The full name with a dot at the end is not in it, and without the dot a search domain answered it (`reference/gitops/bootstrap/values/openbao.yaml`). So the Job turns `shared-rw.data.svc.cluster.local.` into `shared-rw.data`, and refuses any other name with a dot at the end. `--db-host`, which the workloads get through OpenBao, stays as it is.
- **Without encryption** only a loopback address is accepted, for the tests. No argument of the Job asks for it.
- `pg_dump` has to bring a libpq of PostgreSQL 16 or later: the older ones do not know `PGREQUIREAUTH`. The image holds none yet.

### What an error proves

An error can come before the sign-in has ended, when SCRAM has shown nothing yet. Until 2026-12-25 anybody in between could say "3D000", and a purge would have been reported as done. Now an error counts only from a server whose certificate was checked (`DbTls.Says`). **A network error, a timeout or a failure of TLS proves nothing.**

| Error | Concluded | Where |
|---|---|---|
| `3D000` | The database is absent | `VerifyAbsentAsync`: purge, retire phase |
| `3D000` | Nothing to end | `EndSessionsAsync` |
| `42501` | The tenant's role cannot open `postgres` | `VerifyProvisionedAsync` |
| `28P01` | This password is refused: the old one is closed, or the other one has to be tried | `PostgresLogin`, for `StopPassword` |
| any | Printed as `sqlstate ...`, from which `check.sh` concludes | the probe |

`28000` (a role that may not log in) proves nothing here. `3D000`, `28P01`, `28000` and passing network errors also mean "not yet" while the Job waits for the operator: that only makes it try again.

### Limit: OpenBao is asked over plain HTTP

Inside the cluster OpenBao has no TLS. **So nothing shows who sent an answer, and "absent" (404) is only what the answer said.** Whoever can stand between the Job and OpenBao, or answer for its name, can:

- say 404 after a purge while the credential and the key are still there: the Job reports them absent;
- say 404 for the entry of a stop: the Job takes the stop for ended. That the old password opens is still checked on PostgreSQL;
- give a public half of its own for the key pair of a move, which would then be signed in the `arrival`;
- read what passes: the Job's token, credentials and passwords, and in a move the opened fields.

The network policies of the cluster are what stands against it, not this program. A proof that a key is gone needs TLS to OpenBao, or a look at OpenBao itself. The API server of Kubernetes is asked over TLS with the cluster's CA, and the code takes no "absent" from its errors: any error stops the Job.

## The library for a move between two hubs (`src/TenantProvisioner/Moves`)

Piece N7 of the provider migration. **It is a library: no mode of the Job calls it yet**, and it ran on fakes only, never on a PostgreSQL, an OpenBao or a cluster.

| Part | What it does |
|---|---|
| `ListBuilder`, `ListSql`, `TenantLists` | The lists of one side in one text: rows and SHA-256 of each table's ordered export, sequences, large objects by content, the schema, and a keyed hash (HMAC-SHA-256) of each encrypted column. Refuses an encrypted column that nobody declared |
| `ListComparison` | Names every difference. Lists of two purposes, and a list that is empty, cut or changed, are refused |
| `SourceResult` | One line with the hashes of lists and sealed file. **The source's service has to sign its hash, and the target's service has to check that signature: this program does neither** |
| `SealedWriter`, `SealedReader`, `MovePair` | The encrypted fields, sealed for the target's key pair. Anybody with the public half can make such a file, so it is opened only with the hash of the signed result; the fields are written in one transaction, only into declared columns, and the number of rows is checked |
| `TransitFields` | At most 400 fields in one request to OpenBao |
| `StopPassword` | The one login of the tenant: closed at a stop, set back by every later Job |
| `OutJob`, `InJob`, `RehearsalJob` | The three modes, behind interfaces. A rehearsal's result carries a mark and serves no departure |

Not checked here, and to be guaranteed by the caller: that the public half given to `OutJob` is the one of the signed `arrival`, that `FromSource.SignedHash` comes out of a record whose signature was checked, and the dump itself.

## Tests

| Command | What | Where |
|---|---|---|
| `task services:test` (second command) | Arguments (move phase and source, when the source has to be gone, freeze, end-sessions), identifier rule, derived names, the exact text of the tenant policy, the probe's arguments, credential files and output; the library for a move, on fakes (`Category!=Cluster&Category!=Database`) | Mac and CI, in `task verify` |
| `task provisioning:test` | `Provision_Twice_SecondIsNoOp`, `Provision_AfterDeprovision_StartsEmpty`, `Deprovision_WhileDatabaseExists_FailsVerification`; the freeze (other sessions ended, new sessions read-only with SQLSTATE 25006 on a write, reads go on, a second run changes nothing) and the copy check (passes on equal tables, fails on a missing row or an unfrozen source); the end of a running statement of one role while another tenant's session lives on (`Category=Cluster`) | Machine `cad` only, after `task controlplane:up`; part of `task ref:gitops-bootstrap` and `task e2e` |

The cluster tests create the tenant's role and database the way the chart does: a `basic-auth` Secret, a `DatabaseRole` and a `Database` in namespace `data`, applied with `kubectl --context cad`. Each test uses a fresh id `jt<6 hex>` and removes what it made.

`test-cluster.sh` gives the tests:

- port-forwards to `data/shared-rw` and `openbao/openbao`;
- a 30-minute token of the Job's own service account, held in the shell's environment.

Without these the tests fail; they never skip.

## Known limits

- **TLS to PostgreSQL:** the chart does not bring the CA yet, and without `--db-ca-file` no mode starts.
- **TLS to OpenBao:** none; see "Limit: OpenBao is asked over plain HTTP".
- **The provisioner's reach in OpenBao:** it can write any `tenant-*` policy and role. A compromised provisioner could therefore grant itself more. That is the price of a Job that creates policies. The ADR's answer (one identity per step) is not refined further in the proof.
- **Identity objects:** the Keycloak objects of `identity-routing` are not built.
