# Operator-access proof results

Only facts seen in this session are recorded here. Run of **2026-12-10**. The 2026-12-09 entry at the end records why the first build stopped.

## 2026-12-27: with OpenBao over TLS

`task ref:operator-access`, commit `cda7353`, 08:08 to 08:19 local time: **exit 0**, `All assertions passed (PREFLIGHT, E1-E10, E12 recorded) in 641 s.`. Lowest free disk 4,539 MiB. Every request of the scripts checked OpenBao's certificate and name.

## 2026-12-26: under enforced impersonation

`task ref:operator-access`, commit `a08799e`, 23:30 to 23:41 local time: **exit 0**, `All assertions passed (PREFLIGHT, E1-E10, E12 recorded) in 633 s.`. Lowest free disk 4,020 MiB. The hub has two Applications for each tenant now; no tenant was on it.

## Environment

- **Machine:** Podman machine `cad` (applehv, Rosetta, 6 CPUs, 16384 MiB). `task machine:status` printed `project machine "cad" is active` before each cluster command.
- **Profile:** minikube v1.39.0, profile `cad`, podman driver (rootless), containerd 2.3.4, Kubernetes v1.37.0, Calico, `--memory=6g --cpus=4`. It was recreated on 2026-12-10 (`task testbed:down`, OA-D28) through `reference/testbed/profile.sh`. The API server runs with `--audit-policy-file=/etc/ssl/certs/cad-audit-policy.yaml` and `--audit-log-path=-`. Policy sha256 `439ce56e65f2bb9bc20890a8f7952d9a2d4ca5143408bbb8cb577d52af5fba09`: `reference/testbed/audit-policy.yaml`, the chapter's RKE2 policy with no change.
- **How the audit policy got onto the node:** the profile was created without flags; `minikube -p cad cp` copied the file into the node at `/etc/ssl/certs/cad-audit-policy.yaml`; a second `minikube start -p cad` with the two `--extra-config` flags rewrote the API server's static Pod. **Nothing was written under `~/.minikube/files`.** The minikube tutorial's directory was not needed.
- **Shared, from the bootstrap** (`task ref:gitops-bootstrap`, exit 0 on 2026-12-10, see `reference/gitops/bootstrap/RESULTS.md`):
  - CloudNativePG operator `ghcr.io/cloudnative-pg/cloudnative-pg:1.30.2`.
  - OpenBao 2.7.3, standalone, `pebbledb` on an `emptyDir`, Shamir 1 of 1, root token revoked.
  - Audit devices `to-stdout/` and `to-file/` (`/openbao/audit/audit.log`), both declared in the server configuration. **None was enabled through the API**, so D1's rule on audit devices is exercised.
- **The piece's own:** CloudNativePG cluster `oa-pg`, `ghcr.io/cloudnative-pg/postgresql:17.12-standard-trixie`, `server_version` `17.12 (Debian 17.12-1.pgdg13+1)`, pgaudit extension 17.2. RustFS `rustfs/rustfs:1.0.6`. `registry.k8s.io/pause:3.10`.
- **Mac:** kubectl client v1.37.3, AWS CLI v2 (against RustFS only, with `AWS_CONFIG_FILE` and `AWS_SHARED_CREDENTIALS_FILE` set to `/dev/null`), Python 3, jq.
- **Kube context:** `minikube` before and after every run.

## Commands and outcome

1. `bash reference/operator-access/check.sh`, before `up.sh` existed (the failing test): `SETUP FAILURE: CloudNativePG cluster oa-data/oa-pg is not healthy: run reference/operator-access/up.sh`.
2. Development runs of `up.sh` and `check.sh`. Each stopped on a defect of the scripts, fixed before the next run, and none on an assertion of the design. The defects were: the audit-log files of the node listed through a glob that the unprivileged ssh user cannot expand; `zgrep -c` returning 1 on zero matches under `pipefail`; the E8 join not following the replayed request; `down.sh` not removing RustFS. The OpenBao policies first used `control_group = { ... }`. OpenBao accepted that syntax and held nothing, so the bootstrap's OpenBao was reset (see the bootstrap's `RESULTS.md`).
3. `bash reference/operator-access/down.sh` (clean state, exit 0), then **`task ref:operator-access`**: `up.sh`, `check.sh`, `down.sh`. Started 01:56:27 CET. The outcome and the full assertion output are below.

