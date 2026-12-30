---
doc_type: adr
title: Packaging, GitOps and promotion, with signed release files and two Applications per tenant
status: proposed
date: 2026-12-23
deciders: Massimiliano La Puma
---

# ADR 0012: Packaging, GitOps and promotion, with signed release files and two Applications per tenant

## Context and Problem Statement

A product is released as a whole, with one version number, and the same artifact digests go through DEV, TEST, PREPROD and PROD on AKS, GKE and RKE2 with Rancher. [ADR 0009](/adr/0009-tenant-release-rings-and-version-policy.md) gives each tenant a release file and leaves its place, its writer and the tools to this section. [ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md) keeps one signed file per tenant, written only by `tenant-manager`, and assumes Argo CD until this section decides. The question is how a product is packaged, which tool applies it, how a build moves from one environment to the next, and where the release files live.

## Decision Drivers

- No unverified value of a tenant or of a release reaches a tenant, and a suspension cuts access as completely as possible.
- A change to the product's chart follows the rings, like any other change of the product.
- One immutable reference for a whole build, from DEV to PROD.
- The contract of ADR 0009: order, waits, windows, holds, approval, evidence.
- The same way of working on AKS, GKE and RKE2, air-gapped sites included.
- The five criteria of [ADR 0003](/adr/0003-agnostic-or-native-per-capability.md) for the engine and the secrets: operational gain 25, exit cost 30, availability on-prem 15, open standard 15, licence and support 15. A difference of 15 points or less is a tie, and a leader that is ahead only through cells without a source is not eligible.
- Provable on the local test bed at no cloud cost.

## Considered Options

- Packaging: a Helm chart as an OCI artifact; Kustomize in Git; Helm inflated by Kustomize; Helm with patches after rendering
- Engine: Argo CD self-managed; Argo CD with the Azure extension on AKS; Flux self-managed; Flux with the Azure extension; Rancher Fleet; Config Sync
- Promotion tool: a release writer of our own; Kargo; Argo CD Image Updater; GitOps Promoter; Cloud Deploy
- Topology: a hub per target with production apart; one hub for every target; an engine per cluster; a hub per target with agents. For the credential of an RKE2 cluster in a hub: a stored token; Google's Connect gateway
- Secrets: External Secrets with OpenBao; SOPS; Sealed Secrets
- Layout: two Applications per tenant, one for the platform's part and one for the product, with the chart revision taken from the release file; one Application per tenant, with the same; one Application with one chart revision for all tenants; one Application with a pinned release source
- Shape of the release files: one per tenant; one per ring and stamp, with a file per tenant for exceptions
- Approval of a promotion: in the pipeline, before a signed commit; a pull request, followed by a signed seal commit

## Decision Outcome

Chosen option: "Helm chart as an OCI artifact, applied by self-managed Argo CD from signed release files, with two Applications per tenant and a release writer of our own", because one digest names a whole build, a suspension takes the workload to zero in every tier, and a product's chart is applied with an account that reaches the namespace of its own tenant only.

**How the decision was taken.** On 2026-12-22 the decider accepted, with the words "ok vai", six numbered points and the minor choices of the design as a block, not one by one. Two of them go against what the decider was shown as recommended or scored:

- *One Application per tenant* (TR-D25 of ADR 0009 stands), against the author's recommendation of two. **This stood until 2026-12-26**, see below. Three conditions: each tenant's chart digest or version comes from its release file, and this is the first check of the local proof; the Git server refuses unsigned pushes where the forge can; the recovery procedure stays. The first check passed on 2026-12-23, first in a trial and then in the runnable piece, so the point stood.
- *The release writer*, against the scoring rule, which gives Kargo.

On 2026-12-23 the decider accepted, with the words "si si vai pure", three consequences that were not in that block (O1 to O3, as recommended) and the 16 changes to ADR 0006 and ADR 0009, put in one message with their known costs. This too was a block, not one by one, and the decider can overturn any line before accepting this record.

- *O1, approvals before production: six in all.* TEST and PREPROD have one approval each, next to the four steps in production. The cost: six for every release, every ordinary patch build and every change of configuration alone: at least 156 a year at 26 releases, each from a person who did not start the run, cut the release or write a commit in it. Not taken: TEST automatic after DEV, five and 130.
- *O2, the migration is a plain Job in a wave* instead of the `PreSync` hook of ADR 0009. The reason: after a lost tenant file a hook would wait for a credential that the same sync has yet to create, and a Job of ADR 0006 run as a hook blocked the deletion of its Application. The first was an inference when it was decided; the proof of 2026-12-23 confirmed it (the tenant did not run after 420 seconds) and showed a second case, a resume, where the hook ran before the role was allowed to log in. A suspension is not a reason, because it renders no migration. The cost: an accepted line of ADR 0009 changes, what ran with the hook had to be proven again (done in part on 2026-12-23; ADR 0009 lists what was shown again and what was not), and the later database topic is bound. A cost seen only in the proof: after the data of a failed migration was repaired, the Job needed 1186 seconds and a raised attempt, the hook 90 seconds; with `retry.refresh: true`, in a second run, the Job needed 42. With either form the product's part of a suspension waits for a migration that is running or being retried. Since the split the Job is in the product's Application, and the platform's part, which closes the login, does not wait for it. Not taken: keep the hook.
- *O3, `tenant-manager` may start a sync in a closed window* of a premium tenant, used for a suspension or a purge only; a resume or a tier change waits for the window. The reason: TR-D25 has a manual sync "by the control plane". The cost: a write right on Applications for a component that until then could only read them; the limit to two uses is in its code and not in the right; and a sync also applies a release that is waiting. Since the split it is up to two syncs, one for each Application. Not taken: a named person, on record.

