# Results: pipelines, signature and admission

Runs of 2026-12-24 on one workstation (Apple silicon, macOS),
machine `cad` (Podman, applehv, Rosetta), minikube profile `cad`, Kubernetes 1.37.0, containerd
2.3.4, Kyverno 1.20.0 (chart 3.10.0, one replica), `registry:3.0.0`, Cosign 3.1.7, ORAS 1.5.0, Trivy 0.77.0,
Helm 4.3.2, OpenBao 2.7.3 in dev mode, act 0.2.99, actionlint 1.7.12, Node 26.15.1 on the Mac and 24.24.0 in
the tools image.

| Command | Result | Time |
|---|---|---|
| `task pipelines:check`, 03:46 | exit 0; 116 tests pass | 31 s |
| `task ref:pipelines`, 04:05 | exit 0; 40 PASS, 2 RECORDED | 189 s, clean-up included |
| `task ref:pipelines-failures`, 09:29 | exit 0; 13 PASS, 8 RECORDED | 329 s, clean-up included |

## 2026-12-27: with OpenBao over TLS

`task ref:pipelines`, commit `cda7353`, 08:19 to 08:25 local time: **exit 0**, 40 PASS, 2 RECORDED, 354 s with the clean-up. Lowest free disk 4,554 MiB. In P9 the OpenBao of the proof has TLS (`-dev-tls`). Cosign refused it without its CA, and signed with it.

## 2026-12-26: under enforced impersonation

`task ref:pipelines`, commit `a08799e`, 23:44 to 23:48 local time: **exit 0**, 40 PASS, 2 RECORDED, 211 s with the clean-up. Lowest free disk 2,269 MiB. On a hub with two Applications for each tenant; `ref:pipelines-failures` was not run again.

## Changed after the first cluster runs

The first runs of `ref:pipelines` (39 PASS) and of `ref:pipelines-failures` (13 PASS, 367 s) came before these
changes. Both were run again with all of them, and X1 to X4 below are those of the second run. It saw what the first
had seen; the times differ by a second at most.

| Change | Shown by |
|---|---|
| The GitHub wrapper names an environment for each job: `build-release`, `check-release`, `sign-release` | C2, offline; P11 ran the wrapper with them, and `act` ignores environments |
| The policies select the label `tenant.cad/env`, which the tenant chart sets; before, another one | P0 to P5, on namespaces that the proof labels itself |
| The policies refuse an image mounted as a volume, signed or not | P1 |
| The check on the wrappers reports every step that is not a call of a task or on a short list | C2, offline |
| The same check reports what surrounds a step and is not on a list: shell, folder, variables, another repository or commit, where an artifact is unpacked, the image of a job | C2, offline |
| On Cloud Build the id from the message reaches the shell as a variable and has to be an id; the record of the build is read after the files of the job before | C2, offline, with six hostile ids in a real shell; not on Cloud Build |
| Sign refuses an SBOM, a scan or an attestation of another image, and runs the gate on the report again | A test, offline; the good results pass in P0 |
| On a forge `cut` takes neither `--checks` nor `--today` | C7, offline |

## Offline: C1 to C8

| Id | Observed |
|---|---|
| C1 | actionlint finds nothing in the three GitHub wrappers, and finds a planted wrong key |
| C2 | The wrappers have no problem. 61 planted faults are each refused, among them Build with Sign's identity on each forge, a GitHub job without an environment, the key's address outside Sign, a test in Sign, a task of Sign that calls one of the product, 12 kinds of step that are not a call of a task, 14 changes around a step |
| C3 | Both Azure Pipelines files pass Microsoft's generic schema; a wrong key and an unknown task do not. **The schema knows a task by its major version only**: `AzureCLI@2.285.3` is cut to `AzureCLI@2` for the check, so that the full version exists is not shown |
| C4 | A misspelt `serviceAccount` passes the public schema and is found by our check on unknown keys |
| C5 | The same tasks in the same order in the three wrappers; four ways to differ are refused |
| C6 | Eleven kinds of bad exception are refused on a fixed date; the longest and the last day pass |
| C7 | A release, a patch from `main` and from a branch, a lower number, a `feat` and a breaking change in a patch, a branch, a copy, a conflict, a close. A tag of another key, unsigned, lightweight, under another name, or off `main` and `release/*` stops the build. A missing or unread fix list stops nothing |
| C8 | A changed, missing, renamed, added or linked file is found |

## P0 to P11: what admission and the tasks answered

| Id | Observed |
|---|---|
| P0 | Signed and attested with a local key and an empty signing configuration, on a network with no way out, by the same tasks that the wrappers call. Both images admitted, and **a Pod ran** |
| P1 | Unsigned: refused, also as init container and as ephemeral container of a running Pod. An image as a volume: refused, unsigned or signed. A provenance without a signature: refused. An image from elsewhere, by digest: refused. A **Deployment** with an unsigned image is refused at its apply, not only its Pods. **Not run yet**: an image mounted as a volume, unsigned or signed, which the policy is to refuse |
| P2 | Another key: refused |
| P3 | By tag: refused. Tag moved to a foreign image: its digest refused, the old one admitted |
| P4 | No provenance, or one of another key: refused. **A provenance of our key that names another repository is admitted**, unless the policy is told to read the repository |
| P5 | Snapshot key: admitted in DEV, refused in PROD. A release signature with a provenance of the snapshot key: refused in PROD |
| P6 | `verify:release` accepts the good chart from its digest alone, and refuses a changed chart, one that names an unsigned image or one by tag, one without provenance, and one with the provenance of another repository |
| P7 | `oras cp --recursive` keeps digest, signature, provenance and scan; verified in the second registry |
| P8 | Four outside addresses do not answer from the signing network; one of them does from an open network |
| P9 | Signed with a key in OpenBao's transit engine by a token that may only use that key; verified with the public key after OpenBao was removed |
| P10 | lodash 4.17.20 stops the build (`CVE-2021-23337`, High). With an exception for each of its 2 flaws that stop it, the build goes on and the report still lists them. Expired: stopped by our check, and by Trivy alone |
| P11 | The three jobs of the GitHub wrapper run in order and hand their results over |

