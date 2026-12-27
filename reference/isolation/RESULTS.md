# Isolation proof results

Observed with `task ref:isolation` (scripts: `up.sh`, then `check.sh`). Only
facts seen in a run are recorded here.

## Run of 2026-12-04 on machine `cad`

### Environment

- macOS arm64; Podman 6.1.4 (client and server), machine `cad` running
  (`task machine:status`: `project machine "cad" is active`, no Rosetta
  warning).
- minikube v1.39.0, profile `cad`, driver podman, containerd 2.3.4,
  Kubernetes v1.37.0 (server), kubectl client v1.37.3; node OS Debian 12,
  kernel 7.2.7-200.fc44.aarch64 (arm64).
- CNI Calico, node image `quay.io/calico/node:v3.32.2`.
- Kyverno Helm chart `kyverno-3.10.0`, app `v1.20.0`
  (`reg.kyverno.io/kyverno/kyverno:v1.20.0`), one admission-controller
  replica; background, cleanup and reports controllers at their chart
  defaults (one replica each). Kyverno v1.20.0 installed and enforced on
  Kubernetes v1.37.0.
- Probe images: `nginxinc/nginx-unprivileged:1.31-alpine` (`web`, port 8080),
  `curlimages/curl:8.23.0` (`client` and every other probe Pod), all run as
  UID 101.

### How the piece was built (runs of the same day)

1. `task ref:isolation` with only `check.sh`: P1 PASS, P2 FAIL
   (`context was not found for specified context: cad`; no cluster yet).
2. With `up.sh` added: the profile `cad` did not exist; `up.sh` started it
   with Calico and installed the Kyverno chart at 17:22:02 (`Release
   "kyverno" does not exist. Installing it now.`, all four Kyverno
   Deployments Available), then failed because `kyverno/require-limits.yaml`
   did not exist yet.
3. With the policy added: P1-P6 passed, setup failed because
   `namespaces.yaml` did not exist yet.
4. With namespaces, quota and LimitRange added and an empty
   `networkpolicy.yaml`: setup, W1 and A0 passed, then `kubectl apply` failed
   (`no objects passed to apply`).
5. With a NetworkPolicy that selects no Pod in place of `networkpolicy.yaml`:
   `FAIL W2: not enforced after 15 tries` (both ClusterIP probes exited 0).
   This shows W2 fails when no default-deny is in place.
6. With the real `networkpolicy.yaml`: every check passed.
7. Mutation check, `check.sh` alone, with `default: {cpu: 100m, memory: 64Mi}`
   temporarily added to both LimitRange items: P1-A2b passed, then
   `FAIL A3a: default is set: {"cpu":"100m","memory":"64Mi"}`. The file was
   restored afterwards.
8. 17:28:53 to 17:31:10, `task ref:isolation`, exit 0 (the run below).

The final run reused the cluster and Kyverno left by the earlier runs
(`profile cad is running; not restarted`; Helm release upgraded in place,
revision 6). `check.sh` deleted and recreated the three namespaces itself.
The builder did not do a full green run from a cluster that does not exist:
deleting the profile between runs (`task testbed:down`) was refused by the
session's permission check, so the cluster was left running. The controller
did it afterwards (see "Controller runs").

### Controller runs, after the build

9. 18:05:19 to 18:06:54, `task ref:isolation` on the cluster left by run 8
   (`profile cad is running; not restarted`): every check PASS, exit 0.
10. 18:07:31 to 18:08:51, cold start. `task testbed:down` deleted the profile
    `cad` first. `up.sh` started the cluster and installed Kyverno (`Release
    "kyverno" does not exist. Installing it now.`, revision 1, all four
    Deployments `condition met`), then `kubectl apply` of
    `kyverno/require-limits.yaml` failed: `Internal error occurred: failed
    calling webhook "validate-policy.kyverno.svc": ... dial tcp
    10.100.114.144:443: connect: connection refused`. Task exit non-zero;
    `check.sh` did not start. The Deployment was Available before its policy
    webhook accepted connections. `up.sh` was changed to retry that apply
    every 5 s, at most 24 times.
11. 18:09:18 to 18:12:28, cold start again after `task testbed:down`, with
    the changed `up.sh`: cluster created, Kyverno installed (revision 1),
    `require-limits applied after 1 tries`, P1-P6, SETUP, W1 (rejected after
    1 tries), A0, NETPOL, W2 (both exit 28 after 1 tries), A1-A6 and TEARDOWN
    all PASS, last line `All isolation checks passed (P1-P6, W1, W2, A0-A6).`,
    exit 0. The first apply succeeded, so the retry itself did not run.