**Outcome: `ref:operator-access exit=0`**, finished 02:07:38 CET. `up.sh` took 26 s, and `check.sh` printed `All assertions passed (PREFLIGHT, E1-E10, E12 recorded) in 631 s.` `down.sh` printed `operator-access removed (the bootstrap's namespace operator-access and OpenBao objects are kept)`. Afterwards no `kubectl port-forward` process was left and the kube context was `minikube`. The lines `check.sh` printed for each assertion, as seen:

```
PASS PREFLIGHT: profile with audit flags, operator v1.30.2, oa-pg healthy, RustFS, OpenBao unsealed, roles and policies in place, memory fits
PASS E1: operator refused exec, log, port-forward, secrets in tenant-oa-a and exec in oa-data; allowed get namespaces; break-glass allowed exec in oa-data
PASS E2: held (a), unwrap refused before authorisation (b), requester's own (c) and outsider's (d) authorisations do not release it, approver's does (e)
PASS E3: the credential issued for oa-a reads tenant_oa_a
PASS E4: the oa-a credential is refused on tenant_oa_b and postgres (FATAL 42501, permission denied for database); an oa-b credential opens tenant_oa_b
PASS E6: pgaudit record with database tenant_oa_a and user v-oa-userp-oa-a-l1-ad6AGKBGmdCAM5hYBOFe-1796864220; extension in both tenant databases; the tenant's own role is logged under its own name
PASS E7 (issue): the token reads Pods in tenant-oa-a and is refused in tenant-oa-b; expiry is checked at the end
PASS E9 (refusals): mode COMPLIANCE, deletion of the locked version refused before 2026-12-10T01:00:26Z; the control runs after that date
PASS E10: break-glass exec recorded with user and namespace; Secret read at Metadata without its value; E7's calls under system:serviceaccount:tenant-oa-a:v-oa-userp-oa-a-l1-1796864243-xzibccwbjkgqdjg82v4nthqs
PASS E12 recorded
PASS E5: after the lease, a new login is refused (a) and the role is gone (b); the open session: Failed (c, recorded)
PASS E8: joined in clear; two requesters give two different names, each with oa-approver's authorisation
PASS E9: mode COMPLIANCE; refused before the date, deleted after it; bucket removed
PASS E12 recorded (observation, no expected outcome)
PASS E7: service account and RoleBinding deleted at lease end; the token is refused (HTTP 401), accepted before
```

## Per assertion: what was seen

