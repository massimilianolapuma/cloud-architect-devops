---
doc_type: adr
title: Tenancy model and compute isolation, with a namespace pool for shared tenants and a dedicated cluster per premium tenant
status: proposed
date: 2026-11-18
deciders: Massimiliano La Puma
---

# ADR 0004: Tenancy model and compute isolation, with a namespace pool for shared tenants and a dedicated cluster per premium tenant

## Context and Problem Statement

The platform serves three classes of tenant: a standard tier shared by many customers, a premium tier sold with dedicated resources, and internal units of the same group. It runs on Kubernetes on AKS, GKE and RKE2 with Rancher, for customers in finance and insurance, infrastructure and public administration, and healthcare, and every guardrail must be provable on a local cluster. Kubernetes offers several isolation units, from a namespace to a dedicated cluster, each with a different cost, operational load and strength of isolation. The question is which unit each tenant class gets, and which controls every shared unit must carry against cross-tenant access and noisy neighbours.

## Decision Drivers

The weights are the author's proposal and sum to 100; they await the decider's confirmation. Each criterion has one scoring rule applied to every option. The chapter `website/docs/01-multi-tenant/tenancy-models.mdx` will show the rules, the scores and the arithmetic.

- Isolation strong enough for premium and regulated tenants (30): Azure ties a dedicated cluster to untrusted tenants and strict regulatory boundaries, Kubernetes reserves it for "more extreme cases", and Google ranks it highest in isolation and in cost.
- Cost and density (20): scored by what each premium tenant adds on top of the namespace pool, on the ladder namespace, node, cluster, where cost increases at each step.
- Operational load (15): every extra cluster or extra runtime is upgraded, patched and monitored on its own.
- Portability of the isolation units across AKS, GKE and RKE2 with supported, open components (15): the guidelines aim at moving a workload to another provider with minimal effort. The admission engine is the same in every option, so its support gaps are stated in the consequences rather than scored.
- Local provability on minikube with Calico (10): every guardrail is proved on the local test bed before any cloud spend.
- Tier mobility (10): a tenant must be able to move between classes on all three platforms.

## Considered Options

- Pool everywhere: a namespace per tenant on shared clusters, premium tenants on dedicated node pools of the same cluster
- Bridge: a namespace per tenant on shared clusters for the standard tier and internal units, a dedicated cluster per premium tenant
- Bridge with virtual clusters: a namespace per tenant for the standard tier and internal units, a vCluster per premium tenant on a shared host cluster
- Silo everywhere: a dedicated cluster for every tenant
- Bridge with sandboxed premium: a namespace per tenant for every class, premium Pods in a pod sandbox (Kata on AKS, GKE Sandbox) on the shared cluster

## Decision Outcome

Chosen option: "Bridge: a namespace per tenant on shared clusters for the standard tier and internal units, a dedicated cluster per premium tenant", because it is the only option that gives premium and regulated tenants the hard isolation of a separate control plane without charging every tenant for it, while every guardrail inside a shared namespace stays upstream Kubernetes that runs the same on AKS, GKE and RKE2 and can be proved locally.

With the proposed weights the totals are 390 for this option, 355 for pool everywhere, 350 for virtual clusters, 325 for sandboxed premium and 320 for silo everywhere. Moving weight one criterion at a time, pool everywhere overtakes it if isolation weighs 21 or less with the difference given to cost or operational load, or 22 or less with the difference given to tier mobility (23 is a tie); virtual clusters overtake it if portability weighs 4 or less with the difference given to cost (5 is a tie). Moves that combine both reach a tie sooner: isolation 25, cost 30 and portability 10 tie this option with virtual clusters at 370.

Within this option:

- **Standard tier**: one namespace per tenant, `tenant-<id>`, labelled `tenant.cad/id=<id>`, with no tenant access to the Kubernetes API and no tenant workload in the `default` namespace. Namespace names are unique across the fleet, so a tenant can move to a dedicated cluster under the same name.
- **Internal units**: namespaces on a shared cluster with namespace-scoped RBAC bound to groups. The proposal is a shared cluster separate from the customer pool; the decider confirms it.
- **Premium tier**: one dedicated cluster per tenant, built from the same templates and managed as a fleet (Azure Kubernetes Fleet Manager, GKE fleets, Rancher with Fleet); inside it, the same namespace guardrails.
- **Guardrails in every tenant namespace**:
  - Standard `networking.k8s.io/v1` NetworkPolicy: default-deny ingress and egress, allow within the namespace and to cluster DNS, namespaces selected by `kubernetes.io/metadata.name`, no `ipBlock` for pod traffic. Engine-specific policy APIs (Cilium, Calico `projectcalico.org/v3`) are not used, because they tie the policy to one data plane and AKS-managed Calico accepts only the standard API. Tenants get no write access to NetworkPolicy.
  - ResourceQuota on requests, object counts and storage, without `limits.*` entries.
  - LimitRange with `defaultRequest` only: no `default`, no `max` and no `min`, so that no limit is injected before the admission policy sees the Pod. Generators of the baseline (the Kyverno library `add-ns-quota` policy, Rancher project container default limits) must not add `default` limits either.
  - Pod Security Admission `restricted`.
  - A Kyverno `ValidatingPolicy` named `require-limits` (`policies.kyverno.io/v1`, `Deny`) that rejects a Pod whose containers or init containers lack a CPU or a memory limit. Kyverno 1.20 no longer enforces the legacy `ClusterPolicy`, so it is not used.
