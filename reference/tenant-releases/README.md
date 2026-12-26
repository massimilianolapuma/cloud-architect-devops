# tenant-releases: release rings per tenant with Argo CD

The local proof of `01-multi-tenant/tenant-releases` (ADR 0009, decision TR-D7). On one cluster it shows four claims the design depends on that the research left unverified. It also records one observation:

| | What | Requirement | Kind |
|---|---|---|---|
| E1 | A version per tenant, set by one commit per wave: one tenant moves, the others stay | T1 | assertion with control |
| E2 | A failed migration (a `PreSync` Job) stops only its own tenant | T4 | assertion with two controls |
| E3 | A `deny` sync window holds a premium tenant, and no other tenant | T5 | assertion with two controls |
| E4 | A hold, then a catch-up one release at a time; a direct jump runs only the last migration | T6 | assertion with control |
| E5 | One `on-deployed` event per deployment, none for the failed one | T9 | assertion with controls |
| E6 | What `RollingSync` does when a tenant of a step fails | RG2 | observation (plus one assertion, from finding onprem F10, that RollingSync disables automated sync) |

The script makes the commits itself, standing in for the promotion step. The promotion tool, the waits, the Monday slot, the 14-day floor, the gate, the skipped-window limits, approval, patch builds, real migrations on a database and dedicated clusters are **not** exercised by this proof.

## What it adds, and what it shares

- **Shares the Argo CD of the bootstrap** (`reference/gitops/bootstrap/`, plan Task 10), at the version pinned there, with its ApplicationSet and notifications controllers. The piece never installs Argo CD. If Argo CD is missing or not at its pin, the run stops as a setup error that names `task ref:gitops-bootstrap`.
- **Its own objects only**:
  - Namespaces `tenant-tr-int` (ring `internal`), `tenant-tr-early` (`early`), `tenant-tr-std-a` and `tenant-tr-std-b` (`standard`), and `tenant-tr-prem` (`premium`, standing in for a dedicated cluster). Each is labelled `tenant.cad/id`, `tenant.cad/tier` and `tenant.cad/ring`, with Pod Security `restricted`.
  - Namespace `tenant-releases`, which holds the Git server (the bootstrap's image with this piece's own configuration and its repository `releases.git`) and the webhook receiver (busybox `httpd` with a CGI script that logs each POST).
  - AppProject `tenant-releases`. Its only destinations are the five namespaces, and it holds the piece's sync windows only.
  - ApplicationSet `tenant-releases`, with a git files generator on `tenants/*.yaml`. The Application spec takes only the id. The chart reads `tenants/<id>.yaml` and `releases/<id>.yaml` as values files. The Application also carries the ring as a label, because the RollingSync steps of E6 select by label.
- **The release repository** (seeded from `repo/`). It holds `chart/`, `tenants/<id>.yaml` (id, tier, ring) and `releases/<id>.yaml` (release, `migration.fail`).
  - A tenant is one Deployment with one replica. Its release is a Pod label and an environment value.
  - Each sync runs a `PreSync` Job `migrate-<release>`. The Job prints the release and exits 1 when the release file asks it to fail.
  - Every container declares CPU and memory requests and limits.
  - One image: busybox 1.38.0, arm64, pinned by digest (`versions.sh`).
- **Two shared Argo CD settings, changed and then restored**:
  - In `argocd-notifications-cm`: the webhook service `tr-receiver`, the template `tr-deployed` and the trigger `tr-on-deployed`. The trigger is the catalog trigger `on-deployed` of v3.6.4, copied as it is. Only the piece's Applications subscribe to it.
  - For E6 only: `applicationsetcontroller.enable.progressive.syncs` in `argocd-cmd-params-cm`, which restarts the ApplicationSet controller.

  The original value is saved before the change, in the ConfigMap `tr-saved-settings` of the namespace `tenant-releases`. The exit trap of `check.sh` and `down.sh` both restore it.
- **Memory.** The piece requests 104 MiB at most (`lib.sh`, `TR_REQUESTS_MIB`). The run stops as a setup error in three cases: the requests do not fit the node's limit; a Pod is `Pending` for resources; a container is `OOMKilled`.

Signed commits and source integrity are not used on this repository. They belong to ADR 0006, and the control-plane proof tests them.

## Prerequisites

- Podman machine `cad` running (`task machine:status` exits 0). Never start, stop or switch machines for this proof.
- The bootstrap is up on minikube profile `cad`: `task ref:gitops-bootstrap`. It provides Argo CD with its notifications controller, and the Git server image.
- `kubectl`, `helm`, `minikube`, `podman`, `git`, `jq`, `yq` on the Mac.

## Run

```bash
task ref:tenant-releases
```

The task runs, in order:

1. `task machine:status`
2. `down.sh`, to start from a clean state
3. `up.sh`
4. `check.sh`
5. `down.sh`

It takes about 15 to 25 minutes, because each commit reaches the cluster by polling (the bootstrap sets reconciliation to 30 s). Every `kubectl`, `helm` and `minikube` call names context or profile `cad`. The scripts restore the kube context they found.

| Script | What it does |
|---|---|
| `up.sh` | Idempotent. Stops as a setup error unless Argo CD is at its pin with both controllers. Creates the namespaces, the Git server and the receiver, seeds the repository with `r1` for every tenant, then merges the notification entries and applies the AppProject and ApplicationSet. Waits until the five Applications are Synced and Healthy on `r1`. |
| `check.sh` | Preflight, then E1 to E6. Prints `PASS:` for each assertion. Exits 1 on `FAIL:` (an assertion) or `SETUP FAILURE:` (the set-up). |
| `down.sh` | Restores the shared settings and removes everything above. Does not uninstall Argo CD. Reports what it could not remove. |

Results: `RESULTS.md`.
