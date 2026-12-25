# infra: one interface for every target

What is under a hub: a cluster, its addresses and its storage. One module for each target, one common set of
fields, one root folder for each target (`04-business-continuity/provider-migration`, design of 2026-12-25).
OpenTofu; no provider is downloaded, because the local module uses only `terraform_data`, which is built in.

| Path | Holds |
|---|---|
| `modules/local/` | The local target: a minikube profile, made by `reference/testbed/profile.sh` through `cluster.sh` |
| `targets/site-a/`, `targets/site-b/` | The two targets of the migration proof: profiles `cad` and `cad-b`. They differ in the values of the module only |
| `apply.sh <target>` | Applies one target and writes `targets/<target>/target.json`. Needs the Podman machine `cad` |
| `target.mjs <file> [<provider>]` | Checks a `target.json`; with a name, refuses the file of another target |
| `testdata/`, `infra.test.mjs` | A stand-in for the cluster, and the checks |

## The interface

| | Field | Meaning |
|---|---|---|
| In | `name`, `cpus`, `memory`, `pod_cidr`, `service_cidr` | The same for every target |
| In | `site`, `storage_addon`, `facts_file` | Of the local module only |
| Out | `provider` | Folder of the release files, and name of the target in the ApplicationSet |
| Out | `kube_context` | The context that every command names |
| Out | `api_server.address`, `api_server.port` | For the network rule of the database servers |
| Out | `storage_provisioner` | For the StorageClass `tenant-data-retain` |

A new target is a module with the output `target`, a folder under `targets/`, and nothing else.

## What does not work yet

- **`site-b` cannot be applied.** `profile.sh` takes no arguments: name, memory, CPUs, addresses and storage are fixed in it. `cluster.sh` refuses every other value before anything starts, so that no apply makes `cad` under another name.
- **Nobody reads `target.json` yet.** The bootstrap and the proofs still name `cad` and `local` themselves.
- `tofu destroy` forgets the cluster and does not delete it. `task testbed:down` does, for `cad`.
- Modules for Azure, Google Cloud and Rancher are not built.

## Check

    task infra:check      # I1 to I5; OpenTofu, Node and jq; no network, no machine, no cluster

| | Shows |
|---|---|
| I1 | Every folder is formatted and valid, and asks for no provider |
| I2 | `tofu test` on the module with a mock: the four fields; facts of another cluster, a foreign profile, wrong or overlapping ranges are refused |
| I3 | Both targets, applied with a stand-in script: same fields, other values; a second apply changes nothing |
| I4 | `target.json` is refused with a field missing, wrong or unknown, and for another target |
| I5 | `cluster.sh` with a false `profile.sh` and a false `kubectl`: what it refuses, what it reads |

A mocked provider does not keep OpenTofu 1.13.12 from running a `local-exec` provisioner. So the tests name a
stand-in script, and false `minikube`, `podman` and `kubectl` come first on the PATH.

**Not exercised live**: `apply.sh` with the real script, on any cluster. The ranges written for `site-a` are
minikube's defaults as far as known, and were not read from the cluster.