| Id | Result | The observed fact |
|---|---|---|
| Preflight | pass | profile with both audit flags; operator 1.30.2 at the pin; `oa-pg` healthy on the standard image; no database of `oa-pg` grants `CONNECT` to `PUBLIC`; no `oa_` role on `data/shared`; mounts `oa-db/` with `audit_non_hmac_response_keys ["username"]` and `oa-k8s/` with `["service_account_name","service_account_namespace"]`; the audit file is written |
| E1 | pass | `oa-operator` (group `oa-operators`) refused `pods/exec`, `pods/log`, `pods/portforward`, `get secrets` in `tenant-oa-a` and `pods/exec` in `oa-data`; allowed `get namespaces`. `oa-breakglass` allowed `pods/exec` in `oa-data` |
| E2 | pass | (a) HTTP 200 with `wrap_info` (ttl 3600, `creation_path` `oa-db/creds/oa-a-l1`) and `data` null. (b) unwrap before authorisation: **HTTP 400 `wrapping token is not valid or does not exist`**. (c) the requester's own authorisation: **HTTP 500 `1 error occurred: * token owner cannot be approver`**. (d) authorisation by `oa-outsider` (holds the capability, not in the group): **HTTP 200 `{"approved":false}`**, and unwrap after it: HTTP 400, same text as (b). (e) after `oa-approver`'s authorisation the request shows `approved:true`, `request_entity` `oa-req-1`, `authorizations` `oa-userpass-oa-approver`, and unwrap returns the credential |
| E3 | pass | Job in `oa-runner-a` with the issued credential read `oa-a row` from `tenant_oa_a` |
| E4 | pass | the same credential: `FATAL: permission denied for database "tenant_oa_b"` / `DETAIL: User does not have CONNECT privilege.`, and the same for `postgres`. The server log has `sql_state_code` `42501` for both. Control: `oa-req-2`'s credential for `oa-b`, used from `oa-runner-b`, read `oa-b row` |
| E5 | pass | lease 120 s. (a) new login 129 s after the issue: `FATAL: password authentication failed for user "<generated>"`. (b) the role is no longer in `pg_roles` at 129 s. (c) the session opened 17 s after the issue was ended by the revocation statements: `FATAL: terminating connection due to administrator command`; 0 sessions of the role left |
| E6 | pass | pgaudit record `{"logger":"pgaudit","user_name":"<generated>","database_name":"tenant_oa_a","class":"READ","command":"SELECT","object_name":"public.records"}`; extension `pgaudit` in both tenant databases. Control: `oa_a_owner` logged under its own name. Also seen: 0 lines of the PostgreSQL log hold the issued password in clear (the connection uses `password_authentication` `scram-sha-256`); the engine's `CREATE ROLE`, `GRANT ROLE`, `ALTER ROLE` are logged as class `ROLE` under `oa_bao_a` |
| E7 | pass | the engine worked with the reduced permission set; lease and token lifetime 600 s; refused in `tenant-oa-b` (403); after the lease the service account and RoleBinding were gone at 601 s and the same call was answered **HTTP 401 `Unauthorized`** |
| E8 | pass | **joined in clear** (class 1 of the design), for all three names |
| E9 | pass | mode **COMPLIANCE** (the GOVERNANCE fallback was not needed). With a retain-until date 3 minutes ahead, deleting the version was refused: `AccessDenied ... Object is under COMPLIANCE retention and cannot be deleted until <date>`, with `--bypass-governance-retention` too. Deleted after the date; bucket deleted |
| E10 | pass | (a) `{"level":"Metadata","stage":"ResponseComplete","verb":"create","user":"minikube-user","impersonatedUser":"oa-breakglass","objectRef":{"resource":"pods","namespace":"oa-data","name":"oa-pg-1","subresource":"exec"},"code":101}`. (b) Secret read: `level` `Metadata`, no `requestObject` or `responseObject`; the marker value: 0 lines of the API server log in clear, 0 in base64. (c) `list` events under `system:serviceaccount:tenant-oa-a:<name>`: 200 in `tenant-oa-a`, 403 in `tenant-oa-b`. (d) see below |
| E12 | recorded | see below |
| E11 | not run | not built in this version (OA-D2) |

### E7 in detail

- OpenBao's service account works with the reduced set of `manifests/rbac.yaml`, Role `oa-openbao-issuer` in `tenant-oa-a` and `tenant-oa-b`. That set is: `serviceaccounts` `create`, `delete`; `serviceaccounts/token` `create`; `rolebindings` `create`, `delete`; `roles` `bind` with `resourceNames: ["oa-l1"]`. **No permission had to be added**: no `get`, no `escalate`, no ClusterRole.
- Reach of that service account: `can-i create serviceaccounts -n default` no; `escalate roles` no; `create clusterrolebindings` no; `bind clusterroles/cluster-admin` no. A RoleBinding to `cluster-admin` (server dry run) was refused: `user "system:serviceaccount:openbao:openbao" ... is attempting to grant RBAC permissions not currently held: {APIGroups:["*"], Resources:["*"], Verbs:["*"]} {NonResourceURLs:["*"], Verbs:["*"]}`. Control: a RoleBinding to Role `oa-l1` was allowed.
- Issued after one authorisation: service account `tenant-oa-a/v-oa-userp-oa-a-l1-1796864243-xzibccwbjkgqdjg82v4nthqs`, RoleBinding of the same name to `Role/oa-l1`. **OpenBao lease 600 s; token lifetime 600 s** (`iat` 00:57:23Z, `exp` 01:07:23Z).
- `GET /api/v1/namespaces/tenant-oa-a/pods`: HTTP 200 (`oa-workload`). `tenant-oa-b`: HTTP 403 `pods is forbidden: User "system:serviceaccount:tenant-oa-a:v-oa-userp-oa-a-l1-…" cannot list resource "pods" in API group "" in the namespace "tenant-oa-b"`.
- After the lease: the service account was gone **601 s** after the issue, with no RoleBinding of it left. The same `GET` with the same token: **HTTP 401 `Unauthorized`** (before: 200). The refusal comes from authentication of a token whose service account no longer exists, not from authorisation.