### Final run, 17:28:53 to 17:31:10: every check PASS

| Id | Result | Observed |
|---|---|---|
| P1 | PASS | `project machine "cad" is active` |
| P2 | PASS | node `cad` Ready, v1.37.0 |
| P3 | PASS | `calico-node-44pc2` and `calico-kube-controllers-db57f7644-srz8j` Ready |
| P4 | PASS | `kyverno-admission-controller` Available |
| P5 | PASS | `require-limits` exists; `spec.autogen.validatingAdmissionPolicy.enabled` empty |
| P6 | PASS | `validatingadmissionpolicies`: none |
| Setup | PASS | `web` and `client` Ready in `tenant-a` and `tenant-b` |
| W1 | PASS | rejected after 1 try (message below) |
| A0 | PASS | before NetworkPolicy, all four curls exit 0, 1 try each |
| W2 | PASS | ClusterIP probes `tenant-a` -> `tenant-b` and `tenant-b` -> `tenant-a` both exit 28 after 1 try |
| A1 | PASS | `tenant-a` -> own `web` by name and ClusterIP: exit 0, 1 try each |
| A1b | PASS | `tenant-b` -> own `web` by name and ClusterIP: exit 0, 1 try each |
| A2 | PASS | `tenant-a` -> `web` in `tenant-b`: ClusterIP exit 28, name exit 28 (one try each) |
| A2b | PASS | `tenant-b` -> `web` in `tenant-a`: ClusterIP exit 28, name exit 28 (one try each) |
| A3a | PASS | one LimitRange `limitrange/tenant-defaults`; `type='Container'`, `defaultRequest` 50m / 64Mi; `default`, `max`, `min` empty; one item |
| A3 | PASS | `a3-no-limits` rejected, exit 1 (message below); not found afterwards |
| A3b | PASS | `a3b-with-limits` admitted, then deleted |
| A4 | PASS | `a4-over-cpu` rejected, exit 1 (message below) |
| A5 | PASS | `a5-fill-1`, `a5-fill-2` admitted; `a5-extra` rejected (message below); `a5-tenant-a` admitted; `tenant-b` quota used `{"pods":"4","requests.cpu":"500m","requests.memory":"128Mi"}` |
| A6a | PASS | `a6-privileged` admitted in `isolation-control`, then deleted |
| A6b | PASS | `a6b-compliant` admitted in `tenant-a` |
| A6 | PASS | `a6-privileged` rejected in `tenant-a`, exit 1 (message below) |
| Teardown | PASS | `tenant-a`, `tenant-b`, `isolation-control` deleted |

Last line of the run: `All isolation checks passed (P1-P6, W1, W2, A0-A6).`
Task exit code 0.

### Exact rejection messages (final run)

W1 and A3 (Kyverno `ValidatingPolicy`):

    Error from server: error when creating "STDIN": admission webhook "vpol.validate.kyverno.svc-fail" denied the request: Policy require-limits failed: require-limits: every container and init container must set resources.limits.cpu and resources.limits.memory

A4 (ResourceQuota):

    Error from server (Forbidden): error when creating "STDIN": pods "a4-over-cpu" is forbidden: exceeded quota: tenant-quota, requested: requests.cpu=600m, used: requests.cpu=100m, limited: requests.cpu=500m

A5, `a5-extra` (ResourceQuota):

    Error from server (Forbidden): error when creating "STDIN": pods "a5-extra" is forbidden: exceeded quota: tenant-quota, requested: requests.cpu=50m, used: requests.cpu=500m, limited: requests.cpu=500m

A6 (Pod Security Admission):

    Error from server (Forbidden): error when creating "STDIN": pods "a6-privileged" is forbidden: violates PodSecurity "restricted:latest": privileged (container "main" must not set securityContext.privileged=true), allowPrivilegeEscalation != false (container "main" must set securityContext.allowPrivilegeEscalation=false)

### Observations

- A4 reports `used: requests.cpu=100m` in `tenant-a`: at that moment the
  deleted `a3b-with-limits` was no longer counted. The budget of the design
  counts it anyway (150m), so the result does not depend on this.
- A6a: the API accepted a Pod with `privileged: true` and no
  `allowPrivilegeEscalation` in a namespace with Pod Security `privileged`.
  The combination `privileged: true` with `allowPrivilegeEscalation: false`
  was not tried.
