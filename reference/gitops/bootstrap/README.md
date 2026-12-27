# Control-plane bootstrap on minikube `cad`

This brings up, on the minikube profile `cad` of the dedicated Podman machine `cad`, everything that `tenant-manager` needs to turn a tenant file into a running tenant (plan Task 10, ADR 0006). Everything runs on one cluster: the separate management cluster of CP-D4 is not exercised.

| Component | Namespace | Version (`versions.sh`) | How |
|---|---|---|---|
| Argo CD with the ApplicationSet and notifications controllers | `argocd` | v3.6.7, chart `argo-cd` 10.20.13 | Helm, `values/argocd.yaml`: one replica each; no Dex, no commit server; the notifications controller (on since 2026-12-10, for the tenant-releases proof, which shares this Argo CD) has no service, template or subscription of its own; health check for `DatabaseRole`; health check for a CloudNativePG `Cluster` that counts a hibernated one as healthy (Argo CD's own calls it `Suspended`, and the sync that suspends a premium tenant would wait for ever in its wave); the public keys of the service, of the release writer (two) and of the emergency in `argocd-gpg-keys-cm`; repositories of existing Applications looked at every 30 s (`timeout.reconciliation`, a setting of the proof added for Task 11) |
| AppProject `tenants` | `argocd` | | `manifests/appproject.yaml`: the platform's part of the tenants. `sourceIntegrity` in mode `strict` on the tenants repository, trusting the service's key; destinations `tenant-*`, `data`, `provisioning`; exactly the kinds of the tenant chart |
| AppProject `products` | `argocd` | | `manifests/appproject-products.yaml`: for the products' own Applications. Destination `tenant-*` only, the eight kinds of a product; `strict` on the tenants repository and on each release repository, trusting its writer's key and the emergency key; and Argo CD writes as `product-deployer` of the tenant's namespace. **Impersonation is on and enforced** (`values/argocd.yaml`), so every AppProject names an account in `destinationServiceAccounts`, also those of the proofs: without one a sync fails, and a deletion runs with the controller's rights. A sync window goes into both projects |
| ClusterRoles `tenant-product-deployer`, `tenant-pods-reader` | cluster | | `manifests/tenant-access.yaml`, applied before the projects. The tenant chart binds them in each tenant's namespace: the first to `product-deployer`, the second, `list` on Pods, to `tenant-manager` |
| ApplicationSets `tenants-nonprod`, `tenants-prod` | `argocd` | | `../applicationset.yaml`, printed twice by `../applicationsets.sh`: the platform's part of each tenant, `tenant-<id>`, from its tenant file alone; the destination from `cluster` (ADR 0012) |
| ApplicationSets `products-nonprod`, `products-prod` | `argocd` | | `../products-applicationset.yaml`, printed twice too: the product of each tenant, `tenant-<id>--product`, tenant files merged with the release files of one repository, the chart by digest, or the placeholder. A hub that serves production only needs one of the two |
| ApplicationSet `rehearsals` | `argocd` | | `../rehearsals.yaml`: the rehearsal of a move to another hub, as an Application of its own |
| Fence: policies `tenant-fence`, `tenant-fence-delete`, `product-fence`, ConfigMap `argocd/tenant-fence` | cluster | | `../fence/tenant-fence.yaml` with this cluster's API server, and `../fence/product-fence.yaml`, applied before the platform repository is written. It knows an object's Application by the tracking annotation, so `application.resourceTrackingMethod` is pinned in `values/argocd.yaml` |
| CloudNativePG operator | `cnpg-system` | 1.30.2, chart `cloudnative-pg` 0.29.2 | Helm, `values/cnpg.yaml` |
| PostgreSQL cluster `registry` (registry only, PC1) | `control-plane` | PostgreSQL 17.12, `ghcr.io/cloudnative-pg/postgresql:17.12-minimal-trixie` | `manifests/postgres.yaml` |
| PostgreSQL cluster `shared` (standard tenants' databases only) | `data` | as above | `manifests/postgres.yaml`; CONNECT revoked from PUBLIC on `postgres`, `template1`, `app` |
| OpenBao, not in dev mode | `openbao` | 2.7.3, chart `openbao` 0.30.8 | Helm, `values/openbao.yaml`: standalone, storage in the PostgreSQL cluster `openbao-db`, opened by a static key or by shares ("How OpenBao is opened"), two audit devices declared in the server configuration: `to-stdout` and `to-file` (`/openbao/audit/audit.log` on its own `emptyDir`, read by `reference/operator-access`) |
| PostgreSQL cluster `openbao-db` (OpenBao's storage only, ADR 0017) | `openbao` | PostgreSQL 17.12, as below | `manifests/postgres.yaml` |
| OpenBao objects of `reference/operator-access` (OA-D26) | `openbao` | | `up.sh` with the root token, from `openbao/`: policies `oa-admin`, `oa-req-oa-a`, `oa-req-oa-b`, `oa-approver`; mounts `oa-db/` and `oa-k8s/` with their non-HMAC response keys, and the Kubernetes engine's connection; auth mount `oa-userpass/` with the users of `oa-users.json`, one entity and alias each; identity group `oa-approvers`; Kubernetes-auth role `operator-access-admin` |
| Namespace `operator-access` and service account `operator-access-admin` | `operator-access` | | `manifests/namespaces.yaml`, `manifests/platform-policies.yaml`: the identity that role `operator-access-admin` is bound to |
| External Secrets Operator (controller only) | `external-secrets` | 2.15.0, chart 2.15.0 | Helm, `values/external-secrets.yaml`; webhook and cert controller not installed |
| Git server: lighttpd with `git-http-backend` | `gitops` | Alpine 3.24.4, built in the cluster | `git-server/`, `manifests/git-server.yaml`: repositories `platform.git` (the tenant chart), `tenants.git` (empty, written by `tenant-manager` only), `releases.git` and `releases-prod.git` (written by the release writer only, one user each; `up.sh` seeds them with a signed `waves.yaml`) on a 1 GiB volume. The rule of the release repositories is `reference/gitops-promotion/git-server/releases-pre-receive`, copied into the build by `up.sh` |
| Chart registry: `registry:3.0.0`, no TLS, no credentials | `gitops` | 3.0.0 | `manifests/registry.yaml`, a 1 GiB volume; holds the product's charts and the placeholder, the empty chart of a tenant without a release file, which `up.sh` packages once for each version of that chart |
| `tenant-manager` | `control-plane` | image built in the cluster | `reference/charts/tenant-manager` with `examples/proof.yaml` |
| StorageClasses `tenant-data-retain`, `move-files` | cluster | | `manifests/storageclass.yaml`: provisioner and binding mode of the default StorageClass, read from the cluster. The first keeps a volume (`Retain`), the second, for the files of a move, deletes it with its claim |
| CA certificate of `shared`, in `data/shared-ca-public` and `provisioning/shared-ca-cert` | `data`, `provisioning` | | `manifests/shared-ca.yaml`: External Secrets copies `ca.crt` alone, first inside `data`, then to `provisioning`, whose reader has no right on the Secret with the key |
| Service account `provisioner` | `provisioning` | | `manifests/platform-policies.yaml`; the Job's identity in Kubernetes and OpenBao |

NetworkPolicies:

- `data`: the shared cluster is reached only from tenant namespaces, the provisioning Job and the operator.
- `control-plane`: the registry is reached only from its own namespace and the operator.
- `openbao`: OpenBao is reached only from External Secrets and the provisioning Job.
- `provisioning`: a Pod with the label `tenant.cad/network: none` (the Pod `carry` and the run `erasures` of a move) reaches nothing and is reached by nothing. The label alone does nothing, so `task charts:check` fails without this policy (W7).
- `gitops`: the Git server is reached only from Argo CD and `control-plane`, the chart registry only from Argo CD.

## Secrets of a run

No secret is in the repository. `up.sh` makes each one when it is absent, keeps it in shell variables, and hands it to `kubectl` or `curl` on standard input or through process substitution. It is never a command-line argument and never printed.

| Secret | Holds | Lives in |
|---|---|---|
| `gitops/git-server-users` | Push passwords of `tenant-manager` (for `tenants.git`), `platform` (for `platform.git`), `release-writer` (for `releases.git`) and `release-writer-prod` (for `releases-prod.git`) | the cluster |
| `gitops/release-writer-gpg`, `gitops/release-writer-prod-gpg`, `gitops/release-emergency-gpg` | The keys that sign release files, one per repository, and the emergency key that both trust | the cluster, for the proof. In an installation the first two are the pipeline's, and the emergency key opens only with two people |
| `control-plane/tenant-manager-git` | URL of `tenants.git` with `tenant-manager`'s password | the cluster |
| `control-plane/tenant-manager-gpg` | The service's GnuPG key: private key, fingerprint, public key | OpenBao, at `secret/platform/tenant-manager-gpg`; External Secrets copies it to this Secret with a role that reads that entry only (`manifests/service-key.yaml`). It is generated in a temporary GnuPG home outside the repository, which is removed straight after |
| `control-plane/tenant-manager-auth` | The key that signs API tokens (32 random bytes) | the cluster |
| OpenBao's static key, or its shares | | a folder outside the repository and the profile, see below; never a Kubernetes Secret (B4) |
| OpenBao's root token | | the script's environment only. It is revoked at the end |

## How OpenBao is opened

One setting for the life of an OpenBao, read when it is made: `CAD_BAO_SEAL`.

| Value | What it is | At each start of the Pod |
|---|---|---|
| `static`, the default | A key of 32 bytes. It stands for a key mounted from the provider's secret store, which the proof does not have | `up.sh` hands the key to the Pod's memory; the Pod waits for it, then OpenBao opens by itself. Beside it there are three recovery shares, two of which allow a new root token |
| `shares` | Three shares, two of which open it, as on premises | `up.sh` enters two |

The key or the shares are in `~/.cad-platform-keys/openbao-<date>/` (`CAD_KEYS_DIR` changes it), readable by its owner only. The folder stands for what people hold in an installation: whoever has it and a backup of `openbao-db` has everything in OpenBao. It stays after `task testbed:down`, because a backup may need it. Its file `owner` names the profile and the cluster (the id of the namespace `kube-system`). The next new OpenBao removes the folders of the same profile whose cluster is gone, and no other: not those of another profile, not one without `owner`, which a person removes, and not one that holds a file `keep`.

`up.sh` sets the annotation `cad.bootstrap/configured` when it has revoked the first root token. Killed before that, it refuses to go on: that token may be alive, and nobody has it.

A Pod that was deleted comes back with its data and waits to be opened: run `task controlplane:up`. A container that only restarted opens by itself with a static key.

OpenBao signs in to Kubernetes, and its Kubernetes engine connects, by the name `https://kubernetes.default.svc` with the certificate and token of its own Pod. A copy opened in a new cluster then takes that cluster's sign-ins without a change (ADR 0017).

## The administrative path of `reference/operator-access` (OA-D26)

The root token is revoked at the end of the bootstrap, so `up.sh` creates beforehand, with the root token, every OpenBao object that the operator-access proof can fix in advance. The files are in `openbao/`. The proof gets one Kubernetes-auth role, `operator-access-admin`, bound to service account `operator-access/operator-access-admin`, with policy `oa-admin` (`openbao/oa-admin.hcl`). The policy keeps only what needs run-time values: database connections (the engine's database user and its password exist only once the proof's cluster is up), database roles, root rotation, Kubernetes roles, the users' passwords (with `allowed_parameters` limited to `password`), read on the `oa-` objects, and `sys/audit-hash/to-file`. It writes no ACL policy, attaches no policy, creates no alias, auth method or mount, and holds no `sudo` (B14).

What `oa-admin` still reaches, stated as a convenience of the proof and not a pattern to copy:

- It sets the passwords of the five `oa-` users, so its holder can sign in as a requester and as the approver. **The two-person control of the proof does not hold against the holder of this role.**
- Through database connections and roles under `oa-db/`, it runs any SQL that the engine's users `oa_bao_a` and `oa_bao_b` can run. Those users exist only on the proof's own cluster in `oa-data`. A connection can name any PostgreSQL that OpenBao's Pod reaches, with credentials that the role holder supplies. The shared cluster in `data` admits no traffic from namespace `openbao` (NetworkPolicy `openbao-clients` lists the clients of OpenBao, `shared-database-clients` those of the shared cluster).
- Through Kubernetes roles under `oa-k8s/`, it defines roles with any namespace and Role names. OpenBao can create only what its service account's Roles in `tenant-oa-a` and `tenant-oa-b` allow (`bind` on Role `oa-l1` only). The proof asserts that a RoleBinding to `cluster-admin` is refused.
- `sys/audit-hash/to-file`: the HMAC of any value under the key of the file audit device.

## The certificate of OpenBao

OpenBao listens with TLS only, and everybody who asks it checks the certificate and the name `openbao.openbao.svc.cluster.local`. No client here has a way without.

| Secret | Holds | For |
|---|---|---|
| `openbao/openbao-tls` | `tls.crt`, `tls.key` | the server |
| `openbao-ca-cert` in `openbao`, `provisioning`, `control-plane` | `ca.crt` only | the Pod itself and the scripts; the Jobs; the store of the service's signing key |

The tenants' SecretStores and the fence get the same CA from the cluster's values.

- **Who issues it.** Here a CA that `up.sh` makes with `openssl`. **Its key is not in the cluster**: it is in the folder of keys, and in the envelope of the platform's archive. An installation can let cert-manager write `openbao-tls` instead, with the names of `BAO_NAMES` in `parts.sh`, and has to put the CA's certificate into the other Secrets and values. That was not tried.
- **Renewal.** The certificate is good for 90 days. `up.sh` and `openbao-certificate.sh` make a new one when less than 30 are left. OpenBao sees it by itself (`tls_auto_reload`), without a restart, so it is not sealed. **Nothing here runs the script on a date, and nothing warns.** An installation needs both.
- **The kubelet does not check it.** Its readiness probe asks `/v1/sys/health` of the Pod and sends no secret. The chart's own probe would run `bao status` with the check off.
- **Another CA.** Each place takes several certificates one after the other: first both CAs, then the new certificate, then the old CA out. There is no script for it.

### From OpenBao without TLS

`up.sh` refuses such a profile: make it anew. For an installation, **not tried**. Its workloads go on, because they use the Secrets that they have; nobody can be opened, closed or released meanwhile.

1. Close the windows of both projects. No Job of a tenant runs, no move, no tier change.
2. The certificate and the Secrets above. The new image of the provisioner.
3. OpenBao with the new listener. **It restarts, so it is sealed once**, and is opened as at each start.
4. The store in `control-plane`; the fence with address, Secret and CA; then the tenant chart with the cluster's values, in one commit.
5. Open the windows, a tenant without customers first. Each provisioning Job runs once more, under a new name.
6. Whoever could listen before has read what went over the network. Change the tenants' passwords if that is not excluded.

If the products do not have Applications of their own yet, do this together with step 0 and 1 of `../split/README.md`: the fence of the change-over takes the older chart without TLS while its `openbaoCaBundle` is `none` or missing, and the present chart only with it.

## Who may do what in OpenBao

A policy's *name* limits nothing of what is in it. So nobody but the bootstrap, with its first root token, writes a policy, a role or a sign-in. Until 2026-12-24 the provisioning Job wrote a policy and a role for each tenant, and could have given itself any path with them.

| Who signs in | From where | May | Shown refused, on the cluster |
|---|---|---|---|
| Every tenant's `SecretStore`: role `tenant-credential` | Service account `tenant-secrets` in a namespace `tenant-*` | Read `secret/tenants/<its own namespace>/db`, the owner's credential, and `.../logins`, those of the releases (ADR 0014). One policy serves all: OpenBao fills the path in from the namespace that signed in | Another tenant's path, `platform/*`, every write (B18) |
| `provisioner` | The provisioning Job | Write, read and delete `secret/tenants/<namespace>/db` and the Transit keys `tenant-*`; make, read and delete the entry of a stop, `secret/moves/tenant-<id>`, and not change it | Policies, roles, `platform/*`, an exportable or imported key (B5, B18) |
| `tenant-move`: the runs of a move to another hub | Service account `tenant-<id>` in `provisioning`, there only while the tenant moves; 120 seconds | One policy (`openbao/tenant-move.hcl`): encrypt and decrypt with the key of the tenant that the account is named after; make and use its pair `tenant-<id>--move-*` (`rsa-4096` only); read and change its entry `secret/moves/tenant-<id>`, not make it | The other tenant's key, pair and entry, also of `acme-move` for `acme`; credentials; policies; an account of that name in another namespace (B23) |
| `platform-tenant-manager-gpg` | `control-plane/platform-secrets` | Read the service's signing key | Everything else (B17) |
| `platform-archiver` | `control-plane/platform-archiver` | Read versions and public keys of Transit, and the list of mounts | Values, exports, decryption (B17) |
| `platform-key-names` (`openbao/platform-key-names.hcl`) | `control-plane/platform-key-names`; 120 seconds | List the names of the Transit keys, for the comparison after a disaster | A key's entry, its use, its deletion, every secret (B17). **Not run on a cluster yet** |
| `operator-access-admin` | `operator-access/operator-access-admin` | The run-time paths of `oa-*`, listed above | Policies, attachments, OpenBao's own database (B14) |

**Limits that are left, none of them narrowed here:**

- **The provisioner reads and writes the credential of every tenant, and may delete every tenant's key.** One Job identity serves all tenants. It needs to read, to write only what differs and to check what it wrote.
- **The namespace gives the access.** Whoever can make a namespace `tenant-<id>` with a service account `tenant-secrets`, or start a Pod or take a token there, reads that one tenant's credential. On this cluster these are Argo CD's application controller, so whoever may merge into the platform or tenants repository, the CloudNativePG operator, which may start Pods and make service accounts in every namespace, and the cluster's administrators. The provisioner, `tenant-manager` and OpenBao's own service account cannot (B18).
- **External Secrets can take the token of any service account** (its chart's ClusterRole), the provisioner's and `platform-secrets` among them; Argo CD's application controller can too, and the CloudNativePG operator can start a Pod with any of them. Whoever controls one of these three has everything that the roles above open.
- **A namespace made again for a new generation of a tenant reads the same path.** The purge has deleted the credential and the key before; a token from before the purge lives two minutes more. The identity entity of the old service account stays in OpenBao: it holds no policy and opens nothing. Nobody but a root token could delete it, and the right to delete entities would reach those of the operators.
- **`oa-admin` may point a database connection at any PostgreSQL that OpenBao's Pod reaches**, with credentials that it supplies. OpenBao's own database is one of them, so its password must not be in a variable that the engine's driver reads (`values/openbao.yaml`). OpenBao itself comes to that database with TLS, checks its certificate against CloudNativePG's CA, and the server lets nobody in without TLS. After a new password or a new CA the Pod has to be made again.

## An OpenBao of an earlier bootstrap

Policies and roles are in OpenBao's database, and only the first root token writes them. So an OpenBao that a recovery brings back has the configuration of the bootstrap that made it, not the one of these files. **If it is older than the role `tenant-move`** (2026-12-25), role and policy are missing, and the provisioner has no right on `secret/moves/`:

- Every tenant goes on as before: provisioning, suspension, purge and the recovery itself use none of it.
- A move to another hub, or its rehearsal, does not work from or to this hub. Its first Job is refused by OpenBao and fails; no tenant is closed by a rehearsal, but **a stop closes the tenant before the refusal is seen**. Called off, its provisioning Job asks for the same path and is refused again: **the tenant stays closed** until the right is there (read in the design, not tried). So look before the first stop: `B23` and the two lines on `moves` in `B5` of `check.sh`.

There is no way over here: a migration of a living OpenBao is not written. It would need a new root token, as in step 9 of `reference/platform-recovery`, with two holders of a share, and would write the two policies and the role again from `openbao/`.

**After the shared server was made again, its CA is a new one.** External Secrets follows within an hour; until then every provisioning Job refuses the server. `part_shared_ca` brings it at once; the rebuild calls it.

## The parts

`parts.sh` holds the steps of `up.sh` as functions. `up.sh` calls them in the order for a new platform; `reference/platform-recovery/rebuild.sh` calls the same ones in the order of a rebuild.

## Commands

Prerequisite: the Podman machine `cad` is the running machine (`task machine:status`). You also need `minikube`, `kubectl`, `helm`, `jq`, `yq`, `gpg`, `openssl`, `git`, `curl`, the .NET SDK 11.0.100, and network access for images and charts.

```
task controlplane:up         # bring up or complete the bootstrap (idempotent)
task ref:gitops-bootstrap    # up.sh, then check.sh (assertions B1-B25), then the provisioning Job tests
bash reference/gitops/bootstrap/openbao-certificate.sh    # OpenBao's certificate, if less than 30 days are left (`new`: in any case)
task provisioning:test       # the Job tests alone, on a running bootstrap
task testbed:down            # remove the profile cad, and everything in it
```

`CAD_PODS_WAIT_SECONDS`, 0 to 2700, is how long a stop for a move waits for the tenant's last Pod on this hub; without it the chart's 45 minutes hold. `up.sh` writes it into the values of the cluster. The two proofs of a move set 120.

`CAD_PROFILE` names the profile: `cad`, the default, or `cad-b` together with `CAD_MIGRATION_PROOF=yes`, for the proof of the provider migration. Every script here refuses any other name before its first command (`reference/testbed/which-profile.sh`).

The profile is created by `reference/testbed/profile.sh`, the one helper that `reference/isolation/up.sh` and `reference/testbed/smoke.sh` call too (OA-D27). It uses the podman driver, containerd, Calico, 6 GiB and 4 CPUs, and adds the API-server audit flags `--extra-config=apiserver.audit-policy-file=/etc/ssl/certs/cad-audit-policy.yaml` and `--extra-config=apiserver.audit-log-path=-`. The policy is `reference/testbed/audit-policy.yaml`, copied into the node of that profile only. Whichever script runs first creates the profile with them. A running profile with the audit flags is used as it is. A running profile without them is a setup error that asks for `task testbed:down`. No script stops or restarts a profile.

`check.sh` asserts:

- **B1:** every component is ready, with one replica;
- **B2:** every container has requests and limits;
- **B3:** the running versions are the pinned ones;
- **B4:** OpenBao is initialised, unsealed and not in dev mode, on PostgreSQL; its key and its shares are in no Secret, and the listener for a new root token is not there;
- **B5:** the provisioner writes credentials and keys of tenants, and no policy and no role;
- **B6:** both AppProjects are `strict` on each repository of files that they read, with its own keys, and `tenants` has no repository and no kind of a product; and the four keys are in the repo-server keyring; impersonation is enforced, and every project names the account that Argo CD writes as;
- **B7:** the four ApplicationSets have their fixed project, the generators, the 30-second requeue and `retry.refresh`, those of the products `allowEmpty`, and the placeholder that tenant-manager knows and the registry holds;
- **B8:** reads of the Git server are anonymous, and each repository takes a push from its own writer and nobody else;
- **B9:** an unsigned commit of `tenants.git`, on a throwaway branch, is refused by source integrity (probe removed afterwards);
- **B10:** no database of the two clusters grants CONNECT to PUBLIC;
- **B11:** the two StorageClasses are right;
- **B12:** `tenant-manager` answers `401` without a token; on Applications of the two projects it may read and patch, and of nine patches that would do more than start a sync of the compared revisions the admission policy refuses each (`--dry-run=server`, as the service account).

It also records the memory of node and machine (**B13**), and asserts:

- **B14:** the role `operator-access-admin` holds only the run-time paths of `reference/operator-access`. Every write that would widen its reach is attempted and refused with HTTP 403: a new policy `oa-x`, a rewrite of `oa-req-oa-a`, `token_policies` set to `provisioner` or to an unlisted policy on a user, `token_policies` passed with a password (`allowed_parameters`), `policies` on an entity or group, a change to the approvers' members, an entity alias, an auth method, a mount. Positive controls: setting a user's password (HTTP 204), and its capabilities on database roles and connections and on Kubernetes roles. It is denied on the provisioner's and its own policy, `secret/*/tenants/*`, `transit/keys/tenant-*`, `transit/encrypt/tenant-*`, `auth/kubernetes/*`, `sys/mounts/secret`, `sys/auth/*`, `sys/audit*` and the `oa-` credential paths. The provisioner is denied on every `oa-` object tried.
- **B15:** `main` of `tenants.git` holds `tenants/<id>.yaml` and nothing else. With `tenant-manager`'s own credential four other references (a tag called `main` among them) and six other files are refused, `.argocd-source.yaml` first, because Argo CD would let it change the verified source; a commit with a tenant file is accepted.

- **B16:** the same as B15 for `releases.git` and `releases-prod.git`, with each writer's own credential: seven other files, a file of the other repository's environments among them, and two other references are refused.
- **B17:** the service's signing key in the cluster is the one that OpenBao holds, brought by a role that reads that entry only; the two other roles do not read it; the archiver sees versions and public keys of the Transit keys, and no value; the role `platform-key-names` lists their names and may do nothing with one (**this last part was added on 2026-12-27 and has not run**).
- **B18:** with real requests: a tenant's sign-in reads its own credential; another tenant's, `platform/*` and every write are refused; the provisioner is refused a policy `tenant-*`, a role `tenant-*`, the service's key and an exportable key. Each refusal has a control with the same login that succeeds.
- **B19:** every session of OpenBao in its own database is encrypted, with the server's certificate and name checked; the server refuses a login without TLS, with the right password, and takes the same one with TLS.
- **B20:** the fence (`../fence/check-live.sh`): the tenant chart's objects pass, new and living; others are refused by the policy itself; `proofs` is empty, and the project `tenants` names the account that this policy looks at.
- **B21:** a Pod with the label `tenant.cad/network: none` in `provisioning` reaches neither OpenBao, the shared server, DNS nor the API server; the same Pod without it reaches them all. It names, and fails on, every Role and RoleBinding with `cad.piece=provider-migration` that a killed step of a move has left there.
- **B22:** `provisioning` has the CA certificate of the shared server, and nobody there reads its key.
- **B23:** a run of a move signs in as its tenant and has the table of `openbao/tenant-move.hcl`, and nothing of a tenant whose name begins the same.
- **B24:** the account of a product has five verbs on eight kinds in its own namespace and nothing elsewhere; the sample product passes the fence; a Pod with an account of the platform, a Service that is reached from outside, a finalizer, an owner, and a change or deletion of `tenant-secrets` are refused by the policy itself; `tenant-manager` lists Pods only where the tenant chart lets it.
- **B25:** OpenBao does not answer without TLS; `bao` in its Pod and External Secrets refuse the certificate with another CA; a new certificate is served by the same Pod, which stays open.

B1 to B24 passed on 2026-12-26 and 27, with Applications of their own for the products (`RESULTS.md`), **before OpenBao had TLS. Nothing here has run on a cluster since, and B25 never.**

**A profile made before this layout** has the ApplicationSet `tenants`. `up.sh` stops there and asks for `task testbed:down`: taking over its Applications was never tried. **A hub with `tenants-*` but no `products-*`** has the product inside the tenant's Application. If it has tenants, `up.sh` stops too: new ApplicationSets alone would make every product anew. The way over is `../split/README.md`.

**A living platform of an earlier bootstrap has no way over to this one.** `up.sh` stops when OpenBao names no folder of keys, or when nothing says that its configuration came to its end. The tenant chart has none either: its Jobs are named after the state of the tenant, not after the chart, and a Job's Pod template cannot change, so a new chart over living tenants makes their syncs fail. For the proof, a new profile; an installation needs a migration, which is not written.

**What a release writer's key reaches.** The product's Application is of a project with one destination, the tenant's namespace, and Argo CD writes it as an account that has eight kinds there and nothing elsewhere. So a chart that names an object in `provisioning`, in `data` or in another tenant's namespace is refused by the project, by the API server's rights, and by the fence (`../fence/README.md`), whatever the release writer let through. What is left to whoever holds a writer's key, its credential and a place in the registry: everything that a product may do in the namespaces of its environment's tenants, their data included, as ADR 0012 says.

**The writer's check sees a chart at one moment** (found by review on 2026-12-25). Argo CD renders the chart again whenever the tenant file changes, so a template that depends on such a value can pass the check and render something else later. A product chart is therefore trusted code too, whoever holds the key: its templates are read in review. Rights and fence check at the API server what Argo CD really sends; `../fence/README.md` says what it does not catch.

Facts observed: `RESULTS.md`.

## For Task 11

Task 11 is built: `reference/control-plane/check.sh` (`task ref:control-plane`). The notes below were the facts it started from; the volume purge and the `purge-verified` event are now in `reference/control-plane/README.md`.

- **API:** port-forward to `control-plane/svc/tenant-manager` (port 80). Mint tokens with the key in `tenant-manager-auth`: HS256, issuer `cad-proof`, audience `tenant-manager`, claims `sub` and `role`.
- **Commits from outside the service (A8, A9):** use the `tenant-manager` credential in `tenant-manager-git`. For A8 the commit is signed with the key in `tenant-manager-gpg`.
- **Volume purge (A7, PC16):** not here. After the namespace of a premium tenant is gone, delete the released PersistentVolumes of class `tenant-data-retain` whose claim was in `tenant-<id>`, then the directory behind each one on the node (`minikube -p cad ssh`), and verify each absence.
- **`purge-verified` event:** not written by the Job. It needs a registry credential, which the Job does not have. The service, reading the Application's sync status (the observer of Task 11), records it.
- **Memory preflight:** compare the sums printed by `task charts:check` (per tenant) with the node's memory, minus what B13 shows as already requested. Caution: with the rootless podman driver the node reports the machine's memory as allocatable (16324240Ki, about 15.6 GiB), not the 6 GiB limit of the node container. The scheduler therefore never leaves a Pod `Pending` for memory below 15.6 GiB. A shortage shows as `OOMKilled` or as the node container's limit in `podman stats` (RESULTS.md, B13). The preflight has to use the 6 GiB limit, not `allocatable`.
