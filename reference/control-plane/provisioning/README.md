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
   **With `--keep-key true`** (a return to a hub that still has the old copy) the credential goes and the Transit key stays: the Job reads that it is there, says so, and fails if it is not. The returned tenant uses it again, and this hub's older backups open only with it.
3. For a standard tenant, and for the source of a tier change that a purge cut short, verifies that the database is gone: the tenant's own role gets SQLSTATE 3D000 for it. A premium tenant's database goes with its own cluster when the file is removed; its retained volumes are deleted by `reference/control-plane/purge-volumes.sh`, not here.

   **With `--logins`** the entry of the releases' logins goes too, all versions.

**`--mode end-sessions`** (`lifecycle: purge`, standard tier, and the retire phase of a tier change, on the source), Job `end-sessions-<id>-<digest>`, wave 3, after the role and before the database: with the role's own credential, sets on the database `idle_session_timeout`, `idle_in_transaction_session_timeout` and `statement_timeout` to one millisecond, which its owner may do, ends every other session of that role (`pg_terminate_backend`), repeats until none is left, and fails after 3 minutes. Its own session starts with options that set those timeouts aside and lift the read-only default of a frozen source, so an attempt killed at any point is finished by the next. A connection limit of zero, tried first, locked the next attempt out. A running statement outlives its Pod and blocks `DROP DATABASE` (`reference/gitops-promotion/RESULTS.md`). PostgreSQL lets a role end its own sessions and an owner set the defaults of its own database, so the Job needs no right that the provisioner does not have already, and it cannot touch another tenant's. A database that is already gone (SQLSTATE 3D000) has nothing to end.

