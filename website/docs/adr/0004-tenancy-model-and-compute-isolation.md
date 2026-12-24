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

The weights sum to 100; they are the design's choice, not a research finding. Each criterion has one scoring rule applied to every option. [The chapter](/01-multi-tenant/tenancy-models.mdx) shows the rules, the scores and the arithmetic.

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

Chosen option: "Bridge: a namespace per tenant on shared clusters for the standard tier and internal units, a dedicated cluster per premium tenant", because it is the only option that gives premium and regulated tenants the hard isolation of a separate control plane without charging every tenant for it, while every guardrail object inside a shared namespace is an upstream Kubernetes API that AKS, GKE and RKE2 all document, so that one base set of manifests serves the three platforms, with a platform-specific egress allow on top of it where AKS (LocalDNS) or GKE (Workload Identity) needs one. The base was proved on the local test bed; its behaviour on AKS, GKE and RKE2 is an expectation drawn from the documentation and was not exercised.

With the proposed weights the totals are 390 for this option, 355 for pool everywhere, 350 for virtual clusters, 325 for sandboxed premium and 320 for silo everywhere. Moving weight one criterion at a time, pool everywhere overtakes it if isolation weighs 21 or less with the difference given to cost or operational load, or 22 or less with the difference given to tier mobility (23 is a tie); virtual clusters overtake it if portability weighs 4 or less with the difference given to cost (5 is a tie); silo everywhere overtakes it if cost and operational load together weigh 11 or less with the difference given to tier mobility. Moves that combine isolation and portability reach a tie sooner: isolation 25, cost 30 and portability 10 tie this option with virtual clusters at 370.

The result also rests on one score. Pool everywhere gets 2 for isolation, although AKS rates a node pool per tenant "High (Compute isolated)": the score follows what AKS, GKE and Kubernetes say for tenants that do not trust each other ("not ideal for hostile zero-trust tenancy", "should never be used as a primary security boundary", kubelet and API server still shared). With 3 this option still leads, by 5 points (390 to 385); with 4 pool everywhere wins (415 to 390). No single score moved by one point changes the winner.

Within this option:

- **Standard tier**: one namespace per tenant, `tenant-<id>`, labelled `tenant.cad/id=<id>`, with no tenant access to the Kubernetes API and no tenant workload in the `default` namespace. Namespace names are unique across the fleet, so a tenant can move to a dedicated cluster under the same name.
- **Internal units**: namespaces on a shared cluster with namespace-scoped RBAC bound to groups. That cluster is separate from the customer pool (a choice of the design).
- **Premium tier**: one dedicated cluster per tenant, built from the same templates and managed as a fleet (Azure Kubernetes Fleet Manager, GKE fleets, Rancher with Fleet); inside it, the same namespace guardrails. Open: whether a premium tenant's own staff get access to the Kubernetes API of their cluster. No topic of the phase 1 plan owned the question on 2026-12-04; whatever the answer, the tenant gets no write access to NetworkPolicy, ResourceQuota or LimitRange.
- **Guardrails in every tenant namespace**:
  - Standard `networking.k8s.io/v1` NetworkPolicy: default-deny ingress and egress, allow within the namespace and to cluster DNS, namespaces selected by `kubernetes.io/metadata.name`, no `ipBlock` for pod traffic. Engine-specific policy APIs (Cilium, Calico `projectcalico.org/v3`) are not used, because they tie the policy to one data plane and AKS-managed Calico accepts only the standard API. Tenants get no write access to NetworkPolicy.
  - ResourceQuota on requests, object counts and storage, without `limits.*` entries.
  - LimitRange with `defaultRequest` only: no `default`, no `max` and no `min`, so that no limit is injected before the admission policy sees the Pod. Generators of the baseline (the Kyverno library `add-ns-quota` policy, Rancher project container default limits) must not add `default` limits either.
  - Pod Security Admission `restricted`.
  - A Kyverno `ValidatingPolicy` named `require-limits` (`policies.kyverno.io/v1`, `Deny`) that rejects a Pod whose containers or init containers lack a CPU or a memory limit. It matches Pods only; whether Kyverno extends it to Deployments and other controllers is UNVERIFIED. Kyverno 1.20 no longer enforces the legacy `ClusterPolicy`, so it is not used.
  - A Kyverno `ImageValidatingPolicy` for each product ([ADR 0013](/adr/0013-pipelines-and-software-supply-chain.md)): an image of the product by digest, with our signature and provenance; any other image by digest from the approved mirror. In production Kyverno runs three replicas.
