---
doc_type: adr
title: Moving between providers in tenant waves, with two living hubs, a stop and copy per tenant and one infrastructure interface
status: proposed
date: 2026-12-24
deciders: Massimiliano La Puma
---

# ADR 0018: Moving between providers in tenant waves, with two living hubs, a stop and copy per tenant and one infrastructure interface

## Context and Problem Statement

The platform runs on AKS, GKE and RKE2, and [ADR 0003](/adr/0003-agnostic-or-native-per-capability.md) asks that it can move to another provider with minimal effort. [ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md) and [ADR 0012](/adr/0012-packaging-gitops-and-promotion.md) refuse a tenant that changes cluster until such a move is designed. No infrastructure module exists in the repository on 2026-12-24, and ADR 0003 left Terraform and OpenTofu unscored. The question is how tenants and their data go from one provider to another, when going back stops being possible, what happens to the source, and which tool and interface describe the infrastructure.

## Decision Drivers

For moving a tenant of the standard tier, with weights proposed by the author:

- One tenant can move without the others (25).
- It works from and to every admitted database service (20).
- A short stop (20).
- A way back after the first write at the target (15).
- Few parts, for a team of about five people (20).

For the infrastructure tool: the five criteria and the licence gate of ADR 0003.

For both: a tenant is never open in two places; no duration or effort is stated that was not measured; the proof runs locally, at no cloud cost.

## Considered Options

- Moving a tenant: stop and copy, one tenant at a time; logical replication, one tenant at a time; switchover of the whole server; recovery at the target from the source's backups
- Infrastructure tool: OpenTofu; Terraform; scripts only

## Decision Outcome

Chosen option: "Stop and copy, one tenant at a time, between two living hubs, with OpenTofu modules behind one interface", because it lets one tenant leave a shared server alone, with the same order of steps on every engine, and because OpenTofu passes the licence gate of ADR 0003.

**Only standard tenants on PostgreSQL can move today**: no Job copies, loads or compares SQL Server or MongoDB. **No tenant has moved between two clusters, and none on a cloud.** On 2026-12-25 each half of a move passed on one real hub, on a local cluster: a tenant left it, another entered it, and one came back. The other side was a service without a cluster in the first, and a service, PostgreSQL and OpenBao in containers in the second. What was seen in the trials of 2026-12-24 is marked "seen in a trial". The record leans on ADR 0015 to 0017, which are proposed too, and a change there comes back here. Figures marked "proposed" have no source.

