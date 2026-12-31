# Phase 1 results: `task e2e`

Run on **2026-12-22**, 15:54:54Z to 17:02:41Z, on the Podman machine `cad`. **`task e2e` exited 0 in 4067 s.** Only facts seen in this run, or in the two earlier runs of the same day listed at the end, are recorded here. The `RESULTS.md` of each piece holds its first runs and the detail of each assertion.

## Environment

- Podman machine `cad` (applehv, 6 CPUs, 16 GiB), with Rosetta.
- Minikube profile `cad`, deleted with `task testbed:down` just before and created by the run: Kubernetes v1.37.0, containerd 2.3.4, Calico, node limited to 6 GiB, API server with the audit flags.
- Argo CD v3.6.7 (chart 10.20.13), CloudNativePG 1.30.2 with PostgreSQL 17.12, OpenBao 2.7.3, External Secrets v2.15.0, Kyverno v1.20.0 (chart 3.10.0), Traefik v3.7.19, Gateway API CRDs v1.6.3 Standard.
- The databases of `ref:tenant-data` run outside the cluster: PostgreSQL 17, PgBouncer 1.26.1, MongoDB 8.3.17, SQL Server 2022 16.0.4315.2.

## Pieces, in the order of the run

| Piece | Result |
|---|---|
| `ref:isolation` | every check PASS (P1-P6, W1, W2, A0-A6) |
| `ref:tenant-data` | every check PASS (P1-P15, B1-B2, Q1-Q10, M1-M4) |
| `services:test:db` | 15 of 15 tests |
| `ref:gitops-bootstrap` | `All 14 bootstrap assertions passed.`; provisioning tests on the cluster 5 of 5 |
| `ref:control-plane` | `All 13 control-plane assertions passed.` in 1351 s |
| `ref:tenant-releases` | preflight and E1-E5 passed, E6 recorded, in 1206 s |
| `ref:operator-access` | `All assertions passed (PREFLIGHT, E1-E10, E12 recorded) in 632 s.` |
| `ref:identity`, with the ids `idr-acme` and `idr-globex` | `All 26 assertions passed in 74 s` |

## Measured

Single observations on one Mac, not targets.

- `202` to ready: standard tenants 57, 57 and 88 s; premium tenant 67 s; both re-created ids 46 s.
- Tier change of `acme`, data move inside one cluster: 89.6 s of refused writes for 26 MB; 225 s from `PUT` to ready.
- Peak memory of the Argo CD application controller: 688 MiB, against a limit of 1 GiB.
- Node container: at most 3.7 GB of 6.44 GB in the figures printed up to `ref:operator-access`, and 5.29 GB at the end of `ref:identity`. That is the least headroom of the run.

## Earlier runs of the same day, and what they changed

1. **With Argo CD v3.6.4 and a controller limit of 512 MiB**, the pieces started one by one. `ref:control-plane` exited 201: the application controller was OOMKilled. Kyverno was on the profile before Argo CD, which is the order of `task e2e`; the earlier runs of the control plane did not have it. The limit is now 1 GiB (`reference/gitops/bootstrap/values/argocd.yaml`).
2. **`task e2e` with Argo CD v3.6.4 and the new limit** exited 201 at its last piece, after every other piece had passed. The Kyverno policy `require-limits` refused the workloads of `reference/identity/tenants/tenant.yaml`, which had no CPU limit. They have one now, and `ref:identity` alone then passed its 26 assertions.
3. Argo CD was moved to v3.6.7, and the run recorded above was made from a new profile.

Both failures appear only when the pieces share one cluster in this order. Each piece had passed on its own.

## After the run

The admission policy `oa-openbao-issuer` was corrected after this run, because it did not check which Role OpenBao binds. `task ref:operator-access` alone was run again with the corrected policy and exited 0 (`reference/operator-access/RESULTS.md`). `task e2e` was not repeated.

On 2026-12-23 a security review of the branch found two ways by which a commit signed with `tenant-manager`'s key could reach the provisioner's identity. Both were closed, and `task ref:gitops-bootstrap` (15 assertions) and `task ref:control-plane` (13) were run again from a new profile and exited 0.

**The same evening every piece was run again** at commit `2849f21`, 21:48 to 23:05 local time, in the order of `task e2e` and on the profile already in use, each task started by a script. **All exited 0, in 4636 s**: `ref:isolation` (141 s), `ref:tenant-data` (34 s), `services:test:db` (24 s), `ref:gitops-bootstrap` (129 s, 15 assertions), `ref:control-plane` (1830 s, 13), `ref:tenant-releases` (1281 s), `ref:operator-access` (687 s) and `ref:identity` (510 s, 26). It was not a run of the task `e2e` itself, which by then also held `ref:gitops-promotion`, nor from a new profile. Other work ran on the Mac at the same time, so its times are not compared with those above.

The refusal of a `platform` key in a tenant file is still proven without a cluster only.

## Not exercised live

- Any managed or production platform: AKS, GKE, RKE2, managed databases, a customer's identity provider.
- `ref:identity` with its default ids `acme` and `globex`: `ref:control-plane` leaves those namespaces on the profile.
- Sign-in to OpenBao through an identity provider (E11), which is not built.
- The pieces under load, or in any other order.
- What each piece leaves out is listed in its own `RESULTS.md`.