- Kyverno enforced the policy on the first try of W1 in every run that
  reached W1, and Calico enforced the real NetworkPolicies on the first try
  of W2 in every run that applied them (build steps 6, 7 and 8). These are
  single observations, not timings.
- The kube current context was `minikube` before and after every run; the
  context `dol-lab-aks` and the minikube profile `minikube` were not touched.
- State left behind: minikube profile `cad` running, with Calico and Kyverno
  installed (the design keeps Kyverno installed between runs). The three test
  namespaces were deleted. Remove the cluster with `task testbed:down`.

## Runs of 2026-12-05 on machine `cad`: egress control A0c and A2c

`check.sh` gained two checks, after a review finding that no check failed if
egress was not denied. SETUP now also starts `web` and `client` in
`isolation-control`, the fixture namespace that never gets a NetworkPolicy.
A0c: before the policies, both tenants reach that `web` by name and by
ClusterIP. A2c, after A2b: the namespace holds no NetworkPolicy, its own
client reaches `web` (control), and both tenants fail with curl exit 28 by
ClusterIP and by name. The target has no ingress rule, so the refusal can only
come from the egress deny of the tenant's namespace. Same machine, minikube,
Kubernetes, Calico and Kyverno versions as on 2026-12-04.

12. 16:20:12 to 16:28:31, mutation run from a cluster that did not exist. In
    `networkpolicy.yaml`, for `tenant-a` only, `Egress` was removed from the
    `policyTypes` of `default-deny` and of `allow-same-namespace` (with its
    egress rule) and `allow-dns-egress` was deleted; `tenant-b` was left as it
    is. `up.sh` created the cluster and installed Kyverno (`require-limits
    applied after 1 tries`). P1-P6, SETUP, W1, A0, A0c, NETPOL, W2 (both exit
    28 after 1 tries), A1, A1b, A2 and A2b all PASS: the checks that existed
    before did not see the open egress. Then `control: isolation-control ->
    http://10.96.82.234:8080/: curl exit 0 after 1 tries` and `FAIL A2c:
    tenant-a -> http://10.96.82.234:8080/: curl exit 0, expected 28`. Task
    exit non-zero. The file was restored from a copy; `git diff` on it is
    empty.
13. 16:28:31 to 16:31:14, with the restored file, on the cluster left by run
    12 (`profile cad is running; not restarted`): every check PASS, among
    them `PASS A0c: all four curls exit 0` and `PASS A2c: control exit 0; all
    four tenant curls exit 28` (`networkpolicies in isolation-control:
    <none>`), last line `All isolation checks passed (P1-P6, W1, W2,
    A0-A6).`, exit 0. Enforcement was seen on the first try of W1 and W2.

The kube current context was `minikube` before and after both runs.

## Rerun of 2026-12-22 in `task e2e`

`task e2e` ran this piece first, on a profile it created: every check PASS. The whole run, its environment and the earlier runs of that day are in `reference/RESULTS-phase-1.md`.

## Rerun of 2026-12-26 at commit `a08799e`

`task ref:isolation` on a new profile, 21:58 to 22:03: exit 0 in 292 s,
`All isolation checks passed (P1-P6, W1, W2, A0-A6).` Lowest free disk of the
machine: 9,096 MiB.

## Not exercised live

- That the DNS egress allow is needed: no check and no run removed
  `allow-dns-egress` alone and tried name resolution.

- The retry in `up.sh` for a policy webhook that does not accept connections
  yet: added after run 10; in run 11 the first apply succeeded.
- Cilium and GKE Dataplane V2 semantics (`ipBlock`, AKS LocalDNS, GKE metadata
  egress). A Calico result does not prove them.
- AKS managed namespaces, Azure Policy and Deployment Safeguards, Azure Policy
  through Arc; GKE Autopilot behaviour, `gke-resource-quotas`, the private-node
  webhook firewall, network policy logging.
- Rancher Projects, project network isolation and PSA templates; Capsule,
  vCluster and SUSE Virtual Clusters.
- Node pools, dedicated clusters, pod sandboxes (gVisor, Kata).
- Runtime contention for node CPU, memory, disk or network; scheduling of the
  admitted Pods (admission only was asserted).
- Ingress rate limiting, API Priority and Fairness, per-tenant cost allocation
  and log routing, Kyverno `GeneratingPolicy`, the native
  ValidatingAdmissionPolicy exit.