## X1 to X4: something is down (Kyverno's memory set to 120 s)

| Id | Observed |
|---|---|
| X1 | Registry down: an image verified just before is admitted, **provenance included**; one not verified before is refused. The verified one is refused 133 s after its verification, and admitted again as soon as the registry is back |
| X1 | With a policy that reads the repository in the provenance, the verified image is refused at once |
| X2 | **Outage** (the replica is gone, the next one finds no node): new Pod refused, running Pod goes on, a Pod in `kube-system` starts. Good image admitted 32 s after Kyverno's return |
| X2 | **Kyverno scaled to zero: it deletes its own webhook configurations and an unsigned image is ADMITTED.** Closed again 33 s after its return |
| X3 | Webhook configuration deleted during the outage: an unsigned image starts. Kyverno writes the configuration back in 32 s; the Pod that got in stays |
| X4 | Key removed: images verified before and after are both refused as soon as the new policy answers. Kyverno's memory did **not** delay it. Running Pods stay |

## Found while building, for the chapter

1. **Kyverno 1.20.0 takes any statement signed by the key for a signature.** With `verifyImageSignatures`
   alone, an image with a provenance and no signature was admitted; `cosign verify` refused it. The policy
   now asks also for the statement type `https://sigstore.dev/cosign/sign/v1`.
2. **`extractPayload` is not covered by Kyverno's memory**; signature and attestation checks are.
3. **"With Kyverno down new Pods are refused" holds for an outage, not for an orderly stop** (X2).
4. **`cosign copy` lost the signatures** on `registry:3.0.0`, which has no referrers API. A plain
   `crane copy` leaves them behind too.
5. **Trivy 0.77.0 stops on an `expired_at` in quotes.** `exceptions:check` says so first.
6. act 0.2.99 does not work with `upload-artifact` v6 and v7, and passes its `--container-options` only to
   jobs without `container`.
7. The refusal of a tag can come from either policy: the API server passes on the first answer.
8. Two builds of the same images had the same digest; the chart had another one at each packaging.

## Differences from the design

- The policy does not read the repository in the provenance by default (design: "that it names our
  repository (proposed)"), because of finding 2. The verification before a release does.
- X2 is made with a replica that finds no node, not with Kyverno at zero, because of finding 3.
- The registries are containers of the Podman network, reached from the cluster through a Service without
  a selector: signing stays outside the cluster, on a closed network.
- The proof mounts the tools from the Mac's disk instead of building the whole tools image, because the
  machine's disk was full. The whole image was built once on 2026-12-24 (709 MB), its tools started, and it
  was removed.
- `actionlint` is not on GitHub's hosted runner as far as this repository's workflow shows, so CI installs it.
  Since 2026-12-24 `pipelines:check` is part of `task verify` and of the CI workflow; that workflow has not run
  with it yet.

## How it was built

Tests first: the offline tests failed before the code existed. Then 20 single changes were planted in the
code and in the checks: 18 were caught. One of the other two was a missing test, added (a link to the same
content in a bundle); the other changes nothing, because the keyring already holds only the cut key. On the
cluster, leaving init containers or ephemeral containers out of the policy made P1 fail; Kyverno still
refused those images by itself, because of `required: true`, with a message of its own.

One interruption: on 2026-12-23 at 22:36 a build of this piece filled the disk of the machine, while
another proof was running on it. That proof went on and passed. `up.sh` now stops if less than 450 MiB are
free.

## Not exercised live

- Every forge: approvals, environments, permissions, time limits, OIDC, service connections, triggers.
  Azure Pipelines and Cloud Build are checked against a schema only. In P11 act does not know permissions,
  environments, limits and OIDC, the sign-in steps were taken out, and the artifact actions were older.
- On GitHub: that `actions/checkout` leaves the signed tag as it is; `cut.yml` and `ci/on-github.sh`; the
  GitHub App; `gh` against a real repository (a stand-in answered in the tests).
- On Cloud Build: the start by message, the checkout of the tag in Check and Sign, a real build record.
- `registry:login` with `acr` and `gcp`, and `evidence:store` to `az://` and `gs://`: no account was used.
- The locked store, and the attempt to delete a record in it. Audit streams, and what has to be switched on.
- Key Vault and Cloud KMS. OpenBao ran in dev mode, with a root token for its set-up.
- Keyless signing; provenance made by a platform, and its level. Ours was made by a script on a workstation.
- ACR, Artifact Registry, Harbor, SUSE Private Registry; a registry with a referrers API or credentials.
- AKS, GKE, RKE2; several Kyverno replicas, so whether they share the memory; Kyverno's default memory of
  60 minutes; a site without a network and its mirror of Trivy's database.
- A real scan of a real product: the images hold static files on busybox, and the SBOM of each lists 1
  package.
- The snapshot wrapper, the daily scan of released digests, the export of reviews: not written. The release
  writer does not call `verify:release` yet.
