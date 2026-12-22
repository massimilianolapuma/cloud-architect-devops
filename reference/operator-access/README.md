# Operator access to one tenant's data: the local proof

This is the runnable piece of the chapter `website/docs/01-multi-tenant/operator-access.mdx` (ADR 0008). On minikube profile `cad`, it tests condition C2 of the design. A request for a tenant's credential is held until a second person authorises it. The credential reaches that tenant only and stops working at expiry. Each access leaves records that can be joined and attributed to one tenant. Evidence cannot be deleted before its retention ends.

It does **not** test condition C1 (a token issued by OpenBao accepted by AKS and by GKE). That needs cloud clusters.

Facts observed: `RESULTS.md`.

## What it uses, and what it brings

These decisions of the user apply (they are listed in the chapter, section "Decisions by identifier"):

- One OpenBao, the one the bootstrap installs and shares with the control-plane proof (OA-D20, OA-D26).
- The audit flags are set when profile `cad` is created (OA-D27).
- The Job that reaches the database runs in a runner namespace per tenant (OA-D19).

| What | Where | Owner |
|---|---|---|
| Profile `cad` with `--extra-config=apiserver.audit-policy-file=/etc/ssl/certs/cad-audit-policy.yaml` and `--extra-config=apiserver.audit-log-path=-` | `reference/testbed/profile.sh`, `reference/testbed/audit-policy.yaml` (the chapter's policy, unchanged) | test bed |
| OpenBao 2.7.3 with two audit devices declared in the server configuration: `to-stdout`, and `to-file` (`/openbao/audit/audit.log`, read by E8) | `reference/gitops/bootstrap/values/openbao.yaml` | bootstrap |
| The piece's fixed OpenBao objects: policies `oa-req-oa-a`, `oa-req-oa-b`, `oa-approver`; mounts `oa-db/` (database, `username` not HMAC'd in the audit log) and `oa-k8s/` (kubernetes, `service_account_name` and `service_account_namespace` not HMAC'd) with its connection; auth mount `oa-userpass/` with five users, one entity and one alias each; the identity group `oa-approvers` | `reference/gitops/bootstrap/up.sh`, `reference/gitops/bootstrap/openbao/*.hcl`, `oa-users.json` | bootstrap, with the root token, before it is revoked |
| Kubernetes-auth role `operator-access-admin` (policy `oa-admin`), bound to service account `operator-access/operator-access-admin` | as above | bootstrap |
| CloudNativePG operator 1.30.2 | bootstrap | bootstrap; the piece stops if the version differs |
| Namespaces `tenant-oa-a`, `tenant-oa-b` (label `tenant.cad/id`, Pod Security `restricted`), `oa-data`, `oa-runner-a`, `oa-runner-b` | `manifests/namespaces.yaml` | piece |
| RBAC: baseline ClusterRole `oa-baseline` for group `oa-operators` (namespaces `get`, `list`); break-glass Role `oa-breakglass` in `oa-data` (`pods/exec` `create`) for user `oa-breakglass`; elevation Role `oa-l1` in each tenant namespace (Pods and `pods/log` `get`, `list`, bound to nobody); Role `oa-openbao-issuer` for OpenBao's service account in the two tenant namespaces (the reduced set of D3) | `manifests/rbac.yaml` | piece |
| ValidatingAdmissionPolicy `oa-openbao-issuer` and its binding: OpenBao's service account may create and delete only service accounts, tokens and RoleBindings named `oa-bao-*`, and bind only the Role `oa-l1` | `manifests/issuer-policy.yaml` | piece |
| CloudNativePG cluster `oa-pg`: one instance, `ghcr.io/cloudnative-pg/postgresql:17.12-standard-trixie`, `pgaudit.log = 'all, -misc'`, `pgaudit.log_relation = on`, `pgaudit.log_parameter = off`; databases `tenant_oa_a`, `tenant_oa_b` with `CONNECT` revoked from `PUBLIC` | `manifests/workloads.yaml`, `up.sh` | piece |
| RustFS 1.0.6, one Pod in `operator-access`, data on an `emptyDir` (E9 only; it stands in for Ceph RGW) | `manifests/workloads.yaml` | piece |
| OpenBao, set at run time through `operator-access-admin`: database connections `oa-a`, `oa-b` (one per tenant database, with the root credential rotated so that only OpenBao knows it), database roles `oa-a-l1`, `oa-b-l1` (120 s), `oa-a-obs` (180 s, E12), Kubernetes role `oa-a-l1` (10 minutes) | `up.sh`, `sql/creation.sql`, `sql/revocation.sql` | piece |

Every workload declares CPU and memory requests and limits, with one replica each. The piece requests 400 MiB, the two SQL Jobs that can run at once included. A Pod `Pending` for resources, or a container `OOMKilled`, stops the run as a setup error.

### Identities of the proof

OpenBao's own userpass method stands in for the identity provider until E11 (sign-in through Keycloak, after plan Task 13):

| User | Policies | In `oa-approvers` | Role in the proof |
|---|---|---|---|
| `oa-req-1` | `oa-req-oa-a`, `oa-approver` | yes | requester of tenant `oa-a`. As a member of the approvers it holds the right to authorise, so its own authorisation is refused because of `self_auth_allowed` and not for lack of a capability |
| `oa-req-2` | `oa-req-oa-b` | no | requester of tenant `oa-b` (the second requester of E8) |
| `oa-approver` | `oa-approver` | yes | the second person |
| `oa-outsider` | `oa-approver` | no | may call `sys/control-group/authorize`, but is not in the group |
| `oa-req-short` | `oa-req-oa-a`, token TTL 60 s, not renewable beyond it | no | observation E12 |

`check.sh` gives each user a new random password at every run, through `operator-access-admin`, and keeps it only in its own environment.

### What `oa-admin` can still reach (a convenience of the proof, not a pattern to copy)

The bootstrap creates every fixed object with its root token. The role `operator-access-admin` writes no ACL policy, attaches no policy to a user, entity or group, creates no alias, auth method or mount, and holds no `sudo`. The bootstrap's check B14 asserts each of those refusals with a real request, and the provisioner's refusal on every `oa-` object. What the role still reaches:

1. **It can sign in as any of the five `oa-` users.** It sets their passwords, so the holder of the role can request as `oa-req-1` and approve as `oa-approver`. **In the proof the two-person control does not hold against the holder of this role.** In an installation operators sign in through the directory (OA-D13), and nobody sets their passwords.
2. **It can run any SQL that the engine's database users can.** Whoever writes a database role or connection under `oa-db/` decides the statements that OpenBao runs. Those users are `oa_bao_a` and `oa_bao_b`, on the piece's own cluster `oa-pg` only. Each has `CREATEROLE`, `ADMIN` on its tenant's group role (without `INHERIT` or `SET`), `CONNECT` on its tenant database and `pg_signal_backend`. `pg_signal_backend` lets it end any non-superuser session on `oa-pg`, the other tenant's too. The preflight asserts that no `oa_` role exists on the shared cluster `data/shared`. The bootstrap's NetworkPolicy `openbao-clients` covers the other direction: the shared cluster admits no traffic from namespace `openbao`. A connection could still name any other PostgreSQL that OpenBao's Pod reaches, with credentials that the role holder supplies.
3. **It can define any Kubernetes role under `oa-k8s/`**, with any namespaces and Role or ClusterRole names. OpenBao can then create only what its own service account may: service accounts, tokens and RoleBindings in `tenant-oa-a` and `tenant-oa-b`, only with names that start with `oa-bao-` and RoleBindings to the Role `oa-l1` only (admission policy `manifests/issuer-policy.yaml`; RBAC alone would also let it bind its own Role). E7 asserts that a RoleBinding to `cluster-admin` is refused for that service account (`is attempting to grant RBAC permissions not currently held`). It cannot issue credentials itself: `oa-db/creds/*` and `oa-k8s/creds/*` are denied to it.
4. **`sys/audit-hash/to-file`.** It can compute the HMAC of any value under the key of the file audit device. With a copy of the audit file, that tells whether a guessed value appears in it. E8 needs it for names that the audit log hashes.
5. **Read** of the `oa-` policies, mounts, entities and group, and the rights of OpenBao's `default` policy.

The provisioner of the bootstrap has a reach of the same kind, observed while this was built and not exercised. Its policy writes any policy named `tenant-*` and any Kubernetes-auth role named `tenant-*`. Policy content is not limited by its name, so it can write a `tenant-` policy with every capability and bind it to its own service account. See `reference/gitops/bootstrap/README.md`.

## Assertions (`check.sh`)

Preflight (setup errors), then E1 to E10 and observation E12. These are the design's assertions under "Planned runnable piece". E11 is not built. To save wall-clock time, the order follows the clocks: E7's credential lives 10 minutes, E9's lock 3 minutes and E5's credential 2 minutes, and the other assertions run while they wait.

| Id | What |
|---|---|
| Preflight | profile with audit flags; operator at the pin; `oa-pg` healthy on the pinned image; RustFS and the workload Pods ready; memory; `CONNECT` revoked from `PUBLIC` on every database of `oa-pg`; group, engine and tenant roles; no `oa_` role on `data/shared`; Kubernetes Roles; OpenBao unsealed, the role of OA-D26 logs in, the `oa-` policies, group, connections and roles exist; the audit file is written |
| E1 | `kubectl auth can-i` as `oa-operator` (group `oa-operators`): refused `pods/exec`, `pods/log`, `pods/portforward`, `get secrets` in `tenant-oa-a`, `pods/exec` in `oa-data`. Controls: `get namespaces` allowed; `oa-breakglass` allowed `pods/exec` in `oa-data` |
| E2 | request held (wrapped, no data); unwrap before authorisation refused; the requester's own authorisation and the outsider's do not release it; the approver's does |
| E3 | a Job in `oa-runner-a`, with the credential issued for `oa-a`, reads `tenant_oa_a` |
| E4 | the same credential is refused on `tenant_oa_b` and `postgres` (client error and server log `42501`). Control: a credential issued for `oa-b` to `oa-req-2` opens `tenant_oa_b` from `oa-runner-b` |
| E5 | after the 120 s lease: a new login is refused, the role is gone from `pg_roles`; what happened to a session opened before the expiry is recorded |
| E6 | a pgaudit record with `database_name` `tenant_oa_a` and the generated `user_name`; the extension exists in both tenant databases. Control: the tenant's own role is logged under its name |
| E7 | reach of OpenBao's service account (no cluster-wide rights, `cluster-admin` binding refused, `oa-l1` binding allowed); the admission policy refuses it a token of `default` and any service account or RoleBinding outside `oa-bao-*`, and a binding of its own Role, with controls inside the prefix; a token issued for `tenant-oa-a` after one authorisation lists Pods there and is refused in `tenant-oa-b`; after the lease the service account and the RoleBinding are gone and the token is refused |
| E8 | from OpenBao's audit file alone (`e8_join.py`), for two accesses by two requesters and for E7: generated name → requester, requested path (tenant and level), time, approver. The run prints the class: joined in clear, joined only by hash lookups, or not joined (which fails) |
| E9 | RustFS bucket with object lock; an object locked 3 minutes in COMPLIANCE mode; delete of the version refused, with the governance bypass too; deleted after the date; bucket removed. The design's fallback (GOVERNANCE) runs only if COMPLIANCE with so near a date is refused |
| E10 | in the API server's audit log: (a) the break-glass `exec` in `oa-data` with user, impersonated user and namespace; (b) a Secret read at `Metadata` level, and its marker value nowhere in the log (in clear or base64); (c) E7's calls under `system:serviceaccount:tenant-oa-a:<name>`; (d) recorded: what `objectRef` a namespaced `list` carries |
| E12 | observation: a credential issued to a 60 s sign-in token, after the token expires; and a held, authorised request unwrapped with a new token of the same identity |

## Commands

Prerequisites: the Podman machine `cad` is the running machine (`task machine:status`), and the bootstrap is up (`task ref:gitops-bootstrap`). You also need `minikube`, `kubectl`, `jq`, `curl`, `openssl`, `python3` and the AWS CLI v2 (used against RustFS only, with `AWS_CONFIG_FILE` and `AWS_SHARED_CREDENTIALS_FILE` set to `/dev/null`).

```
task ref:operator-access    # up.sh, check.sh (about 15 minutes), down.sh
```

`down.sh` removes the piece's namespaces, the cluster-scoped RBAC, RustFS, and the connections and roles in OpenBao. It keeps what belongs to the bootstrap: namespace `operator-access` and its service account, OpenBao's `oa-` mounts, policies, users and group, and the audit file, which is shared with the control-plane proof and so is not deleted (the design wanted it deleted). The audit flags stay on the profile until `task testbed:down`.
