---
doc_type: adr
title: Tenant data isolation by tier, with a database per tenant in the shared tier
status: proposed
date: 2026-11-18
deciders: Massimiliano La Puma
---

# ADR 0005: Tenant data isolation by tier, with a database per tenant in the shared tier

## Context and Problem Statement

The platform serves tenants in regulated sectors (finance and insurance, infrastructure and public administration, healthcare) in three groups: a standard shared tier, a premium dedicated tier and internal units of the same group. Their data lives in PostgreSQL, SQL Server and MongoDB, managed on Azure or Google Cloud or self-hosted on Rancher/RKE2. Each engine offers several ways to separate one tenant's data from another's (shared tables with a tenant column, row-level security, a schema, a database or an instance per tenant), and each platform sets per-tenant encryption keys, key ownership and restores at a different level. The question is which isolation model each tier uses, weighing how much the database itself refuses, the cost of the shared tier, and portability across engines and platforms.

## Decision Drivers

The weights sum to 100. They were proposed by the design and approved by the decider with it on 2026-11-18.

- A connection opened for one tenant cannot reach another tenant's data, whatever statements it runs (25). Microsoft says regulated tenants [may need a higher level of isolation](https://learn.microsoft.com/azure/architecture/guide/multitenant/approaches/storage-data).
- One tenant's use of connections and compute can be capped (15).
- The same model, enforced by the data store, works on PostgreSQL, SQL Server and MongoDB, on Azure, Google Cloud and self-hosted, with few service-specific mechanisms (20).
- Density and operations at scale: cost per tenant, connections, migrations, platform limits (20).
- One tenant can be restored, removed or moved to the dedicated tier on its own (15).
- A storage-level encryption key used for one tenant only is possible (5). Whether the tenant owns that key is a separate requirement, decided per tier below and not weighted.

Two gates apply before scoring: the standard tier shares infrastructure (an instance per tenant is the premium tier), and the data store must refuse another tenant's data (an application filter alone does not pass, on MongoDB too).

## Considered Options

- Shared tables, application filter only (on Cosmos DB, the partition-key-per-tenant model)
- Shared tables with row-level security (on Google Cloud, also the parameterized secure views variant)
- Schema per tenant
- Database per tenant on a shared server
- Instance per tenant for every tenant

## Decision Outcome

Chosen option: "Database per tenant on a shared server", because the engine confines each tenant's connection to that tenant's database without any tenant context the application could get wrong, it exists on all three engines, and it makes each tenant a unit that can be removed and moved, and on SQL Server restored and keyed, on its own.

The rule by tier:

- **Standard tier and internal units**: one database per tenant on a shared server, instance, elastic pool or cluster, reached with a credential that can open only that database, planned for hundreds of tenants per shared server. Every tenant-owned table or collection keeps a `tenant_id`.
  - PostgreSQL: a shared CloudNativePG cluster on Azure, Google Cloud and self-hosted alike, not Azure Database for PostgreSQL flexible server or Cloud SQL, following the default of [ADR 0003](/adr/0003-agnostic-or-native-per-capability.md) for PostgreSQL. Each tenant database has `CONNECT` revoked from `PUBLIC` and a role of its own, because ["by default, all users can connect to all databases"](https://www.postgresql.org/docs/17/manage-ag-overview.html). One CloudNativePG `Pooler` ["sets only the `*` fallback database"](https://cloudnative-pg.io/docs/1.27/connection_pooling), so it caps every tenant alike; different caps need separate poolers.
  - MongoDB on Azure: Azure DocumentDB with database-scoped roles, which are [in preview and managed only through `mongosh`](https://learn.microsoft.com/azure/documentdb/secondary-users); the preview is a declared risk.
- **Tenants that need a key of their own, or their own restore**: on Azure SQL they keep a [database-level customer-managed key](https://learn.microsoft.com/azure/azure-sql/database/transparent-data-encryption-byok-database-level-overview) and a per-database restore on the shared server or elastic pool; on self-hosted SQL Server a [database encryption key per database](https://learn.microsoft.com/sql/relational-databases/security/encryption/transparent-data-encryption) and a restore of that database. Everywhere else they move to the premium tier. On PostgreSQL the shared CloudNativePG cluster has no key per database (community PostgreSQL [describes no built-in transparent data encryption](https://www.postgresql.org/docs/17/encryption-options.html), and in the CloudNativePG family [TDE is available only for EDB's commercial operands](https://www.enterprisedb.com/docs/postgres_for_kubernetes/latest/tde/)), and its backups give [full and point-in-time recovery](https://cloudnative-pg.io/docs/1.29/); a restore of one database on its own is not documented in the research (unverified), so restoring one tenant is a cluster recovery plus a copy. On cloud such a tenant gets a managed instance: on Azure Database for PostgreSQL ["a dedicated server is the only way to give a tenant its own key"](https://learn.microsoft.com/azure/architecture/guide/multitenant/service/postgresql), and on Cloud SQL ["You can't enable customer-managed encryption keys on an existing instance"](https://docs.cloud.google.com/sql/docs/postgres/cmek), so a promotion is a migration out of CloudNativePG into the managed service.
- **Tenants that must own their key** (held in their own vault): on Azure SQL the database's protector can be [owned by the ISV's customer in their own Key Vault or Managed HSM](https://learn.microsoft.com/azure/azure-sql/database/transparent-data-encryption-byok-database-level-overview), so they stay on the shared pool. Everywhere else they are premium: on Azure a dedicated flexible server with cross-tenant CMK, which [separates key ownership from server administration but gives no different keys to tenants that share a server](https://learn.microsoft.com/azure/architecture/guide/multitenant/service/postgresql), and does not support long-term-retention backups. On self-hosted SQL Server the per-database key is protected by [a certificate that the server's master database stores](https://learn.microsoft.com/sql/relational-databases/security/encryption/transparent-data-encryption), so on a shared instance the operator, not the tenant, holds it (an inference; the documentation does not discuss tenants).
- **A key per tenant and a key the tenant owns are two separate product options.** Where the standard tier gives no key per tenant, application-level envelope encryption with a key per tenant covers selected fields, for example with [OpenBao's transit engine](https://openbao.org/docs/secrets/transit/).
- **Premium tier, and tenants with their own compliance boundary**: an instance (server, cluster or account) per tenant, with a customer-managed key chosen at creation. For PostgreSQL on cloud that instance is managed (flexible server, Cloud SQL or AlloyDB); self-hosted it is a CloudNativePG cluster in the tenant's namespace.
- **On-prem key manager**: OpenBao, whose repository is [licensed under the Mozilla Public License 2.0](https://github.com/openbao/openbao) and whose [namespaces support multi-tenancy within a single instance](https://openbao.org/docs/concepts/namespaces/).
- **Shared tables with row-level security** only as a declared deviation where per-tenant databases do not fit, a tier of thousands of tenants per shared server (see More Information), with the tenant context set per transaction.

On the approved weights the options total 340 (database per tenant), 310 (schema per tenant), 235 (row-level security), 210 (application filter, which fails the second gate) and 415 (instance per tenant, which fails the first gate). The order of the gated options holds with equal weights, with only the relational engines in scope (database per tenant leads schema per tenant by 30 and row-level security by 65) and with either contested score read the other way. It does not hold against the weight of density: with density weighted 40, database and schema per tenant are 5 points apart and the matrix does not separate them; with density 40 and both contested scores read against the chosen option, row-level security leads with 300 against 295 and 290. With the scores as given, row-level security overtakes database per tenant whenever the density weight exceeds the isolation, portability, restore and key weights plus half the capping weight, and schema per tenant overtakes it whenever the density weight exceeds the isolation and restore weights plus twice the key weight. The levels, the reason for each score, the arithmetic and the sensitivity runs are in the chapter, `website/docs/01-multi-tenant/tenant-data.mdx`.

This departs from the phase 1 plan, which provisions a schema per shared tenant (`docs/superpowers/plans/2026-11-18-phase-1-multi-tenant.md`, Task 10), and from the specification's wording of a shared tier with row-level security (section C, point 5). The decider approved the design, with this departure, on 2026-11-18; the plan and the specification are to be updated to match. If this decision is accepted, the control plane provisions a database and a role per shared tenant and an instance per dedicated tenant.

### Consequences

- Good, because a statement inside one tenant's connection cannot reach another tenant: on PostgreSQL ["It is not possible to access more than one database per connection"](https://www.postgresql.org/docs/17/manage-ag-overview.html), while row-level security filters by a tenant the session declares, and on SQL Server ["Any user can set session context for their own session"](https://learn.microsoft.com/sql/relational-databases/system-stored-procedures/sp-set-session-context-transact-sql).
- Good, because it exists on all three engines: MongoDB has no row-level security, and Google lists [row-level security as unavailable on Cloud SQL for SQL Server](https://docs.cloud.google.com/sql/docs/sqlserver/features).
- Good, because one tenant's database can be dropped at offboarding or moved to the premium tier, schema migrations can run in waves per tenant, and on Azure SQL Microsoft [recommends a database per tenant](https://learn.microsoft.com/azure/architecture/guide/multitenant/service/sql-database) for independent restore and its own key.
- Good, because no tenant context can leak through a pooled connection on the shared path, and each tenant's pool can be capped ([PgBouncer](https://www.pgbouncer.org/config.html) pools per user and database pair).
- Good, because the standard tier's PostgreSQL is the same operator on all three targets, and a CloudNativePG [replica cluster can span providers and switch over without a rebuild](https://cloudnative-pg.io/docs/1.29/replica_cluster).
- Bad, because pools, migrations and monitoring multiply with tenants, and the total of pools times application instances must fit the server's connection limit ([SqlClient pooling](https://learn.microsoft.com/sql/connect/ado-net/sql-server-connection-pooling)); elastic pools and Firestore cap the number of databases.
- Bad, because on PostgreSQL the shared CloudNativePG cluster has no key per tenant, and on cloud whether its volumes take a customer-managed key is unverified (on Google Cloud, [Cloud EKM keys cover GKE VM disks](https://docs.cloud.google.com/kms/docs/ekm); on Azure the research has nothing); on managed MongoDB the standard tier shares the cluster's key; a key the tenant owns is available on the shared tier only on Azure SQL; and restoring one PostgreSQL tenant of the shared cluster is a cluster recovery plus a copy.
- Bad, because on Azure and Google Cloud the standard tier's PostgreSQL runs outside the providers' support: open-source software deployed on AKS is [excluded from AKS SLAs and Azure support](https://learn.microsoft.com/azure/aks/postgresql-ha-overview), and the team runs the operator. The support source is ADR 0003's decision.
- Bad, because on managed MongoDB the mechanism is a different one per service, each with a caveat: database-scoped roles on Azure DocumentDB are [in preview and managed only through `mongosh`](https://learn.microsoft.com/azure/documentdb/secondary-users); Microsoft [does not recommend a database per tenant on Cosmos DB](https://learn.microsoft.com/azure/architecture/guide/multitenant/service/cosmos-db); Firestore with MongoDB compatibility uses IAM conditions and allows [100 databases per project by default](https://docs.cloud.google.com/firestore/mongodb-compatibility/quotas); Atlas is a third-party service. These are exit costs.
- Bad, because the lead over schema per tenant rests on the isolation, restore and key drivers against density; a decider who weights density at about 40 or more gets no separation from the matrix.

### Confirmation

- `task ref:tenant-data` (runnable piece `reference/tenant-data/`) checks on the local test bed, after a preflight of every role, grant, database and policy it relies on, that a tenant's credential cannot open, read or write another tenant's database on PostgreSQL, SQL Server and MongoDB; and that the row-level-security deviation returns only the declared tenant's rows, zero rows without context, rejects a cross-tenant insert and a cross-tenant update (on SQL Server through the `AFTER UPDATE` block predicate and the `DENY UPDATE` on the tenant column), does not carry context from one transaction to the next on the same connection, and cannot be disabled or bypassed by the application role. Every refusal has a control that runs the same statement where it must succeed, and must return its expected error code (SQLSTATE, SQL Server error number or MongoDB error code); a different code fails the run. It also records that the application role can declare another tenant inside a transaction, the weakness the first driver scores. Through a PgBouncer container in transaction mode it shows that a session-level tenant setting leaks to the next client sharing the server connection and that a transaction-local one does not. If SQL Server does not start on the local test bed, the run goes ahead with PostgreSQL and MongoDB and SQL Server is recorded as not exercised. The check runs containers only; CloudNativePG on AKS or GKE and every managed service are not exercised by it.
- Design review of every new service: the tenant catalog names the tier and placement of each tenant, no application credential reaches more than one tenant database, and on SQL Server no application user is `dbo` or a member of `db_owner`.

## Pros and Cons of the Options

### Shared tables, application filter only

- Good, because it is the densest and cheapest model and works the same on every engine; on Cosmos DB it is the partition-key model Microsoft recommends.
- Bad, because isolation lives entirely in application code, so nothing is enforced by the data store to port between engines; it fails the second gate.

### Shared tables with row-level security

- Good, because one schema and one pool give the highest density with a database-enforced filter: on PostgreSQL a cross-tenant insert or update [is rejected by the policy check](https://www.postgresql.org/docs/17/sql-createpolicy.html), and on SQL Server a policy [binds `dbo` too](https://learn.microsoft.com/sql/relational-databases/security/row-level-security), with block predicates after insert and after update and a `DENY UPDATE` on the tenant column.
- Bad, because the filter depends on a tenant value the application's own credential declares, for every tenant.
- Bad, because it does not exist on MongoDB and is listed as unavailable on Cloud SQL for SQL Server; Google's parameterized secure views are a Preview, Google-only variant.
- Bad, because a session-scoped tenant context can leak through a pooled connection, owners and `BYPASSRLS` roles on PostgreSQL and `dbo` on SQL Server can bypass or alter the policy, and side channels are documented.
- Bad, because restoring one tenant needs a server restore and a filtered copy.

### Schema per tenant

- Good, because each tenant has a unit to drop and its own role can be capped, and on MongoDB the collection analogue is available about as widely as a database per tenant.
- Bad, because schemas ["are not rigidly separated"](https://www.postgresql.org/docs/17/ddl-schemas.html): another tenant's objects are one grant away inside the shared database, and restore stays server-wide.
- Bad, because the schema-based sharding of Azure PostgreSQL elastic clusters, as Microsoft describes it, switches `search_path` per transaction from one application role, so it is an application filter, not schema per tenant.

### Database per tenant on a shared server

- Good, because the engine refuses a tenant's credential access to any other database, on all three engines.
- Good, because a tenant can be removed or promoted as one unit, and SQL Server restores and keys each database on its own; on Azure SQL the tenant can own that key.
- Bad, because connections, migrations and monitoring grow with the number of tenants, and managed MongoDB services each implement it differently.
- Bad, because on PostgreSQL a database gets neither a key nor, as far as the research shows, a restore of its own, on the shared CloudNativePG cluster as on the managed services; a tenant that needs either is an instance.

### Instance per tenant for every tenant

- Good, because nothing of the engine is shared, and every managed platform sets the key per instance; self-hosted, a key needs specific editions (community PostgreSQL has no built-in TDE).
- Bad, because it is the most expensive per tenant (Cloud SQL allows [1,000 instances per project](https://docs.cloud.google.com/sql/docs/quotas) with the new network architecture); it is the premium tier, and it fails the first gate for the standard tier.

## More Information

- Chapter: `website/docs/01-multi-tenant/tenant-data.mdx` (to be written; the design was approved on 2026-11-18).
- Related: [ADR 0001](/adr/0001-docs-as-code-with-docusaurus.md) and [ADR 0002](/adr/0002-guideline-governance-in-the-repository.md) govern how this record and its chapter are kept. [ADR 0003](/adr/0003-agnostic-or-native-per-capability.md) (proposed) sets CloudNativePG as the default PostgreSQL on every target and a managed instance on cloud for premium and own-key tenants; this record follows it for the standard tier, and is revisited if that verdict changes. ADR 0004 (tenancy models and compute isolation, proposed) is being designed in parallel.
- When to deviate:
  - Per-tenant databases do not fit (a free or trial tier, or internal units in the thousands, against the hundreds per shared server the tier is planned for): per-tenant pools exceed the server's connection limit even with small caps, or the platform's database count limits are reached, or a later review weights density at about 40 or more (the approved weight is 20). Then shared tables with row-level security on PostgreSQL or SQL Server. On PostgreSQL: `ENABLE` and `FORCE ROW LEVEL SECURITY`, tenant context set with `set_config('app.tenant_id', <id>, true)` inside each transaction, an application role that does not own the tables and is `NOBYPASSRLS`. On SQL Server: a filter predicate and block predicates after insert and after update in a separate schema, `DENY UPDATE` on the tenant column, `sp_set_session_context` with `@read_only = 1`, and an application user that is not `dbo`, not in `db_owner`, and cannot alter the policy. On MongoDB that case is an application filter, which needs an approved exception.
  - Cloud SQL for SQL Server: the deviation is not available there; shared tables would rest on application filtering with column encryption.
  - On cloud the deviation, as a form of the standard tier, is expected to run on CloudNativePG too (an inference the decider may overrule). Only if it ran on a managed service: behind Cloud SQL Managed Connection Pooling, whether the per-transaction context passes the pooler in transaction mode is unverified, so session mode or a client-side pool until it is; Azure Database for PostgreSQL elastic clusters hold one database per cluster, so row-based sharding with row-level security, if policies work on distributed tables (unverified), and schema-based sharding as documented is an application filter.
  - A tenant under a control package that mandates customer-managed keys, on PostgreSQL on Google Cloud: until a customer-managed key on CloudNativePG volumes is confirmed, a managed Cloud SQL or AlloyDB instance with a customer-managed key.
  - A sovereignty or compliance requirement that names a separate subscription, project or management group: the tenant's instance goes there. A control package that mandates customer-managed keys (Assured Workloads CJIS, ITAR, IL5) requires a customer-managed key on the instance, not an instance per tenant; it moves the tenant to premium only if its resources must sit in a folder of their own, which is unverified.
- Revisit the PostgreSQL service of the standard tier if ADR 0003's PostgreSQL verdict changes to the managed services, if a customer-managed key on CloudNativePG volumes is ruled out on AKS or GKE while regulated tenants need one on the shared tier, or if a per-database restore becomes a requirement of the standard tier.
- Revisit this decision if Cloud SQL documents row-level security for SQL Server, if MongoDB or a managed MongoDB-compatible service gains a server-side row filter, if Azure DocumentDB's database-scoped roles reach general availability or Microsoft changes its Cosmos DB guidance, or if the standard tier grows to the point where per-tenant databases no longer fit.
- UNVERIFIED: whether `CREATE SECURITY POLICY` actually fails on Cloud SQL for SQL Server; whether `SET LOCAL` passes Cloud SQL Managed Connection Pooling in transaction mode; whether Cloud SQL for SQL Server accepts a different TDE certificate per database (at most ten imported certificates per instance in any case); whether Firestore with MongoDB compatibility sets a different key per database; whether any service outside Azure lets a tenant own the key; whether managed PostgreSQL and MongoDB services other than Azure SQL restore a single database; whether a customer-managed key reaches CloudNativePG volumes on AKS or GKE; whether CloudNativePG restores a single database; how a tenant database moves from CloudNativePG into a managed premium instance; the error codes the runnable piece expects. All are open in the research.
