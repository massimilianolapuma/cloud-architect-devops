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
| `incident.mjs` | The incident file: each change is a new numbered object in the store, written only if the number is free, so that two people cannot undo each other |
| `rebuild.mjs` | The rules, without a cluster: order of the steps, who takes over, the one moment, the accepted gap, when a copy of OpenBao is not whole |
| `openbao-copy.mjs` | The four checks of a copy that was opened, its Transit keys against those kept outside, the end of its old tokens. What it expects of a tenant in each state is the table beside `PARTS`. Until 2026-12-27 it refused every OpenBao of a hub that one tenant had left, or to which one was moving. The case on a cluster, P2f of `check.sh`, **has not run yet**; its two rows are written by hand, because the proof has no second hub |
| `archive.sh` | The daily archive, the envelopes, and how both are opened |
| `store.sh`, `s3.mjs` | The store: a container on the machine `cad`, outside the profile, and its client. It has a network of its own and joins the profile's while the cluster needs it, because no packet passes between two Podman networks there |
| `lib.sh` | Archives of the servers, recovery to a moment, living Secrets compared with OpenBao |
| `read-cluster.sh` | What a living cluster has of its tenants, for the comparison |
| `read-transit-keys.sh` | The names of the keys in OpenBao's Transit, for the same: which belong to nobody. Its cases on a cluster are K1 and K2 of `t2.sh`. **They have not run yet** (written on 2026-12-27) |
| `up.sh`, `before.sh`, `archives.sh`, `check.sh`, `after.sh`, `failures.sh`, `down.sh` | The stage, the proof, the clean-up |

The parts of the platform are installed by the functions of `reference/gitops/bootstrap/parts.sh`, the same that `up.sh` of the bootstrap calls for a new one. The list of tenants is made and written by `tenant-manager` itself (`reference/control-plane/README.md`, "After a disaster").

## Who holds what

On this computer everything is in one folder of mode 700, `$TMPDIR/cad-pr`, removed by `down.sh`. It stands for several people and places.

| In the folder | In an installation |
|---|---|
| `envelopes/A`: a file that opens only with the passphrase of B. It holds the key that opens the archive, OpenBao's key or shares with their id, the CA of OpenBao's certificate with its key, and the emergency key | A stick, in a sealed envelope |
| `envelopes/B`: the passphrase, the fingerprint of the archive's signer, those of the two who sign a list | Paper, in another envelope and with another person |
| `hub-archive`: the key that signs the archive | The recovery cluster of ADR 0016 |
| `store/keys`: the backup key of each server | The server's, and the backup custodian's copy |
| `store/*.json`: users of the store. Each may do one thing: a server writes its own folder; the archiver only adds archives, it cannot read or remove one. The store takes a second version under a name that is there; the first version stays, and is the one that is read | One credential for each role |
| `people`: the keys of Rita and Sara | Their own hardware keys |

A rebuild gets a user of the store that reads the folder of one server, and gives it back when that server stands alone.

## What a signature does not say

A signature says who made a file, not that the file is the one that its name or place claims, nor that it is the newest. Where this piece reads something from the store, this is what ties it down:

| What is read | What ties it to its name, its hour and this incident |
|---|---|
| The archive | Its name and hour are inside the signature and have to be those of the object. It is refused if it is later than now, than the loss, or than the start of an intrusion, and if it is older than the accepted gap, unless a person takes it by name with a reason. Name and SHA-256 go into the incident file; every later step compares them |
| What the archive holds (list, bundles, public keys, digests, Transit versions) | The archive |
| The envelope's keys | Their public halves are in the archive (step 7); OpenBao does not open with a key of another id |
| The copy of OpenBao | The registry, which came back to the same moment: every living tenant has both its parts, and a key of the archive may be missing only if the registry calls its tenant deleted. A tenant that the registry calls deleted has nothing left in OpenBao, because a purge empties it first; the one honest exception, keys that an earlier recovery left, a person names (`leftover`). A tenant of the archive that the registry does not know is refused, also when it is new and the archive is younger than the moment |
| The signed list of step 11 | It names the incident, the head of the repository, the digests of registry, incident file and clusters, and both moments. `tenant-manager` makes it again from the sources and writes only if it is the same byte for byte |
| The database backups | **Not signed.** Each server has an encryption key of its own, so a file of another server does not open. "The newest" and the hour of a file are the store's word: so the moment is named by a person, and the last row that came back has to be within the accepted gap, and not later than the loss (steps 8 and 14) |
| The start of an intrusion (step 1) | It holds for the archive, and with it for the Git bundles, the charts, the known list, the image digests and the public keys; for the moment and the last rows of the registry and OpenBao; and for the tenants' data, where a person has to choose between the newest and an earlier moment (`data`, step 14). Step 9 is refused: the design wants a new, empty OpenBao, and that is **not built** |
| The incident file | **Not signed.** It names its incident. Whoever holds its credential can add a false one; every one stays in the store under the lock. A step ends only if what it read from the file has not changed meanwhile |
| A living cluster's file | **Not signed, and it does not say which cluster it is of**: the person who runs `read-cluster.sh` names it. After an intrusion it shows what the intruder left |

## Not to copy

One person runs both sides here. The store has a lock of one day, the shortest it takes. The archive is made from the living servers and not, as ADR 0017 asks, from servers recovered from the newest backup. `RESULTS.md` has the whole list.
