# Control-plane bootstrap on minikube `cad`

This brings up, on the minikube profile `cad` of the dedicated Podman machine `cad`, everything that `tenant-manager` needs to turn a tenant file into a running tenant (plan Task 10, ADR 0006). Everything runs on one cluster: the separate management cluster of CP-D4 is not exercised.

| Component | Namespace | Version (`versions.sh`) | How |
|---|---|---|---|
| Argo CD with the ApplicationSet and notifications controllers | `argocd` | v3.6.7, chart `argo-cd` 10.20.13 | Helm, `values/argocd.yaml`: one replica each; no Dex, no commit server; the notifications controller (on since 2026-12-10, for the tenant-releases proof, which shares this Argo CD) has no service, template or subscription of its own; health check for `DatabaseRole`; the service's public key in `argocd-gpg-keys-cm`; repositories of existing Applications looked at every 30 s (`timeout.reconciliation`, a setting of the proof added for Task 11) |
| AppProject `tenants` | `argocd` | | `manifests/appproject.yaml`: `sourceIntegrity` on the tenants repository, mode `strict`, trusting the service's key; destinations `tenant-*`, `data`, `provisioning`; only the kinds of the tenant chart |
| ApplicationSet `tenants` | `argocd` | | `../applicationset.yaml` |
| CloudNativePG operator | `cnpg-system` | 1.30.2, chart `cloudnative-pg` 0.29.2 | Helm, `values/cnpg.yaml` |
| PostgreSQL cluster `registry` (registry only, PC1) | `control-plane` | PostgreSQL 17.12, `ghcr.io/cloudnative-pg/postgresql:17.12-minimal-trixie` | `manifests/postgres.yaml` |
| PostgreSQL cluster `shared` (standard tenants' databases only) | `data` | as above | `manifests/postgres.yaml`; CONNECT revoked from PUBLIC on `postgres`, `template1`, `app` |
| OpenBao, not in dev mode | `openbao` | 2.7.3, chart `openbao` 0.30.8 | Helm, `values/openbao.yaml`: standalone, storage `pebbledb` on an `emptyDir`, two audit devices declared in the server configuration: `to-stdout` and `to-file` (`/openbao/audit/audit.log` on its own `emptyDir`, read by `reference/operator-access`) |
| OpenBao objects of `reference/operator-access` (OA-D26) | `openbao` | | `up.sh` with the root token, from `openbao/`: policies `oa-admin`, `oa-req-oa-a`, `oa-req-oa-b`, `oa-approver`; mounts `oa-db/` and `oa-k8s/` with their non-HMAC response keys, and the Kubernetes engine's connection; auth mount `oa-userpass/` with the users of `oa-users.json`, one entity and alias each; identity group `oa-approvers`; Kubernetes-auth role `operator-access-admin` |
| Namespace `operator-access` and service account `operator-access-admin` | `operator-access` | | `manifests/namespaces.yaml`, `manifests/platform-policies.yaml`: the identity that role `operator-access-admin` is bound to |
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

OpenBao's storage is an `emptyDir`. It goes with the pod, and its unseal key goes with the script. A restarted container keeps the `emptyDir` and comes back sealed. A deleted pod gets a new, empty one: OpenBao then starts uninitialised, and `up.sh` initialises and configures it again. That was done once on 2026-12-10 (see `RESULTS.md`); everything stored in it before is lost. So OpenBao is a temporary proof, not an installation to copy (plan point 7). If its pod restarts, OpenBao is sealed and cannot be unsealed: run `task testbed:down`, then `task controlplane:up` again. `up.sh` stops and says so if it finds OpenBao sealed.

## The administrative path of `reference/operator-access` (OA-D26)

The root token is revoked at the end of the bootstrap, so `up.sh` creates beforehand, with the root token, every OpenBao object that the operator-access proof can fix in advance. The files are in `openbao/`. The proof gets one Kubernetes-auth role, `operator-access-admin`, bound to service account `operator-access/operator-access-admin`, with policy `oa-admin` (`openbao/oa-admin.hcl`). The policy keeps only what needs run-time values: database connections (the engine's database user and its password exist only once the proof's cluster is up), database roles, root rotation, Kubernetes roles, the users' passwords (with `allowed_parameters` limited to `password`), read on the `oa-` objects, and `sys/audit-hash/to-file`. It writes no ACL policy, attaches no policy, creates no alias, auth method or mount, and holds no `sudo` (B14).

What `oa-admin` still reaches, stated as a convenience of the proof and not a pattern to copy:

- It sets the passwords of the five `oa-` users, so its holder can sign in as a requester and as the approver. **The two-person control of the proof does not hold against the holder of this role.**
- Through database connections and roles under `oa-db/`, it runs any SQL that the engine's users `oa_bao_a` and `oa_bao_b` can run. Those users exist only on the proof's own cluster in `oa-data`. A connection can name any PostgreSQL that OpenBao's Pod reaches, with credentials that the role holder supplies. The shared cluster in `data` admits no traffic from namespace `openbao` (NetworkPolicy `openbao-clients` lists the clients of OpenBao, `shared-database-clients` those of the shared cluster).
- Through Kubernetes roles under `oa-k8s/`, it defines roles with any namespace and Role names. OpenBao can create only what its service account's Roles in `tenant-oa-a` and `tenant-oa-b` allow (`bind` on Role `oa-l1` only). The proof asserts that a RoleBinding to `cluster-admin` is refused.
- `sys/audit-hash/to-file`: the HMAC of any value under the key of the file audit device.

**The provisioner has a reach of the same kind.** This was observed on 2026-12-10, not exercised and not changed. Its policy writes any policy named `tenant-*` and any Kubernetes-auth role named `tenant-*`, and the name of a policy does not limit its content. It can therefore write a `tenant-` policy with every capability and bind it to its own service account. B5 shows that its paths stop at `tenant-*` names; it does not show what those policies may contain.

## Commands

Prerequisite: the Podman machine `cad` is the running machine (`task machine:status`). You also need `minikube`, `kubectl`, `helm`, `jq`, `yq`, `gpg`, `openssl`, `git`, `curl`, the .NET SDK 11.0.100, and network access for images and charts.

```
task controlplane:up         # bring up or complete the bootstrap (idempotent)
task ref:gitops-bootstrap    # up.sh, then check.sh (assertions B1-B13), then the provisioning Job tests
task provisioning:test       # the Job tests alone, on a running bootstrap
task testbed:down            # remove the profile cad, and everything in it
```

The profile is created by `reference/testbed/profile.sh`, the one helper that `reference/isolation/up.sh` and `reference/testbed/smoke.sh` call too (OA-D27). It uses the podman driver, containerd, Calico, 6 GiB and 4 CPUs, and adds the API-server audit flags `--extra-config=apiserver.audit-policy-file=/etc/ssl/certs/cad-audit-policy.yaml` and `--extra-config=apiserver.audit-log-path=-`. The policy is `reference/testbed/audit-policy.yaml`, copied into the node of profile `cad` only. Whichever script runs first creates the profile with them. A running profile with the audit flags is used as it is. A running profile without them is a setup error that asks for `task testbed:down`. No script stops or restarts a profile.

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

It also records the memory of node and machine (**B13**), and asserts:

- **B14:** the role `operator-access-admin` holds only the run-time paths of `reference/operator-access`. Every write that would widen its reach is attempted and refused with HTTP 403: a new policy `oa-x`, a rewrite of `oa-req-oa-a`, `token_policies` set to `provisioner` or to an unlisted policy on a user, `token_policies` passed with a password (`allowed_parameters`), `policies` on an entity or group, a change to the approvers' members, an entity alias, an auth method, a mount. Positive controls: setting a user's password (HTTP 204), and its capabilities on database roles and connections and on Kubernetes roles. It is denied on the provisioner's and its own policy, `secret/*/tenants/*`, `transit/keys/tenant-*`, `transit/encrypt/tenant-*`, `auth/kubernetes/*`, `sys/mounts/secret`, `sys/auth/*`, `sys/audit*` and the `oa-` credential paths. The provisioner is denied on every `oa-` object tried.
- **B15:** `main` of `tenants.git` holds `tenants/<id>.yaml` and nothing else. With `tenant-manager`'s own credential four other references (a tag called `main` among them) and six other files are refused, `.argocd-source.yaml` first, because Argo CD would let it change the verified source; a commit with a tenant file is accepted.

Facts observed: `RESULTS.md`.

## For Task 11

Task 11 is built: `reference/control-plane/check.sh` (`task ref:control-plane`). The notes below were the facts it started from; the volume purge and the `purge-verified` event are now in `reference/control-plane/README.md`.

- **API:** port-forward to `control-plane/svc/tenant-manager` (port 80). Mint tokens with the key in `tenant-manager-auth`: HS256, issuer `cad-proof`, audience `tenant-manager`, claims `sub` and `role`.
- **Commits from outside the service (A8, A9):** use the `tenant-manager` credential in `tenant-manager-git`. For A8 the commit is signed with the key in `tenant-manager-gpg`.
- **Volume purge (A7, PC16):** not here. After the namespace of a premium tenant is gone, delete the released PersistentVolumes of class `tenant-data-retain` whose claim was in `tenant-<id>`, then the directory behind each one on the node (`minikube -p cad ssh`), and verify each absence.
- **`purge-verified` event:** not written by the Job. It needs a registry credential, which the Job does not have. The service, reading the Application's sync status (the observer of Task 11), records it.
- **Memory preflight:** compare the sums printed by `task charts:check` (per tenant) with the node's memory, minus what B13 shows as already requested. Caution: with the rootless podman driver the node reports the machine's memory as allocatable (16324240Ki, about 15.6 GiB), not the 6 GiB limit of the node container. The scheduler therefore never leaves a Pod `Pending` for memory below 15.6 GiB. A shortage shows as `OOMKilled` or as the node container's limit in `podman stats` (RESULTS.md, B13). The preflight has to use the 6 GiB limit, not `allocatable`.