- **Two hubs.** The target gets a hub of its own, built from Git in the order of ADR 0017, with a new, empty registry and a new OpenBao. The source hub goes on serving the tenants that have not moved. The hubs do not talk to each other. The new tenants repository starts empty and is signed with the target's key only.
- **Waves.** A synthetic tenant goes and comes back first; then internal units, a few standard tenants, and the others in groups of at most 10 (proposed). Premium tenants wait until their move is built. Microsoft advises [small early waves with representative, lower-risk workloads](https://learn.microsoft.com/azure/cloud-adoption-framework/migration/roadmap-waves), and Google [a gradual plan](https://docs.cloud.google.com/architecture/migration-to-google-cloud-best-practices).
- **One tenant** moves in 12 steps, kept in one file: open, prepare, rehearse, agree, stop, copy, compare, decide, depart, accept, open the address, close. Microsoft's order for a move with downtime is [the same in substance](https://learn.microsoft.com/azure/cloud-adoption-framework/migration/execution-cutover).
- **What a move does not give.** ***No restore to a moment before it***: the 30 days of ADR 0016 begin again with the first backup at the target, and the tenant is told before it agrees. Standard tenants only, and on PostgreSQL only until the other engines have their Jobs. Two hubs at a time. The product first meets the moved data after the point of no return.
- **Open in one hub at most, also for an operator who calls the APIs directly.** The right to open travels as small files signed by each hub's `tenant-manager`, of one form and five kinds: "arrival" (target), "copied" and "departure" (source), "taken" and "refused" (target). All name both hubs, the environment, the tenant and the generation, and say whether the tenant is to stay closed.
  - *The source* signs a departure only for a stored arrival, with lists of checksums made in this stop by a Job that has first seen no Pod, no session and closed logins. The Job waits for the last Pod, 45 minutes at most, *before* it touches the login: if the wait runs out it ends once, for good, and nothing was changed. A resume throws the lists away. It purges only with "taken", and takes the tenant back only with "refused", suspended until a person resumes it. **That the signer of the departure is not the person who said go is checked by the script `move.sh` only**: the service asks for one operator and knows of no decision, so one operator who calls it directly can hand a tenant over alone.
  - *"Copied"* names what the source's Job made in one stop, or in one rehearsal: lists, encrypted fields, dump and the list of erasures. The target opens and loads nothing else. It gives no right to the tenant. A load empties only a database that is empty or half loaded, after it has opened the files with the key pair, which the acceptance deletes.
  - *The target* accepts only a departure for itself, for its generation, its build and the lists that its own Job makes from the loaded data. The product starts only after "taken" is stored, by a second commit of the tenant file: the first opens the platform's part, and the account, the Job and the Pod of the move are gone before the product starts.
  - *Stored first*: the signer stores a record in its hub's record store before it leaves, the receiver before it acts. The store takes new names only. Records do not expire. When a source is closed they go into the target's store and into the locked evidence.
  - *A doubt closes one tenant, never the hub.* Registry, Git and record store are compared before every write. A tenant about which they disagree is closed and nothing of it is deleted, until its record is brought from the other hub or two people say what is true. An order to close always passes.
  - *The Job* works with the tenant's own role, also to dump and to load, so that the tenant's own code never runs in an administrator's session, as in ADR 0016. It signs in to OpenBao with a service account named after the tenant, which exists only while the signed tenant file says that the tenant moves. One role and one policy serve all moves, and OpenBao fills the account's name into the path ([templated policies](https://raw.githubusercontent.com/openbao/openbao/v2.7.3/website/content/docs/concepts/policies.mdx), with the name that [a Kubernetes sign-in](https://raw.githubusercontent.com/openbao/openbao/v2.7.3/website/content/docs/auth/kubernetes.mdx) carries), so a sign-in reaches the key and the password entry of one tenant.
  - *A product cannot make such an account.* Until 2026-12-26 the product's chart was a source of the same Argo CD Application as the platform's, and only an admission policy on the content of each object kept it from that. Now the product is an Application of its own, which Argo CD writes with an account of the tenant's namespace ([ADR 0012](/adr/0012-packaging-gitops-and-promotion.md)). It has no right in `provisioning`, and two policies stand behind that. They do not stop a product that harms its own tenant or mounts any Secret of its namespace, nor the operators, the administrators or whoever may change the platform repository.
  - *One login for each tenant* exists today, so the Job changes its password at the stop. It stores the new one in OpenBao before it sets it, and every later Job begins by setting the old one back. This goes away with the application logins of ADR 0014.
- **Orders to close** are taken at both sides at every step, and every record carries them. After the departure is signed, an order given only at the source cannot reach the target: the source answers that it is not in force there.
- **A move that somebody forgot is reported**, once at each hub, when it has been under way for more than a day (a setting). The time counts from the signature of "arrival", which is never made anew, so a restart or a registry from a backup does not set it back. It is only a report: nothing is called off. After a refused arrival the tenant's own key stays in the target's OpenBao. Only the comparison after a disaster lists such keys (ADR 0017), so in ordinary work a person writes the id down.
- ***Two people who say something false can open a tenant in two hubs***, because the hubs do not talk. Three statements have this power: that the target is shut out and has no "taken"; that the other hub does not have a missing record and none is on its way; that a record store is whole again and no signed file is on its way. The first is the emergency refusal: it rests on two names, which are only compared, and one key. The same happens if Git and the registry are put back from before a departure while Argo CD runs. A cluster administrator, or whoever holds a signing key, is not stopped by these rules.
- **Reused ids and new customers.** The generation at the target is higher than any that either hub gave. The source signs the list of its ids, which closes its onboarding; new customers start at the target, which refuses an id on the list. A hub moves tenants with one other hub at a time; the next one begins after the target has taken the full list and signed the union.
- **A target lost for good** before it answers is shut out of its record store by two people, who then read that store. Without "taken" there, they sign a refusal with the emergency key of ADR 0012, for one tenant and one generation. With "taken", or if the store cannot be read, the target is recovered instead (ADR 0017). A target reads its store before it accepts, so such a refusal ends the arrival even if somebody connects the hub again.
- **Comparison.** Rows and a SHA-256 of an ordered export for each table, with collation, time zone and formats fixed (without that, equal data differed in a trial), and without the encrypted columns; for these a second list, of the plaintext; every hash keyed, with the key among the encrypted files; sequences, schema, the content of large objects, the indexes of MongoDB; for objects a list of names, sizes and SHA-256.
- **Rehearsal.** Dump and lists come from one snapshot, while the tenant works, and never serve a departure. The copy is loaded at the target, compared, timed and deleted. The product is not started on it: that was seen in a trial with a small stand-in, and is decided not to be built. So the product first meets the data at the target after the point of no return, unless people run it by hand in a closed place.
- **Point of no return: the acceptance at the target**, decided by a named person after the comparison (no service sees that decision). The product starts only then, and may write at once. Before it, the source takes the tenant back and nothing is lost, because no product has run on the target's copy. After it, traffic does not go back [unless a tested reverse synchronization or reconciliation](https://learn.microsoft.com/azure/migration/migrate-n-tier-from-on-premises-3-execute) has restored the source: the problem is corrected at the target, or the tenant moves back with the same steps and a second stop, for 30 days (proposed). A return begins with the removal of the old database at the source, agreed by two offboarders; the tenant's key there stays and is used again. The list of erasures travels with every move, and the target accepts only when its own list has every line of it.
- **Prepared reverse replication** is not the default. It comes with CloudNativePG's switchover, and [the link of Azure SQL Managed Instance](https://learn.microsoft.com/azure/azure-sql/managed-instance/managed-instance-link-disaster-recovery?view=azuresql) works in both directions. On request, after a trial: PostgreSQL (inference), Azure SQL Database fed by [transactional replication from SQL Server](https://learn.microsoft.com/azure/azure-sql/database/replication-to-sql-database?view=azuresql), and a whole MongoDB Atlas or Enterprise cluster with [`reverse`, prepared from the start](https://www.mongodb.com/docs/mongosync/current/reference/api/reverse.md). Rejected for Cloud SQL for SQL Server, self-run SQL Server, Community MongoDB, Azure DocumentDB and Firestore. A tested one moves the point of no return to the moment when the reverse flow ends or breaks.
- **Downtime** is not promised. A rehearsal, made without stopping the tenant, measures it. If twice that time is more than the tenant accepts (proposed), logical replication is used on PostgreSQL, and a log or differential backup on SQL Server; Microsoft also names [distributed availability groups](https://learn.microsoft.com/sql/linux/business-continuity/overview?view=sql-server-ver17), which were not weighed. **Self-run MongoDB has no way ready**: `mongosync` is [not tested by its vendor on Community builds](https://www.mongodb.com/docs/mongosync/current/reference/limitations/), and [Percona ClusterSync](https://docs.percona.com/percona-clustersync-for-mongodb/) filters by namespace but writes to Percona Server for MongoDB, another product, so it is used on request only, after a trial. A premium tenant on its own CloudNativePG server may use [the operator's switchover](https://raw.githubusercontent.com/cloudnative-pg/cloudnative-pg/release-1.30/docs/src/replica_cluster.md), if architecture, major version and image are the same, the minor version has the fix that the page names, and roles and passwords are carried for the switchover and changed afterwards.
- **At the end nothing at the target depends on a key held by the source.** [Key Vault](https://learn.microsoft.com/azure/key-vault/general/migrate-key-workloads) and [Cloud KMS](https://docs.cloud.google.com/kms/docs/locations) keys cannot leave, and a tenant's own key in OpenBao is made not exportable, which [OpenBao then refuses to export](https://raw.githubusercontent.com/openbao/openbao/v2.7.3/internal/builtin/logical/transit/path_byok.go). That is a choice, open for the owner: a key made `exportable` can be [handed over wrapped by a key of the target](https://raw.githubusercontent.com/openbao/openbao/main/website/content/docs/api/secret/transit.mdx), and the fields need not be encrypted again during the stop. Against it: the setting cannot be turned off again, whoever has the right can take the key out, and both hubs then hold the same key. New keys are made, and the fields, or the data keys that protect them, are encrypted again during the copy, by one Job at each side: the values travel encrypted to a key pair of the target made for this move and deleted after it. **OpenBao has to be reached over TLS with a checked certificate at both hubs before a tenant moves**, because somebody in between could put a key of their own in its place. The clients do that since 2026-12-27, with no way round. For an installation two things are missing: a renewal on a date, and a warning before the 90 days of the certificate end. A product has no right to its tenant's key yet (ADR 0005). **Where a native format forces the old key**, it is reached or carried for the copy only. A database of Azure SQL Managed Instance goes to SQL Server [only under a customer's key that the destination can reach](https://learn.microsoft.com/azure/azure-sql/managed-instance/managed-instance-link-migrate?view=azuresql), and a TDE database opens elsewhere [only with its certificate and private key](https://learn.microsoft.com/en-us/sql/relational-databases/security/encryption/move-a-tde-protected-database-to-another-sql-server?view=sql-server-ver17). So the protection is removed before leaving, or the key is carried, replaced at the target and verified there. The first log backup after the replacement still needs the old certificate, and SQL Server lets that be dropped without a warning (seen in a trial): so a log backup and then a full one come first, and the old certificate is kept as long as any backup or log from before. Before the source closes, each target database is restarted and restored with the source's keys out of reach.
- **DNS.** One writer for each zone. The source holds the tenants' zone during the waves and the target has no credential for it; the zone passes once, after the last wave. With ExternalDNS, [`policy=sync` in a shared zone can delete another cluster's records](https://kubernetes-sigs.github.io/external-dns/latest/docs/registry/txt/).
- **Releases of the tenant** are held by a person between the agreement and the stop; no service does it. The build is fixed when the move is opened, and one that changes before the stop makes the target refuse the acceptance, so `move.sh` compares it right before the stop and does not begin the stop if it differs.
- **Images** are copied by digest, with ORAS and its referrers, before the first tenant and again for each build that a tenant brings, because the source goes on releasing during the waves. A person does this before the target is prepared. The script `move.sh` asks for it, by digest or by the name of who has seen them; no service checks it. `cosign copy` lost signature and attestation in the default form of Cosign 3 and ended with exit code 0; ORAS carried them (seen in a trial). Images signed in the older form need [`cosign copy`](https://raw.githubusercontent.com/sigstore/cosign/v3.0.2/doc/cosign_copy.md) in addition. No exit code counts as proof: every image is verified at the target. The providers' registries were not tried.
- **Infrastructure.** One OpenTofu module for each target with the same outputs: provider, cluster context, API server address, storage provisioner. They go into one file, and nothing after it asks which provider it is on. More outputs are added when a cloud module needs them.
- **Register.** The lock-in register of ADR 0003 gets three columns: fixed at creation, ends on, measured. A choice that cannot be changed after creation is decided before the resource exists.
- **Closing the source.** Purge at the end of the 30 days, by the ordinary offboarding of ADR 0006. **A restore from the source's backups into the target is open**: it is not built and has no trial. Tenants' backups then stay 36 days, 43 on Google Cloud. Locked evidence keeps its account open until its date: [a locked bucket cannot be deleted earlier](https://docs.cloud.google.com/storage/docs/bucket-lock), nor [a locked container and its account](https://learn.microsoft.com/azure/storage/blobs/data-protection-overview).
- **Contracts.** The [Data Act](http://publications.europa.eu/resource/cellar/ef51c6ab-a06c-11ee-b164-01aa75ed71a1.0006.03/DOC_1) sets at most two months of notice, a transition of 30 calendar days, or up to seven months where 30 days are not feasible, at least 30 days to retrieve the data, and no switching charges from 12 January 2027. [DORA](http://publications.europa.eu/resource/cellar/0caf473a-85bd-11ed-9887-01aa75ed71a1.0006.03/DOC_1) asks for exit strategies and an adequate transition period, without a number of days. A move in waves takes longer than 30 days (inference), so the notice declares the extension from the start. At Google an exit whose completion is not notified within 180 days [is deemed withdrawn](https://cloud.google.com/security/compliance/eudataact); Microsoft's credit [covers at most 60 days and leaves out VPN and ExpressRoute](https://learn.microsoft.com/azure/cost-management-billing/manage/cancel-azure-subscription). This is technical support, not legal advice.

**How the scores read.** Stop and copy 390, logical replication 350, switchover 300, recovery from backups 195. Stop and copy has 4 of 5 on "every admitted service", because Azure SQL Database, Azure DocumentDB and Firestore are exceptions. With the short stop weighted 40 the totals are 345, 365, 345 and 220: logical replication is first by 20, and the stop that a tenant accepts decides. With the way back weighted 30 they are 365, 345, 345 and 200, and with moving alone at 5 they are 360, 310, 355 and 220, where the first and the third tie. For the tool, OpenTofu 360, Terraform 345, scripts 260: a tie of the first two by the rule of ADR 0003, which the licence gate decides. [Terraform's licence](https://www.hashicorp.com/en/bsl) allows our internal use; whoever changes the gate reopens this choice.

### Consequences

- Good, because tenants that do not move are not touched, and a wave can stop at the first problem.
- Good, because the order of the steps is designed to be the same on PostgreSQL, SQL Server and MongoDB, and is largely that of the restore in ADR 0016.
- Bad, because only PostgreSQL has the Jobs that copy, load and compare: a tenant on SQL Server or MongoDB cannot move until they are built.
- Good, because until the acceptance at the target going back costs a resume.
- Good, because it gives ADR 0006 and ADR 0012 the move between hubs that they lack.
- Bad, because the stop grows with the tenant's size, and no source gives a figure for it.
- Bad, because two hubs run and are paid for together, for the whole move and at least 30 days after it.
- Bad, because the transfer of the data out is billed by volume unless the conditions of the credit are met: at Google [only when a service is left whole, over the internet](https://cloud.google.com/exit-cloud), with images [not among the products](https://cloud.google.com/terms/data-portability), and at Microsoft for at most 60 days. Waves before the notice are billed (inference).
- Bad, because the account at the source outlives the move by months where evidence is locked. Whether a locked store survives the cancellation of its subscription is UNVERIFIED, and [Microsoft's egress credit](https://learn.microsoft.com/azure/cost-management-billing/manage/cancel-azure-subscription) asks to cancel them all.
- Bad, because three services are exceptions. Azure SQL Database leaves by [an export that is consistent only without writes, of 200 GB at most to blob storage](https://learn.microsoft.com/azure/azure-sql/database/database-export?view=azuresql), so its whole export is inside the stop. Azure DocumentDB has [`mongoexport`](https://learn.microsoft.com/azure/documentdb/how-to-migrate-native-tools) outwards, and Firestore [an export in Google's own format](https://docs.cloud.google.com/firestore/mongodb-compatibility/docs/export-import).
- Bad, because logins, jobs and linked servers of SQL Server, and users and roles of MongoDB, [are not in the database](https://learn.microsoft.com/en-us/sql/relational-databases/databases/manage-metadata-when-making-a-database-available-on-another-server?view=sql-server-ver17) and are made again.
- Bad, because products that encrypt fields directly with the tenant's key make the stop longer; a key carried in wrapped form would avoid it, at the price named above.
- Bad, because the fence around the platform's part is tied to the fields that one version of CloudNativePG fills in.
- Bad, because the product meets the moved data for the first time after the point of no return.
- Bad, because after a move no moment before it can be restored.
- Bad, because premium tenants cannot move yet, and because two whole hubs at once do not fit on the project's machine: the check of phase 5 in the specification stays open.
- Bad, because an order to close that is given only at the source, after the departure is signed, does not reach the target.
- Bad, because OpenTofu is [a CNCF Sandbox project](https://www.cncf.io/projects/opentofu/), an early level of maturity.
- Neutral, because the modules for Azure, Google Cloud and Rancher are not part of this record: checked with mocks, they would show that they keep to the interface, not that a provider accepts them.

### Confirmation

- `task ref:provider-migration-jobs` and `task ref:provider-migration-records`, on containers, in the night of 2026-12-25 to 26, commit `da3f684`, exit 0, 15 cases each (`reference/provider-migration/RESULTS.md`): the Jobs with real databases and OpenBao; two real services with their records, the ways back, kills, a lost target and restored registries.
- `task ref:provider-migration-source`, on the real hub `cad`, 2026-12-25, commit `edcf920`, exit 0, 14 cases, with one Application for each tenant and without the wait for the last Pod: a tenant is rehearsed, stopped, called off, stopped again with its Job killed twice, and leaves; two people have its copy purged. *Stand-in*: the other hub, a real service without a cluster whose Jobs are only said.
- `task ref:provider-migration-target`, on the same hub, 2026-12-25, commit `edcf920`, exit 0, 12 cases, with one Application for each tenant: real files are loaded beside living tenants, compared and accepted; a tenant that had left comes back and is accepted; the other side is removed, and the tenant works on with no address, key or credential of it. *Stand-in*: the other side, a real service, record store, PostgreSQL and OpenBao in containers, not a cluster. A host name left behind would not show, because it is the same on both sides. Each half had failed twice before; the chapter says on what.
- With two Applications for each tenant:
  - `task ref:provider-migration-source`, 2026-12-27, commit `a08799e`: exit 0 in 2,279 s, 15 cases. With a Pod left the Job of the stop waited once, 120 s here, ended with 12 and never touched the login; with a Pod that ended in time it went on.
  - `task ref:provider-migration-target`, 2026-12-27, commit `a08799e`: exit 0 in 2,264 s, 12 cases. The product started only after the acceptance, when the account, the Jobs and the Pod of the move were gone.
  - `task ref:provider-migration-records` and `task ref:provider-migration-jobs`, on containers, 2026-12-27, commit `a08799e`: exit 0 in 369 s and 378 s, 15 cases each.
  - The stand-ins are those named above: **no tenant has moved between two real clusters.**
- With TLS to OpenBao, and with the report of a move that takes too long:
  - `task ref:provider-migration-jobs`, 2026-12-27, commit `0473937`: **exit 0** in 394 s, 15 cases, in containers. Every Job checked the certificate and the name of OpenBao, here and in the two halves on `cad`.
  - `task ref:provider-migration-source`, 2026-12-27, commit `168b4e4`: **exit 0** in 2,409 s, 15 cases.
  - `task ref:provider-migration-target`, 2026-12-27, commit `168b4e4`: **exit 0** in 2,204 s, 13 cases. A move under way for longer than the limit, one minute here, gave one event and one alert, counted from the signature of `arrival`, and still one after a restart of the service; the arrival went on (L1). The key that a refused arrival leaves was in the list of names that a comparison reads, and its pair was not (beside D5).
- A model of the rules: 29,737,418 states in 19 scenarios, no violation, and no tenant that nobody can open; of 56 rules taken away one at a time, the loss of 53 was noticed. It tests the rules, not code, and never loses a record store.
- **Not confirmed**: one tenant through all twelve steps between two whole hubs, with the first switched off at the end, and the effort of a change of provider; `move.sh` driving the steps on a cluster; a real first backup at the target. Two hubs did not fit on the project's machine on 2026-12-24. The task `ref:provider-migration` for it is not built.
- Once a year a tenant is rehearsed for each project, and the column "measured" of its register is filled.
- `task content:lint` passes on this ADR and on the chapter.

## Pros and Cons of the Options

### Stop and copy, one tenant at a time

- Good, because it needs no network between the two databases, works between hardware architectures, and can be rehearsed.
- Good, because the dump is loaded into the existing shared server of the target, beside other tenants. CloudNativePG's [import](https://raw.githubusercontent.com/cloudnative-pg/cloudnative-pg/release-1.30/docs/src/database_import.md) fills a new cluster only, so it serves a tenant that gets a server of its own.
- Bad, because its stop is the longest of the first three.

### Logical replication, one tenant at a time

- Good, because the stop covers only the last changes.
- Bad, because [schema changes, sequence values and large objects are not carried](https://www.postgresql.org/docs/17/logical-replication-restrictions.html), and an unused slot [fills the source's storage](https://learn.microsoft.com/azure/postgresql/configure-maintain/concepts-logical).
- Bad, because it is another tool on each engine, and Azure SQL Database [cannot publish](https://learn.microsoft.com/azure/azure-sql/managed-instance/replication-transactional-overview?view=azuresql).

### Switchover of the whole server

- Good, because it has a short stop and a real way back: the old primary follows the new one.
- Bad, because all tenants of a shared server move together, both sides must be CloudNativePG, and [the hardware architecture must be the same](https://www.postgresql.org/docs/17/warm-standby.html).

### Recovery at the target from the source's backups

- Good, because the steps exist already in ADR 0016.
- Bad, because it also moves a whole server, and on cloud its backups are under a key of the provider's service (ADR 0016), which is not exported.

### OpenTofu

- Good, because it is under [the Mozilla Public License 2.0](https://github.com/opentofu/opentofu), works with [current Terraform providers](https://opentofu.org/faq/), and [tests modules with mocked providers](https://opentofu.org/docs/cli/commands/test/).
- Bad, because its foundation rates it Sandbox, and Google's managed runner [does not mention it](https://docs.cloud.google.com/infrastructure-manager/docs/infra-manager-terraform).

### Terraform

- Good, because the providers' own guides and modules are written for it.
- Bad, because its licence is source-available, which the gate of ADR 0003 rejects.

### Scripts only

- Good, because it is what the test bed has today.
- Bad, because there is no common interface to compare two targets, and nothing for a cloud.

## More Information

- Chapter: [Moving between providers](/04-business-continuity/provider-migration.mdx).
- Related: [ADR 0003](/adr/0003-agnostic-or-native-per-capability.md), [ADR 0005](/adr/0005-tenant-data-isolation-model.md), [ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md), [ADR 0007](/adr/0007-tenant-identity-and-routing.md), [ADR 0008](/adr/0008-operator-access-to-tenant-data.md), [ADR 0012](/adr/0012-packaging-gitops-and-promotion.md), [ADR 0013](/adr/0013-pipelines-and-software-supply-chain.md), [ADR 0014](/adr/0014-schema-change-and-rollback.md); [ADR 0015](/adr/0015-service-contracts-and-events.md); [ADR 0016](/adr/0016-backup-and-recovery-of-a-tenant.md) and [ADR 0017](/adr/0017-recovery-of-the-platform.md), all proposed.
- **Changes it asks of other records**, made on 2026-12-25: the states and records of a move in ADR 0006; OpenTofu, three columns of the register and TLS to OpenBao in ADR 0003; the fence and the split, which is built since 2026-12-26, and the build of a tenant that arrives, in ADR 0012; the rights during a move in ADR 0008; the window that does not hold over a move in ADR 0016; a product's right to its tenant's key in ADR 0005; the records after a recovery in ADR 0017; one writer for each zone in ADR 0007.
- Revisit when:
  - a rehearsal shows a stop that most tenants of a tier do not accept;
  - the licence gate of ADR 0003 changes, or OpenTofu changes maturity or licence;
  - the switching rules of the Data Act change;
  - a tenant asks to run on two providers at once;
  - the local proof fails, or there is room for two hubs;
  - a contract promises a restore over a move, or a premium tenant has to move.
- UNVERIFIED: downtime on any engine at a real size; Microsoft's terms for switching under the Data Act; a locked store after its subscription or project is cancelled; signatures and attestations after a copy out of the providers' registries; a procedure for [the replication out of Azure DocumentDB that Microsoft states](https://learn.microsoft.com/azure/documentdb/at-a-glance); a Managed Instance backup with TDE switched off, restored outside Azure; two certificate issuers on one challenge record; AlloyDB; exit duties in health and public administration.