- **Admission engine**: Kyverno, because one engine covers all three platforms without a cloud connection and can also generate a per-namespace default that the NetworkPolicy API cannot express. GKE Policy Controller is deprecated since 2026-11-12. Azure Policy covers AKS and, through Azure Arc, RKE2, but every on-prem cluster then needs an Arc connection and an Azure subscription, the validated RKE2 versions stop at v1.33, enforcement is fail-open, and it cannot be proved locally without a cloud account. A `ValidatingPolicy` can autogenerate a native ValidatingAdmissionPolicy, which keeps an exit to the built-in engine open.
- **Managed flavours**: shared tenant clusters run the AKS Standard cluster mode (not Automatic) on the AKS Standard pricing tier (not Free), and GKE Standard, because AKS Automatic's Deployment Safeguards and GKE Autopilot fill in missing limits themselves, and then the limits rule no longer rejects anything; the AKS Standard pricing tier scales the shared API server with load, while the Free tier has an in-flight request limit and is not advised for production.
- **Noisy neighbours beyond CPU and memory**: API Priority and Fairness on shared API servers; node pools where network or node-level contention matters; per-tenant rate limiting at the edge, implemented per platform and keyed on the tenant identity; no GPU sharing between untrusted tenants.
- **Regulated tenants**: a tenant whose regulator or contract requires it gets a dedicated cluster, whatever tier it buys.

### Consequences

- Good, because premium and regulated tenants get a separate API server, which isolates security, networking and resource consumption.
- Good, because the standard tier keeps the density of namespaces, and the cost of dedication falls on the tier that pays for it.
- Good, because the namespace guardrails are upstream objects, identical on AKS, GKE and RKE2, and `task ref:isolation` is planned to prove them on the local test bed.
- Good, because the namespace is the unit every platform can bill and filter logs by, and a dedicated cluster gives the easiest cost allocation for premium tenants.
- Bad, because every premium tenant adds a cluster to upgrade and patch; fleet tooling reduces the work but differs per platform.
- Bad, because moving a tenant from the standard to the premium tier is a migration between clusters, not a relabelling; the control-plane proof measures its downtime.
- Bad, because Kyverno is self-installed software: AKS excludes it from SLAs and support, Microsoft finds Azure Policy's central compliance reporting easier, Google's Policy Controller migration guide does not name it and it is not on the Autopilot partner list, private GKE clusters need an extra firewall rule for its webhook, its webhook must be monitored because an unhealthy webhook can block API requests, and its behaviour on GKE Autopilot and next to the Azure Policy add-on is UNVERIFIED.
- Bad, because the LimitRange gives no default limits: every team must declare limits in its manifests, and a missing limit is a rejected deployment, not a silent default.
- Bad, because AKS Automatic and GKE Autopilot, which Microsoft and Google promote, are a deviation for shared tenant clusters.
- Bad, because the local proof runs on Calico; Cilium on AKS and GKE Dataplane V2 treat `ipBlock` differently and need extra egress allows (AKS LocalDNS, GKE metadata server), which the proof does not exercise.
- Bad, because the NetworkPolicy API cannot log denied connections; network-decision audit is a per-platform addition (on GKE only with Dataplane V2).
- Neutral, because Google's enterprise guide recommends starting shared GKE clusters with GKE Sandbox; this decision keeps the sandbox per workload and as a deviation, and leaves its use in the GKE shared tier to the decider.

### Confirmation

- `task ref:isolation`, run on the machine `cad`, passes every check of `reference/isolation/check.sh`, in order, after its preflight and two bounded waits (Kyverno enforcing, NetworkPolicies enforced):
  - A0: before the network policies, each tenant reaches the other tenant's Service by name and by ClusterIP;
  - A1 and A1b: after them, each tenant reaches its own Service by name and by ClusterIP;
  - A2 and A2b: `tenant-a` to `tenant-b` and `tenant-b` to `tenant-a` fail with curl exit 28 exactly, by ClusterIP and by name;
  - A3a: the stored LimitRange exists, carries the expected `defaultRequest`, and carries no `default`, `max` or `min`;
  - A3: a Pod without limits is rejected with `require-limits:` in the message;
  - A3b: the same Pod with limits is admitted;
  - A4: the same Pod with a CPU request above the quota is rejected with `exceeded quota` and `requests.cpu`;
  - A5: with `tenant-b` at its CPU quota (a further Pod rejected with `exceeded quota` and `requests.cpu`), the same Pod is admitted in `tenant-a`;
  - A6a and A6b: the privileged Pod spec is accepted by the API in a fixture namespace without Pod Security restrictions, and its compliant twin is admitted in `tenant-a`;
  - A6: the privileged Pod is rejected in `tenant-a` by Pod Security.