### E8 in detail: which fields carry the join

- **Where the generated name appears:** in the `response` record of the **mount path** (`oa-db/creds/oa-a-l1`, `oa-db/creds/oa-b-l1`, `oa-k8s/creds/oa-a-l1`), field `.response.data.username` or `.response.data.service_account_name`, **in clear**. When the requester unwraps after the approval, OpenBao replays the held request and logs it on its mount, so the mount's non-HMAC response keys apply. The successful unwrap was **not** logged as `sys/wrapping/unwrap`. Only the refused unwraps were, as requests on `sys/wrapping/unwrap` with error `wrapping token is not valid or does not exist`, and their `auth.display_name` was empty.
- **Requester:** `auth.display_name` (`oa-userpass-oa-req-1`), `auth.metadata.username`, `auth.entity_id` of the same record, in clear.
- **Tenant and level:** `request.path`, in clear (`oa-db/creds/oa-a-l1`: tenant `oa-a`, level L1).
- **Time:** `time` of the held response (the request) and of the replayed response (the issue).
- **Link to the approval:** the replayed request keeps the `request.id` of the held one (in clear). The held response carries `response.wrap_info.accessor` (HMAC'd). The approver's `sys/control-group/authorize` request carries the same value as `request.data.accessor` (HMAC'd). The two HMACs are equal, so no hash lookup is needed: the join is made from the records alone.
- **Approver:** `auth.display_name` of the authorize record with `response.data.approved` `true` (`oa-userpass-oa-approver`). The refused attempts are in the same chain: `oa-req-1` with error `token owner cannot be approver`, and `oa-outsider` with `approved:false`.
- **Control:** two requesters give two names. `oa-req-1` → `oa-db/creds/oa-a-l1`; `oa-req-2` → `oa-db/creds/oa-b-l1`; each approved by `oa-approver`.
- `sys/audit-hash/to-file` worked for the role `operator-access-admin`, but the join did not need it.

### E10 (d): a `list` inside one namespace

`{"resource":"pods","namespace":"tenant-oa-a","apiVersion":"v1"}`: **the event of a namespaced `list` carries `objectRef.namespace`.** The design took the findings literally ("Does not apply for List-type requests") and expected no `objectRef` for a list; on Kubernetes v1.37.0 the namespace is there, without a name. The refused list in `tenant-oa-b` carries `objectRef.namespace` `tenant-oa-b`.

Also seen in E10 (a): before the successful exec, the same `kubectl exec` produced events with verb `get` on `pods/exec`, answered **403** (4 of them in the final run). kubectl first tries the WebSocket upgrade (`get`). The break-glass Role grants `pods/exec` `create` only, so kubectl fell back to the `create` request, which was answered 101.

### E12: what a lease does when its sign-in token ends (no expected outcome)

- `oa-req-short` signed in with a token TTL of 60 s, not renewed. A credential of role `oa-a-obs` (lease 180 s) was requested, authorised by `oa-approver` and unwrapped with that token.
- After the token's TTL, `auth/token/lookup-self` with it: HTTP 403 `permission denied`. **68 s after its issue, the credential's role was no longer in `pg_roles`**, and a login with it failed: `FATAL: password authentication failed for user "v-oa-userp-oa-a-obs-…"`. The lease (180 s) ended with the sign-in token (60 s).
- A second request of the same identity, held and authorised before the token expired, then unwrapped with a new token of the same identity after the first had expired: **HTTP 403 `permission denied`**.
- This selects the first branch of D3: **a lease ends with the token that requested it**, and a held request does not survive the requester's token.

### Memory

| When | Node container (podman stats) | Requests of all pods | Requests of the piece | Machine `free -m` available |
|---|---|---|---|---|
| before `up.sh` | 2429 MiB used of 6442 MiB | 1754 MiB (other pods) | 400 MiB planned (incl. two Jobs) | |
| after `up.sh` (preflight) | `2.547GB / 6.442GB` | 2090 MiB | 336 MiB | 12407 of 15941 MiB |
| end of `check.sh` | `2.447GB / 6.442GB` | 2090 MiB | 336 MiB | 12561 of 15941 MiB |

The Kubernetes node reports capacity and allocatable `16324240Ki`, the machine's memory, not the 6 GiB limit of the profile. The preflight compares requests with the node container's limit from `podman stats`. No Pod was `Pending` for resources and no container was `OOMKilled`; `guard_pods` ran before every Job ended and at the end. The piece fits next to the bootstrap on the 6 GiB node. The control-plane proof's tenants were not running at the same time.

## Differences from the design and from the chapter's text

1. **OpenBao** is the bootstrap's (OA-D20, OA-D26), not an instance of the piece (design point 4). The piece's fixed objects (policies, mounts, userpass users, entities, aliases, group) are created by the bootstrap with the root token. The piece holds role `operator-access-admin`, whose reach is listed in `README.md`. **Its holder can sign in as every `oa-` user, the approver included, so in the proof the two-person control does not hold against the holder of that role.**
2. **The audit file is not deleted** by the clean-up (design E8, "deleted by the clean-up"): it belongs to the shared instance.
3. **Namespace `operator-access`** and its service account are the bootstrap's; `down.sh` removes the piece's other four namespaces, the runner namespaces and RustFS.
4. **Runner namespaces** `oa-runner-a`, `oa-runner-b` (OA-D19), each with an egress NetworkPolicy to DNS and `oa-data:5432` only. The design's point 1 put the client Jobs in `operator-access`.
5. **Lifetimes of the run:** database roles 120 s (E5, "about a minute") and 180 s (E12); Kubernetes 600 s. The chapter's 1 h and 8 h are not exercised.
6. **Identities:** OpenBao userpass stands in for the directory (E11 later). `oa-req-1` is also in `oa-approvers`, so (c) tests `self_auth_allowed` and not a missing capability.
7. **The policy file of E10** is the chapter's, unchanged. Whether a namespaced `list` carries `objectRef` (E10 (d)) is answered differently from the design (above).
8. **Database roles:** `creation_statements` as the chapter gives them, membership of group role `oa_<tenant>_l1`. `revocation_statements` (`sql/revocation.sql`): `pg_terminate_backend` of the role's sessions, `REVOKE` of the group role, `DROP ROLE IF EXISTS`. The engine's user per tenant (`oa_bao_a`, `oa_bao_b`) has `CREATEROLE`, `ADMIN` on the group role without `INHERIT` or `SET`, `CONNECT` on its tenant database, and `pg_signal_backend`, which reaches every non-superuser session of `oa-pg`. **`username_template` was not applied.** `up.sh` sent `{{ printf "%s-%s-%s" .RoleName (.DisplayName | truncate 20) (random 6) | truncate 63 }}` with the **role**, as the chapter's table places it. OpenBao answered 204 and stored no such field: a read of `oa-db/roles/oa-a-l1` lists `creation_statements`, `credential_type`, `db_name`, `default_ttl`, `max_ttl`, `renew_statements`, `revocation_statements` and `rollback_statements` only. The names generated follow the engine's default: `v-oa-userp-oa-a-l1-<20 random characters>-<unix time>`. The display name is cut to 8 characters (`oa-userp`), and the role name `oa-a-l1` is short enough to stay whole. The requester is not in the name; E8 joins it through the audit records. That the parameter belongs to the connection (`oa-db/config/<name>`) is the reading of the upstream API, **not exercised**.
9. **Control-group syntax:** OpenBao 2.7.3 accepted `control_group = { ... }` in a policy without error and then held nothing. The documented form `control_group { ... }` works. The chapter's table gives the stanza in words; a copied policy must use the block form. The run also sets `ttl = "1h"` on the control group. The `wrap_info.ttl` observed was 3600.

## Rerun of 2026-12-22 in `task e2e`

`task e2e` ran this piece: `All assertions passed (PREFLIGHT, E1-E10, E12 recorded) in 632 s.` New since the run above: the admission policy `oa-openbao-issuer`. As OpenBao, six attempts outside the prefix `oa-bao-` were refused by the policy (a token of `default`, a service account outside the prefix, the deletion of `default`, and RoleBindings of `oa-l1` to `default`, to a service account of another namespace and to a user). The controls passed: a RoleBinding and a token of `oa-bao-probe`, and an issued credential. The whole run, its environment and the earlier runs of that day are in `reference/RESULTS-phase-1.md`.

## Run of 2026-12-22 after `task e2e`: the policy also checks the Role

The policy that `task e2e` ran had a hole, found by a review of the commit and reproduced on the same cluster. OpenBao created a service account `oa-bao-evil`, bound its own Role `oa-openbao-issuer` to it (Kubernetes lets an identity bind permissions it holds), and that account took a token of `default`. The policy now refuses OpenBao a RoleBinding to any Role but `oa-l1`.

`task ref:operator-access`, commit `7f385b6`, 2026-12-25 14:30 to 14:42 local time: **exit 0**, `All assertions passed (PREFLIGHT, E1-E10, E12 recorded) in 629 s.` Again on commit `a2cc505`, 2026-12-26 01:48 to 02:00: **exit 0**, in 634 s. The bootstrap writes the policies of this piece through another function now, with the same text.

`task ref:operator-access` with the corrected policy: **exit 0**, `All assertions passed (PREFLIGHT, E1-E10, E12 recorded) in 631 s.` E7 shows seven refusals, the new one being the binding of `oa-openbao-issuer` to an `oa-bao-*` service account.

## Not exercised live

- Condition C1: an OpenBao-issued token accepted by AKS and by GKE. It cannot be tested locally.
- E11: sign-in through an identity provider (Keycloak, Entra ID, Google), group claims, removal from a group.
- The chapter's lifetimes (1 h by default, 8 h at most) and token renewal every 15 minutes.
- Who may start the Job of OA-D16 and where its output goes. The proof prints test rows to the Job's stdout.
- Ceph RGW object lock (RustFS stands in), the collection of logs into the evidence store, the notice to the tenant.
- OpenBao on its PostgreSQL storage backend; several clusters from one instance; OpenBao down or its audit device unable to write.
- RKE2, Rancher, AKS and GKE audit and hardening; node access; SQL Server; MongoDB; masking; every break-glass path other than the `pods/exec` of E1 and E10.
- The separation of the evidence custodian from the operators: one person holds every role in the proof.
- The `Stopped` branch of `reference/testbed/profile.sh`; `reference/testbed/smoke.sh` and `reference/isolation/up.sh` calling it (only the bootstrap created the profile in this session).

## 2026-12-09: build stopped before the first assertion

The first build stopped on 2026-12-09, after these read-only checks: `task machine:status` exit 0; OpenBao 2.7.3, initialised and unsealed; no audit flag on the API server. The bootstrap of plan Task 10 revoked OpenBao's root token and gave this piece no administrative path, and the restart that OA-D21 then allowed for the audit flags would have sealed the shared OpenBao for good. The user's decisions of 2026-12-10 (OA-D26, OA-D27, OA-D28) removed both obstacles, as recorded above.
