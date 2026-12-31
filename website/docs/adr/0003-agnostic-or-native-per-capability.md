---
doc_type: adr
title: Agnostic or native chosen per capability, with an open interface first and a scored rule
status: proposed
date: 2026-11-18
deciders: Massimiliano La Puma
---

# ADR 0003: Agnostic or native chosen per capability, with an open interface first and a scored rule

## Context and Problem Statement

The platform runs on AKS, GKE and RKE2 with Rancher and must be able to move to another provider with minimal effort; it is not meant to run on several clouds at once. Its tenants are in regulated sectors (finance and insurance, infrastructure and public administration, healthcare) and are mixed: a standard shared tier, a premium dedicated tier and internal units of the same group. For the financial entities among them, an exit strategy for ICT services supporting critical or important functions is a regulatory duty under DORA. For each capability of the platform (Kubernetes, registry, telemetry, gateway, secrets, certificates, databases, object storage, application runtime, infrastructure provisioning, on-prem management) the team can use the provider's native service or run an open component the same way everywhere. The question is how that choice is made, capability by capability, and what each choice commits the platform to.

## Decision Drivers

The five criteria come from the brief; the weights, the score levels and the rule steps are set out in the chapter's [Criteria and scales](/01-multi-tenant/agnostic-vs-native.mdx#criteria-and-scales) and [The rule](/01-multi-tenant/agnostic-vs-native.mdx#the-rule), sum to 100 and were confirmed by the decider with the design on 2026-11-20.

- Operational gain (25): how much work the candidate takes off the platform team (a managed service, a supported add-on, or a component the team runs, with or without an operator or a vendor subscription).
- Exit cost (30): the work to move the capability, with its data, to another target; the main goal of the platform. It is scored as the lower of two levels: what happens to the manifests and code, and how the state moves (nothing to move, a documented replication or switchover in the same format, or a logical export and re-creation).
- Availability on-prem (15): whether the same thing runs on RKE2 under Rancher, with a supported build.
- An equivalent open standard (15): whether workloads talk to a vendor-neutral interface with several implementations.
- Licence and support risk (15): for an open component its CNCF maturity, its notable limitations and its support sources; for a native service or a vendor product its lifecycle and retirements. Whether a licence is open is checked by a gate, not by this score.

## Considered Options

- Native first: the provider's native service for every capability, and the provider's hybrid plane (Azure Arc, GKE attached clusters) over the on-prem clusters, with open components filling the gaps on-prem
- Agnostic everywhere: managed Kubernetes on each cloud, and above it the same open components on all three targets, with Dapr between application code and backing services and Crossplane for infrastructure
- Per-capability rule: an open interface first, the implementation behind it chosen per capability by gates, an eligibility test and a weighted score with a threshold, every native choice recorded in a lock-in register and every open choice with a named support source

## Decision Outcome

Chosen option: "Per-capability rule", because the verdicts depend on conditions that a blanket policy cannot express: with on-prem tenants the scored verdicts are open components in most capabilities, without them the telemetry backend, the secret store and PostgreSQL turn native, and gates, an eligibility test and a threshold change verdicts that a weighted sum alone would not.

The rule:

1. **Interface first.** Workloads and manifests use the open interface where one exists: the conformant Kubernetes API, OCI, OTLP and PromQL, the Gateway API standard channel, PostgreSQL through its standard tools, ACME and X.509, Kubernetes Secrets, the S3 API. Provider-only objects (GatewayClass names, provider gateway policies and annotations, `SecretProviderClass` parameters, workload identity bindings, RKE2 registry mirrors) live only in a per-provider overlay and are listed in the lock-in register.
2. **Gates**, before scoring:
   - an open component is admissible only with an open-source licence (not source-available), active maintenance and a support path that a finding names (a foundation that hosts the project, or a vendor that packages a current build of it); where the licence is not confirmed, the verdict is conditional until it is; where the support path is not documented, the component passes with a flag: it is usable, the chapter states the missing support, and for regulated tenants a support path is found before production; a commercial product is scored as a vendor product;
   - a control that, for a tenant that needs it, only a provider's service gives (for example Assured Workloads, Access Transparency, Cloud External Key Manager, Azure Policy regulatory compliance, a customer-managed key per PostgreSQL instance, which ADR 0005 sets at creation) is used native for that tenant and recorded as a control to re-establish on exit;
   - a capability with no agnostic alternative (workload identity federation) is native, and exit means re-binding identities.
