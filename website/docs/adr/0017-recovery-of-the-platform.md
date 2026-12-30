---
doc_type: adr
title: Recovery of the platform, rebuilt from Git with an encrypted archive and sealed envelopes kept outside
status: proposed
date: 2026-12-24
deciders: Massimiliano La Puma
---

# ADR 0017: Recovery of the platform, rebuilt from Git with an encrypted archive and sealed envelopes kept outside

## Context and Problem Statement

The platform is a set of parts that need each other: a Git host, pipelines and their keys, a registry of images, OpenBao, the tenant registry in PostgreSQL ([ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md)), an Argo CD hub per target with production apart ([ADR 0012](/adr/0012-packaging-gitops-and-promotion.md)), state files, DNS, identity providers, an evidence store ([ADR 0013](/adr/0013-pipelines-and-software-supply-chain.md)) and monitoring. It runs on AKS, GKE and RKE2. [ADR 0016](/adr/0016-backup-and-recovery-of-a-tenant.md) (proposed) covers the data of one tenant and leaves the platform itself open. The question is what is rebuilt, restored or bought, in which order, what has to be kept outside so that the order has no circle, and what may be promised when a cluster, a region, a provider or the trust in the administrators is lost.

## Decision Drivers

- Every circle between the parts is broken by something that exists outside them, and that something is small.
- Nobody gets access to a tenant because of a restore.
- No single person can open or destroy what is kept outside for a recovery.
- Nothing is promised that an exercise has not measured.
- Little to run, and few named people, for a team of five; the same on the three targets, a site without a network included.
- For the pattern of a second place, scored with weights for the management cluster, a standard stamp and a premium tenant: time to come back (15, 25, 40), little data lost (10, 15, 15), cost while nothing happens (35, 30, 15), little to run (30, 20, 20), same on every target (10, 10, 10).
- For the way OpenBao is opened, scored for cloud and for premises: after the loss of a region or site (15), after the loss of a provider or of the key (15), nobody alone (25), restarts without people (20), same on every target (10), little to run, people included (15). For regulated tenants a gate comes first: one person who opens a copy must leave a record outside his reach.
- For the place of the second copy: out of reach of a hostile top administrator (35), after the loss of the provider (25), cost (10), work (30). As in [ADR 0003](/adr/0003-agnostic-or-native-per-capability.md), 15 points or less is a tie.

## Considered Options

Pattern of the second place, scored:

- Backup and restore on prepared ground
- Pilot light
- Warm standby
- Active-active

How OpenBao is opened, scored:

- Shares of a key held by people, three of five or two of three
- The provider's key service: a key made there in one region, a key in several regions, a key made by us and imported
- A static key in a Kubernetes Secret
- A static key in the provider's secret store
- A second OpenBao

Place of the second copy of the platform's data, scored:

- Another provider
- Offline media at our site
- The same provider, in a tenant or organisation of its own
- The same provider, in another subscription or project

Compared in words:

- Means to bring back a cluster: rebuild from Git; restore of its etcd snapshot; Velero; Backup for GKE
- After a theft: the old OpenBao with a new key; a new, empty OpenBao

## Decision Outcome

Chosen option: "Backup and restore on prepared ground" for the management cluster and the standard stamps, because tenants should not stop when the management cluster does, and it costs least while nothing happens; with "A static key in the provider's secret store" for OpenBao on cloud, because it ties with five shares on the score and needs no people at a restart, and "Shares of a key held by people", two of three, on premises, because no such store was found there; and "Another provider" for the second copy. For a premium tenant the score is a tie and the contract chooses.

**On cloud this weakens six rules of ADR 0008, and the owner has to confirm it**: see "OpenBao on cloud" below.

**This record is not approved yet. The rebuild after a plain loss is built and ran on the local test bed on 2026-12-25** (`reference/platform-recovery/`); a new, empty OpenBao after a theft is not built. Four trials of 2026-12-24 and 25 belong to it: T1, a copy of OpenBao, and T4, a new signing key, came before the piece; T2, the comparison with living tenants, and T3, a store that outlives the cluster, are part of it. What ran and what did not is under Confirmation. The decider approved the designs in advance on 2026-12-23, on condition that they rest on best practice and make sense, and can change any line. Figures marked "proposed" have no source.

