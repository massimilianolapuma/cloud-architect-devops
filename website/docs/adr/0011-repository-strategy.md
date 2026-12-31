---
doc_type: adr
title: Repository strategy, with one repository per product and separate repositories where readers differ
status: proposed
date: 2026-12-22
deciders: Massimiliano La Puma
---

# ADR 0011: Repository strategy, with one repository per product and separate repositories where readers differ

## Context and Problem Statement

A product of the platform is made of several services in .NET, Node/TypeScript and Python, with shared libraries, infrastructure code and the desired state of its environments. Code is hosted and built on GitHub, Azure DevOps and Google Cloud, for customers in regulated sectors. The decider has fixed trunk-based development with short branches, an application repository that is always separate from the GitOps repository, and, on 2026-12-22, the whole product as the unit of release, with one version number, as in [ADR 0009](/adr/0009-tenant-release-rings-and-version-policy.md); [ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md) keeps the tenants' desired state in a repository that only the control plane writes. The question is into how many repositories the rest is split, by which rule, how code is shared between them, and what shape the GitOps repository has.

## Decision Drivers

The first driver is the unit of release: the whole product, with one version number. The others are scored as a check. Their weights are the author's proposal, confirmed by the decider on 2026-12-22 in the block described under More Information, and sum to 100. The totals are read with the tie rule of [ADR 0003](/adr/0003-agnostic-or-native-per-capability.md): a difference of 15 points or less is a tie, decided by the lower exit cost, then the higher operational gain, then the topic.

- Access separation (25): who may read and who must approve which code.
- Change across components, and a known set (20): whether one reviewed step changes several components, and whether something names the set of versions that belongs together.
- Release and team independence (15).
- Cost of shared code (15): what it takes to change a library and its consumers.
- Pipelines and gates to build and keep (15).
- Portability across forges, CI services and registries (10).

A gate comes before the score: if some people who work on the product may not read part of its code, that part goes in a repository of its own.