3. **Score** every deployable candidate from 1 to 5 on the five drivers with their weights, recording the evidence behind each score; the higher total wins. A difference of 15 points or less is a tie, decided by the lower exit cost, then the higher operational gain, then by the topic that uses the capability. With on-prem tenants, a native service that has no on-prem form, or one only on the provider's own on-prem stack, is scored as a split (native on cloud, the open component on-prem), taking the open component's on-prem availability and the lower of the two parts on every other driver, because the team runs the on-prem part in any case; a cloud service that research documents, on both providers, for use from on-prem (the secret stores) stays a candidate on its own. A leader whose advantage rests only on scores that no research finding supports cannot win.
4. **Threshold.** If the best eligible total is below 300 (an average below 3), the capability stays out of the common substrate until a topic needs it; a capability that another verdict depends on is kept, flagged and re-scored first.
5. **Obligations.** A native winner keeps the open interface, names its on-prem counterpart and gets an entry in the lock-in register with its exit path and last rehearsal. The register also says whether the choice is fixed at creation, on which date its last lock, commitment or key ends, and what the last rehearsal measured. An open winner has its licence confirmed, is pinned to a supported minor, is installed from a supported build where one exists, is upgraded on a calendar set by the slowest component, names its support source (AKS excludes software the customer deploys from its support; Google's position is documented only for its own Collector build), and has a written fallback when its licence and support score is 2 or less.
6. **Re-score** on a retirement or deprecation notice, a licence or distribution change, a change of CNCF maturity, a new on-prem or regulatory requirement, the on-prem target added or dropped, or a closed research gap, and at least once a year.

The rule applied to the platform's capabilities, with on-prem tenants (totals out of 500; the native service alone is what a platform without on-prem tenants would compare):

| Capability | Native alone | Split | Open or vendor | Verdict |
|---|---|---|---|---|
| Kubernetes cluster | 410 | 365 | RKE2 on cloud VMs: not researched | AKS and GKE on cloud, RKE2 on-prem (the brief fixes RKE2) |
| OCI registry | 395, not eligible (its operational gain rests on no finding) | 355 | SUSE Private Registry 355, Harbor 340 | Native on cloud, SUSE Private Registry on-prem: the tie is decided by [ADR 0013](/adr/0013-pipelines-and-software-supply-chain.md), which scores the row again on later findings (380, 380, upstream Harbor 340); upstream Harbor on-prem is a declared deviation for sites without regulated tenants |
| Telemetry instrumentation and collection | 325 | 360 | 435 | OpenTelemetry SDKs and Collector everywhere |
| Telemetry backend | 380, not deployable alone (no finding for Azure Monitor as a target from on-prem) | 295 | 325 | A self-run stack everywhere; the provider backends win without on-prem tenants, and with them (395) if research documents Azure Monitor as a target for on-prem collectors |
| Gateway API implementation | 325 | 345 | Traefik 420, Envoy Gateway 405 | An open implementation; Traefik and Envoy Gateway tie, `01-multi-tenant/identity-routing` decides |
| Secret delivery into the cluster | 310 | 315 | 375 | External Secrets Operator, reading OpenBao through its stable Vault provider with find by name on KV v2 only, conditional on a test-bed check of the current versions; the provider CSI driver as fallback on cloud |
| Secret store | 280 | 245 | OpenBao on its PostgreSQL storage backend 290, OpenBao on Raft 265 | OpenBao everywhere on its PostgreSQL storage backend: a tie with the native stores, won on exit cost; below 300, kept and flagged because secret delivery needs it |
| Certificates | 310 | 345 | 405 | cert-manager everywhere |
| PostgreSQL | 320 | 290 | CloudNativePG 350, AlloyDB Omni 290 | CloudNativePG for the standard tier on every target; a managed instance on cloud for premium, own-key and own-restore tenants (gate) |
| Application access to backing services with no shared open interface | 250, not eligible (provider SDKs not researched) | 255, not eligible | Dapr 345 | Dapr on Stable components; open interfaces used directly where they exist |
| Provisioning cloud resources from Kubernetes | 210 | none | Crossplane 250 | Out of the common substrate; the control-plane topic decides if it needs in-cluster provisioning |
| Management plane for on-prem clusters | 265 | none | Rancher Prime 305 | Rancher Prime on-prem; cloud clusters keep their provider's fleet tooling |
| Infrastructure provisioning outside Kubernetes | not scored | not scored | OpenTofu 360; Terraform 345, fails the licence gate; scripts only 260 | OpenTofu everywhere: a tie that the licence gate decides ([ADR 0018](/adr/0018-moving-between-providers.md)) |
| Object storage behind the S3 API | 290, not deployable alone with on-prem tenants; its operational gain rests on no finding, and it trails Ceph RGW via Rook with or without that score | 245 | Ceph RGW via Rook 335, RustFS 310, SeaweedFS 305, Zenko CloudServer 280, PGSTY Silo (a MinIO fork) 280, Garage, Apache Ozone and Versity Gateway 265 | Ceph RGW via Rook everywhere, except the release evidence of a forge on cloud, which goes to that provider's locked storage ([ADR 0013](/adr/0013-pipelines-and-software-supply-chain.md)); backups of the platform's own data kept outside the failure domain they protect; encryption at rest through SSE-KMS by KMIP or through SSE-C |

For PostgreSQL the decider set the standard tier on cloud to CloudNativePG on 2026-11-18, in line with the rule; premium tenants, and tenants that need a key of their own, a key they own or their own restore that only an instance gives, keep a managed instance on cloud ([ADR 0005](/adr/0005-tenant-data-isolation-model.md)). Workload identity (native by gate), admission policy (Kyverno, [ADR 0004](/adr/0004-tenancy-model-and-compute-isolation.md)) and GitOps (decided in the delivery section) are shown in the capability map without a score. The open components whose licence the research did not confirm (the OpenTelemetry Collector, the self-run telemetry stack's Prometheus parts, Envoy Gateway, cert-manager) carry conditional verdicts; AGPLv3 passes the licence gate by the decider's choice; HashiCorp Vault, the original MinIO community edition and ingress-nginx fail the licence and maintenance gate; the MinIO exclusion does not extend to its forks, so PGSTY Silo is an ordinary object-storage candidate, which scores 55 points below Ceph RGW via Rook. RustFS, SeaweedFS, Zenko CloudServer, Garage and Silo pass the gate with a flag, because no support path for them is documented; none of them wins a row. The secret-store and object-storage rows were re-scored and added on 2026-11-20 from two research addenda, and the decider confirmed them the same day: OpenBao on its PostgreSQL storage backend (on CloudNativePG), read through External Secrets' stable Vault provider with find by name on KV v2 only, conditional on a test-bed check of the current versions; Ceph RGW via Rook on every target, with backups kept outside the failure domain they protect and encryption at rest through SSE-KMS by KMIP or through SSE-C. The local test bed uses RustFS as its S3 store, which proves S3 clients, not this verdict; running Rook on the test bed is a later, separate check.

**Where OpenBao runs and how it opens** ([ADR 0017](/adr/0017-recovery-of-the-platform.md), proposed). One OpenBao on each management cluster, on a PostgreSQL database of its own. On premises two people of three open it at each start; on cloud a static key in the provider's secret store would open it, **which the owner still has to confirm** (Q6). It signs in to Kubernetes by the name `https://kubernetes.default.svc` and not by an address, so that a copy works in a new cluster. After each rotation of a Transit key its log is seen in the backup store, and the version and public key are put outside, before the new version is used. No management cluster is created by Rancher, because Rancher comes back last. *Seen on the local cluster*: both ways of opening (`reference/gitops/bootstrap/RESULTS.md`), and OpenBao read whole in a new cluster after a restore (`reference/platform-recovery/RESULTS.md`). *Not exercised*: a provider's secret store, several Pods, the rule on rotation, Rancher. Where Keycloak stands is in [ADR 0007](/adr/0007-tenant-identity-and-routing.md). In an installation OpenBao is reached over TLS only, and every client checks its certificate and its name. The runnable pieces do that since 2026-12-27; the certificate lasts 90 days, and an installation still needs a scheduled renewal and an alarm on its date ([what is missing](/01-multi-tenant/control-plane.mdx#security-of-the-control-plane)). It is a condition before a tenant moves to another provider ([ADR 0018](/adr/0018-moving-between-providers.md)).

### Consequences

- Good, because every manifest talks to an open interface and every provider-specific object is in one overlay and one register, which is the documented list of proprietary dependencies and exit rehearsals that [Microsoft's sovereign guidance](https://learn.microsoft.com/azure/azure-sovereign-clouds/sovereignty-implementation) asks for and the input to the exit strategy that [DORA Article 28(8)](https://learn.microsoft.com/compliance/assurance/assurance-fsi-resilience) requires of financial entities.
- Good, because with on-prem tenants the same open component runs on every target in most capabilities, so an exit is a redeployment plus the data move, and PostgreSQL leaves by a replica-cluster switchover rather than a logical migration.
- Good, because regulatory controls that only a provider offers, including the per-instance key of premium PostgreSQL tenants, stay native and recorded instead of being forced into an open substitute.
- Good, because native wrappers that providers have retired, announced for retirement, superseded or deprecated (pod-managed identity, Arc-enabled PostgreSQL, Open Service Mesh, the Arc Key Vault Secrets Provider extension, AGIC, [GKE Policy Controller](https://docs.cloud.google.com/kubernetes-engine/docs/deprecations/policy-controller)) trigger a re-score instead of an unplanned migration.
- Bad, because the team runs stateful stores on cloud that a provider could run (telemetry storage, the secret store, the standard tier's PostgreSQL, object storage), and the criteria do not count the provider-run instances a split would save; nor do they count that backups need a store outside the failure domain they protect.
- Bad, because eight verdicts on cloud (collection, telemetry backend, gateway, secret delivery, secret store, certificates, PostgreSQL, object storage) run open components that [AKS excludes from its SLAs and support](https://learn.microsoft.com/azure/aks/integrations), and for Dapr Microsoft supports the extension but sends runtime issues to the open-source project, so each needs a support source of its own, which for regulated tenants is a contract question; Google's position on most of them is not documented in the research.
- Bad, because native services carry compliance evidence (audit logging, customer-managed keys, built-in policy definitions) that an open component on cloud has to produce itself.
- Bad, because the secret store scores below the threshold and wins only a tie against the native stores, which turn native when operational gain weighs more or without on-prem tenants; OpenBao offers best-effort support with no stated support window, has no cross-cluster replication, and External Secrets reaches it through its stable Vault provider, whose only documented test with OpenBao used versions far older than today's, so the on-prem path is conditional on a test-bed check of the current versions, while the dedicated OpenBao provider is alpha; External Secrets itself is a CNCF Sandbox project whose releases paused in 2025.
- Bad, because several verdicts are fragile: the registry and the gateway are ties decided by a topic, the secret store is a tie decided on exit cost, the telemetry backend and the on-prem management plane each rest on one score, the telemetry backend also on a research gap, and without on-prem tenants the telemetry backend, the secret store and PostgreSQL turn native.
- Bad, because every capability needs a score sheet with the evidence of each score and a register entry, and both must be kept current.

### Confirmation

- Every new capability, and every re-score trigger, produces a score sheet in the format of the chapter (each score with its evidence or marked as a definition, and the eligibility test) and a pull request that updates the capability map; the owner of the chapter reviews it.
- Review of every change to the per-provider overlays: each provider-only object in it has an entry in the lock-in register.
- Before an open component with a conditional verdict is adopted, its licence is confirmed and recorded with the score sheet; before a component that passed the gate with a flag serves a regulated tenant in production, its support path is found and recorded.
- Before External Secrets reads OpenBao on-prem, a test-bed check of its stable Vault provider against the current OpenBao release passes, and `ExternalSecret` objects are reviewed for find by name on KV v2 only.
- `task content:lint` passes on the chapter and this ADR.

## Pros and Cons of the Options

### Native first

- Good, because on cloud every capability is run by the provider, with SLAs and ready-made audit evidence where they exist, for example a 99.99% SLA and zero-data-loss failover on Azure Database for PostgreSQL with zone-redundant HA, pgaudit and built-in policy definitions.
- Good, because it follows the providers' own advice to explore managed services before building tooling, and the Azure landing-zone principle to avoid dependency on abstraction layers.
- Bad, because native offers add provider-only objects (GKE GatewayClasses and policies, the certificate-map annotation, Application Gateway for Containers CRDs, provider `SecretProviderClass` parameters) that must be rewritten on exit, and managed databases leave only by logical export.
- Bad, because most native services have no on-prem form on RKE2 (managed PostgreSQL, managed gateways; the Arc Secret Store extension does not list RKE2), so on-prem it deploys a split: the team runs the open component anyway and carries two implementations.
- Bad, because it scores lowest of the three policies with on-prem tenants (3,925 against 4,540 and 4,555 over thirteen capabilities).

### Agnostic everywhere

- Good, because the same components run on every target, so exit is a redeployment plus the data move.
- Good, because the on-prem estate is the same as the cloud estate, and its sum equals the per-capability rule's within one tie.
- Neutral, because its components pass the same licence and maintenance gate as the per-capability rule's winners and carry the same unconfirmed licences, the same AGPLv3 telemetry stack and the same secret store below the threshold, so none of these separates the two policies.
- Bad, because it adopts Crossplane although it scores below the threshold, and puts Dapr between every service and its backing services, including those that have an open interface such as PostgreSQL.
- Bad, because it fixes the registry and the gateway where the per-capability rule leaves two ties to the topic that uses the capability.
- Bad, because it has no place for controls only a provider offers, such as the per-instance key premium PostgreSQL tenants need, and cannot follow a change of conditions, such as dropping the on-prem target, under which native services win.

### Per-capability rule

- Good, because each capability gets the candidate that scores best on the drivers among those the evidence supports, and the gates handle licences, regulatory controls and identities that have no agnostic form.
- Good, because it takes both pulls the research records: exit strategies, documented proprietary dependencies and rehearsed exits on one side, native compliance evidence and the providers' advice to use managed services on the other.
- Bad, because it needs a scoring, evidence, register and support-source discipline that a blanket policy would not, and three of its verdicts are left to other topics (the registry, the gateway and in-cluster provisioning).

## More Information

- Chapter: [Agnostic or native: choosing per capability](/01-multi-tenant/agnostic-vs-native.mdx), with the criteria and score levels, the matrix with the basis of every score, the sensitivity runs, the capability map, the scoring sheet and the lock-in register template. The chapter cites the source of every score inline, and marks every research gap UNVERIFIED where it is used.
- Related: [ADR 0004](/adr/0004-tenancy-model-and-compute-isolation.md) (tenancy model; Kyverno; fleet tooling per platform), [ADR 0005](/adr/0005-tenant-data-isolation-model.md) (tenant data; CloudNativePG for the standard tier, an instance with its own key for the premium tier), [ADR 0001](/adr/0001-docs-as-code-with-docusaurus.md) (the document contract). The ADRs of `01-multi-tenant/control-plane` (in-cluster provisioning) and `01-multi-tenant/identity-routing` (gateway product) apply this rule.
- A fourth policy, the provider's own on-prem stack (AKS on Azure Local, Google Distributed Cloud) instead of RKE2, was not scored, because the brief fixes Rancher with RKE2 on-prem; it is a condition to revisit.
- Revisit the decision, or the verdict of one capability, when:
  - no tenant will run on-prem in the planning horizon (the telemetry backend, the secret store and PostgreSQL turn native; the PostgreSQL decision is then taken again);
  - research documents Azure Monitor as a target for telemetry collectors outside Azure (the telemetry backend turns native with on-prem tenants too, 395 against 325);
  - the weights or the readings of the secret-store scores change (operational gain weighted 35, the native stores' operational gain read as 5 with OpenBao's licence and support risk read as 2, or OpenBao kept off its PostgreSQL backend): the secret store turns native everywhere, with on-prem reading the cloud store through External Secrets' stable providers;
  - the test-bed check of External Secrets' stable Vault provider against current OpenBao fails;
  - research shows how the providers operate their registries and object stores (the native registry becomes eligible and the native object store's operational gain becomes a finding; neither verdict changes while on-prem tenants exist);
  - a premium or regulated tenant needs a customer-managed key per instance (set at creation, per ADR 0005), a key it owns, its own restore, a financially backed database SLA or the provider's database audit evidence (a managed PostgreSQL instance for that tenant);
  - a tenant's regulation requires a control that only one provider offers (that provider, native, recorded as non-portable);
  - the organisation replaces Rancher with the provider's own on-prem stack, or a tenant requires a provider-supported on-prem site with no connection to the cloud;
  - Rancher should also manage AKS clusters, which requires AKS local accounts to stay enabled;
  - External Secrets stops shipping releases again (provider CSI drivers on cloud; on-prem no fallback has been researched);
  - a service needs a feature that no Dapr Stable component offers on a target (the provider SDK for that service, recorded);
  - a provider retires or deprecates a service the map uses, an open component changes licence, distribution or CNCF maturity, or a research gap below is closed.
- UNVERIFIED: how ACR, Artifact Registry, Azure Blob Storage and Google Cloud Storage are operated, and the SLA percentages of Key Vault and Secret Manager; the licences of Harbor, cert-manager, the upstream OpenTelemetry Collector, Prometheus and Envoy Gateway; running and supporting RKE2 on Azure or Google VMs; restoring an OpenBao snapshot into another cluster, commercial support for OpenBao, and External Secrets' current Vault provider against current OpenBao; an S3 API on Azure Blob Storage itself; support sources for Rook and Ceph, and whether a Rook test cluster runs on the local test bed; Google's support position on self-installed open components; a per-tenant encryption key for CloudNativePG outside EDB's commercial operands; SQL Server and MongoDB, which this rule has not yet scored; Azure Monitor as a target for telemetry collectors outside Azure. The chapter marks each of them where it is used.