With `--logins` it ends the sessions of the listed logins too, by their whole names. The owner is a member of each login (the chart's `inRoles`), and PostgreSQL lets a member end the sessions of that role.

**`--logins 1.8,1.7,owner`: the logins of the releases** (ADR 0014; standard tier only; without it only step 0 below, and the look of `out`, are new). Release numbers, and `owner` for a tenant that still works as the owner of its database. In `provision`, as the owner:

0. **If somebody may work as the owner, the mark is false**: with `owner` in the list, **and also without `--logins`**, `release.state.owner_mark` is set to false if it is true. A table of that name without the mark is a product's own and is left alone. No session is ended here. It comes before everything else, so it holds also when the list is then refused.
1. **It looks, and changes nothing.** A login that exists and is not in the list is leaving. The Job refuses, and names it, if it has any right in any database of the server but `CONNECT` on this one (`pg_shdepend`, the server's own list of what `DROP ROLE` would refuse for), or if its release is `newest` or `previous` in `release.state`: after the final pass of a backfill the release before has no right any more, and is still the way back. A listed login that the operator has not made is refused here too. Only `CONNECT` of `PUBLIC` was taken, and the mark of step 0 set, before that.
2. After the Transit key and the owner's credential: `CONNECT` is taken from the leaving logins and given to the listed ones, in one transaction.
3. The entry `tenants/tenant-<id>/logins` in OpenBao is written whole: a property `r-<a>-<b>` for each release, with `username`, `password`, `host`, `port`, `dbname`. The passwords are read from the Secrets `tenant-<id>--r-<a>-<b>-db`, beside the owner's. The operator sets them, and the Job does not sign in as a release.
4. If `owner` is not in the list and `release.state.owner_mark` is not true: every other session of the owner is ended until none is left, and **only then** the mark is written, as the last act. Without the table there is no mark: the migrator makes both. **A Job that was killed anywhere is made good by the next one**, because no step asks what an earlier run has done.

A login is told by its **whole name**, never by how it begins: `tenant_acme_corp__r_1_6` is not one of `tenant_acme`. The rule is the migrators' own, and a test compares the two.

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

## The Jobs of a move between two hubs (`src/TenantProvisioner/Moves`)

The arguments are those of the tenant chart, and the fence at the API server accepts the same (`tests/TenantProvisioner.Tests/testdata/chart-jobs.txt` holds every Job that the chart renders for its example files; `render-jobs.sh` writes it again). **None of this has run on a PostgreSQL, an OpenBao, a cluster or with a real `pg_dump`**: only on stand-ins.

| Mode | Side | Does | Says (termination message, one line of JSON) |
|---|---|---|---|
| `pair` | Target | Makes the key pair `tenant-<id>--move-<generation>` | `publicKey`: base64 of its SubjectPublicKeyInfo |
| `out` (`--stop`) | Source | Waits until the tenant has no Pod (below); closes the login; 0 Pods, 0 sessions; lists, sealed fields and sealed dump from one snapshot; looks again | `line` |
| `rehearsal` (`--rehearsal`) | Source | The same files, while the tenant works. Touches neither password nor sessions | `line`, with `purpose=rehearsal` |
| `in` (`--stop` or `--rehearsal`) | Target | Below | `source`, `lists`, `fieldsOpen`, and for a stop `erasures` |
| `erasures` (`--stop`) | Target | After `in`: waits until this hub's own list has every line of the source's. No login, no OpenBao, no lock; it can be made again at any time | `source`, `erasures`, `erasuresAdded` |
| `carry` (alone, no other argument) | Both | The Pod through which the files are carried: it waits, and ends after 7 days or when it is told to | |
| `end-move` (`--move-state refused`) | Target | Deletes the key pair and reads until it is absent | |
| `provision --move-state departing` | Source | The ordinary work, then the entry of this stop. If the stop is under way, only that is said | |
| `provision --move-state accepted` | Target | Looks at the database, closes the load (below), then the ordinary work, before the product's wave | |
| `provision` or `deprovision` with `--stop` | Source | After a call-off: takes the password of that stop back first. At a purge: deletes its entry, after the database was seen gone | |

**`in`, in this order.** 1. The result line is compared with the signed hash, and lists, sealed file and dump with the line. The dump is copied to `/tmp` first, and only the copy is used. 2. The same version of `pg_dump` at both sides. 3. A session takes the lock; it runs none of the tenant's code. 4. The sealed file is opened with the key pair. 5. The mark is looked at (below); if this load may go on, the database gets its mark, is emptied (`DROP OWNED BY`) and seen empty. 6. `pg_restore` as the tenant's role, in one transaction. 7. The fields are encrypted with this hub's key, with the triggers of their tables switched off, and read back. 8. The same lists. 9. The mark is set again. A rehearsal empties the database now. After a stop, and only if the lists are equal, the source's erasures are written out: that is its last act, and it waits for nobody, because it holds the lock.

**`out` waits for the Pods, before it touches the login**, because a migration that runs may finish. `--pods-wait-seconds <n>` says how long; without it the Job looks once. It asks every 5 seconds, and says at once and then every minute for how many Pods it waits. If the wait runs out it ends with **exit code 12**, and that run has touched neither login nor data; every other failure ends with 1. The chart lets no further try begin on 12. The program's limit is 280 minutes for `out`: these 45 and the 235 of the other modes. A Pod that comes back after the wait ends the run at once, with 1 and the login closed. A try after such a failure waits again, with the login closed already. With `--logins` the sessions of the releases' logins are ended with the owner's.

**`out` sees for itself that the logins of the releases are closed**: every role with the whole name of one of this tenant, listed or not, and also without `--logins`. After the owner's login is closed and before sessions are ended it waits for that, 3 minutes at most, and then fails with the names. Before the files are finished it asks again, without a wait, before and after the last look at the sessions: a login that is open there may have written behind the files. No result is left; the next try begins from the start. `end-sessions` does not ask: what a login could write there goes with the database.

**The mark** is a comment on the database, and names what is loaded: `loading:stop:<number>:<hash>` or `loading:rehearsal:<number>:<hash>`, with the signed hash of the source's result. A load goes on only over an empty database without a comment, or over a mark that it may replace: **a rehearsal never over a stop's, an older number never over a newer one**, one number with one result only. A comment that is not such a mark is refused, also over an empty database.

**The acceptance**, under the same lock. While the key pair is there, it believes nothing that a Job said earlier. The database must have the mark of exactly the accepted result (`--source-result`, `--source-stop`, `--source-generation`), must not be empty, and, if the Job has `--move-folder`, must have the tables and row counts of the signed lists. If one is not so, the pair stays, the Job fails with the reason, and nothing opens. Then the pair is deleted, every other session of the role ended, the mark taken away. The data are looked at also when the pair is gone already, because that is only what OpenBao says.

| Key pair | Mark | The acceptance |
|---|---|---|
| Absent | None, or somebody's comment | Success, nothing touched: an earlier try had finished. The Job runs again in every later state, when the product is alive |
| There | The accepted result | Looks at the data, then closes the load |
| Absent | The accepted result | The same: an earlier try was killed after the pair went |
| There | None | Refused: nothing was loaded, or somebody took the mark away |
| There or absent | Another result, a rehearsal, or unreadable | Refused, with what it found |

Killed at any step, the next try ends in success, or the tenant stays closed. The Job shows `refused` in its termination message.

| File in `--move-folder` | Holds |
|---|---|
| `lists` | Tables, encrypted columns, sequences, large objects, settings, schema, the version of `pg_dump`. **Every hash of data is keyed**, with the key in the sealed file. In clear: names, numbers of rows, values of sequences |
| `sealed` | The keys, for the target's pair; the erasures; the encrypted fields |
| `dump` | `pg_dump --format=custom`, sealed in pieces |
| `result` | The result line, written last. Whoever carries the files puts it there last too, whole, by a rename |
| `erasures.json` | This hub's own list of erasures (the form of `reference/tenant-recovery`), put there from its store **before the Job, at both hubs**. A tenant without erasures has a list without lines. `out` and `rehearsal` wait for the file before they touch anything: Argo CD makes folder and Job together |
| `erasures-of-the-source.json` | At the target, written by `in`: `result` (the signed hash), `salt`, and `list`, the source's list as it was. `move.sh` adds the lines of `list` to this hub's list in the store and puts the new list here as `erasures.json`, by a rename |

**Personal data in clear.** The two lists of erasures are the only files that hold any. While they are there they can be read by the Job, by whoever may `exec` into `carry`, and by the cluster's administrators. They are to be deleted when the run `erasures` has ended well; this program deletes nothing.

**`erasures` has no key**, so it cannot open the sealed file and see whether the file from `in` was changed on the way. Therefore both runs say the SHA-256 of that file, as `erasures`, and **the service has to compare the two**: only `erasuresAdded: true` beside the same hash counts. The salt keeps that hash from telling a short list. `in` made again writes the same bytes.

**`carry`** needs `tar` or `cat` for `kubectl cp` and `exec`: both are in the base image, and nothing was added.

**Not checked by this program**, and to be guaranteed by who calls it: that `--source-result` comes out of a signed `copied`, that `--move-public-key` is the one of a signed `arrival` (the plaintexts are sealed for whoever has its other half), and that `erasures.json` is what the store has.

**Limits.** Without `--move-folder` the runs `out`, `in`, `rehearsal` and `erasures` stop before they touch anything; the acceptance does without it, and then says that it compared no rows. The sealed file is held in memory. Settings made with `ALTER DATABASE` or `ALTER ROLE` are compared and not carried: a person sets them at the target, and a rehearsal shows that they are missing. Rights are not carried. An encrypted value inside JSON or a longer text is not noticed.

### What the tenant's own code can do

The tenant's role owns its database, and Job and product use the same role. Its code runs in the load (constraints, defaults, casts, triggers) and, at the source, until the stop.

| It can | At | What stands against it |
|---|---|---|
| Write a mark, also a right one: its code can read the mark while it is loaded | `in` | `in` writes the mark again after the last code of the tenant has run. Until the acceptance no code of the tenant runs any more, so the mark that is accepted is the one of `in` |
| Write a mark into its living database | After the acceptance | It cannot get the database emptied: the pair is gone, and `in` opens the sealed file before it looks at the mark. It cannot open anything either. **It can hold itself up**: with the mark of another load its next provisioning Job is refused until the comment is gone; with the right one too, as soon as its rows are not those of the load |
| Take the mark away in the load | `in` | The same: it is written again. Without the mark the acceptance is refused |
| End the session with the lock (`pg_terminate_backend`) | `in`, `out`, acceptance | `in` asks that session after the load and at the end; a session that was ended answers with an error. `out` uses it for its last look. The acceptance ends every other session first, and then asks |
| Take the lock itself | Any time | The Jobs wait, and fail at their limit: it can hold up its own move. A person ends that session |
| Put functions or operators with the server's names before them (`ALTER DATABASE ... SET search_path`) | Every mode, also today's | Every session of the Job begins with `search_path=pg_catalog`; the lists set it to nothing |
| Set timeouts, or read-only, on its database or role | Every mode | The sessions of a move, and of `end-sessions`, set them aside when they start. The other modes can fail by it, and then say so |
| Give a type of its own a cast to text, which the lists call | Lists | The transaction is read-only. It can spoil an order or fail: the lists are then not equal, or there are none. **It can also end sessions**: see the lock |
| Hide rows with a policy, also from the owner | Lists, dump | `row_security = off` makes that an error |
| Write into its data while a trigger runs | `in`, step 7 | The triggers are off |
| A rule on UPDATE that leads the fields elsewhere | `in`, step 7 | The number of rows is compared, then the fields are read back and the lists compared |
| Leave a session behind that writes later | After the load | The acceptance ends every other session of the role, after the pair is gone. A session cannot be opened by SQL without `dblink` or the like, which is an untrusted extension |
| Event triggers | | Only a superuser makes them; the tenant's role is none |
| Change its own password (`ALTER ROLE`) | Any time | `out` closes the old password and looks again at the end. **A password that nobody knows locks the tenant and the Jobs out**: a Job then fails and deletes nothing, and a person lets the operator set it again |
| Change data in the load so that the target differs | `in` | The lists are made afterwards. What its code changes at both sides in the same way is the tenant's own doing |

## When a Job fails

A Job says the kind of the failure and its code, and never the text of a server or of `pg_restore`: such a text quotes values ("invalid input syntax for type integer: ..."), and the people who read the Job's log or its termination message may not be allowed to read the tenant's data. `Failures` decides this for every mode and for the probe.

| Failed | What is said |
|---|---|
| A check of this program | Its own text, with names of tables and columns, never a value |
| PostgreSQL | The SQLSTATE only. Not the names that come with an error: a tenant's own code can fill them |
| `pg_dump`, `pg_restore` | The program and its exit code; for a load also the object, by its name in the dump's own table of contents. They print no SQLSTATE, so there is none |
| OpenBao | Path and status, without its text |
| Network, TLS | The kinds of the errors, from the outside in |

In a move the same line is in the termination message, as `refused`, and then no result stands beside it.

**To find the cause**, take the time (UTC) that the Job printed and look into the **server's own log**: for a standard tenant the log of the Pod `shared-1` in `data`, lines with the application name `tenant-provisioner` and the tenant's role and database. There the text, the statement and the values are. For OpenBao it is its audit log, where values are hashed. **Who may read it**: whoever has `pods/log` in `data`, and that log has lines of **every** tenant of the server. In this proof that is the cluster's administrators only: the log role of `reference/operator-access` is for a tenant's namespace, and none of its roles reads logs in the databases' namespace. Copy no line of it into a ticket. *Not tried yet: that CloudNativePG's log has the application name in each line.*

## Tests

| Command | What | Where |
|---|---|---|
| `task services:test` (second command) | Arguments (move phase and source, when the source has to be gone, freeze, end-sessions), identifier rule, derived names, the exact text of the tenant policy, the probe's arguments, credential files and output; the names and the list of the logins; the library for a move, on fakes (`Category!=Cluster&Category!=Database`) | Mac and CI, in `task verify` |
| `task services:test:db` (second command) | On a plain PostgreSQL 17: the end of sessions before a drop, the lists of a move, and the logins of the releases (who may leave, a kill after each step, a full pool, a neighbour's sessions). Last run: 2026-12-27, all 64 passed; with one rule at a time taken out of the program the tests of the logins failed, for each of nine rules | Machine `cad` only |
| `task provisioning:test` | `Provision_Twice_SecondIsNoOp`, `Provision_AfterDeprovision_StartsEmpty`, `Deprovision_WhileDatabaseExists_FailsVerification`; the freeze (other sessions ended, new sessions read-only with SQLSTATE 25006 on a write, reads go on, a second run changes nothing) and the copy check (passes on equal tables, fails on a missing row or an unfrozen source); the end of a running statement of one role while another tenant's session lives on (`Category=Cluster`) | Machine `cad` only, after `task controlplane:up`; part of `task ref:gitops-bootstrap` and `task e2e` |

The cluster tests create the tenant's role and database the way the chart does: a `basic-auth` Secret, a `DatabaseRole` and a `Database` in namespace `data`, applied with `kubectl --context cad`. Each test uses a fresh id `jt<6 hex>` and removes what it made.

`test-cluster.sh` gives the tests:

- port-forwards to `data/shared-rw` and `openbao/openbao`;
- a 30-minute token of the Job's own service account, held in the shell's environment.

Without these the tests fail; they never skip.

## Known limits

- **TLS to PostgreSQL:** required everywhere. Without `--db-ca-file` no mode starts, and the tenant chart gives every Job the CA of its server (`provisioning/shared-ca-cert` for the shared one, a copy made by `templates/premium-ca.yaml` for a premium tenant's).
- **TLS to OpenBao:** none; see "Limit: OpenBao is asked over plain HTTP".
- **The provisioner's reach in OpenBao:** it writes no policy and no role (`reference/gitops/bootstrap/openbao/provisioner.hcl`). But one account serves all tenants: it can read and replace the database credential of every tenant, and make and delete every tenant's Transit key. A compromised provisioner reaches all of them. The ADR's answer (one identity per step) is not refined further in the proof.
- **Identity objects:** the Keycloak objects of `identity-routing` are not built.
