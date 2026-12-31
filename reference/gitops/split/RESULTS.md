# Results: the product's own Application, and the change-over

2026-12-26, machine `cad`, minikube profile `cad`, on one Mac. Local times. Each run on a profile made new for it (`task testbed:down`, `task controlplane:up`), nobody helped. The two commits differ only in the part `changeover` of `check.sh`.

| Task | Commit | Time | Result | Lowest free disk |
|---|---|---|---|---|
| `task ref:product-application` | `e73f3c7` | 16:03 to 16:33 | **Exit 0**, 1,807 s: `check.sh application: 6 cases passed` | 5,928 MiB |
| `task ref:product-changeover` | `2a4756f` | 17:26 to 17:53 | **Exit 0**, 1,570 s: `check.sh changeover: 2 cases passed` | 5,841 MiB |

## 2026-12-30: with lists of logins

Commit `4a62be9`, on one profile made new for both, local times, nobody helped.

| Task | Time | Result | Lowest free disk |
|---|---|---|---|
| `task ref:product-application` | 15:47 to 16:19 | **Exit 0**, 1,957 s, 6 cases | 4,504 MiB |
| `task ref:product-changeover` | 16:19 to 16:48 | **Exit 0**, 1,701 s, 3 cases | 4,006 MiB |

- **O6** has a tenant with a list: beside an unsigned release commit the suspension closed the owner's login and that of the next release.
- **X2**: the lists were turned on only under the fence of the end, and off by `back` before anything else.
- **X3, for the first time**: a list refused before the last act was taken after it, and its tenant can be closed. With that list `back` stopped, and nothing had changed.

## 2026-12-27: with OpenBao over TLS

`task ref:product-changeover`, commit `168b4e4`, on a profile made new for it, 10:37 to 11:04 local time: **exit 0**, 1,625 s, X1 and X2, nobody helped. Lowest free disk 5,675 MiB. The hub was shut for 157 s and 159 s over, 157 s back. The fence of the change-over had the address and the CA of OpenBao. **The older tenant chart without TLS under it is shown offline only** (W9). `task ref:product-application` was not run again.

## `application`

| Case | What was seen |
|---|---|
| S1 | With the fence off, five objects refused by RBAC for `product-deployer`; all five made by the controller's account, the control |
| S2 | `Replace` with `Force` over `data/shared` refused at the deletion. A hook over `provisioning/provisioner` refused. The product's own ConfigMap was replaced, the control |
| S3 | A chart that makes a Role only under a suspension: synced while active, refused under the suspension. The login was closed all the same; the suspension was not applied until the chart was put right |
| S4 | A project without an entry in `destinationServiceAccounts`: no sync. With it: synced |
| S6 | With impersonation off, refused by the fence. With it on, synced as `product-deployer` of the tenant |
| O6 | An unsigned release commit beside a suspension: the login closed, the suspension not applied for 180 s, applied after the seal |

**Beside a refused comparison Argo CD goes on to say `Synced` and `Healthy`** (O6). Whoever reads only these two fields takes the state for good; `tenant-manager` reads the error too.

**After a sync that was refused before it wrote anything**, the way back to the old release has nothing to do: `Synced` beside the failed operation.

## `changeover`

| Case | What was seen |
|---|---|
| X1 | Three tenants (standard, premium, suspended) changed over with the same Pods, restarts and rows. A foreign object with the old mark and a second Application without the marks stop it |
| X2 | Back and forward again with the same Pods; a suspension is applied in each layout; `back` is refused while a tenant is being opened |

The hub was shut for some 160 s with three small tenants: 157 s and 159 s over, 157 s back. **That supports no figure for a hub with many tenants.**

## Runs that failed before, all on mistakes of `check.sh`

| Commit | What was wrong |
|---|---|
| `73d99e4` | O6 expected `Synced` to go away under an unsigned commit |
| `6545e1b` | S2 had the hook and the replacement in one chart. The hook is refused first, so the replacement was never tried |
| `e73f3c7` | X1: the control started its sync without `FailOnSharedResource`. The fence refused it, not the option |
| `16e67f3` | Both cases passed. The end waited for a premium tenant whose volume nobody had removed; ended by hand, so it does not count |

## Not exercised live

- A hub with many tenants, or with the tenants in another cluster than Argo CD.
- An `apply` that stops halfway, and the time limit: only in `changeover.test.mjs`.
- The older tenant chart under the fence of the change-over: offline only (W9).
- "Days later": taking the product's kinds out of the project `tenants`.