Audit is not scored. On GitHub Enterprise Server the [clone, fetch and push events](https://docs.github.com/en/enterprise-server@latest/admin/monitoring-activity-in-your-enterprise/reviewing-audit-logs-for-your-enterprise/audit-log-events-for-your-enterprise) name the repository and no path. The [Azure DevOps Git events](https://learn.microsoft.com/azure/devops/organizations/audit/auditing-events?view=azure-devops) read include no clone, fetch or ordinary push, and no page states whether those are logged; the events they do include, such as a policy bypass, name the repository. On Google Cloud, [Secure Source Manager](https://docs.cloud.google.com/secure-source-manager/docs/audit-logging) records repository and pull request operations as Data Access events, whose logging has to be checked per project, and its page lists no method for a push; whether its events can be filtered by repository was not researched. So, where the events name the repository, a repository per component lets the log be filtered by component, a point in favour of many repositories that the score does not count. Counting it takes 25 points from the monorepo and leaves a tie.

## Considered Options

- Monorepo per product
- One repository per component, with versioned packages
- One repository per component, with an umbrella repository that holds a manifest of versions
- Hybrid: one product repository, at least one of its components in a repository of its own, and a manifest of versions

A virtual monorepo, a synchronised source copy of many repositories like [`dotnet/dotnet`](https://github.com/dotnet/dotnet), was found and not scored: it is tooling on top of the second option.

## Decision Outcome

Chosen option: "Monorepo per product", because the unit of release is the whole product with one version number, and in one repository a commit names the set of components that makes it up. The decider chose it on that ground on 2026-12-22. The score is not the reason; this record stays proposed until the decider accepts it.

**How the score reads.** Every option is scored in one configuration, with everything it needs: one product, several teams of one organisation, internal libraries used only by this product, everybody allowed to read all of its code, regulated customers, a forge plan that includes ownership by path, and, across repositories, a package registry, an updater and automation that keeps settings the same.

- The totals are **355** for the monorepo, **320** for one repository per component, and **310** both for the same with an umbrella and for the hybrid. The last two are described by no source as scored; their totals are deductions.
- **The lead of 35 points is not robust.** If each repository keeps its own settings, the totals are 355, 345, 335 and 320, and the first two tie. If audit by component is counted, they are 330, 320, 310 and 310, again a tie. With both, one repository per component is first, 345 against 330, a tie. The totals leave out one point against the monorepo: an earlier version counted the affected-change gate as something to redo on each forge, which puts the monorepo 10 points lower, at 345. Not counting it rests on an inference. If it is counted, one repository per component leads by 25 in that last reading, outside the tie band: the score then favours it, and the choice rests on the unit of release alone. The part of the lead beyond the tie band rests on deductions: that settings have to be aligned, that a commit names the set, and that the gate is not redone per forge.
- **In a tie the rule comes down to the topic.** No source gives a figure for exit cost, and no finding weighs simpler pipelines (one repository per component) against cheaper shared code (the monorepo). What decides is the unit of release.
- **Weights.** Of the 30 ways to move 10 points between two criteria, the monorepo is first in 24 and one repository per component in 6, all ties. If the gate is counted it is first in 8, and in two of them, where the points go to access separation, by 25, outside the tie band.
- **Two sources that take a side lean the other way.** Microsoft's .NET guidance says that a single repository is [in most cases not worth its overhead](https://learn.microsoft.com/dotnet/architecture/cloud-native/devops), and Google's engineers do not think that the monorepo is [the perfect answer for everyone](https://abseil.io/resources/swe-book/html/ch16.html). The decision departs from them because of the numbered release.

**What would change the choice:**

- *Releasing single components.* One repository per component, without an umbrella, is then the natural model. It requires rewriting ADR 0009, whose release, train, limits on skew and on releases in flight, and release file all assume one numbered product.
- *A part of the code that somebody working on the product may not read.* That part goes in its own repository, whatever the model. If the conditions below hold for most components, the model becomes one repository per component with the umbrella, because the product is still released as one set.

The decision by parts:

- **When a part leaves the product repository.** It must leave when somebody who works on the product may not read it, or somebody outside must. Git [is not designed to restrict access to certain files in a repository](https://raw.githubusercontent.com/fluxcd/website/main/content/en/flux/guides/repository-structure.md), and the pages read describe read permissions per repository on [GitHub](https://docs.github.com/en/organizations/managing-user-access-to-your-organizations-repositories/managing-repository-roles/repository-roles-for-an-organization) and per repository or branch on [Azure Repos](https://learn.microsoft.com/azure/devops/organizations/security/permissions?view=azure-devops); one [Microsoft Q&A answer](https://learn.microsoft.com/answers/a/2066911) also names folders, and no official page confirms it. It leaves too when its approving owner differs and the forge cannot enforce approval by path. In these cases the product takes on the cost of the hybrid: packages or images across the cut and a manifest. Two more conditions describe parts that are not only the product's: more than one product uses it, or it is a product of its own with its own users and cadence. A component of this product that wants its own cadence is not a cut: it reopens the unit of release. The README of the new repository says which condition holds. Size and number of teams are not conditions: no source gives a threshold.
- **Repositories that are not the product's.** Code used by more than one product, platform, shared infrastructure code, shared pipeline templates, the product's environments and the tenants repository are separate in every case. Google advises separating [configurations with different approval requirements](https://docs.cloud.google.com/docs/terraform/best-practices/version-control) into different repositories.
- **Shared code.** Direct references inside a repository. Across repositories, packages with exact versions, an automated updater and one supported version at a time: Google's engineers put the [One-Version principle](https://abseil.io/resources/swe-book/html/ch16.html) above the choice of layout, and packages let consumers choose a version again. Git submodules are not used for shared code: they have [documented failure modes](https://git-scm.com/book/en/v2/Git-Tools-Submodules) and [constraints on CI credentials](https://learn.microsoft.com/en-us/azure/devops/pipelines/repos/pipeline-options-for-git?view=azure-devops). Git subtree is a means to move code with its history, not to share it.
- **The umbrella is a manifest, and only when needed.** With one product repository the commit is enough. When the components of a release come from more than one source repository, an umbrella repository holds one file per build of a release, never overwritten, with each component's repository, version and commit. An umbrella chart is a different thing: Helm creates [one release](https://helm.sh/docs/topics/charts/) with all its parts, so it ties the components together. Whether to use one belongs to `02-delivery/packaging-gitops`.
- **The required check.** One required check that always starts, has no path filter, computes what a change affects, and fails if that computation fails. On GitHub a workflow skipped by a path filter [stays pending and blocks the merge](https://docs.github.com/en/pull-requests/collaborating-with-pull-requests/collaborating-on-repositories-with-code-quality-features/troubleshooting-required-status-checks), while a job skipped by a condition [reports success](https://docs.github.com/en/actions/how-tos/write-workflows/choose-when-workflows-run/control-jobs-with-conditions); other forges behave differently.
- **The environments repository.** One per product, one branch, a folder per environment, as [Google](https://docs.cloud.google.com/kubernetes-engine/config-sync/docs/concepts/gitops-best-practices) and [Red Hat](https://developers.redhat.com/articles/2022/07/20/git-workflows-best-practices-gitops-deployments) advise for Kubernetes configuration. "One per product" is the author's reading; no source names that layout. Build pipelines open pull requests on it and do not push. A limit to certain paths holds only where a forge rule on paths enforces it; otherwise it is a convention. Production moves to a repository of its own when people without production rights may not read or write its state, or when approval by path cannot be enforced.
- **The tenants repository stays apart**, written by `tenant-manager` only, as [ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md) states.
- **One file states each fact.** The commit that a build was made from, or the manifest for that build, says what it contains; a release that is patched has several builds under one number. Which release a tenant runs is stated only in the release file per tenant of ADR 0009. The environments repository holds the configuration of an environment, and never one version for a whole environment of an application that tenants run. Release files, one per tenant, are not excluded from it: their place is open, below.
- **Nobody commits by hand to the tenants repository, not even in an emergency.** A commit without the trusted key at the head stops the synchronisation of the tenants, and `tenant-manager` does not write on top of it. An urgent change goes through the API of the service; if it is down, changes wait until it is restored. A foreign commit is removed, never built upon. A stolen credential can still leave one, a residual risk that the chapter of ADR 0006 records.
- **The repository of the release files is not decided here.** ADR 0009 names none. This record leaves the place open, the environments repository included; the tenants repository is excluded while `tenant-manager` is its only writer. The question goes to `02-delivery/packaging-gitops`, a choice of scope approved on 2026-12-22 (RS-D3). [ADR 0012](/adr/0012-packaging-gitops-and-promotion.md) (proposed, 2026-12-23) answers it: two repositories per product for the release files, `<product>-releases` and `<product>-releases-prod`. This record asks for no change to ADR 0006 or ADR 0009.

Not decided here: branches, version numbers and hotfixes ([Branching and release flow](/02-delivery/branching.mdx)); the GitOps tool, Helm or Kustomize, the promotion tool, where charts live and where the release files live (`02-delivery/packaging-gitops`); signing and pipeline wrappers (`02-delivery/pipelines-supply-chain`); the product for language packages, which needs a score sheet under ADR 0003.

### Consequences

- Good, because a change to several components, or to a product library and its consumers, is one pull request, and a commit names the set that is released.
- Good, because the product's own libraries need no package registry. Of the cloud registries researched, only [Azure Artifacts](https://learn.microsoft.com/azure/devops/artifacts/reference/limits?view=azure-devops) covers all three languages: [Artifact Registry](https://docs.cloud.google.com/artifact-registry/docs/supported-formats) lists no NuGet and [GitHub Packages](https://docs.github.com/en/packages/learn-github-packages/introduction-to-github-packages) no Python.
- Good, because a component can leave later with its history, by a [documented path](https://docs.github.com/en/get-started/using-git/splitting-a-subfolder-out-into-a-new-repository).
- Bad, because everybody who can read the product repository reads all of it, and [a leak of it could expose everything](https://learn.microsoft.com/dotnet/architecture/cloud-native/devops).
- Bad, because the affected-change gate has to be built and kept, and a mistake in it can let untested code through; the gate has to fail when the detection fails. A change to shared code or to a common file tests every component that it affects, one after the other or on more build machines (inference).
- Bad, because approval by path depends on the forge and the plan: [GitLab](https://docs.gitlab.com/user/project/codeowners/) and [private GitHub repositories](https://raw.githubusercontent.com/github/docs/main/data/reusables/gated-features/code-owners.md) need a paid tier, and on Azure Repos the rule is [a branch policy](https://learn.microsoft.com/en-us/azure/devops/repos/git/branch-policies?view=azure-devops), not a file in the repository.
- Bad, because teams share one default branch, its settings and its activity limits.
- Bad, because the audit events of the forge cannot be filtered by component.
- Bad, because cutting later rewrites commit ids and [removes signatures](https://raw.githubusercontent.com/newren/git-filter-repo/main/Documentation/git-filter-repo.txt) when done with `git filter-repo`, so in a regulated context the original repository is kept read-only as evidence.
- Bad, because without `tenant-manager` nobody can change a tenant: while the service is down, a suspension needed in a security incident waits too, and the rule against commits by hand leaves no way round.
- Bad, because a folder per environment restricts who approves a change to production and not who reads it, and Google also calls it [a good idea to separate production and non-production repositories](https://docs.cloud.google.com/kubernetes-engine/config-sync/docs/concepts/gitops-best-practices).

### Confirmation

- `task multirepo:check`, on the skeleton in `reference/multirepo-sample/`, runs locally without a container or a cluster and checks: exact versions in the manifest, no reference from one repository into another, an owner for every component folder, the selection of affected components with a failing case, one folder per environment, no single version for a whole environment of an application that tenants run, no two components with different versions of one internal library, and a split that keeps history. On 2026-12-23 it ended with exit 0, 68 tests of 68 passed (`reference/multirepo-sample/RESULTS.md`). It tests the skeleton and the selection logic, not a forge, a build service or a registry. Its checks M1 to M5 are part of `task verify` and of this repository's CI workflow (RS-D5).
- Review of every new repository: its README names the condition that it meets.
- A repository that departs from the rule has an exception record under [ADR 0002](/adr/0002-guideline-governance-in-the-repository.md).
- `task content:lint` passes on this record and on the chapter.

## Pros and Cons of the Options

### Monorepo per product

- Good, because code sharing, refactoring and discoverability are [easier](https://learn.microsoft.com/azure/architecture/microservices/ci-cd), and one pull request changes any set of components.
- Good, because separate releases per service from one repository are [documented](https://learn.microsoft.com/azure/architecture/microservices/ci-cd-kubernetes).
- Bad, because no page read describes a way to split reading inside it, so it is not admissible where a reader must be excluded.
- Bad, because ownership by path is redone on another forge.
- Bad, because GitHub's recommended activity limits are [per repository](https://docs.github.com/en/repositories/creating-and-managing-repositories/repository-limits), and path filters, required checks and a build graph per language have to be designed.

### One repository per component, with versioned packages

- Good, because access and ownership follow the component, the audit events that name a repository can be filtered by component, and teams are autonomous.
- Good, because each pipeline is simple, and it ties with the monorepo if each repository keeps its own settings.
- Good, because Microsoft's .NET guidance [prefers it in most cases](https://learn.microsoft.com/dotnet/architecture/cloud-native/devops). Google's application blueprint [creates repositories per application](https://docs.cloud.google.com/architecture/blueprints/enterprise-application-blueprint/deployment-methodology), without saying whether that is a product or a component.
- Bad, because a change across components is a sequence of pull requests, and a library is published and then updated in every consumer, with [version conflicts](https://learn.microsoft.com/dotnet/standard/library-guidance/dependencies) as a failure mode.
- Bad, because the package registry and the automation that aligns settings across repositories are redone on another forge or cloud.
- Bad, because nothing names the set of versions that makes a release before it is deployed, so it does not fit a product released as a whole.

### One repository per component, with an umbrella repository that holds a manifest of versions

- Good, because the set of a release is a reviewable file, as in [the .NET source manifest](https://raw.githubusercontent.com/dotnet/dotnet/main/src/source-manifest.json), and the boundaries of the previous option stay. It fits a product released as a whole.
- Bad, because the change itself is still a sequence, and the manifest needs tooling and a step of its own.
- Bad, because one more repository states what a single commit states in the monorepo.

### Hybrid

- Good, because the cuts follow readers and owners, and what changes together stays together. It is what the monorepo becomes when a part must leave.
- Bad, because it needs the affected-change gate, the package registry and the manifest together.
- Bad, because its value depends on where the cuts are made.
- Bad, because no source describes or measures it as a model.

## More Information

- Chapter: [Repository strategy](/02-delivery/repo-strategy.mdx).
- Related: [ADR 0002](/adr/0002-guideline-governance-in-the-repository.md) (exceptions), [ADR 0003](/adr/0003-agnostic-or-native-per-capability.md) (scoring rule, OCI registry), [ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md) (tenants repository), [ADR 0009](/adr/0009-tenant-release-rings-and-version-policy.md) (release rings, release file per tenant), [ADR 0010](/adr/0010-trunk-based-release-flow.md) (branches, versions, tags).
- Decided on 2026-12-22. The unit of release (RS-D1) was the answer to a direct question. The other points were approved with the design and all its recommendations (the decider's words, "ok approvo"), as a block and not one by one; the decider can overturn any of them before accepting this record:
  - RS-D2: the whole product is the unit of release for premium tenants too, which ADR 0009 had left open;
  - RS-D3: the repository of the release files is decided in `02-delivery/packaging-gitops`;
  - RS-D4: whoever works on a product is assumed to be allowed to read all of it, and the gate applies when a case appears;
  - RS-D5: the weights as they are; a manifest, if one is needed, in an umbrella repository; the forge's own registry for language packages where it covers the languages, with the product chosen in `02-delivery/pipelines-supply-chain`; a production environments repository only under a stated condition; the checks M1 to M5 in `task verify`; `git filter-repo` documented only.
- Revisit the decision when:
  - single components are to be released on their own (ADR 0009 is rewritten first);
  - somebody who works on a product must be excluded from reading part of it (that part leaves; if this holds for most components, one repository per component with an umbrella);
  - a repository comes close to a limit its forge documents.
- UNVERIFIED: a number of teams, a size or a number of components at which one model wins; the effort of moving between models or forges, without which exit cost ranks no option; whether Azure Repos can deny reading of a folder; whether Azure DevOps auditing records clones, fetches or pushes; whether Secure Source Manager records pushes; the fields of the Git events on GitHub Enterprise Cloud; what a required check does on GitHub when a Cloud Build trigger is skipped, and on Azure Repos when the path filter is in the YAML and not in the policy; whether a push to a GitHub repository starts an Azure pipeline through a repository resource, on which two Microsoft pages disagree.