- **Rebuild, do not repair.** A lost cluster is built again from Git; only databases are restored. Microsoft too [bootstraps clusters by GitOps](https://learn.microsoft.com/azure/architecture/reference-architectures/containers/aks/baseline-aks). An etcd snapshot is not used after a loss: it needs [the old server token](https://docs.rke2.io/datastore/backup_restore) and brings back whatever an attacker left (inference).
- **Two things are kept outside.**
  1. *The archive*: every day, one signed and encrypted file at another provider or at our own site, under a new name, in a store that refuses to replace or delete. A Job on the recovery cluster of ADR 0016, which the operators of the management cluster do not administer, makes it: every repository as [a bundle](https://git-scm.com/docs/git-bundle), dumps of the databases of OpenBao, the tenant registry and Keycloak, state files with their passphrase, the DNS zone, an administrator's certificate for each RKE2 cluster, public keys, the versions to install and, on premises, Rancher's backup with its encryption file; beside it, the images in use with their signatures. Every hour, the bundles of the tenants and release repositories and the last known list of tenants: generation, state, purge date and release, deleted ones included. **Closed accounts and erasures are not in it today**: no list of closed accounts exists, and erasures are listed apart, by ADR 0016. Nothing from it is run before its signature is checked with the public key on paper. A signature does not say that a file is the one its name claims, so the archive is bound to its name, its hour and the incident: name and hour are inside the signature, and its checksum is written in the incident file. The credential that adds archives can add a second version under a name and not take the first away; the first is the one that is read. After an attack an archive from before the first intrusion is taken. It is the second copy: the first is the log archive and base backup of ADR 0016, extended to the platform's databases. **A rebuild from the archive and the envelopes alone was never run**: in the runs the databases came from the first copy, and no step of the piece reads the dumps. A certificate lets an administrator in without the sign-in provider, is renewed within [365 days](https://docs.rke2.io/security/certificates) and [cannot be revoked by itself](https://kubernetes.io/docs/concepts/security/hardening-guide/authentication-mechanisms/). For AKS the archive holds none: local accounts stay off there, and Microsoft calls their certificate [a non-auditable backdoor option](https://learn.microsoft.com/azure/aks/local-accounts).
  2. *Two pairs of sealed envelopes*, in different places; one pair is enough. The first of a pair has, encrypted, the archive's private key, OpenBao's cloud keys each with its `current_key_id`, without which the right key does not open, the emergency key of ADR 0012 and the runbook's script, with one share; the second has the passphrase and another share. What was opened is to be destroyed at the end of a recovery and at each refusal (seen). With the envelopes are the printed runbook, fingerprints, phone numbers and an [emergency account](https://learn.microsoft.com/entra/identity/role-based-access-control/security-emergency-access) for cloud, Git host and registrar.
- **Who may not hold what.** The backup custodian, one of the team and one from security or management hold one envelope and one share each; the fourth envelope is in a safe whose keeper is none of them. Nobody may open both envelopes of a pair. The custodian administers backups and the archive's store and reads neither; security administers the secret store; the administrators of the recovery cluster hold no envelope. Whoever has the archive and one pair has everything in OpenBao: that takes two people.
- **OpenBao on premises** is opened by [two shares of three](https://openbao.org/docs/commands/operator/init/) at every start of every Pod. The rules of ADR 0008 hold.
- **OpenBao on cloud** opens by itself, with [a static key](https://openbao.org/docs/configuration/seal/static/) kept in Key Vault or Secret Manager, in an account that the operators of the management cluster do not administer, and [mounted](https://learn.microsoft.com/en-us/azure/aks/csi-secrets-store-identity-access) by OpenBao's own identity. Whoever controls OpenBao's Pod or identity, by break-glass or by merging to the platform's repository, can take the key and a copy of the database and open the copy alone. **Six rules of ADR 0008 can then be got round:**
  1. approval by a second person (OA-D4): not given back;
  2. a credential for one tenant that expires (OA-D5): not given back;
  3. a quorum for a new root token: not given back, because a copy needs none;
  4. one record per access and a notice to the tenant (OA-D25): in part, because the log outside shows that the key was read and not which tenants were; so a read without a start of OpenBao is told to every tenant of that management cluster;
  5. emergency credentials split between two holders with an alert at each use (OA-D5): the alert is given back, the split is not;
  6. no person knows the root credential of a database (OA-D17): not given back; it is changed after an alert.
- **The controls against that.** *Existing*: none. *Decided*: no standing administrator on management cluster, node or cloud role, partly by procedure only (OA-D15); a second person reviews what automations deploy (OA-D17). *To be built*, before a regulated tenant enters: the store in an account of its own, readable by OpenBao's identity only; each read logged outside, which is off until switched on on [Azure](https://learn.microsoft.com/en-us/azure/key-vault/general/logging) and [Google Cloud](https://docs.cloud.google.com/logging/docs/audit); an alert at a read without a start, another Pod with the key, a shell in the namespace or access to a node; the platform's repository signed and with two reviewers.
- **How OpenBao opens is one setting for each management cluster**, so both answers of the decider can be built. Both ways opened a recovered copy in the trial.
- **A root token is refused by default.** OpenBao [does not make one from shares](https://raw.githubusercontent.com/openbao/openbao/main/website/content/community/deprecation/unauthed-generate-root.mdx) since 2.5.3; in the trial it answered 405. When one is needed, one Pod starts with a second listener on `127.0.0.1` only, [with that endpoint allowed](https://raw.githubusercontent.com/openbao/openbao/main/website/content/docs/configuration/listener/tcp.mdx); two people enter their shares; the token is used and revoked, the listener is taken out and the Pod restarted, which on premises asks for two shares again. The closing was seen in the rebuild of 2026-12-25, with the static key. The break-glass of ADR 0008 needs the same.
- **After a plain loss OpenBao comes back with what is in it**, the service's signing key included. NIST [asks to replace a recovered signing key](https://nvlpubs.nist.gov/nistpubs/specialpublications/nist.sp.800-57pt1r5.pdf): within a week (proposed). Tokens valid at the moment of the backup are valid again, so all are revoked by accessor; that a later revocation is undone is an inference.
- **A copy is read whole before anybody uses it.** In the trial an inconsistent copy opened without an error. Four checks found it: every listed key is read, every token looked up, the parts of each tenant compared (its key and its credential; one policy and one role serve all tenants), the stored versions compared with the metadata. They need OpenBao open and a right to read everything, so they run at every rebuild and every quarter with one pair of envelopes, and not daily on the recovery cluster, which would then hold backups and key together.
- **Transit keys.** After each rotation the log is seen in the store, and version and public key are put outside, before the new version is used. After a recovery the versions are compared before anybody rotates, because the same number would mean another key. What has to be there follows from the tenant's state in the restored registry. A living, a departing and a departed tenant have their key; a deleted one has none; for one that is arriving or was refused both are possible. Any other missing key stops the step. **Until 2026-12-27 the check was wrong for hubs with moves**: it refused every copy of a hub that one tenant had left, or to which one was moving, so step 9 would have stopped there. Found by reading and corrected, with tests; on a cluster the corrected step passed on 2026-12-27, with the rows of such tenants written by hand (P2f).
- **Keys that belong to nobody.** The comparison reads the names of the keys in OpenBao, with a role that may list names and read no key, and its list names each key without a tenant and without a move under way: of a deleted tenant, of a refused arrival, of an id that no source knows. It deletes none; a person does, by name. If the names could not be read, the list says so. In ordinary work nothing makes this list.
- **The logins of the releases** ([ADR 0014](/adr/0014-schema-change-and-rollback.md), built on 2026-12-27, run in a rebuild on 2026-12-30 with one tenant). The lists come back with the tenants repository, and every password is new. Each list gets a new request number and waits, so that the provisioning Job runs again for it at the resume. A login that only the living cluster shows is not trusted: it goes among those that leave. `owner` is never put back into a list that lacks it. A suspended tenant with a list cannot be moved to another hub until it has been resumed once; it can be suspended further, offboarded and purged. **A restore made after the service was back at work is a new incident with a new name**, because the request number comes from that name.
- **After a theft it starts new and empty** (decided, not built: the script refuses the step). A new key on the old one does not shut out whoever copied it, because [values written with earlier keys stay readable](https://raw.githubusercontent.com/openbao/openbao/main/website/content/docs/internals/rotation.mdx). The cost: policies, sign-in and every password are made again, and a tenant's own key, which is not exportable, needs the old OpenBao opened in a closed place while each product encrypts its fields again.
- **Replaced keys.** The service's key enters with a seal commit signed with it, after two people have read the history; Argo CD [documents this use](https://raw.githubusercontent.com/argoproj/argo-cd/v3.6.7/docs/user-guide/source-integrity-git-gpg.md). ADR 0012 said until 2026-12-25 that no seal works in a tenants repository; in the trial one by the service's own new key did, with no interruption when both keys were trusted during the change. If the old key is in the wrong hands, its id leaves the Argo CD projects at once, `tenants` and `products`, because both read the tenant files: until then a commit signed with it is valid and can open a tenant (inference). Its push credential is withdrawn with it, because each refused commit blocks the repository, and its changes are taken back before the seal, which approves everything below it. Until the seal tenants run on, but nobody can be suspended. A release writer's key enters with a seal by the emergency key. For the image key the digests that run are checked against locked evidence, signed again, the new public key is added to the policies, and only then the old one is removed, so that a restart never finds an image without a good signature (inference).
- **Nothing that OpenBao needs to start is in OpenBao.** The password of its database [is made new at the recovery](https://raw.githubusercontent.com/cloudnative-pg/cloudnative-pg/release-1.30/docs/src/recovery.md), and the backup key is the custodian's copy of ADR 0016.
- **What OpenBao's backup rests on.** PostgreSQL's guarantee that a dump [is consistent](https://www.postgresql.org/docs/17/app-pgdump.html) and that a recovery [ends in a consistent state](https://www.postgresql.org/docs/17/continuous-archiving.html). In the trial, under constant writes, two recoveries and 24 dumps had nothing missing or half written. OpenBao still [prefers offline backups](https://openbao.org/docs/concepts/storage/), so one is made before every upgrade or key rotation.
- **The order.** The incident file, against which the archive is judged; envelopes and archive; the old management cluster shut out of Git, the stores, the tenants' clusters and its own API; network and cluster; identities; Git, which nobody may write; Argo CD with sync off for everything, the platform's own parts synced by hand; databases; OpenBao, open to its own cluster only and checked; its Kubernetes sign-in is configured by name, so that it works at once in a new cluster; DNS and certificates, on premises the object store and the registry of images; the comparison; the two services that write; Keycloak; the tenants; CI and Rancher. `tenant-manager` starts in recovery mode, in which it writes nothing and refuses changes, only after OpenBao, because its signing key is there. The list of what each part needs was corrected, with the incident before the archive, and sorted with `tsort` on 2026-12-25: no circle among the needs written down. One is not ours to cut: on Azure nothing can be built while Entra is completely down. No management cluster is created by Rancher. The runbook has fifteen steps on the incident file of ADR 0016. Two rules guard the end of a step and the first sync; both are built and were seen (P2c and P3). An order given while a step runs is kept, and that step does not end on the older file. Before the first sync of a lost stamp the databases on its shared server are compared with the registry, and one without a living tenant stops step 14 until a named person has decided what becomes of it. A tenant has two Applications ([ADR 0012](/adr/0012-packaging-gitops-and-promotion.md)), so sync goes off in both projects, `tenants` and `products`. It comes back for `tenants` first, and for each product when its tenant is synced: one tenant that does not sync holds up no other.
- **Nothing reconciles before the comparison is signed.** ADR 0006 makes the registry the truth, and its reconciler writes it to Git: a registry older than a suspension would open the tenant again, and so would an older Git through Argo CD, because [an older signed head stays valid](https://ssl.engineering.nyu.edu/papers/torres_toto_usenixsec-2016.pdf). So nobody asks which copy is older. Five voices are compared: registry, tenants repository, the last known list (which keeps deleted tenants), the incident file and the living clusters, read before any sync.
  1. The highest generation wins; within it the more closed: deleted, purge, suspended, active.
  2. A living cluster can only close a tenant, never open one; a tenant that should be active and is absent there is suspended and asked about. No tenant is marked deleted while its objects exist.
  3. A purge is held: a mark in the registry's row with its generation, written before the file, which says suspended. The ordinary resume refuses it. It is confirmed by name for one tenant and one generation, never by a switch for all, or withdrawn by two people. A confirmation does not skip the grace period: the purge runs at the later of now and the date that the original approval fixed, which the mark carries, or, if that is unknown, after the grace days counted from now. The signed list shows the date. A confirmation is refused while a withdrawal is open for the same tenant and generation, and an open withdrawal stops a purge already confirmed. An approved offboarding whose date nobody answers becomes held, and an opening by name does not lift it. If the purge had already dropped the data, the list says so. **Every tenant of a cluster declared lost has the same mark, active ones included, and is closed**, because the first sync makes an empty database under the same name. What nobody can tell counts as gone. Resume and opening are refused until an offboarder has recorded the restore of ADR 0016, by name and generation; then only the authenticated resume in the service opens the tenant, one by one, and it refuses the person who recorded the restore; an opening by name in the incident file does not count there, because its author cannot be verified. Two limits: one person with two accounts is two persons for the service, and a registry restored from before the record no longer knows who recorded it.
  4. Openings and closings by name are kept in the incident file. An opening beats a suspension, never a purge, and a second run respects it.
  5. The row is changed only if it is as it was read, with its lifecycle event; a row or a head that moved means comparing again, without a second try.
  6. Keys of an earlier generation, or of a deleted tenant, that come back with OpenBao are listed and deleted by name before provisioning runs, because OpenBao's names for a tenant carry no generation. Those of a held purge go with the purge.
  7. While the writers are stopped the API refuses changes. An urgent suspension is written by name in the incident file and done by hand on the cluster; the comparison then runs again.
  8. Copies that disagree on tier, cluster, environment or class, a tier change under way, or a closing that names another generation than the one that would open, block the list until a person answers in the incident file.
  9. The people who gave orders in the gap are asked. Then two different people of a fixed list sign the exact bytes, each with a detached GnuPG signature; the service's own key is refused. The list is made again from the sources and applied only if it is byte for byte the signed one, while no normal instance of `tenant-manager` runs.
  10. In normal mode the service writes only on a head of the tenants repository that its registry recorded. Any other head is confirmed by two offboarders, or recorded when the signed list is written. This is a net under the recovery mode and not a replacement: in the proof two people who confirmed a head without comparing opened a closed tenant.
- **Tenants that moved between hubs** ([ADR 0018](/adr/0018-moving-between-providers.md)): the signed records are read first, before any sync, and beat every other voice. A tenant that departed stays closed here, one that arrived is known and suspended if nothing else says active, and every tenant that was not active, or is in doubt, is closed. Each record is kept in the archive's store of both hubs before the receiver acts on it, and does not expire. A hub that was shut out acts again only through this recovery, even if its registry is whole. The comparison always asks for the records (`--move-records`): it reads the hub's record store, a witness like registry, Git and the last known list, or a person says by name that the hub has taken part in no move. **A doubt closes that tenant and not the hub**: a missing record is brought back from the other hub, or two people say that the other hub has none and that none is on its way; said falsely, that can open the tenant in two hubs. If Git and the registry of a living hub come back from a snapshot, stop the sync before Git is restored: Argo CD applies a restored file that says `active` whatever the service says, and the tenant may be at work at another hub. The model below does not cover this; that of ADR 0018 does. Built; the service's tests played it, and in containers the comparison called a tenant that had left `DEPARTED` (`reference/provider-migration/RESULTS.md`). Not run on a cluster.
- **Needed for a confirmed purge to end** (seen in the trial of the comparison): a suspended tenant gets no `SecretStore`, except in the copy phase of a change of tier, and the observer takes a suspension as applied when both Applications are `Synced` and `Healthy`, even if no operation ever ran. Without that a held purge on a living cluster would be confirmed and never start. The product is read from what Argo CD compared, so such an Application shows its product too, once it is `Synced`.
- **When only the Git host is lost**, sync goes off at once, whatever the reason, and never back on without the same comparison, not even if the old host returns.
- **What the rules cannot repair**, because nobody who survives knows: a suspension accepted but not yet written or applied; with the stamp lost too, every closure newer than all copies, which keeps the tenant closed but is not known to the person who resumes it; an approved offboarding newer than the copies, which is closed at best; a tenant onboarded after all copies; a second use of an id that nobody recorded.
- **How this is known.** A model explored every order of events under these rules on 2026-12-24: only those limits were left. Of 37 faults put into the rules on purpose it found 27; the other ten need a person who errs or an event that it does not have, end in a limit already listed, or make no difference, so it says nothing on those rules. A rule added after a review, on tenants that their living cluster does not have, was explored in the same way. Its bounds: one tenant, one disaster, one backup of each source, persons who do not lie. It says nothing about a cluster. That the reconciler never opens a closed tenant stays as a second line of defence; the model showed no difference.
- **Accounts closed, persons erased and tenants purged** since the backup are applied to Keycloak before it opens. No list of closed accounts exists today.
- **Passwords on a living stamp.** Where a password changed after the backup, External Secrets writes the old one over the good one and reports success (seen in the trial). So before such a stamp may reach the recovered OpenBao its External Secrets is stopped, the living Secrets are compared with OpenBao, and newer values are written back. Provisioning then runs again for each tenant. After a theft [the Secret is deleted first](https://raw.githubusercontent.com/external-secrets/external-secrets/v2.15.0/docs/api/externalsecret.md), so that a new password is made. The order for a living stamp was shown on its secrets alone; the replacement after a theft has to be built.
- **Alerts** on a sealed OpenBao Pod, and on Argo CD's condition `ComparisonError`: during it `Synced` and `Healthy` stay on.
- **Another region.** The backup account of ADR 0016 is placed in another region or site than the data, and the servers write to it directly. The rules for NIS2 ask for copies far enough ["to escape any damage from a disaster at the main site"](https://eur-lex.europa.eu/legal-content/EN/TXT/?uri=OJ:L_202402690), and some regions, Italy North among them, [have no pair](https://learn.microsoft.com/en-us/azure/reliability/regions-paired).
- **A premium tenant** is treated like a standard stamp unless its contract pays for more: pilot light on a managed database, warm standby on premises. For the rest pilot light would need a managed database in place of CloudNativePG; scored as such, on cloud only, it is second.
- **A hostile administrator.** No platform operator is a Global Administrator or a super administrator. A Global Administrator can [give himself every subscription](https://learn.microsoft.com/en-us/azure/role-based-access-control/elevate-access-global-admin), and on Google whoever removes a lien [can delete the project](https://docs.cloud.google.com/backup-disaster-recovery/docs/configuration/project-liens-multi-party-approval), so the protection relied on is the archive under the custodian's accounts elsewhere, not the lock alone. A separate tenant or organisation at the same provider is the fallback where there is no second provider, with the loss of the provider declared. After an attack the platform is built new and every change since the first intrusion is read by two people. The start of the intrusion limits the archive, the moment of registry and OpenBao, and their last rows. For the tenants' data a named person chooses and says why: an earlier moment, which has to be from before the intrusion, or the newest, which also brings back what was written after it. A date or number that cannot be read is refused. Signed commits and digests show who signed and that nothing changed since, not that it was good.
- **A Git host that we run ourselves**, as on a site without a network, is left open: no step restores it. Argo CD can read from a plain Git server filled from the bundles; users, rules and approvals need the host's own backup, with the secret and the version that it asks for. GitLab's backup [leaves out its secrets file and is restored only to the same version](https://docs.gitlab.com/administration/backup_restore/backup_gitlab/). A standby does not replace that backup.
- **Exercises** (proposed). Every day the archive's Job recovers the platform's databases from the newest backup. Every six months people rebuild a management cluster without production from the backups, the archive and the envelopes alone, once a year in the second region. Every quarter the emergency accounts are tried, and the newest archive's OpenBao is opened in a closed place and checked. Something fetched from the old platform, or a closed tenant found open at any moment, fails the exercise. Microsoft's benchmark suggests [quarterly tests for critical systems and six-monthly ones for standard](https://learn.microsoft.com/security/benchmark/azure/mcsb-v2-backup-recovery); a management cluster counts as standard here, because tenants run without it. Four chaos experiments without a new tool: OpenBao, the Git host, the registry of images and the identity provider, each stopped.

**What is not promised.** *The tenants' data after the sudden loss of a provider*: the platform should come back, up to a day old, from the archive alone, which was never run; their data only if a copy outside exists, which is open. Any time: the objective for a lost region is two working days for a standard stamp and 15 minutes of data (proposed), and an exercise has to measure it; for the management cluster ADR 0006 leaves the figures to each installation. Capacity in the second region without a reservation, because [quota does not guarantee it](https://learn.microsoft.com/azure/virtual-machines/capacity-reservation-overview). A way into AKS while Entra is completely down. That what is restored is clean.

**How the scores read.** *Management cluster*: backup and restore 405, pilot light 335, warm standby 260, active-active 200. *Standard stamp*: 375, 335, 290, 260; if time weighed 50 and cost 5, they would be 300, 310, 340 and 360: active-active wins, and is not taken because a CloudNativePG topology has one writer, so warm standby would be. *Premium*: 330, 320, 320, 320, a tie of all four. *OpenBao, cloud*: static key in a Kubernetes Secret 385, refused for regulated tenants because one person opens a copy alone and nobody would know; static key in the provider's secret store 375, three shares of five 375, two of three 365, provider's key in several regions 320, imported 315, in one region 285, second OpenBao 280. *Premises*: the Kubernetes Secret 385, refused; three of five 375, two of three 365, second OpenBao 280. The ties are settled by the number of people. OpenBao's own page says that for most users opening by itself [gives a better experience](https://openbao.org/docs/concepts/seal/). If "nobody alone" weighed 40, shares would win (415 and 390 against 330); if restarts did, the secret store (405 against 365). *Second copy*: another provider 400, offline media 360, own tenant at the same provider 305, another subscription 295; if the loss of the provider did not count, the first and the third would tie at 380. Weights and scores are the author's proposal.

### Consequences

- Good, because every circle has a named place where it is broken, and an exercise can show it.
- Good, because what is kept outside is meant to open the platform without the provider that ran it (not run yet), and OpenBao on cloud restarts without people.
- Good, because no tenant that was suspended or purged came back through a restore in the runs of the comparison, within the limits stated above.
- Bad, because on cloud one person can open a copy of OpenBao alone, against six rules of ADR 0008, with only a record outside.
- Bad, because on premises two people are needed at each start of an OpenBao Pod.
- Bad, because if every copy of the key is lost OpenBao [cannot be recovered, even from backups](https://openbao.org/docs/concepts/seal/), with the fields that a tenant's own key encrypted; for shares below the threshold the same is an inference.
- Bad, because a tenant resumed shortly before a loss, or known only to its cluster, stays closed until a person opens it by name.
- Bad, because the archive is one more place with sensitive data, and its key and four envelopes have to be guarded and tested.
- Bad, because the loss of a region means days, not minutes, for a standard tenant.
- Bad, because the recovery cluster reads every repository and the platform's databases.
- Bad, because an operator is locked out of AKS during a full outage of Entra, the price of keeping no certificate for AKS.
- Bad, because the certificates for RKE2 in the archive cannot be revoked one by one.
- Bad, because after a theft the way back is decided and not built, so a rebuild stops there at OpenBao.
- Neutral, because ADR 0003, ADR 0006, ADR 0007, ADR 0008, ADR 0012, ADR 0013 and ADR 0016 were completed on 2026-12-25 with what this record asks. They say what is decided, what is built and what was seen; the exception to ADR 0008 waits for the owner (Q6). The recovery mode and the comparison are built in the service of ADR 0006; most of the rest is not built.

### Confirmation

- **The rebuild**: `task ref:platform-recovery`, 2026-12-25, commits `5e87465` and `edcf920`, exit 0 both times, with one Application for each tenant. The profile was deleted and rebuilt from a store outside it. False, replayed and changed archives were refused; registry and OpenBao came back to one moment from backups by the Barman Cloud plugin, each into a CloudNativePG `Cluster`; a torn copy of OpenBao was refused; the signed list was exactly the expected one; two tenants returned with equal rows, and one suspended in Git only stayed closed. No tenant of these runs had moved between hubs.
- **What goes wrong when the order is left**: `task ref:platform-recovery-failures`, on request, 2026-12-25, commits `5e87465` and `edcf920`, exit 0 both times, with one Application for each tenant. The comparison left out, a living stamp let in too early, and a commit by a stolen key **after its id had been taken out of the Argo CD project**, which was refused. While the id is still trusted no such commit was tried, and the push credential was not withdrawn.
- **With two Applications for each tenant**:
  - `task ref:platform-recovery`, 2026-12-27, commit `a08799e`: exit 0 in 2,807 s, P1 to P3. Sync off in both projects at step 7; after step 14 three tenants and three products `Synced`, all closed.
  - `task ref:platform-recovery-failures`, 2026-12-27, commit `a08799e`: exit 0 in 2,426 s, F1 to F3, with the same outcomes.
  - `t2.sh`, 2026-12-27, commit `a08799e`: exit 0 in 3,079 s, 15 assertions; the watcher looked 1,130 times and saw no closed tenant open and no purged one return.
- **With TLS to OpenBao, with hubs that have moves, and with the list of keys**:
  - `task ref:platform-recovery`, 2026-12-27, commit `168b4e4`: **failed**. P1 to P3c had passed; then step 15 hung on the look at the new archive and was ended by hand after 31 minutes: `pg_restore --list` reads only the beginning of a dump, and with more than 64 KiB left unread `kubectl exec` never came back. **The archive of any larger OpenBao or registry would have hung** (inference). Corrected in `2eadf28`: the rest is read.
  - The same, commit `2eadf28`: **exit 0** in 2,923 s, P1 to P3 and P2f in 2,164 s. OpenBao came back with a certificate made before its start, by the CA in the envelope. Step 9 opened the OpenBao of a hub that one tenant had left and to which another was moving (P2f); the rows of these two were written by hand, because the proof has no second hub.
  - `task ref:platform-recovery-failures`, 2026-12-27, commit `2eadf28`: **exit 0** in 2,394 s, F1 to F3.
  - `t2.sh`, 2026-12-27, commit `bf13959`: **exit 0** in 2,889 s, 16 assertions; the watcher looked 1,011 times and could read the cluster each time. A key whose tenant nobody knows was on the list, and no other, and the comparison deleted nothing (K1). Names that nobody had read were said to be unread (K2). A run before, at `2eadf28`, stopped at F2 with **exit 1**: the script took a new line at the head of the list for a tenant's. The list was right.
- **Never run**: a whole rebuild of a hub with a tenant that has departed.
- **The comparison with living tenants**: `t2.sh`, exit 0 each time: 2026-12-24, commits `65293e7` and `50d017b`; 2026-12-25, commits `16f1508` and `edcf920`. A registry older than Git, Git lost and back older, a suspension that only the cluster knew, a name used again, a kill between row and file, held purges that ended: no closed tenant was seen open and no purged one returned.
- **Both ran again after a review of that day**, which had found faults in the first version: an order given while a step runs is kept and stops that step; a Transit key may be missing only for a tenant that the restored registry calls deleted; the databases are compared with the registry before the first sync; what was opened is destroyed.
- *Trials of 2026-12-24, one node.* OpenBao, written to without pause, went into a second Kubernetes API server from its log archive and from dumps; it opened with a static key and with two shares of three, and not with a wrong key or one share. The seal by the service's new key was accepted, and later commits by the old key, whose id was out of the project, were refused.
- *Not covered by any run*: any cloud; a rebuild from the archive and the envelopes alone; a Git host of our own; the old management cluster shut out; Keycloak; a second cluster; a new OpenBao after a theft; OpenBao opened by shares in a rebuild, and several Pods of it; the image key replaced with a Pod running; premium tenants; real sizes. The archive was made from the living servers, and one person ran both sides. No time measured supports a target.
- In production, the weekly test and the exercises, with their records in the evidence store.
- A monthly list of who holds the highest roles of each cloud, with no platform operator on it.
- `task content:lint` passes on this ADR.

## Pros and Cons of the Options

### Backup and restore on prepared ground

- Good, because it is the cheapest, and the same on every target.
- Bad, because it is [the slowest](https://learn.microsoft.com/azure/aks/reliability-multi-region-deployment-models), and capacity may be missing.

### Pilot light

- Good, because the data is already there, [minutes old at most in typical use](https://learn.microsoft.com/azure/postgresql/backup-restore/concepts-business-continuity).
- Bad, because it needs [a managed database](https://learn.microsoft.com/azure/postgresql/read-replica/concepts-read-replicas-geo), which only premium tenants on cloud have.

### Warm standby

- Good, because only size is missing when it is needed.
- Bad, because a second cluster is paid, upgraded and guarded every day, and a standby [copies damage too](https://docs.gitlab.com/administration/geo/).

### Active-active

- Good, because a loss is barely seen.
- Bad, because it needs [full infrastructure and synchronisation both ways](https://learn.microsoft.com/azure/networking/design-guide/cross-region), while a CloudNativePG topology has [one primary](https://raw.githubusercontent.com/cloudnative-pg/cloudnative-pg/release-1.30/docs/src/architecture.md). Between clouds it stays in the backlog.

### Shares of a key held by people, three of five or two of three

- Good, because it depends on no provider, and on no single person.
- Bad, because people are needed at every start of every Pod. Three of five needs more names than a team of five has; two of three is chosen on premises, and everywhere if the owner does not confirm the choice for cloud.

### The provider's key service

- Good, because OpenBao starts by itself and a key made there cannot be copied.
- Bad, because since OpenBao 2.7.0 it needs [a plugin](https://openbao.org/docs/configuration/seal/), one more thing to install and to keep outside.
- Bad, because if the key is gone OpenBao [cannot be recovered, even from backups](https://openbao.org/docs/concepts/seal/), and the key [cannot be exported](https://docs.cloud.google.com/kms/docs/locations). A key in several regions survives a region, not the provider; for an imported key we can keep a copy, but that OpenBao opens with it at another provider is UNVERIFIED.

### A static key in a Kubernetes Secret

- Good, because OpenBao starts by itself on every target.
- Bad, because one person takes key and database from the same cluster and opens a copy, and nobody would know. Refused for regulated tenants.

### A static key in the provider's secret store

- Good, because OpenBao starts by itself, the store is the [existing source of trust](https://openbao.org/docs/configuration/seal/static/) it asks for, each read can be logged and the right taken away from outside, and the copy in the envelopes survives the provider.
- Bad, because it does not keep the rule that nobody opens it alone, and exists on cloud only.

### A second OpenBao

- Good, because the first [starts by itself](https://openbao.org/docs/configuration/seal/transit/) on every target.
- Bad, because the second one has to be opened, run and recovered as well.

### Means to bring back a cluster

- *Rebuild from Git* (chosen). Good, because it is used every day and starts clean. Bad, because it brings back no data and no secrets.
- *Restore of its etcd snapshot*. Good, because Kubernetes objects and Secrets come back together. Bad, because it holds no volumes, so not the databases, is documented here for RKE2 only and restores a compromise too.
- *Velero*. Bad, because it saves objects that Git already holds.
- *Backup for GKE*. Good, because it restores objects and disks [into another region or project](https://docs.cloud.google.com/kubernetes-engine/docs/add-on/backup-for-gke/concepts/backup-for-gke). Bad, because it is on GKE only, needs a cluster that exists, and does not save the cluster's settings.

### Another provider

- Good, because it shares neither fate nor administrators with the platform.
- Bad, because it may be a day old, and is one more storage service unless the platform already runs there.

### Offline media at our site

- Good, because no administrator of a provider reaches it. Bad, because people carry it.

### The same provider, in a tenant or organisation of its own

- Good, because the highest administrator of the first does not reach it. Bad, because it is lost with the provider, for nearly the same work.

### The same provider, in another subscription or project

- Good, because it is simple. Bad, because the same highest administrator reaches both.

### After a theft

- *A new, empty OpenBao* (chosen). Good, because nothing the thief copied opens it. Bad, because everything in it is made again.
- *The old OpenBao with a new key*. Good, because it is quick. Bad, because the thief keeps the keys inside.

## More Information

- Chapter: [Recovery of the platform](/04-business-continuity/platform-recovery.mdx).
- Related: [ADR 0003](/adr/0003-agnostic-or-native-per-capability.md) (OpenBao on PostgreSQL, CloudNativePG), [ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md) (registry, reconciler), [ADR 0007](/adr/0007-tenant-identity-and-routing.md) (Keycloak), [ADR 0008](/adr/0008-operator-access-to-tenant-data.md) (break-glass), [ADR 0012](/adr/0012-packaging-gitops-and-promotion.md) (hubs, seal, emergency key), [ADR 0013](/adr/0013-pipelines-and-software-supply-chain.md) (evidence, signatures), [ADR 0016](/adr/0016-backup-and-recovery-of-a-tenant.md) (backups, custodian, recovery cluster).
- Rules, as technical support and not legal advice: [DORA](https://eur-lex.europa.eu/legal-content/EN/TXT/HTML/?uri=CELEX:32022R2554), articles 11(6), 12 and 28(8); [Delegated Regulation 2024/1774](https://eur-lex.europa.eu/legal-content/EN/TXT/HTML/?uri=CELEX:32024R1774), articles 25 and 26; [Implementing Regulation 2024/2690](https://eur-lex.europa.eu/legal-content/EN/TXT/?uri=OJ:L_202402690), annex 4.1 and 4.2.
- Open for the decider. **To be confirmed: that on cloud one person can open OpenBao, if it is recorded**, taken by the coordinator (the AI agent that runs the work of this repository for the decider) under the advance approval; if not, two of three shares on cloud too. The names of the custodian, the person of security and the keeper of the safe. Proposals to be signed: two working days for a lost region; a copy of tenants' data outside the provider, at least for tenants under DORA; the places of the archive and of the second region or site; that nobody gets into AKS during a full outage of Entra, the other answer being local accounts left on and the certificate of one, not auditable, in the archive.
- Revisit when:
  - a rule or a customer asks that nobody can open OpenBao alone on cloud (shares, two of three);
  - tenants of every tier are sold a recovery in hours (warm standby for the stamps);
  - an exercise finds a closed tenant open;
  - a customer pays for service on two clouds at once.
- UNVERIFIED: more than one OpenBao Pod; a new OpenBao after a theft; the order for the image key; the key mounted from a provider's store; External Secrets while its source is down for long, read in the code and seen for a short time; a locked copy after its subscription or project is deleted; a new hub taking over running tenants; a store at another provider that refuses replacement; the time of any step at real size.
