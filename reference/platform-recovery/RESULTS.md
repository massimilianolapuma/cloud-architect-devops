# Results: the comparison after a disaster (trial T2 of the platform recovery)

`t2.sh` on the minikube profile `cad`, Podman machine `cad`, on 2026-12-24. Local times. Only what was seen in these runs is recorded.

## The run that passed

Commit `65293e7`, nothing uncommitted, a profile made new for the trial.

| Step | Ended | Result |
|---|---|---|
| `task services:test:db` | 12:51 | exit 0: 49 tests of the registry and 5 of the step `end-sessions` |
| `task testbed:down`, `task controlplane:up` | 12:55 | exit 0 |
| `t2.sh` | 13:34 | **exit 0**, 12 assertions passed, 2389 s |
| `task testbed:down`, `task controlplane:up` | 13:38 | exit 0 |
| `reference/control-plane/check.sh` on the same commit | 14:15 | **exit 0**, `All 16 control-plane assertions passed.`, 2252 s |

Eleven tenants with a product, two people who sign, and a watcher that tried the login, the Pods and the namespace of the closed and purged tenants every two seconds: 846 looks, none of which failed to read the cluster. No closed tenant opened and no purged one returned.

| Case | What was seen (single observations) |
|---|---|
| R1, the hub lost, the registry older than Git | The suspension, the purges, the onboarding, the used id and the urgent closing were kept. The live tenant was not restarted |
| R1, signatures | The list signed before an urgent closing was refused, and so was the old list after a kill between the rows and the files. The second run gave the same verdicts, held purges, dates and old keys |
| R1, a late push of the old service | Not written over: the run stopped, and the next comparison closed what the push had opened |
| R2, Git lost, the hub alive | With the sync off nothing was applied for 120 s, also not by the service. The older host opened nobody |
| R3, a suspension that only the cluster knew | Closed, and never opened |
| R4, a Git generator that fails | 9 Applications after 180 s without the Git host: none was deleted |
| J1, J2 | A confirmed purge ended `deleted`, both when its database was gone before the disaster and when Argo CD had nothing to sync |
| J3, J4, J5 | An empty database did not pass for the data. A tenant without its data did not open, by resume or by name. A missing `Database` object counted as gone until it was back |

Highest memory of the Argo CD application controller: 1123 MiB, with a limit of 2 GiB.

## The runs before it

| Run | Commit | Result |
|---|---|---|
| 1 | `313a430` | Stopped after 273 s, exit 1. The Argo CD application controller was OOMKilled at its limit of 1 GiB while the tenants synced for the first time. The limit is now 2 GiB |
| 2 | `e5f8685` | Stopped after 1635 s, exit 1, 5 assertions passed. The script waited for an operation of Argo CD that never comes: over living objects that are as Git says, a new Application is `Synced` with no operation |
| 3 | `ea76902` | Stopped before the trial: 3 database tests failed, because the schema was applied, with its locks, at every start |

**What run 2 showed about the service.** The first sync after a recovery made a new, empty database for a tenant whose purge had already dropped it, and a purge confirmed for such a tenant would never have started. The service now marks the data as gone (`reference/control-plane/README.md`, "Data gone") and takes an Application without an operation as settled. J1 to J5 are the cases for it.

## Not exercised

- A lost cluster, whose tenants are all marked as without their data, and the restore itself.
- A premium tenant.
- OpenBao brought back to a moment: the old keys were seen on the list, not in OpenBao.
- A second cluster, a real Git host, and a sync stopped halfway.
- The old hub as a second one: it was the same service, stopped, and its late push was made with its key and its credential.
- The control of J1, with the chart and the observer from before the fixes.
