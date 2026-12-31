---
doc_type: adr
title: Pipelines and software supply chain, with a key-based signature checked at admission and evidence in locked storage
status: proposed
date: 2026-12-23
deciders: Massimiliano La Puma
---

# ADR 0013: Pipelines and software supply chain, with a key-based signature checked at admission and evidence in locked storage

## Context and Problem Statement

A product is built once from a tag and promoted by digest through four environments to tenants on AKS, GKE and RKE2, some of them regulated and one site without a network ([ADR 0010](/adr/0010-trunk-based-release-flow.md), [ADR 0012](/adr/0012-packaging-gitops-and-promotion.md)). It can be built on GitHub Actions, Azure Pipelines or Google Cloud Build. The earlier records leave open how the pipelines are made, how an artifact is shown to come from them, what a cluster checks before it starts a container, which registry holds the artifacts, where the evidence of a release is kept, and what the workflow that cuts a release does.

## Decision Drivers

- The same checks on the three targets, a site without a network included.
- No stored cloud key in a pipeline where federation exists, and no signing right near code that is not ours.
- Nothing about private products published in a public log.
- A cluster refuses what it cannot verify.
- Evidence that nobody can change, kept longer than the forges keep it: 24 months for public administration and healthcare ([ADR 0009](/adr/0009-tenant-release-rings-and-version-policy.md)).
- One trust model together with the signed commits of ADR 0012.
- Little to run for a small platform team, and a proof on the local test bed at no cloud cost.
- For the registries, the five criteria of [ADR 0003](/adr/0003-agnostic-or-native-per-capability.md): operational gain 25, exit cost 30, availability on premises 15, open standard 15, licence and support 15. A difference of 15 points or less is a tie.

## Considered Options

- Signing: Cosign with a key in a key-management service; Cosign keyless on the public Sigstore; a private Sigstore; Notation with a Key Vault certificate; Notation with Artifact Signing; GitHub artifact attestations alone
- Admission: Kyverno; the Sigstore policy controller; Kubewarden (SUSE Security Admission Controller) on every target; each platform's own (Binary Authorization on GKE, Ratify with Azure Policy on AKS, Kubewarden on RKE2)
- OCI registry: the provider's registry on cloud with SUSE Private Registry on premises; the same with upstream Harbor on premises; SUSE Private Registry everywhere; Harbor everywhere; zot everywhere; the cloud registries alone
- Language packages: Azure Artifacts; Nexus Repository Pro; Nexus Repository Community; Forgejo
- Evidence store: write-once cloud storage, with Ceph RGW on premises; Ceph RGW everywhere; log stores; the forge's own records; a Git repository; SeaweedFS or RustFS, which fail a gate
- Patch build: rebuild every service; carry over the digest of an unchanged service

## Decision Outcome

Chosen option: "Cosign with a key in a key-management service, checked by Kyverno at admission, with the provider's registry on cloud and SUSE Private Registry on premises, and evidence in write-once storage", because it works without a network and is meant to work the same on the three targets, publishes nothing, and adds no controller to the clusters. The local proof showed the first point; AKS, GKE and RKE2 were not tried.