**On 2026-12-26 the layout became two Applications per tenant**, the author's first recommendation. This was decided under the decider's advance approval of designs and not confirmed line by line.

*The reason.* With one Application both charts were applied with Argo CD's own account, which reaches the credentials of every tenant. Only checks of the content kept a product's chart away from them. Argo CD chooses the account by [the project and the destination of an Application](https://github.com/argoproj/argo-cd/blob/v3.6.7/docs/operator-manual/app-sync-using-impersonation.md), not by the source. So an account that fits a product needs an Application of its own.

*The three flaws* for which two Applications had been turned down, and what answers each:

- *A lost tenant file left the workload without its guardrails.* The denial of the network, the quota, the limits and the product's account now outlive the platform's Application, and the product's Application deletes what it made.
- *A purge met open sessions.* A purge now starts only when the suspension is applied in both Applications and no Pod is left. A Job of the tenant chart ends the sessions that are still open at the server.
- *The two parts had to agree on the cluster.* Both take it from the same verified tenant file.

*Settled with it*: impersonation may be used although Argo CD calls it beta; a tier change of a tenant with a product is refused until a piece of its own is built; a purge waits for the last Pod, with no way round, and the service may list Pods in the tenants' namespaces; the sample `reference/gitops-promotion/` keeps one Application, because it proves the generator, the writer and the signatures, which did not change.

This record is proposed. **It changes ADR 0006 and ADR 0009**: the 16 changes were written into them on 2026-12-23, and 10 of them replace, narrow or widen a rule already accepted. What they ask of `tenant-manager`, of the tenant chart and of the ApplicationSet was built the same day in `reference/control-plane`, `reference/charts` and `reference/gitops`, except a second management cluster.

**What has run, with one Application for each tenant.** On 2026-12-23, on one local cluster with Argo CD v3.6.7: first a throwaway trial of the generator, then the runnable piece, `task ref:gitops-promotion`, which exited 0 with G1 to G11 passed (`reference/gitops-promotion/RESULTS.md`). It has a small stand-in product with a workload and a migration, a script in the place of `tenant-manager`, a stand-in tenant chart, and one Argo CD for two hubs. It confirmed the mechanism and changed four expectations:

- *A suspension does not end a statement that is running.* A workload with 20 sessions, idle between short statements, went to no Pod and no session. A long statement was still running 60 seconds after its Pod had ended, with logins already refused; it can also be a write, and it blocks the drop of the database in a purge.
- *A sync that is being retried keeps the commits it started with.* A suspension committed after three failed attempts was applied after 1089 seconds; with `retry.refresh: true` in the ApplicationSet, after 100. The sample and the platform's ApplicationSets set it since 2026-12-23. **Since 2026-12-27 the products' ApplicationSets retry five times instead of ten.** After a refused migration every retry repeats the old chart and can only fail, and the returned file waits behind it. Five pauses add up to 270 seconds, ten to 870 (arithmetic; not measured yet). The price: a fault of the registry or of the API server that lasts longer leaves the product unsynced until the next commit, or until a person sends the build again. The platform's ApplicationSets keep ten.
- *After a seal* a waiting suspension was applied after 805 seconds; with `retry.refresh: true`, in the second run, after 98. The ApplicationSet had recovered after 33 seconds in that run and after 817 in an earlier one.
- *The product chart refuses a tenant file with a key that it does not know*, which stops the product's updates: a new field of the tenant file has to be accepted by every product chart in use first (inference).

`tenant-manager` and the real tenant chart ran on 2026-12-24 (`task ref:control-plane`, exit 0, `reference/control-plane/RESULTS.md`), and again on 2026-12-25, commit `edcf920`, with the fence as it was then. **All these runs are of the layout before the split**; those with two Applications, of 2026-12-26 and 27, are under "Confirmation". Its slow and failure cases passed on both days (`task ref:control-plane-failures` or its script): a tenant held by a closed window, the one sync that the service may start, no purge before an applied suspension, a purge and a tier change that a statement or a connected product did not block. The windows were set on a standard tenant in `test`. Not exercised: with that service, a release to production and the window of a premium tenant; every forge; several hubs or clusters; every cloud.

**What [ADR 0014](/adr/0014-schema-change-and-rollback.md) asked for is built since 2026-12-27**, in the release writer, the sample product chart, the tenant chart and the control plane: the limits and exit codes of the migration; commits of at most 10 active tenants, with none after a failure; one release at a time; the build before back for a refused tenant; and one database login for each release, which reaches the tenant through its tenant file and not through the release file. It ran on the cluster on 2026-12-30, with one or a few tenants at a time; groups of ten have run in tests only. Not built: the way back from a withdrawn build, and a CronJob for long work in the sample chart; `reference/database-releases/` has one.

- **Package.** One Helm chart per build, with the version of the product, kept in the product repository. The chart holds the image digests, names images only by digest and only from the product's repositories or the mirror of approved images ([ADR 0013](/adr/0013-pipelines-and-software-supply-chain.md)), and it is [referenced by digest](https://helm.sh/docs/topics/registries/).
- **Engine.** Argo CD, pull, self-managed on every target. It scores 390, like Flux, so the topic alone decides: ADR 0006 asks to verify a commit [and all its ancestors](https://argo-cd.readthedocs.io/en/stable/user-guide/source-integrity-git-gpg/), while Flux documents [the head and the tag](https://fluxcd.io/flux/components/source/gitrepositories/), and Argo CD is already proven here (`reference/control-plane/RESULTS.md`).
- **Release files.** One per tenant and product, as in ADR 0009, in `<product>-releases` for DEV, TEST and PREPROD and in `<product>-releases-prod` for production. The release writer is the only writer, with a key for each repository. `<product>-environments` keeps the configuration, changed by pull request; the writer copies it, with its commit, into the release file. The Git server has to refuse, on `main` of both release repositories, every file but the release files and the record of the steps: with a signed `.argocd-source.yaml` Argo CD v3.6.7 applied an object of the author's choice (2026-12-23), as ADR 0006 records for the tenants repository. The tenant file and the release file are read before the chart's own values, so that they cannot override them, and the chart's schema refuses other keys. The runnable piece has both rules, for a plain Git server.
- **Two Applications.** `tenant-<id>` applies the platform's tenant chart with the values of the tenant file, in the project `tenants`. `tenant-<id>--product` applies the product chart with the values of the tenant file and of the release file, in the project `products`, whose only destination is the namespaces `tenant-*`. For the second one the generator merges the two repositories on environment, identifier and generation, which are flat fields of both files, and supplies the cluster and the chart digest. A tenant without a release file gets an empty placeholder chart, so its second Application is always there: a missing one would mean both "nothing runs" and "not made yet". The placeholder fails if a release file for that very tenant and generation is there, so that a waiting release is seen. The product's migration is a plain Job in a wave before its workload (O2). It has the limits and exit codes of ADR 0014; work whose length depends on the data runs in a CronJob of the product chart. The sample chart has the deadline, the two retries and the exit codes; the CronJob is in `reference/database-releases/`. The writer refuses a chart whose Job has no deadline, or one of more than 1,800 seconds.
- **The order between the two.** Waves do not reach from one Application to another. *Closing* needs no order: one commit, and each part follows by itself. *Opening* takes two signed commits. The first tenant file says `productWaits: true`, with which the product chart renders no Pod and no Job. `tenant-manager` takes the field out when it has seen the platform's part applied at that very file. A second lock needs no service: the Secret with the database credential exists only for an open tenant and is made after the provisioning Job, and [a container does not start before its Secret is there](https://kubernetes.io/docs/concepts/configuration/secret/). With one login for each release this holds for the migration Job as well: it refers to the Secret of its own release, so it cannot run before that login is there.
- **What keeps a product's chart in its place.** Three borders, one behind the other.
  - *The account.* Argo CD writes the product's Application as `product-deployer`, an account of the tenant's namespace, with five verbs on eight kinds there and nothing elsewhere. This is Argo CD's impersonation, [beta since v3.5.0 and still beta in v3.6.7](https://github.com/argoproj/argo-cd/blob/v3.6.7/docs/operator-manual/app-sync-using-impersonation.md): the API is called stable, details may change. It is one setting for all Applications, so every project has to name an account. Without one a sync fails, but a deletion runs with the controller's own rights (read in Argo CD's source). A test over all project files looks for that.
  - *`product-fence`*, an admission policy for that account. Rights know kinds, not names or contents. So the policy lets it touch only objects with the tracking id of its own Application, and refuses a Service reached from outside, an owner, a finalizer, a hook, a sync option, a priority, and a Pod that runs with an account of the platform.
  - *`tenant-fence`*, for what Argo CD writes with its own account. It stays for the platform's Application, which writes where the credentials of all tenants are, from a repository that is not verified: every object has to be what the tenant chart makes, field by field. It has no rule for a product any more. **If impersonation is switched off, a product's objects arrive as the controller's and are refused, not let through.** The policy on deletions lets Argo CD delete only what has a tracking id, and never a tenant's database. `FailOnSharedResource=true` in the ApplicationSets makes a sync fail before it writes over an object of another Application (read in Argo CD's source).
  - *What none of them stops*: a product that harms its own tenant within its own objects, or mounts any Secret of its namespace; the operators, the administrators, or whoever may change the platform's repository. `tenant-fence` is tied to the fields that one version of CloudNativePG fills in. The files are in `reference/gitops/fence/`.
- **Tenants that exist** are changed over, one hub at a time, by a script with a plan, an apply and a way back (`reference/gitops/split/`). It moves Argo CD's tracking id on exactly the product's objects while the hub is shut, so that nothing is made anew and no migration runs a second time. Two things come before everything else: the fence of the change-over, because the old one refuses the new tenant chart and the new one refuses a product in the tenant's Application; and the sync windows of the project `tenants`, written into `products` too. While the hub is shut nobody can suspend a tenant. The steps are [in the chapter](/02-delivery/packaging-gitops.mdx#changing-over-a-hub-that-runs).
- **Hub and cluster.** Each `tenant-manager` has a tenants repository of its own, and a hub reads only that one. The destination of both Applications is the field `cluster` of the tenant file. In a hub apart from its tenants' cluster the projects and the policies have to name accounts that exist in that cluster, and the hub's identity needs the right to impersonate: UNVERIFIED on AKS, GKE and RKE2. **A tenant that changes cluster inside one hub is not designed**, and no way round exists by hand, because `tenant-manager` is the only writer of the file. A tenant that moves to another hub ([ADR 0018](/adr/0018-moving-between-providers.md)) keeps its build: the release writer writes nothing for it during the move, and its first release file at the target has the chart digest that its tenant file names. If the hub has no signed record of that digest, this tenant is skipped with an alert and the others go on. Until ADR 0006 is completed there is no upgrade to premium on a dedicated cluster and no rebalancing between stamps.
- **Suspension and purge.** One commit closes both parts, in no order: the product chart takes every workload to zero, and the tenant chart closes every login of the tenant or puts the premium server to sleep. The login may close first; the product then logs errors for a moment. A suspension counts as applied only when it is applied in both. The writer does not advance a tenant that is not active; after a resume, or once a refusal is cleared, it takes the tenant forward one release at a time, and from a withdrawn build it first goes back to that release's `previous`. A managed premium instance still answers whoever holds a credential. A purge is committed only after a suspension has been applied **and no Pod is left in the tenant's namespace**, because a namespace that ends takes its network policies away without waiting for Pods. There is no way round: a person ends the Pod. After 30 minutes the service reports the purge that waits.
- **From a build to its digests.** The chart of a version is the record of that build: it holds the commit and the image digests. The release file repeats version, commit and chart digest, and the writer refuses a mismatch. It does not name the release before it, which the pipeline's record of the build does, nor the logins, which are in the tenant file (ADR 0014). A tenant goes forward one release at a time, and only when the login of that release has been seen. A refused tenant gets back the build before, without an emergency, and no release is committed during a change of tier. **A product chart has to accept the three fields of the logins before a tenant gets a list**, because it refuses a file with a key that it does not know, also one that closes the tenant. So a patch build that accepts them comes first, and the pipeline tries it before it asks. For the images the writer built here compares one digest, that of the application: with several images the others are neither compared nor reported, and the check has to be extended first.
- **First, last and lost file.** A tenant becomes ready without a release file, with the placeholder in its second Application; the writer then adds the first one, never while the tenant file has `productWaits` or a change of tier, and removes the last one only after the signed commit of a completed offboarding. **A release file of another generation or environment removes the product of a running tenant** (seen in the trial), so the writer refuses to write one. A lost tenant file takes both Applications away. The denial of the network, the quota, the limits and the product's account stay until the namespace goes, so a Pod that is still ending has no network rather than an open one; the databases stay. The product's Application goes only after a running sync, and the retries of a failed one, have ended. The product chart may not hold a volume claim, which pruning would delete.
- **Promotion.** A person approves each step in the protected environment of the pipeline: TEST, PREPROD and four steps in production, six approvals in all (O1). A change of configuration alone takes the same steps; how it is carried for a build already in rollout is not designed. The job has to show the approver the difference and the evidence before the approval; this is not built, and the writer lists its files only afterwards. The approver did not start the promotion, did not cut the release and wrote no commit in it. The writer then verifies the signature and the provenance of the chart and of every image, and the scan result of every image ([ADR 0013](/adr/0013-pipelines-and-software-supply-chain.md); not built in the writer yet), checks the evidence for that digest, copies it to the active tenants of the wave, at most 10 in a commit and with no further commit after a failure (`promote` writes the first ten and `follow`, run again and again, the rest), and signs each commit, which names the approver and, once that check exists, the address and hash of the evidence index. A pull request is possible only with [a signed seal commit](https://argo-cd.readthedocs.io/en/stable/user-guide/source-integrity-git-gpg/) after the merge, because [the forge writes the final commit](https://learn.microsoft.com/azure/devops/repos/git/branch-policies?view=azure-devops); it is not chosen.
- **DEV.** Each merge sends a snapshot to DEV without a person; the writer accepts it there only.
- **State of the hubs.** A read-only job on a pipeline runner inside each management cluster tells the writer when a step is synced and healthy. The writer takes it as a file, the answer of `tenant-manager`'s list of tenants: from it it learns which build runs, which login is there, and which tenant gave a build back. How often that job runs is open. A disconnected site needs a writer of its own.
- **Critical fix.** As in ADR 0009, a named operator releases it at once, on record, and it is approved afterwards, by the end of the next working day. **It goes back one release at most, for the whole wave**, and what it took back nobody gets again without a new promotion or a newer build. A patch of the release before, once the next one is in rollout, is such an emergency too: it takes the newer one back at its step. An emergency does not reach every tenant: one that has no login for the older release, or whose owner has left while that build works as the owner, stays where it is, and the command and the commit name it. A build of a new release needs its login, in an emergency too, so a fix is a patch build of the running release wherever it can be. With the pipeline down the script runs offline with an emergency key that opens only with two people. The emergency key has one more use: the refusal of a move whose target is lost (ADR 0018).
- **Recovery.** After an unsigned commit in a **release** repository two people add a seal with the emergency key. After a seal or an offline release the writer refuses to work until a person runs `adopt`, which puts a commit of the writer on top. Argo CD does not resume at once: see "What has run". In a **tenants** repository a seal works only with the service's own new key, when that key is replaced: Argo CD accepted it, two people confirmed the new head, and the waiting suspension was applied (2026-12-25, F3 in `reference/platform-recovery/RESULTS.md`; the trial before it is [in the chapter](/04-business-continuity/platform-recovery.mdx#keys-after-a-theft)). The emergency key does not open that repository. With the service's key unchanged the foreign commit is removed, as ADR 0011 says, by moving the branch back by hand, and no procedure for it is written.
- **After a theft, and at a rebuild** ([ADR 0017](/adr/0017-recovery-of-the-platform.md)). *A stolen service key*: its id leaves both Argo CD projects at once and its push credential is withdrawn; two people read the history and take the thief's changes back; only then the seal by the new key. On the cluster a commit by the old key was refused **after** its id was out; what one does before that, and the withdrawal of the credential, were not tried. *An alert* on Argo CD's condition `ComparisonError`, during which `Synced` and `Healthy` stay on, next to that on the ApplicationSet (decided, not built). *A rebuilt hub starts with sync off for everything*, and it comes on only after the signed comparison (seen, P2 and P3). Sync is off in both projects; `tenants` opens first, and a product's window goes when its tenant is synced (seen with two Applications on 2026-12-27). *The platform's repository is signed and needs two reviewers* (decided, not built).
- **Topology.** A hub per target, with production on its own management cluster. It ties with an engine per cluster at 365, the tie rule does not settle it, and it is chosen because ADR 0006 already runs the engine and `tenant-manager` on a management cluster per target. Towards RKE2 the hub keeps a stored token; Connect gateway would avoid it and is not chosen, for the reasons given under the options.
- **Secrets.** External Secrets reading OpenBao, as in ADR 0003. No secret is stored in Git, encrypted or not.
- **Rollout inside a tenant.** A rolling update. Argo Rollouts is for services with enough traffic to measure; its rollback [does not touch Git](https://argo-rollouts.readthedocs.io/en/stable/FAQ/).

**How the scores read.**

- Packaging: Helm 380, Kustomize 290, Helm with later patches 260, Helm inflated by Kustomize 250. The critical flaw of December touches Helm and Kustomize alike. After the upgrade that fixes it, made on the test bed on 2026-12-22, the two have 410 and 350; in the reading worst for Helm 380 and 350, a lead that some weights reverse. Helm rests on one digest per build and one values file per tenant.
- Engine: Argo CD 390, Flux 390, each with the Azure extension 360; Fleet (390) and Config Sync (345) fail the gate on commit signatures.
- Promotion tool: release writer 345, Kargo 320, Cloud Deploy 285, Image Updater 225, GitOps Promoter 210. On the criteria where both have a source Kargo has 160 and the writer 140, so the writer is not eligible and **Kargo wins by the rule**. The writer is chosen on two judgements: Kargo would not replace our code for the train, the windows, the first and last file and the approver rule; and the files stay the same if Kargo comes later. Kargo's lead over Cloud Deploy, 35 points, is not robust either.
- Topology: hub per target 365, engine per cluster 365, hub with agents 315, one hub 255.
- Secrets: External Secrets 375, Sealed Secrets 315, SOPS 300.

### Consequences

- Good, because a suspension takes the workload to zero in every tier, which ended its idle database sessions in the proof.
- Bad, because it does not end a statement that is running, and nothing designed does: an administrator has to. At a purge a Job of the tenant chart ends the sessions of the tenant's role, with that role's own credential. `client_connection_check_interval` ended one such statement in the proof, set in its session; set on a tenant's role it has not been tried.
- Good, because the login of a suspended tenant closes without a wait for the product's sync, a migration and its retries included.
- Bad, because the workload goes to zero only when that sync has ended, without a limit until the migration has a deadline: about 18 minutes in the longest case of the proof that did not involve an unsigned commit, with one Application. Until then sessions that are open go on, writes included: closing the login refuses new ones only.
- Bad, because one unsigned commit among the release files stops the product's part of every tenant that the repository serves, in production on all three targets together, until two people seal it and for some minutes after. No release goes out and no workload goes to zero. The platform's part goes on, so a suspension closes the login or puts the premium server to sleep, but it does not count as applied, and no purge starts. In an incident a person ends the Pods and the open sessions by hand.
- Good, because one digest in a signed commit names the chart, and through it every image.
- Good, because a lost tenant file takes the workload away and leaves its guardrails: an outage, not a loss of isolation.
- Bad, because a premium tenant's window also delays the control plane's own changes, which pass by a recorded manual sync (TR-D25): `tenant-manager` may start one in each Application for a suspension or a purge only (O3), a right whose limit is in its code, although an admission policy narrows it to the revisions already compared, and a sync applies a waiting release too.
- Bad, because `ready` in ADR 0006 now includes the product: a tenant that is resumed or restored with a broken product becomes `failed`, and nothing tells the product's health from the tenant's.
- Bad, because a window has to hold both Applications by name, `tenant-<id>` in `tenants` and `tenant-<id>--product` in `products`. If they differ, a release can reach the product outside its window, and the service only warns.
- Bad, because a tenant with a product cannot change its tier until a later piece is built. For a product that names its server as a constant, like the sample here, the change used to end without a database while the tenant showed `ready`. An installation whose product reads the mounted Secret again could change tier before, and has to wait.
- Bad, because the border between a product and the platform rests on a feature that Argo CD calls beta. Switched off or broken, it closes: the product's sync fails or is refused. The one gap is the deletion in a project that names no account.
- Bad, because there are twice as many Applications, and what they cost in memory and time is not measured; and because every opening of a tenant takes one signed commit more.
- Bad, because `tenant-manager` can take a state that is in order for one that is not (that it waits is read in its code, not run). A release that is refused before it wrote anything, and is then taken back, leaves the product's Application `Synced` beside a failed operation, and the service counts that as not applied. A later change of the tenant that gives the product nothing to sync would then wait until its deadline. A new release or a sync by hand should clear it; that was not tried.
- Neutral, because `tenant-manager` and the tenant chart support release files since 2026-12-23 and two Applications since 2026-12-26, outside the runnable piece of this record: the environment field, the check of a suspension before a purge, the held state, the refusal of a change of `cluster` and the product's digest. The held state ran on the cluster on 2026-12-24.
- Bad, because the platform's tenant chart is still read from `main`, unsigned, for all tenants: a change to it reaches every tenant of a hub at once and skips the rings. The signature and two reviewers are decided and not built (ADR 0017).
- Bad, because the rule on files sits in each forge and was exercised on none. UNVERIFIED: that a forge can allow only a list of paths, and that the writer's own identity cannot bypass the rule; where it can, whoever holds the writer's credential and key can have any object applied that the project allows.
- Good, because a product's chart cannot make, change or delete an object of the platform or of another tenant, whatever the release writer let through: the project, the right of its account and `product-fence` each refuse it.
- Bad, because all tenants of a hub share one repo-server: in [a critical flaw fixed in v3.6.7](https://github.com/argoproj/argo-cd/security/advisories/GHSA-32j2-vqvw-hj3m) push access to a tracked repository was enough to run commands there, with a race to win. Whoever can push a release file is trusted by the whole hub.
- Bad, because the writer needs a runner in every management cluster to read the state of its tenants, the kind of access that pull was chosen to avoid, although for reading only.
- Bad, because Argo CD warns that [50 or more applications on one repository](https://argo-cd.readthedocs.io/en/stable/operator-manual/high_availability/) can slow it down, and hundreds of tenants, with two Applications each, exceed that.
- Bad, because the release writer is code on the path of every release, and whoever controls it or its runner can release without approval.
- Bad, because parts of the contract of ADR 0009 are not met: an automatic stop inside a wave, a tenant's approval with a deadline, a gate on a disconnected site without its own writer, and the same behaviour shown on every target.
- Bad, because a failed migration cannot be run again for every tenant: `promote --again` refuses a premium tenant, and any tenant once a later build has started. Such a tenant keeps its old build until a newer one reaches it.
- Bad, because an overdue approval of an emergency stops the next normal step but not another emergency, so a build can pass every step without an approval.
- Bad, because if Git is down while the engine runs, no proven way exists to change one tenant.
- Bad, because self-managed Argo CD is [outside Azure support](https://learn.microsoft.com/azure/aks/integrations), and SUSE lists [a package](https://apps.rancher.io/applications/argo-cd) without stating support terms.
- Bad, because Argo CD needs prompt upgrades: v3.6.4, on which the first proofs ran, has the flaw named above; the test bed moved to v3.6.7 on 2026-12-22.
- Bad, because an unsigned commit in the tenants repository still blocks everything, in both Applications, as in ADR 0006.
- Neutral, because ADR 0006 now says how a hub finds its tenants and their cluster, and a move to another hub is in ADR 0018.

### Confirmation

- `task ref:gitops-promotion`, on the machine `cad`, exit 0 on 2026-12-23. Its first check, G1: two tenants run two chart digests, a signed change to one release file moves that tenant only, and a tenant without a release file gets the placeholder. Negative controls: with the digest fixed in the template the same change of the file moves nobody, and a change of the template moves both; an unsigned change moves nobody and sends nobody to the placeholder.
- The same task, G2 to G11: the same digests in two environments; a suspension behind an unsigned commit, the seal, `adopt` and the writer's next promotion; a suspension with 20 sessions; a failed migration; a purge and a returning identifier; a lost tenant file; a closed window with a manual sync; one event per deployment; a change by hand and a cluster that is not allowed; the refusal of `.argocd-source.yaml` and of every other foreign file.
- `task release-files:check` (no cluster), exit 0 on 2026-12-23, 56 tests, and 80 that evening with those added since: the format of a release file, the match between file and chart, a promotion with identical digests and the right signature, the refusals of the writer, a file of another generation or environment among them, the emergency path with its deadline, the snapshot limited to DEV, and every workload at zero in the chart of a suspended tenant. It is part of `task verify` (PG-D8).
- `task ref:control-plane`, on the machine `cad`, exit 0 on 2026-12-24 and on 2026-12-25 (commit `edcf920`): the layout with one Application, with the real `tenant-manager` and tenant chart, a product promoted by the release writer, its suspension and its return, and a purge only after an applied suspension.
- `task ref:control-plane-failures`, the slow and failure cases C1 to C6, with one Application: all six passed in one run on 2026-12-24 and in another on 2026-12-25 (commit `edcf920`, exit 0). Before that, on 2026-12-24, they had passed over two runs. The first passed C1 to C3 and stopped at C4 with exit 201, on an error of the check script; the second, `check-failures.sh C4` with the script corrected, passed C4 to C6 with exit 0.
- For the layout with two Applications, without a cluster and part of `task verify`: `task release-files:check` (each set with its project, sources and names; every project names an account for each of its destinations; the right of the product's account is the list of kinds of the release writer, no more; the plan of the change-over), `task charts:check` (both policies against the charts, rendered in every state) and `task services:test` (one part pending, for every rule that asks for both).
- For the layout with two Applications, on the machine `cad`:
  - `task ref:gitops-bootstrap`, three runs: 2026-12-26 at commit `0c1b77e`, on a new profile, **exit 0** in 397 s, and at `a08799e`, after `task ref:isolation`, **exit 0** in 337 s; 2026-12-27 at `a08799e`, on a new profile, **exit 0** in 478 s. `All 24 bootstrap assertions passed.` each time, and the six cluster tests of the provisioning Job. The account of a product has five verbs on eight kinds in its own namespace and nothing elsewhere; the sample product passes the fence, thirteen other requests do not (B24).
  - `task ref:control-plane`, 2026-12-26, commit `a08799e`: **exit 0** in 4,166 s, `All 16 control-plane assertions passed.` Four tenants with two Applications each; a promoted product; a suspension applied in both parts after 71 s, and a resume in two commits; no purge while a Pod was left; a tenant file lost during a migration, with no living Pod without `default-deny`, quota and limits in 1,130 looks.
  - `task ref:control-plane-failures`, 2026-12-26, commit `2a4756f`: **exit 0** in 9,299 s, `All 13 assertions of the slow and failure cases passed`, C1 to C9 and C11 in one run. Two syncs by the service in a closed window; a tier change refused with `409`, and one called off when a first release was in Git already; a provisioning Job held for longer than a migration may take, with no migration meanwhile; a purge that waited for a Pod.
  - `task ref:product-application`, 2026-12-26, commit `e73f3c7`: **exit 0** in 1,807 s, 6 cases passed (`reference/gitops/split/RESULTS.md`). With the fences off, five objects outside its rights refused to the product's account, and all five made by the controller's; with impersonation off, the product refused by the fence; under an unsigned release commit the login closed, and the suspension not applied until the seal.
  - `task ref:product-changeover`, 2026-12-26, commit `2a4756f`: **exit 0** in 1,570 s, 2 cases passed (same file). A standard, a premium and a suspended tenant changed over, back, and forward again, with the same Pods, restarts and rows. The hub was shut for 157 s, 157 s and 159 s; three small tenants support no figure for a real hub.
  - Not exercised: a change-over with many tenants, or with the tenants in another cluster than Argo CD; an `apply` that stops halfway, which only the tests without a cluster cover; "days later", when the product's kinds leave the project `tenants`; a hub apart from its tenants' cluster.
- Review of every change to the ApplicationSets: the projects are fixed; the generator supplies only the environment, the identifier, the generation, the cluster and the chart digest.
- `task content:lint` passes on this ADR and on the chapter.

## Pros and Cons of the Options

### Helm chart as an OCI artifact

- Good, because it has a version and a digest, and [ACR](https://learn.microsoft.com/azure/container-registry/container-registry-helm-repos), [Artifact Registry](https://docs.cloud.google.com/artifact-registry/docs/helm) and [Harbor](https://goharbor.io/docs/main/working-with-projects/working-with-oci/working-with-helm-oci-charts/) store it.
- Bad, because templates have to be rendered to be reviewed, [Config Sync](https://docs.cloud.google.com/kubernetes-engine/config-sync/docs/how-to/sync-helm-charts-from-artifact-registry) does not support Helm's full life cycle, and Helm 3 is [out of support](https://helm.sh/blog/helm-4-released), so Helm 4 is needed.

### Kustomize in Git

- Good, because the manifests are plain. The critical flaw of December touched it as well.
- Bad, because a build has no single artifact, and each tenant needs an overlay.

### Helm inflated by Kustomize

- Bad, because it is [a limited subset of Helm's features](https://kubectl.docs.kubernetes.io/references/kustomize/kustomization/helmcharts/), and in Argo CD it needs the flag named in [a critical advisory](https://github.com/argoproj/argo-cd/security/advisories/GHSA-43vj-mr2c-f2gw).

### Helm with patches after rendering

- Good, because [Fleet](https://fleet.rancher.io/) combines the two. UNVERIFIED for Flux.
- Bad, because it ties the package to such an engine and adds a second layer to review.

### Argo CD, self-managed

- Good, because it verifies the whole history and is the same on every target.
- Bad, because one source that fails verification stops the whole Application, and because it verifies [GnuPG signatures only](https://argo-cd.readthedocs.io/en/stable/user-guide/source-integrity-git-gpg/).

### Argo CD with the Azure extension on AKS

- Good, because it is [generally available on AKS](https://learn.microsoft.com/azure/azure-arc/kubernetes/tutorial-use-gitops-argocd) and Microsoft supports it.
- Bad, because it is a preview on Arc and the team runs the open one elsewhere anyway. UNVERIFIED: the Argo CD version it ships.

### Flux, self-managed or with the Azure extension

- Good, because it verifies each source on its own, also with SSH keys, and [verifies signed OCI artifacts](https://fluxcd.io/flux/components/source/ocirepositories/).
- Bad, because no check of the ancestors is documented, and nothing was proven here with it.

### Rancher Fleet and Config Sync

- Good, because Fleet comes with Rancher and Config Sync [with GKE](https://docs.cloud.google.com/kubernetes-engine/config-sync/docs/overview).
- Bad, because neither [Fleet's](https://fleet.rancher.io/reference/ref-crds) nor [Config Sync's](https://docs.cloud.google.com/kubernetes-engine/config-sync/docs/reference/rootsync-reposync-fields) reference has a field that verifies a Git commit.

### Release writer of our own

- Good, because the train, the windows and the approver rule need code of ours in any case, and one program then writes the repository.
- Bad, because the scoring rule does not support it, the team writes, tests and guards it, and it has to read the state of every hub from outside.

### Kargo

- Good, because it wins by the scoring rule, and it documents ordered stages, [a soak time](https://docs.kargo.io/user-guide/how-to-guides/verification) and signed commits.
- Bad, because the open build has [no backports](https://docs.kargo.io/release-support), and [promotion windows are a paid feature](https://docs.kargo.io/user-guide/how-to-guides/promotion-windows).

### Argo CD Image Updater, GitOps Promoter, Cloud Deploy

- Good, because Cloud Deploy is managed, with approvals and audit logs, and the other two are open source.
- Bad, because Image Updater reacts to new images and [advises tests in non-critical environments](https://argocd-image-updater.readthedocs.io/en/stable/); GitOps Promoter [works on a branch per environment](https://gitops-promoter.readthedocs.io/en/latest/); Cloud Deploy writes to Git only through [an unsupported sample](https://github.com/GoogleCloudPlatform/cloud-deploy-samples/tree/main/custom-targets/git-ops) and exists on one provider.

### A hub per target, with production apart

- Good, because a few engines are patched, and each disconnected site has its own.
- Bad, because the hub holds access to its clusters, by default [as cluster administrator](https://argo-cd.readthedocs.io/en/stable/operator-manual/security/), and on RKE2 with a stored token.

### Connect gateway, for the RKE2 clusters of a hub

- Good, because [it reaches clusters outside Google Cloud](https://docs.cloud.google.com/anthos/multicluster-management/gateway), [any conformant cluster with x86 nodes](https://docs.cloud.google.com/kubernetes-engine/multi-cloud/docs/attached/generic/how-to/attach-cluster) can be attached, and [a Google article of 2022](https://cloud.google.com/blog/products/containers-kubernetes/connect-gateway-with-argocd/) shows a central Argo CD that uses it with no token per cluster.
- Bad, because access to our own data centres would depend on Google, with [outbound access](https://docs.cloud.google.com/kubernetes-engine/multi-cloud/docs/attached/generic/reference/cluster-prerequisites) that an air-gapped site does not have, [10 active streams per fleet host project](https://docs.cloud.google.com/kubernetes-engine/enterprise/multicluster-management/gateway/quotas) and [a charge](https://cloud.google.com/kubernetes-engine/pricing). The article is the only source for Argo CD, and no statement that names RKE2 was found.

### One hub, an engine per cluster, a hub with agents

- Good, because one hub is the least to run, and an engine per cluster has the smallest reach and no central credential.
- Bad, because one hub reaches every provider's clusters; an engine per cluster means one more to patch for each premium tenant; the agents of `argocd-agent` are [still at version 0](https://github.com/argoproj-labs/argocd-agent/releases).

### External Secrets with OpenBao, SOPS, Sealed Secrets

- Good, because with External Secrets nothing secret is in Git and [no static credential is stored](https://openbao.org/docs/auth/kubernetes/) to sign in.
- Bad, because External Secrets [supports only its current minor version](https://external-secrets.io/latest/introduction/stability-support/); SOPS and [Sealed Secrets](https://github.com/bitnami-labs/sealed-secrets) leave a private key to protect in each cluster.

### One Application per tenant, with the chart revision from the release file

- Good, because waves order the whole tenant, the workload goes together with the tenant's state, and it is what the decider chose on 2026-12-19 and what ran until 2026-12-25.
- Bad, because both charts are applied with one account, so that only checks of content keep a product's chart away from the credentials of all tenants; because one failed source stops everything for a tenant, a suspension included; and because a release file that does not match its tenant removes the product.

### One Application with one chart revision, or with a pinned release source

- Bad, because one revision moves every tenant at once and jumps the rings, and a pin has to be moved by somebody in a verified place.

### Two Applications per tenant

- Good, because the product is applied with an account of its own namespace; and because an unsigned release commit, a failing migration or a chart that does not render holds up the product only, while the platform's part goes on.
- Bad, because no wave orders the two parts, so an opening needs a second commit; because the guardrails, the purge and the windows each need a rule of their own; and because it needs impersonation, a beta feature. The first design checks found defects in each of these points; the design of 2026-12-26 answers them.

### A release file per tenant, against one per ring and stamp

- Good, because a hold, an urgent fix and what a tenant runs are read in one file, and it is the mechanism accepted for ADR 0009 (TR-D27).
- Bad, because somebody has to write the first file and remove the last. With a file per ring and stamp nobody does, but the ring and the stamp have to choose the file, and what [a Matrix generator](https://argo-cd.readthedocs.io/en/stable/operator-manual/applicationset/Generators-Matrix/) does with a missing file is not documented.

### Approval in the pipeline, before a signed commit

- Good, because the commit on `main` is the writer's own, signed with a key that Argo CD trusts.
- Bad, because the approver sees only what the pipeline shows, and the preview is not built.

### A pull request, followed by a signed seal commit

- Good, because it is [Microsoft's reference flow](https://learn.microsoft.com/azure/azure-arc/kubernetes/conceptual-gitops-flux2-ci-cd), where the reviewer reads the change with the rendered manifests.
- Bad, because [the forge writes the final commit](https://learn.microsoft.com/azure/devops/repos/git/branch-policies?view=azure-devops) in most merge types, without a key trusted here, so every merge blocks the repository until the seal follows (inference).

## More Information

- Chapter: [Packaging, GitOps and promotion between environments](/02-delivery/packaging-gitops.mdx); the design was approved on 2026-12-23.
- Set by [ADR 0014](/adr/0014-schema-change-and-rollback.md): `retry.refresh: true` in the ApplicationSet, which the runnable piece turns on. Open for the decider, after the proof: who ends the running statements of a suspended tenant, and with which right. Set by ADR 0014: going back to an earlier build is an emergency, except to return a refused tenant to the build it runs and to rehearse with the synthetic tenant. The writer knows the first since 2026-12-27 (`return`). It does not know the second: the way back of a synthetic tenant is an emergency for its whole step.
- Related: [ADR 0003](/adr/0003-agnostic-or-native-per-capability.md), [ADR 0004](/adr/0004-tenancy-model-and-compute-isolation.md), [ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md), [ADR 0009](/adr/0009-tenant-release-rings-and-version-policy.md); [ADR 0010](/adr/0010-trunk-based-release-flow.md) (release flow), [ADR 0011](/adr/0011-repository-strategy.md) (repositories), which leaves the place of the release files to this record.
- Signing of images and charts, SBOM, admission and pipeline wrappers: [ADR 0013](/adr/0013-pipelines-and-software-supply-chain.md); database migrations to a later phase.
- Revisit when:
  - Argo CD changes or withdraws impersonation, or a provider's Argo CD does not offer it (one Application per tenant with the fence by content, whose old layout is kept in `reference/gitops/split/one-application/`);
  - all tenants are on AKS and Microsoft's support is required (the extension);
  - the decider follows the scoring rule, a contract for Kargo is acceptable, or the writer outgrows its team;
  - a tenant forbids a shared engine with access to its cluster (an engine in that cluster);
  - a load test shows that hundreds of Applications on one repository are too many.
- UNVERIFIED: impersonation from a hub to another cluster; what twice as many Applications cost; whether Argo CD can grant the start of a sync and nothing else; the generator with an unsigned head in the tenants repository, or with two files of the same keys; whether a source used only for values is verified after v3.6.4; self-heal while a window is closed (while a source was refused, a manual scale to zero was not reverted in 120 seconds); how GitHub signs squash and merge commits; whether Azure Repos can refuse unsigned commits; what happens to the old objects when a destination changes.
