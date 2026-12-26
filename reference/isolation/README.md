# Isolation proof: two standard tenants in one cluster

Proves, on the local minikube profile `cad` (Calico), that two tenants
`tenant-a` and `tenant-b`, each in its own namespace with the standard-tier
guardrails, are isolated:

- traffic between the two namespaces is blocked both ways, while traffic
  inside each namespace and to cluster DNS still works;
- the ResourceQuota is enforced per namespace at admission, and one tenant at
  its quota does not stop the other;
- a Pod without CPU and memory limits is rejected by the Kyverno policy
  `require-limits`, and the LimitRange does not silently add limits;
- a privileged Pod is rejected by Pod Security `restricted`.

It does not prove runtime contention, scheduling, or any managed-platform or
Cilium behaviour. Results: `RESULTS.md`. Design: chapter
`01-multi-tenant/tenancy-models`.

## Files

| File | What |
|---|---|
| `namespaces.yaml` | `tenant-a`, `tenant-b` (labels `tenant.cad/id`, `tenant.cad/tier=standard`, PSA `restricted`); `isolation-control`, a test fixture only (PSA `privileged`, no quota, LimitRange or NetworkPolicy) |
| `networkpolicy.yaml` | per tenant: default-deny ingress and egress, allow same namespace, allow DNS egress to CoreDNS |
| `resourcequota.yaml` | per tenant: `requests.cpu` 500m, `requests.memory` 512Mi, `pods` 8; no `limits.*` |
| `limitrange.yaml` | per tenant: `defaultRequest` only (50m / 64Mi); no `default`, `max`, `min` |
| `kyverno/require-limits.yaml` | `ValidatingPolicy` (Deny) requiring CPU and memory limits on every container in namespaces labelled `tenant.cad/id` |
| `up.sh` | starts profile `cad` with Calico if it is not running, installs Kyverno chart 3.10.0 (app v1.20.0) with one admission-controller replica, applies the policy; restores the kube context |
| `check.sh` | preflight P1-P6, setup, waits W1/W2, assertions A0-A6 (with A0c and A2c, the egress control), teardown of the namespaces; `PASS`/`FAIL` per id, exits at the first failure |

## Prerequisites

- The dedicated Podman machine `cad` is the running machine
  (`task machine:status` exits 0).
- `minikube`, `kubectl`, `helm`, `jq` on the Mac; network access to pull the
  Kyverno chart and the images.

## Run

    task ref:isolation

It starts the cluster if needed (a few minutes the first time), leaves the
cluster and Kyverno running, and deletes the three test namespaces at the
end. Remove the cluster with `task testbed:down`.