- **Admission engine**: Kyverno, a choice and not a technical need. The research gives the native ValidatingAdmissionPolicy equal standing: it is stable since Kubernetes v1.30, runs in the API server without an extra controller, is Google's recommended target, and would be enough for the one rule of this base (inference). Kyverno is chosen because the project specification names it for the policies of this topic, because one engine covers all three platforms without a cloud connection, because its other policy types (mutating, generating, image validating) stay available to later topics although none is in this base, and because a `ValidatingPolicy` can generate the native policy, which keeps the built-in engine one setting away. The proof exercised Kyverno's own enforcement; the native path was not run. Self-managed Gatekeeper, the third target Google lists, is a self-installed webhook engine like Kyverno and is unsupported on AKS outside the Azure Policy add-on. GKE Policy Controller is deprecated since 2026-11-12. Azure Policy covers AKS and, through Azure Arc, RKE2, but every on-prem cluster then needs an Arc connection and an Azure subscription, the validated RKE2 versions stop at v1.33, enforcement is fail-open, and it cannot be proved locally without a cloud account.
- **Managed flavours**: shared tenant clusters run the AKS Standard cluster mode (not Automatic) on the AKS Standard pricing tier (not Free), and GKE Standard. On AKS Automatic and GKE Autopilot the platform sets requests and limits itself, and the limits rule can then no longer be relied on to reject a Pod without limits. For AKS Automatic this is an inference from the admission order: Deployment Safeguards set missing requests and limits in `Enforce` mode, and mutation runs before validation. For GKE Autopilot it is UNVERIFIED: Autopilot sets limits only on non-bursting clusters and only when requests are set, and the order between its mutation and validating webhooks is not documented in the research. Neither was run. The AKS Standard pricing tier scales the shared API server with load, while the Free tier has an in-flight request limit and is not advised for production.
- **Noisy neighbours beyond CPU and memory**: API Priority and Fairness on shared API servers; node pools where network or node-level contention matters; per-tenant rate limiting at the edge, implemented per platform and keyed on the tenant identity; no GPU sharing between untrusted tenants.
- **Regulated tenants**: a tenant whose regulator or contract requires a dedicated control plane gets a dedicated cluster, whatever tier it buys. "Regulated tenant" in this ADR means a tenant in this position, not any tenant of a regulated sector. The trigger is a written requirement: a clause of the contract, or a rule of the regulator that applies to that tenant; regulated data alone does not trigger it. The research holds no test for when a regulator requires a dedicated control plane. Open: who assesses the requirement for a new tenant and rules on a doubtful case.

### Consequences