- The result is recorded in `reference/isolation/RESULTS.md`, with versions, the tries each wait needed and the observed rejection messages.
- Review of every new tenant namespace, shared or dedicated: it carries the labels, the four guardrail objects, a LimitRange without `default` or `max`, and the Pod Security label.

## Pros and Cons of the Options

### Pool everywhere

- Good, because namespaces have a negligible resource cost and a premium tenant adds only a node pool, not a control plane.
- Good, because moving a tenant to a dedicated node pool is a change of tolerations and selectors in the same cluster.
- Bad, because namespace isolation is rated "Low to Medium" and node pools are "not complete tenant isolation": the API server, CRDs, webhooks and kubelet stay shared, which falls short for regulated tenants.
- Bad, because a change to the shared cluster affects the entire customer base.

### Bridge: a namespace per tenant on shared clusters for the standard tier and internal units, a dedicated cluster per premium tenant

- Good, because it puts each class at the isolation its contract and data require, as the bridge model intends.
- Good, because both units exist on AKS, GKE and RKE2 with upstream objects only.
- Bad, because each premium tenant adds nodes and a control plane, premium clusters are updated independently, and moving a tenant between tiers is a migration.

### Bridge with virtual clusters: a namespace per tenant for the standard tier and internal units, a vCluster per premium tenant on a shared host cluster

- Good, because a virtual control plane removes control-plane noisy neighbours and CRD and webhook conflicts at the cost of one Pod per premium tenant, and vCluster OSS needs no licence.
- Bad, because on shared nodes a virtual cluster is not a security boundary for untrusted tenants, and a dedicated node pool scopes placement, not isolation; the fully isolated private-node variant needs a licence.
- Bad, because no Microsoft or Google product documentation covers it, and on Rancher the integrated product (SUSE Virtual Clusters) is part of Rancher Prime.

### Silo everywhere

- Good, because every tenant gets the strongest isolation and the easiest cost allocation.
- Bad, because cost grows with the number of tenants ("100 tenants probably require 100 times that cost") and the fleet sprawls.
- Bad, because internal units and small standard tenants pay for isolation they do not need.

### Bridge with sandboxed premium: a namespace per tenant for every class, premium Pods in a pod sandbox (Kata on AKS, GKE Sandbox) on the shared cluster

- Good, because Microsoft names pod sandboxing as an alternative to dedicated clusters or node pools for a premium tier and positions it for PCI DSS, ISO 27001 and HIPAA, and Google's enterprise guide recommends starting shared GKE clusters with GKE Sandbox.
- Good, because premium tenants share the sandbox nodes, with no node pool or control plane per tenant.
- Bad, because the API server, CRDs and webhooks stay shared, and sandboxed Pods lose seccomp, AppArmor and host-kernel observability (GKE), and are not assessed by Defender for Containers (Kata on AKS).
- Bad, because the runtimes and their limits differ per platform, and no sandbox runtime on RKE2 was found in the research, so on RKE2 a premium tenant cannot use this unit at all.

## More Information

- Chapter: `website/docs/01-multi-tenant/tenancy-models.mdx` (written after the design is approved).
- Runnable proof: `reference/isolation/`, task `ref:isolation`.
- Related: [ADR 0001](/adr/0001-docs-as-code-with-docusaurus.md) for the document contract; the ADRs of `01-multi-tenant/agnostic-vs-native`, `01-multi-tenant/tenant-data` and `01-multi-tenant/control-plane` (namespace creation through GitOps, tier changes and their measured downtime) are written in the same phase.
- Revisit the decision when:
  - a standard-tier tenant's regulator or contract forbids a shared control plane (dedicated cluster for that tenant);
  - a regulator accepts a shared control plane but asks for kernel isolation (pod sandbox on AKS or GKE; not on RKE2 until a runtime there is researched and proved);
  - tenants run untrusted code (add a pod sandbox on AKS or GKE, or a dedicated cluster; on RKE2 a dedicated cluster, because node isolation and virtual clusters on shared nodes are not a security boundary for untrusted code);
  - internal units on Rancher need self-service namespaces or a quota shared across their namespaces (Capsule Tenants with Rancher Projects);
  - a trusted tenant needs its own CRDs or webhooks without a full cluster (vCluster OSS on shared nodes, never for untrusted tenants);
  - on-prem hardware cannot host a cluster per premium tenant (vCluster private nodes or dedicated node pools, a commercial decision);
  - a contract demands no shared physical host (Azure Dedicated Host, which still shares network and storage infrastructure, or GKE sole-tenant nodes);
  - central compliance reporting through Azure Policy is mandated on AKS, and possibly through Arc on RKE2, or Kyverno cannot run on GKE Autopilot (native ValidatingAdmissionPolicy generated from the same policy);
  - AKS Automatic or GKE Autopilot is chosen for a shared tenant cluster (the platform's defaulting replaces the limits rejection, and quotas are sized for the platform defaults).
