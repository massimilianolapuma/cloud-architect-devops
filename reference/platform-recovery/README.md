# Recovery of the platform

The runnable piece of the chapter "Recovery of the platform" (ADR 0017). The profile `cad` is the whole platform: Argo CD, the tenant registry, OpenBao, the Git server and the tenants. It is deleted, and comes back from what was kept outside: a store with the backups of three PostgreSQL servers, a signed and encrypted archive, and two envelopes. What was seen, and what was not run, is in `RESULTS.md`; the steps for people are in `RUNBOOK.md`.

| Command | What it does | Needs |
|---|---|---|
| `task platform-recovery:check` | Offline: the order of the steps, the moment and the gap, what a copy of OpenBao has to show, the store's client | Node |
| `task platform-recovery:model` | Offline: the rules of the comparison, every order of events for one tenant | Node |
| `task ref:platform-recovery` | P1 to P3 and T3. **Deletes the profile `cad` and makes it again, twice** | Machine `cad`, 3 GB of free disk; Node, the .NET SDK, Git, GnuPG, OpenSSL, `jq`, `yq` |
| `task ref:platform-recovery-failures` | On request: the comparison left out (F1), a living stamp let in too early (F2), a stolen signing key (F3) | The same |
| `t2.sh` | The trial T2: the comparison with living tenants, in four disasters | A fresh `task controlplane:up` |

## What is where

| Path | Holds |
|---|---|
| `rebuild.sh` | `rebuild.sh <incident> <step>`: one step of the runbook. It reads the incident file in the store, refuses if the state is not the one it expects, and ends with a line that begins with `OK` |
| `rebuild.mjs` | The rules, without a cluster: order of the steps, who takes over, the one moment, the accepted gap, when a copy of OpenBao is not whole |
| `openbao-copy.mjs` | The four checks of a copy that was opened, its Transit keys against those kept outside, the end of its old tokens |
| `archive.sh` | The daily archive, the envelopes, and how both are opened |
| `store.sh`, `s3.mjs` | The store: a container on the machine `cad`, outside the profile, and its client |
| `lib.sh` | Archives of the servers, recovery to a moment, living Secrets compared with OpenBao |
| `read-cluster.sh` | What a living cluster has of its tenants, for the comparison |
| `up.sh`, `before.sh`, `check.sh`, `after.sh`, `failures.sh`, `down.sh` | The stage, the proof, the clean-up |

The parts of the platform are installed by the functions of `reference/gitops/bootstrap/parts.sh`, the same that `up.sh` of the bootstrap calls for a new one. The list of tenants is made and written by `tenant-manager` itself (`reference/control-plane/README.md`, "After a disaster").

## Who holds what

On this computer everything is in one folder of mode 700, `$TMPDIR/cad-platform-recovery`, removed by `down.sh`. It stands for several people and places.

| In the folder | In an installation |
|---|---|
| `envelopes/A`: a file that opens only with the passphrase of B. It holds the key that opens the archive, OpenBao's key or shares with their id, and the emergency key | A stick, in a sealed envelope |
| `envelopes/B`: the passphrase, the fingerprint of the archive's signer, those of the two who sign a list | Paper, in another envelope and with another person |
| `hub-archive`: the key that signs the archive | The recovery cluster of ADR 0016 |
| `store/keys`: the backup key of each server | The server's, and the backup custodian's copy |
| `store/*.json`: users of the store. Each may do one thing: a server writes its own folder; the archiver only adds archives, it cannot read, replace or remove one | One credential for each role |
| `people`: the keys of Rita and Sara | Their own hardware keys |

A rebuild gets a user of the store that reads the folder of one server, and gives it back when that server stands alone.

## Not to copy

One person runs both sides here. The store has a lock of one day, the shortest it takes. The archive is made from the living servers and not, as ADR 0017 asks, from servers recovered from the newest backup. `RESULTS.md` has the whole list.