On 2026-12-24 a runnable piece was built and run on one local cluster, with a tiny product and test keys: signing without any service, the check at admission and the failures below (`reference/pipelines/RESULTS.md`). No forge, cloud service or locked store was used, and several parts are not built; the [chapter](/02-delivery/pipelines-supply-chain.mdx#open-gaps) lists them. The points marked (c) were decided by the coordinator, all on 2026-12-23 except the owner of Sign's scripts on 2026-12-24, under the decider's advance approval of the designs; the decider can overturn any of them before accepting this record.

- **Pipelines.** One Taskfile, and a thin wrapper for each forge. The wrapper holds the trigger, the identity, the permissions, the runner, the approval and the platform's own provenance; the rest is a task. On Cloud Build the image push stays in the wrapper, because [an image pushed by a step gets no provenance](https://docs.cloud.google.com/build/docs/securing-builds/view-build-provenance).
- **Three jobs, each with its own identity.** *Build* runs the product's code and pushes the images. *Check* makes the SBOM and scans. *Sign* packages and pushes the chart with the digests, signs and stores the evidence; it uses neither the product's services nor their dependencies (c), and only its identity opens the signing key. It does run `Taskfile.yml` and `ci/` of the product's repository, next to the key, so **the platform team is the required owner of those files and of the wrappers** (c). To take the scripts of Sign from the platform's tools image is stronger, and not built. On GitHub the identity of **each** job is [an environment of its own](https://docs.github.com/en/actions/reference/security/oidc), [limited to release tags](https://docs.github.com/en/actions/reference/workflows-and-actions/deployments-and-environments), because repository and tag are the same for every job of a run. The wrapper names the three, and the offline check refuses a job without one; the limit to tags and the trust condition of the cloud are settings that no forge has tried. On Cloud Build the three are separate builds with separate accounts, the next started by [the message that ends the one before](https://docs.cloud.google.com/build/docs/subscribe-build-notifications).
- **Pinning.** Actions by [full commit SHA](https://docs.github.com/en/actions/reference/security/secure-use), images and tools by digest. The same page says that a lockfile supersedes SHA pinning; it is not used until its release status is confirmed. For Azure Pipelines tasks no digest was found, only [a full version](https://learn.microsoft.com/azure/devops/release-notes/2020/pipelines/sprint-175-update#features), which Microsoft recommends only as a temporary workaround, so few and built-in ones are used.
- **Identity.** Federation instead of stored keys, on [GitHub](https://docs.github.com/en/actions/how-tos/secure-your-work/security-harden-deployments/oidc-in-azure), on Azure Pipelines with [the Entra issuer](https://learn.microsoft.com/azure/devops/pipelines/release/configure-workload-identity?view=azure-devops#azure-devops-issuer-deprecation), and towards [Google Cloud](https://docs.cloud.google.com/iam/docs/workload-identity-federation-with-deployment-pipelines). For Azure DevOps Server none was found: a recorded exception.
- **Untrusted pull requests** must get no secret, no cloud identity and no push right. `pull_request_target` is not used. GitHub withholds secrets [from forks](https://docs.github.com/en/actions/reference/workflows-and-actions/events-that-trigger-workflows); for a branch of the same repository, the usual case of a private product, no source was found that says so. Therefore no secret is kept at the level of the repository or the organisation, only in environments limited to a branch or to tags. Two more settings have to be made, because neither is a given: the default token of GitHub Actions [read-only](https://docs.github.com/en/organizations/managing-organization-settings/disabling-or-limiting-github-actions-for-your-organization), and the job authorization scope of Azure DevOps [limited to the project](https://learn.microsoft.com/azure/devops/pipelines/process/access-tokens?view=azure-devops#job-authorization-scope). Without the second every YAML job can reach any repository of the organization.
- **Build once.** A tag builds the whole product, patch builds too (c). The price: a new signature, SBOM, scan and evidence for every service at every patch. In return every digest of a release comes from one commit, and no rule has to decide what is unchanged. No official guidance was found on this point.
- **Signature.** Images, chart, SBOM and provenance are signed with a key that stays in Key Vault, Cloud KMS or OpenBao, [which Cosign supports](https://docs.sigstore.dev/cosign/key_management/overview/), without a transparency log. The policy holds the public key. A second key signs snapshots and is accepted in DEV only. **To replace the key of the images** ([ADR 0017](/adr/0017-recovery-of-the-platform.md)): list the digests that run, check each against the locked evidence, sign them again, add the new public key to the policies, and only then remove the old one, so that a restart always finds a good signature. This order is an inference and was not tried.
- **Two kinds of signature, one model.** The GnuPG key of the release workflow signs the tag: what to build. The Cosign key signs the digest: our pipeline made it. The GnuPG key of the release writer signs the release file: this tenant runs it. Argo CD [verifies GnuPG signatures on Git only](https://argo-cd.readthedocs.io/en/stable/user-guide/source-integrity-git-gpg/), so **the release writer verifies the Cosign signature and the provenance of the chart and of every image, and the scan of every image, before it commits**. The task for it exists; the writer did not call it on 2026-12-24.
- **SBOM and scan.** SPDX, made by Trivy. A Critical or High flaw that has a fix stops the build. An exception has [an end date](https://trivy.dev/docs/latest/configuration/filtering/), a reason and a ticket: at most 30 days for Critical and 90 for High (chosen here; no source gives a figure). Releases under patch are scanned again every day. Admission does not check vulnerabilities, so that a new finding never stops a healthy service from restarting.
- **SLSA level** ([v1.2](https://slsa.dev/spec/v1.2/build-track-basics)), stated for what it is. Our own provenance is **Build L1** on every forge, because the job signs it and not the platform. GitHub Enterprise Cloud adds its attestation, which GitHub rates [Build L2 of SLSA v1.0](https://docs.github.com/en/actions/concepts/security/artifact-attestations). Google states [level 3](https://docs.cloud.google.com/build/docs/securing-builds/view-build-provenance) for Cloud Build, not claimed here until a real build is read; [private pools](https://docs.cloud.google.com/build/docs/securing-builds/use-provenance-and-binary-authorization) give none unless it is asked for. Azure Pipelines, GitHub Enterprise Server and Azure DevOps Server stay at L1.
- **Admission.** A Kyverno [`ImageValidatingPolicy`](https://kyverno.io/docs/policy-types/image-validating-policy/) in tenant namespaces asks for a digest, our signature and our provenance; a second policy admits images only from the product's repository and the approved mirror, and refuses an image mounted as a volume, signed or not. Kyverno 1.20.0 takes a provenance for a signature, so the policy also asks for the type of a Cosign signature. It does not read the repository named in the provenance, because that content is not in Kyverno's memory; `verify:release` reads it. The policies cover only namespaces with the label `tenant.cad/env`, which this repository's tenant chart sets. In an **outage** of Kyverno, new Pods [are refused](https://kyverno.io/docs/installation/) and running ones go on; production has three replicas. **An orderly stop does the opposite**: scaled to zero, Kyverno deleted its own webhook configuration and an unsigned image was admitted (proof of 2026-12-24). So it is never scaled to zero, and an alert watches the replicas and the webhook configuration. With the registry down, a digest verified in [the last 60 minutes](https://kyverno.io/docs/installation/customization/) is admitted and any other refused; in the proof, with a memory of 2 minutes, this covered the attestation too. That replicas share the memory is UNVERIFIED. Deleting the webhook configuration by hand also opens the gate: two people, on record.
- **Evidence.** One bundle per build with a signed index, whose hash the signed release commit is to name. On 2026-12-24 the bundle holds digests, test results, SBOM, scan, exceptions and the content of the provenance. **It does not hold the signatures of images, chart and attestations, which are in the registry only, nor the fix list, the authors and who cut.** It goes to storage that [not even an administrator can change](https://learn.microsoft.com/en-us/azure/storage/blobs/immutable-storage-overview), or [its counterpart on Google Cloud](https://docs.cloud.google.com/storage/docs/bucket-lock), and to Ceph RGW with Object Lock, [set when the bucket is created](https://docs.ceph.com/en/latest/radosgw/s3/bucketops/), when the forge is on premises. The period starts at 30 months: the 24 of ADR 0009 plus the life of a release; legal counsel is asked before the lock (c). A lock can be lengthened, [on Azure five times for a container](https://learn.microsoft.com/en-us/azure/storage/blobs/immutable-storage-overview). The evidence custodian of [ADR 0008](/adr/0008-operator-access-to-tenant-data.md) administers it. Logs reach it from the first day through an unlocked landing store and a copy, because a GitHub stream straight into a locked store is UNVERIFIED. **Most log sources are off until switched on**, those of [Key Vault](https://learn.microsoft.com/en-us/azure/key-vault/general/monitor-key-vault), [Cloud KMS](https://docs.cloud.google.com/kms/docs/audit-logging), [OpenBao](https://openbao.org/docs/audit/) and [RKE2](https://docs.rke2.io/security/hardening_guide) among them; the chapter lists each. A source that goes silent raises an alert.
- **OCI registry.** ACR on Azure, Artifact Registry on Google Cloud, SUSE Private Registry on premises (c). Upstream Harbor on premises is a declared deviation for a site without regulated tenants: 40 points less, no vendor to call, the same stores to run, and no subscription to pay. A copy between registries takes the signatures along and is verified again on arrival: between two local registries `oras cp --recursive` did it, while `crane copy` and `cosign copy` lost the signatures. **A second copy of the images in use, with their signatures, lies outside the provider**, beside the archive of [ADR 0017](/adr/0017-recovery-of-the-platform.md): decided, not built.
- **Language packages.** The forge's registry where it covers the languages, as [ADR 0011](/adr/0011-repository-strategy.md) says; otherwise Azure Artifacts. A forge on premises other than Azure DevOps Server is not settled.
- **Release workflow.** With an identity of its own, whose keys sit in an environment limited to `main` with the release approvers as required reviewers, it computes the number, signs the tag, opens and closes release branches, and copies fixes. **It never judges the fix list and does not look for its signature.** A person decides the cut, confirms the number, signs the list, resolves conflicts and approves.

**How the scores read.**

- Signing: Cosign with a KMS key 425, private Sigstore 335, Notation with Artifact Signing 315, GitHub attestations alone 305, Notation with Key Vault 290. Public keyless has 375 and fails the gate on public logs. The scores are those of the design, before the proof. The proof showed signing without a service; had it failed, the first would have 335, equal to a private Sigstore. It also showed the check of the attestation at admission, which would raise the first to 465.
- Admission: Kyverno 385 (445 with what the proof showed), Kubewarden 280, policy controller 250, each platform's own 160.
- OCI registry: the split with SUSE Private Registry 380, SUSE Private Registry everywhere 380, the split with upstream Harbor 340, Harbor everywhere 340, zot 280. **A tie of the first two that the rule does not settle**, and of all four if SUSE's subscription earned nothing on operational gain (355 against 340). The split is chosen because on cloud pipelines and nodes need no stored secret, while [a Harbor robot account has one](https://goharbor.io/docs/2.16.0/administration/robot-accounts/), and because [high availability of the Harbor engine](https://goharbor.io/docs/2.16.0/install-config/harbor-ha-helm/) needs a database, Redis and shared storage. The cloud registries alone have 395 and cannot serve tenants on premises.
- Language packages: Azure Artifacts 380, Nexus Pro 335, Nexus Community 310, Forgejo 295. With one cell read a level lower Azure Artifacts has 350, a tie that Nexus Pro would win on exit cost.
- Evidence store: write-once cloud storage 440, Ceph RGW everywhere 335, log stores 290 (scored on Azure's, the weaker of the two clouds; 380 if Google's lockable log bucket were scored alone on that criterion), forge records 260, Git 250. SeaweedFS has 380 and RustFS 320, but ADR 0003 found no support path for them. **SeaweedFS is thus above Ceph RGW on this sheet**, because its lock is described; Ceph stays because the platform runs it and has passed the gate, on condition that the test of its lock succeeds.

### Consequences

- Good, because in a covered tenant namespace an image under the product's name starts only with our signature and provenance, and any other only from the approved mirror. Shown on one local cluster; AKS, GKE and RKE2 were not tried.
- Good, because a stolen signing key alone cannot release anything, and a stolen writer's key can choose only what our pipeline signed. A stolen cut key needs the right to create tags, and then the approvals.
- Bad, because the cut key and the App's key are in the same workflow: who controls it can have a commit built and signed, and only the approvals are left.
- Good, because a site without a network verifies everything with a public key. Signing and verifying ran on a closed local network; no such site was tried.
- Good, because the evidence is meant to survive the forge, the registry and our own administrators.
- Bad, because it does not yet: with the registry lost, the signatures of images, chart and attestations are lost too, until the bundle holds them; and no locked store was tried.
- Bad, because the check of the provenance depends on the format: [an open defect](https://github.com/kyverno/kyverno/issues/19081) of Kyverno refuses attestations signed with a key and without a log in the older one. The Cosign 3 bundles used here were accepted in the proof, so the check at admission does not have to be left to the release writer alone.
- Bad, because Kyverno 1.20.0 takes a provenance for a signature, so the policy has to ask for the type of the statement as well.
- Bad, because a namespace without the label is not covered, and nothing reports it.
- Bad, because without a log a misuse of the key leaves no public trace. The key service logs each signature once that is switched on; comparing it every day with the builds is a proposal that nobody has tried (UNVERIFIED), and detects late. It may also miss a forgery: the fields listed for [Key Vault's log](https://learn.microsoft.com/en-us/azure/key-vault/general/logging) do not include the digest that was signed, and [Google's page](https://docs.cloud.google.com/kms/docs/audit-logging) does not say, so on Azure only time, caller and number can be compared. Kyverno labels the setting that skips the log [for testing only](https://kyverno.io/docs/policy-types/image-validating-policy/).
- Bad, because an outage of Kyverno stops new Pods of tenants, those of a failed node included, while an orderly stop, such as a scale to zero, lets every image in.
- Bad, because who gets a change to `Taskfile.yml` or `ci/` merged and tagged runs code in Sign, next to the key. The required owner makes that a decision of the platform team; it does not remove it.
- Bad, because a stolen writer's key can still choose an old signed build with known flaws.
- Bad, because images from the approved mirror are trusted for their place, and platform namespaces are not covered at first.
- Bad, because with every pipeline down no new fix can be built and signed.
- Bad, because a patch build signs, scans, documents and restarts every service, also those that did not change.
- Bad, because stored credentials remain: GitHub's audit stream on both clouds, [which offers federation only for Amazon S3](https://docs.github.com/en/enterprise-cloud@latest/admin/monitoring-activity-in-your-enterprise/reviewing-audit-logs-for-your-enterprise/streaming-the-audit-log-for-your-enterprise), the registry's robot accounts on premises, the App key and the cut key of the release workflow, the writer's keys of ADR 0012, and what Azure DevOps Server uses.
- Bad, because a locked period cannot be shortened, and names of authors and approvers stay in it.
- Bad, because evidence on the provider's storage departs from ADR 0003, which puts object storage on Ceph RGW everywhere.
- Bad, because Azure DevOps Server [has no audit log](https://learn.microsoft.com/en-us/azure/devops/organizations/audit/azure-devops-auditing?view=azure-devops), so its evidence is weaker whatever is chosen here.
- Bad, because if Ceph fails the test of its lock, evidence of a forge on premises has no approved store.
- Neutral, because this record asks for changes to ADR 0003 and its chapter (registry, object storage, Harbor's licence), ADR 0004 (the policy joins the base), the chapter of ADR 0010 (the manual steps) and ADR 0012 (the writer's checks, the hash in the commit). They were accepted as proposals to apply at build time (c). On 2026-12-24 the texts of those documents carry them; the checks of the writer and the hash in the commit are not built.

### Confirmation

The normal cluster run below is of 04:05 on 2026-12-24, with the policies as they are now. The run of the failures is of earlier that night, before the label `tenant.cad/env` and the refusal of image volumes, and was not repeated.

- `task ref:pipelines`, on the machine `cad`. Run on 2026-12-24: exit 0, 40 assertions passed, 189 s. **First check: Cosign signs and attests with a key and no outside service, and the image is admitted.** Then: an unsigned image, one signed with another key, a moved tag, a missing provenance and a snapshot outside DEV are refused with the policy's own message; a copy in a second registry verifies there; the signing network does not reach the four outside addresses tried.
- `task ref:pipelines-failures`, on request. Run on 2026-12-24: exit 0, 13 assertions passed, 329 s. Registry stopped, Kyverno in an outage and scaled to zero, webhook configuration deleted, key removed.
- `task pipelines:check`, offline. Run on 2026-12-24: exit 0, 110 tests passed, in 31 s. Since that day it is part of `task verify` and of the CI workflow. It covers pins, the right to sign in one job only, a different client id, service connection or account per job, an environment for each job on GitHub, steps that are not a call of a task, what surrounds a step (shell, folder, variables, the code checked out), the same tasks in the three wrappers, exceptions with a valid date, the release workflow on throwaway repositories, a changed file in an evidence bundle.
- Azure Pipelines and Cloud Build files are checked against a schema only. No forge, cloud service, locked store or platform provenance is exercised.
- Before the evidence store is locked: an attempt to delete, overwrite and unlock a record, on Ceph RGW above all, on a throwaway bucket, for which [a bypass was reported](https://bugzilla.redhat.com/show_bug.cgi?id=1989752).
- `task content:lint` passes on this ADR.

## Pros and Cons of the Options

### Cosign with a key in a key-management service

- Good, because, a maintainer says, [an empty signing configuration and a local key](https://github.com/sigstore/cosign/issues/4831) need no outside service, which the proof confirmed, and another key service changes one address.
- Bad, because a key has to be guarded and rotated, and a signature carries no trusted date.

### Cosign keyless on the public Sigstore

- Good, because there is no key, and the signature names the pipeline.
- Bad, because [it uses the public services by default](https://raw.githubusercontent.com/sigstore/cosign/main/CHANGELOG.md), which publishes names and needs the internet.

### A private Sigstore

- Good, because it gives identities instead of keys and publishes nothing.
- Bad, because it is [several services and a trust root to distribute](https://documentation.suse.com/cloudnative/admission-controller/latest/en/howtos/policy-servers/05-private-sigstore.html).

### Notation, with Key Vault or Artifact Signing

- Good, because it is [Microsoft's path](https://learn.microsoft.com/azure/container-registry/container-registry-content-trust) and Kyverno verifies it.
- Bad, because it adds certificates, or [an account with an identity validation](https://learn.microsoft.com/azure/artifact-signing/how-to-renew-identity-validation), and the documented services are Azure's.

### GitHub artifact attestations alone

- Good, because the platform signs, at Build L2, with no key.
- Bad, because they are [not supported on Enterprise Server](https://github.com/actions/attest), nor on other forges.

### Kyverno

- Good, because it already runs, refuses in an outage, and checks signatures and attestations.
- Bad, because its availability is ours to keep, an orderly stop opens the gate, it takes a provenance for a signature unless the policy asks for the type, and because of the open defect in the older format.

### Sigstore policy controller

- Good, because it is [the way GitHub documents](https://docs.github.com/en/actions/how-tos/secure-your-work/use-artifact-attestations/enforce-artifact-attestations) for its attestations.
- Bad, because it is a second controller and [refuses bundles signed with a key](https://github.com/sigstore/policy-controller/issues/1958).

### Kubewarden, on every target

- Good, because SUSE supports it with Rancher.
- Bad, because [its page on signatures](https://documentation.suse.com/cloudnative/admission-controller/latest/en/reference/spec/host-capabilities/02-signature-verifier-policies.html) does not mention attestations.

### Each platform's own admission

- Good, because Binary Authorization is managed by Google.
- Bad, because there are three policies to keep equal, and those of [GKE](https://docs.cloud.google.com/binary-authorization/docs/deploying-containers) and [Azure](https://learn.microsoft.com/azure/governance/policy/troubleshoot/general#add-on-for-kubernetes-general-errors) admit what they cannot check.

### Provider's registry on cloud, SUSE Private Registry on premises

- Good, because no registry of ours is on the path of a Pod on cloud, no push secret is stored there, and [each release has 18 months of support](https://documentation.suse.com/en-us/cloudnative/suse-private-registry/html/private-registry/pr-relnotes.html).
- Bad, because there are three products to know, and it needs [Rancher Suite or an add-on to Rancher Prime](https://www.suse.com/c/suse-private-registry-harbor), whose price was not found. ACR does not list signatures [when encrypted with a customer's key](https://learn.microsoft.com/azure/container-registry/container-registry-tutorial-sign-build-push#sign-a-container-image-by-using-the-notation-cli-and-key-vault-plug-in).

### Provider's registry on cloud, upstream Harbor on premises

- Good, because it is the same engine without a subscription.
- Bad, because there is no vendor to call, and it scores 40 points less.

### SUSE Private Registry, Harbor or zot everywhere

- Good, because one product serves every target. Harbor is [a graduated project](https://www.cncf.io/projects/harbor/) under Apache 2.0.
- Bad, because the team runs a stateful service on every cloud; [zot](https://www.cncf.io/projects/zot/) is a sandbox project.

### The cloud registries alone

- Good, because there is nothing to run.
- Bad, because they do not serve a cluster on premises without a network.

### Azure Artifacts, Nexus, Forgejo

- Good, because each covers NuGet, npm and Python. Azure Artifacts is a service and also part of [Azure DevOps Server](https://learn.microsoft.com/azure/devops/artifacts/start-using-azure-artifacts?view=azure-devops).
- Bad, because Nexus Community [stops taking components above its limits](https://help.sonatype.com/en/usage-center.html), the price of Nexus Pro was not found, and no support path was found for Forgejo.

### Write-once cloud storage, with Ceph RGW on premises

- Good, because on cloud the lock binds administrators too, and GitHub streams its audit log to the same storage services.
- Bad, because there are two products, and Ceph [lists its lock modes without describing them](https://docs.ceph.com/en/latest/radosgw/s3/bucketops/).

### Ceph RGW everywhere, log stores, forge records, Git

- Good, because Ceph is already the platform's object store, and the forge's records need no export.
- Bad, because Log Analytics data [can be purged](https://learn.microsoft.com/azure/well-architected/service-guides/azure-log-analytics#security), GitHub Enterprise Cloud keeps 180 days and Azure DevOps Services 90, and an administrator can rewrite a Git repository (inference). On Google a log bucket [can be locked for good](https://docs.cloud.google.com/logging/docs/buckets), for [up to 3,650 days](https://docs.cloud.google.com/logging/quotas), but it holds only what goes through Cloud Logging.

### SeaweedFS or RustFS

- Good, because [SeaweedFS](https://github.com/seaweedfs/seaweedfs/wiki/S3-Object-Lock-and-Retention) describes a lock that not even root can lift.
- Bad, because ADR 0003 found no support path for either, it would be one more store to run, and [early builds of RustFS](https://github.com/rustfs/rustfs/issues/1509) had reports of locked objects deleted.

### Rebuild every service, or carry over a digest

- Good, because a full rebuild gives one commit and one bundle for a release; carrying over changes less in the cluster.
- Bad, because [builds are not identical by default](https://github.com/moby/buildkit/blob/master/docs/build-repro.md), so every service needs new signature, SBOM, scan and evidence; carrying over ships old code when a change is missed.

## More Information

- Chapter: [Pipelines and supply chain](/02-delivery/pipelines-supply-chain.mdx). Runnable piece: `reference/pipelines/`, results in its `RESULTS.md`.
- Related: [ADR 0003](/adr/0003-agnostic-or-native-per-capability.md), [ADR 0004](/adr/0004-tenancy-model-and-compute-isolation.md), [ADR 0008](/adr/0008-operator-access-to-tenant-data.md), [ADR 0009](/adr/0009-tenant-release-rings-and-version-policy.md), [ADR 0010](/adr/0010-trunk-based-release-flow.md), [ADR 0011](/adr/0011-repository-strategy.md), [ADR 0012](/adr/0012-packaging-gitops-and-promotion.md).
- Rules considered, as technical support and not legal advice: the DORA technical standard asks for [change logs protected from tampering, with a period the entity sets](https://eur-lex.europa.eu/eli/reg_del/2024/1774/2024-06-25/eng/pdf); the [Cyber Resilience Act](https://eur-lex.europa.eu/legal-content/EN/TXT/PDF/?uri=OJ:L_202402847) asks, for products in scope, for an SBOM, and for technical documentation kept and security updates available for at least 10 years; [NIST SP 800-218](https://nvlpubs.nist.gov/nistpubs/specialpublications/nist.sp.800-218.pdf) asks to archive each release with its provenance.
- For the decider: whether the product is in the scope of the Cyber Resilience Act, which would lengthen the period; who the evidence custodian is, with a check on personal data before the lock. Neither blocks the local proof, where nothing is locked.
- Revisit when:
  - a new version of Kyverno or Cosign fails the proof, or the defect in Kyverno is corrected;
  - a product is public, and a public log is wanted (keyless);
  - every product is on GitHub Enterprise Cloud and no site is without a network (the platform's attestations at admission);
  - a customer or a rule asks for SLSA Build L3 by name;
  - a tenant forbids the provider's registry or storage;
  - ADR 0003 scores its capabilities again.
- UNVERIFIED: whether several replicas of Kyverno share its memory; whether Ceph's lock holds on the version in use; a GitHub stream straight into a locked store; the comparison of the key service's log with the builds; logs of admission refusals on AKS and GKE; Azure Pipelines towards Google Cloud, on which the two vendors' pages do not agree; how each forge gives a job the approver's name; signatures listed by Artifact Registry; the level Cloud Build writes; Kyverno on GKE Autopilot; GitHub's L2 with self-hosted runners; the prices of SUSE Private Registry and Nexus Pro.