- Good, because premium and regulated tenants get a separate API server, which isolates security, networking and resource consumption.
- Good, because the standard tier keeps the density of namespaces, and the cost of dedication falls on the tier that pays for it.
- Good, because the namespace guardrails are upstream objects, written once as a base for AKS, GKE and RKE2, and the run of `task ref:isolation` recorded on 2026-12-04 in `reference/isolation/RESULTS.md` passed every check on the local test bed (minikube with Calico, one admission-controller replica; one run on a cluster reused from earlier runs of the same day, and a later one from a cluster that did not exist).
- Good, because a dedicated cluster gives the easiest cost allocation for premium tenants, and on GKE logs can be routed per tenant namespace and, on Standard clusters, costs can be split by namespace.
- Neutral, because per-tenant billing inside the shared pool is supported by the research on GKE Standard only: on AKS it shows dashboards filtered by namespace and no billing by namespace, GKE cost allocation is not supported on Autopilot, and for RKE2 it holds no finding.
- Bad, because every premium tenant adds a cluster to upgrade and patch; fleet tooling reduces the work but differs per platform.
- Bad, because moving a tenant from the standard to the premium tier is a migration between clusters, not a relabelling. Its downtime is not measured: the phase 1 plan measures a tier change for the tenant's database only.
- Bad, because every customer of the platform comes from a regulated sector: if written requirements for a dedicated control plane prove to be the norm, the standard pool empties and this option becomes silo everywhere in practice, which the matrix rejects on cost. The research gives no figure for that share.
- Bad, because Kyverno is self-installed software: AKS excludes it from SLAs and support, Microsoft finds Azure Policy's central compliance reporting easier, Google's Policy Controller migration guide does not name it and it is not on the Autopilot partner list, private GKE clusters need an extra firewall rule for its webhook, its webhook must be monitored because an unhealthy webhook can block API requests, and its behaviour on GKE Autopilot and next to the Azure Policy add-on is UNVERIFIED. Most of these costs come with a webhook engine and would not apply to a native ValidatingAdmissionPolicy (inference).
- Bad, because the LimitRange gives no default limits: every team must declare limits in its manifests, and a Pod without limits is rejected, not silently defaulted. For a Deployment or another controller the result was not tested: the expected one is that the object is accepted and its Pods are refused afterwards, which the apply does not report (inference).
- Bad, because AKS Automatic and GKE Autopilot, which Microsoft and Google promote, are a deviation for shared tenant clusters.
- Bad, because the local proof runs on minikube with Calico only. The guardrails were not exercised on AKS, on GKE or on RKE2 with Canal; Cilium on AKS and GKE Dataplane V2 treat `ipBlock` differently, and under default-deny egress AKS with LocalDNS and GKE with Workload Identity each need one more allow in a per-platform overlay (the LocalDNS address, the metadata server), so the manifests are not identical across the three.
- Bad, because the proof has gaps of its own: no check shows that the DNS egress allow is needed, and the statement that a LimitRange `default` would hide the limits rule is an inference that no run tested.
- Bad, because the NetworkPolicy API cannot log denied connections; network-decision audit is a per-platform addition (on GKE only with Dataplane V2).
- Neutral, because Google's enterprise guide recommends starting shared GKE clusters with GKE Sandbox; this decision keeps the sandbox per workload and as a deviation, outside the portable base (a choice of the design).

### Confirmation

- `task ref:isolation`, run on the machine `cad`, passes every check of `reference/isolation/check.sh`, in order, after its preflight and two bounded waits (Kyverno enforcing, NetworkPolicies enforced):
  - A0: before the network policies, each tenant reaches the other tenant's Service by name and by ClusterIP;
  - A0c: before them, each tenant also reaches a Service in a fixture namespace that never gets a NetworkPolicy;
  - A1 and A1b: after them, each tenant reaches its own Service by name and by ClusterIP;
  - A2 and A2b: `tenant-a` to `tenant-b` and `tenant-b` to `tenant-a` fail with curl exit 28 exactly, by ClusterIP and by name;
  - A2c: each tenant to the Service in the fixture namespace fails with curl exit 28 exactly, by ClusterIP and by name, while a client of that namespace reaches it: the egress deny alone stops the request;
  - A3a: the stored LimitRange exists, carries the expected `defaultRequest`, and carries no `default`, `max` or `min`;
  - A3: a Pod without limits is rejected with `require-limits:` in the message;
  - A3b: the same Pod with limits is admitted;
  - A4: the same Pod with its CPU request and limit raised to 600m, above the quota of 500m on requests, is rejected with `exceeded quota` and `requests.cpu`;
  - A5: with `tenant-b` at its CPU quota (a further Pod rejected with `exceeded quota` and `requests.cpu`), the same Pod is admitted in `tenant-a`;
  - A6a and A6b: the privileged Pod spec is accepted by the API in a fixture namespace without Pod Security restrictions, and its compliant twin is admitted in `tenant-a`;
  - A6: the privileged Pod is rejected in `tenant-a` by Pod Security.
