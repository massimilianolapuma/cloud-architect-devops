# Control-plane bootstrap on minikube `cad`

This brings up, on the minikube profile `cad` of the dedicated Podman machine `cad`, everything that `tenant-manager` needs to turn a tenant file into a running tenant (plan Task 10, ADR 0006). Everything runs on one cluster: the separate management cluster of CP-D4 is not exercised.

| Component | Namespace | Version (`versions.sh`) | How |
|---|---|---|---|
| Argo CD with the ApplicationSet controller | `argocd` | v3.6.4, chart `argo-cd` 10.20.4 | Helm, `values/argocd.yaml`: one replica each; no Dex, no notifications, no commit server; health check for `DatabaseRole`; the service's public key in `argocd-gpg-keys-cm`; repositories of existing Applications looked at every 30 s (`timeout.reconciliation`, a setting of the proof added for Task 11) |
| AppProject `tenants` | `argocd` | | `manifests/appproject.yaml`: `sourceIntegrity` on the tenants repository, mode `strict`, trusting the service's key; destinations `tenant-*`, `data`, `provisioning`; only the kinds of the tenant chart |
| ApplicationSet `tenants` | `argocd` | | `../applicationset.yaml` |
| CloudNativePG operator | `cnpg-system` | 1.30.2, chart `cloudnative-pg` 0.29.2 | Helm, `values/cnpg.yaml` |
| PostgreSQL cluster `registry` (registry only, PC1) | `control-plane` | PostgreSQL 17.12, `ghcr.io/cloudnative-pg/postgresql:17.12-minimal-trixie` | `manifests/postgres.yaml` |
| PostgreSQL cluster `shared` (standard tenants' databases only) | `data` | as above | `manifests/postgres.yaml`; CONNECT revoked from PUBLIC on `postgres`, `template1`, `app` |
| OpenBao, not in dev mode | `openbao` | 2.7.3, chart `openbao` 0.30.8 | Helm, `values/openbao.yaml`: standalone, storage `pebbledb` on an `emptyDir`, declarative audit device to standard output |
| External Secrets Operator (controller only) | `external-secrets` | 2.15.0, chart 2.15.0 | Helm, `values/external-secrets.yaml`; webhook and cert controller not installed |
| Git server: lighttpd with `git-http-backend` | `gitops` | Alpine 3.24.4, built in the cluster | `git-server/`, `manifests/git-server.yaml`: repositories `platform.git` (the tenant chart) and `tenants.git` (empty, written by `tenant-manager` only) on a 1 GiB volume |
| `tenant-manager` | `control-plane` | image built in the cluster | `reference/charts/tenant-manager` with `examples/proof.yaml` |
| StorageClass `tenant-data-retain` | cluster | | `manifests/storageclass.yaml`: the provisioner of the default StorageClass, read from the cluster, `reclaimPolicy: Retain` |
| Service account `provisioner` | `provisioning` | | `manifests/platform-policies.yaml`; the Job's identity in Kubernetes and OpenBao |

NetworkPolicies:

- `data`: the shared cluster is reached only from tenant namespaces, the provisioning Job and the operator.
- `control-plane`: the registry is reached only from its own namespace and the operator.
- `openbao`: OpenBao is reached only from External Secrets and the provisioning Job.
- `gitops`: the Git server is reached only from Argo CD and `control-plane`.

## Secrets of a run

No secret is in the repository. `up.sh` makes each one when it is absent, keeps it in shell variables, and hands it to `kubectl` or `curl` on standard input or through process substitution. It is never a command-line argument and never printed.

| Secret | Holds | Lives in |
|---|---|---|
| `gitops/git-server-users` | Push passwords of `tenant-manager` (for `tenants.git`) and `platform` (for `platform.git`) | the cluster |
| `control-plane/tenant-manager-git` | URL of `tenants.git` with `tenant-manager`'s password | the cluster |
| `control-plane/tenant-manager-gpg` | The service's GnuPG key: private key, fingerprint, public key | the cluster. The key is generated in a temporary GnuPG home outside the repository, which is removed straight after |
| `control-plane/tenant-manager-auth` | The key that signs API tokens (32 random bytes) | the cluster |
| OpenBao unseal key and root token | | `up.sh`'s environment only, for the length of the script. The root token is revoked at the end |

OpenBao's storage is an `emptyDir`. It goes with the pod, and its unseal key goes with the script. So OpenBao is a temporary proof, not an installation to copy (plan point 7). If its pod restarts, OpenBao is sealed and cannot be unsealed: run `task testbed:down`, then `task controlplane:up` again. `up.sh` stops and says so if it finds OpenBao sealed.

## Commands

Prerequisite: the Podman machine `cad` is the running machine (`task machine:status`). You also need `minikube`, `kubectl`, `helm`, `jq`, `yq`, `gpg`, `openssl`, `git`, `curl`, the .NET SDK 11.0.100, and network access for images and charts.

```
task controlplane:up         # bring up or complete the bootstrap (idempotent)
task ref:gitops-bootstrap    # up.sh, then check.sh (assertions B1-B13), then the provisioning Job tests
task provisioning:test       # the Job tests alone, on a running bootstrap
task testbed:down            # remove the profile cad, and everything in it
```

The profile is created with the same flags as `reference/isolation/up.sh` and `reference/testbed/smoke.sh`: podman driver, containerd, Calico, 6 GiB, 4 CPUs. A profile that is already running is used as it is.

`check.sh` asserts:

- **B1:** every component is ready, with one replica;
- **B2:** every container has requests and limits;
- **B3:** the running versions are the pinned ones;
- **B4:** OpenBao is initialised, unsealed and not in dev mode, on `pebbledb` on an `emptyDir`;
- **B5:** the provisioner's rights in OpenBao stop at `tenant-*` objects;
- **B6:** the AppProject is `strict` and trusts the service key, and that key is in the repo-server keyring;
- **B7:** the ApplicationSet has the fixed project and the 30-second requeue;
- **B8:** reads of the Git server are anonymous, and a push needs the writer's credential;
- **B9:** an unsigned commit of `tenants.git`, on a throwaway branch, is refused by source integrity (probe removed afterwards);
- **B10:** no database of the two clusters grants CONNECT to PUBLIC;
- **B11:** the StorageClass is right;
- **B12:** `tenant-manager` answers `401` without a token and has read-only access to Applications.

It also records the memory of node and machine (**B13**).

Facts observed: `RESULTS.md`.

## For Task 11

Task 11 is built: `reference/control-plane/check.sh` (`task ref:control-plane`). The notes below were the facts it started from; the volume purge and the `purge-verified` event are now in `reference/control-plane/README.md`.

- **API:** port-forward to `control-plane/svc/tenant-manager` (port 80). Mint tokens with the key in `tenant-manager-auth`: HS256, issuer `cad-proof`, audience `tenant-manager`, claims `sub` and `role`.
- **Commits from outside the service (A8, A9):** use the `tenant-manager` credential in `tenant-manager-git`. For A8 the commit is signed with the key in `tenant-manager-gpg`.
- **Volume purge (A7, PC16):** not here. After the namespace of a premium tenant is gone, delete the released PersistentVolumes of class `tenant-data-retain` whose claim was in `tenant-<id>`, then the directory behind each one on the node (`minikube -p cad ssh`), and verify each absence.
- **`purge-verified` event:** not written by the Job. It needs a registry credential, which the Job does not have. The service, reading the Application's sync status (the observer of Task 11), records it.
- **Memory preflight:** compare the sums printed by `task charts:check` (per tenant) with the node's memory, minus what B13 shows as already requested. Caution: with the rootless podman driver the node reports the machine's memory as allocatable (16324240Ki, about 15.6 GiB), not the 6 GiB limit of the node container. The scheduler therefore never leaves a Pod `Pending` for memory below 15.6 GiB. A shortage shows as `OOMKilled` or as the node container's limit in `podman stats` (RESULTS.md, B13). The preflight has to use the 6 GiB limit, not `allocatable`.