- The result is recorded in `reference/isolation/RESULTS.md`, with versions, the tries each wait needed and the observed rejection messages.
- Review of every new tenant namespace, shared or dedicated: it carries the labels, the four guardrail objects, a LimitRange without `default` or `max`, and the Pod Security label.

## Pros and Cons of the Options

### Pool everywhere

- Good, because namespaces have a negligible resource cost and a premium tenant adds only a node pool, not a control plane.
- Good, because moving a tenant to a dedicated node pool is a change of tolerations and selectors in the same cluster.
- Good, because AKS rates a node pool per tenant "High (Compute isolated)", one step under "Highest" for a cluster per tenant.
- Bad, because the same AKS page calls node pools "not complete tenant isolation" and "not ideal for hostile zero-trust tenancy", the AKS cost guide classes them as "Soft multitenancy", and GKE says that workload separation "should never be used as a primary security boundary": the API server, CRDs, webhooks and kubelet stay shared, which falls short for premium customers that do not trust each other and for regulated tenants. Namespace isolation alone is rated "Low to Medium".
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

- Chapter: [Tenancy models and compute isolation](/01-multi-tenant/tenancy-models.mdx).
- Runnable proof: `reference/isolation/`, task `ref:isolation`.
- Related: [ADR 0001](/adr/0001-docs-as-code-with-docusaurus.md) for the document contract; [ADR 0003](/adr/0003-agnostic-or-native-per-capability.md) for the rule that picks an open component or a native service per capability; [ADR 0005](/adr/0005-tenant-data-isolation-model.md) for tenant data isolation; the ADR of `01-multi-tenant/control-plane` (namespace creation through GitOps, tier changes) is written in the same phase.
- Revisit the decision when:
  - a standard-tier tenant's regulator or contract requires a dedicated control plane (dedicated cluster for that tenant);
  - dedicated clusters for standard-tier customers stop being the exception (the cost score of the chosen option assumes a pooled standard tier; the threshold is not set);
  - a dedicated node pool is accepted as isolation for premium customers that do not trust each other (pool everywhere then wins the matrix);
  - only the limits rule is needed and no extra controller is wanted (native ValidatingAdmissionPolicy written directly, not exercised);
  - a regulator accepts a shared control plane but asks for kernel isolation (pod sandbox on AKS or GKE; not on RKE2 until a runtime there is researched and proved);
  - tenants run untrusted code (add a pod sandbox on AKS or GKE, or a dedicated cluster; on RKE2 a dedicated cluster, because node isolation and virtual clusters on shared nodes are not a security boundary for untrusted code);
  - internal units on Rancher need self-service namespaces or a quota shared across their namespaces (Capsule Tenants with Rancher Projects);
  - a trusted tenant needs its own CRDs or webhooks without a full cluster (vCluster OSS on shared nodes, never for untrusted tenants);
  - on-prem hardware cannot host a cluster per premium tenant (vCluster private nodes or dedicated node pools, a commercial decision);
  - a contract demands no shared physical host (Azure Dedicated Host, which still shares network and storage infrastructure, or GKE sole-tenant nodes);
  - central compliance reporting through Azure Policy is mandated on AKS, and possibly through Arc on RKE2, or Kyverno cannot run on GKE Autopilot (native ValidatingAdmissionPolicy generated from the same policy);
  - AKS Automatic or GKE Autopilot is chosen for a shared tenant cluster (the platform's defaulting is expected to replace the limits rejection, an inference on AKS Automatic and UNVERIFIED on GKE Autopilot; quotas are sized for the platform defaults).
