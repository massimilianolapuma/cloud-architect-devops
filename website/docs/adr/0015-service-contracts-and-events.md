---
doc_type: adr
title: Contracts and events between services, with reader-first versions, an outbox of our own and contract files checked in the pull request
status: proposed
date: 2026-12-24
deciders: Massimiliano La Puma
---

# ADR 0015: Contracts and events between services, with reader-first versions, an outbox of our own and contract files checked in the pull request

## Context and Problem Statement

A product is made of several services in .NET, Node.js or TypeScript and Python, released as a whole from one repository ([ADR 0011](/adr/0011-repository-strategy.md)); products are released apart from each other. Each tenant has databases of its own on PostgreSQL, SQL Server or MongoDB ([ADR 0005](/adr/0005-tenant-data-isolation-model.md)), and a tenant can go back one release while its data stay ([ADR 0014](/adr/0014-schema-change-and-rollback.md), proposed). The services of one product may stand in the same database of a tenant, where the engine does not separate them; services of different products are released apart. A service has to learn what changed in another, and a message that was sent cannot be taken back. The question is how one service tells another, how contracts are written, versioned and checked, how an event leaves a database without being lost, what holds when a release goes back or a tenant is suspended, and what is done when a tenant's database is restored.

## Decision Drivers

- One release back stays safe with messages in flight.
- No event is lost without somebody being told, and a duplicate has no second effect.
- No message of one tenant reaches another tenant's data.
- The same rules on three engines, on Azure, Google Cloud and on premises, whatever messaging product is chosen later.
- Few rules, each enforced by an engine or checked by a test, for a small team.
- For the way an event leaves the database: the three engines (25), little to run (25), order for an entity and duplicates (20), fit with [ADR 0003](/adr/0003-agnostic-or-native-per-capability.md) and the languages (15), licence and exit (15).
- For the check of contracts: finding what would stop a return (30), effort (30), calls and events in three languages (20), use between repositories (10), licence and exit (10). A difference of 15 points or less is a tie, as in ADR 0003.

## Considered Options

How an event leaves the database, scored:

- An outbox table of our own with a polling relay
- The Dapr outbox
- Reading the engine's log
- A messaging framework

How a contract is checked, scored:

- Contract files compared in the pull request, with example messages
- Pact files without a server
- Pact with a broker
- A schema registry

Compared in words:

- A change that concerns two services of one product: each changes its own tables and an event tells the other; one transaction across the tables of both; one service for both
- Change of an event: reader first, one version sent; both versions sent for a time
- Version of an API: in the path; in a query parameter; in a header or media type
- Format of an event: JSON Schema; AsyncAPI; Protobuf with `buf`; Avro
- Tenants in the broker: a space per tenant and product; a shared topic with the tenant in the message
- After the restore of one tenant: a list and a person; bringing the other services back in line automatically
- Saga: orchestration in the owning service; Dapr Workflow; choreography

## Decision Outcome

Chosen option: "An outbox table of our own with a polling relay", together with "Contract files compared in the pull request, with example messages", because they are a published pattern, work with any broker and add no service to run. **They are adopted on PostgreSQL with one language first**; another engine or language only after it has passed the test suite of the runnable piece, which has to be adapted first.

**What was run, and where.** On 2026-12-24 a runnable piece, `reference/service-contracts/`, passed its cases on one Mac, with Node.js, PostgreSQL and NATS (see "Confirmation"). **Nothing was run on SQL Server, MongoDB, .NET, Python, Dapr, a cluster or a cloud broker.** Before that the rules were explored by a small program within stated bounds, and two independent checks read the first two versions of the design, not the third.

**How it was decided.** The decider approved the designs in advance on 2026-12-23, on condition that they rest on best practice and make sense. Under that approval the coordinator withdrew, on 2026-12-24, an earlier promise of this record: to bring other services back in line automatically after a restore. The decider can change any line. Figures marked "proposed" have no source.

- **Contracts are files.** OpenAPI for calls, JSON Schema for events, because one language that a person can read serves both; its price is a small checker of our own, since no mature offline tool was found for it. The files stand beside the service that offers them, which [is responsible for not breaking its users](https://cloud.google.com/resources/rearchitecting-to-cloud-native). Each receiver has a file with only the fields it reads. Between products the files come from a repository of their own, as ADR 0011 asks for what more than one product uses: schemas and not classes, because [a shared library of events couples the services](https://learn.microsoft.com/dotnet/architecture/microservices/multi-container-microservice-net-applications/integration-event-based-microservice-communications).
- **A service owns its tables**, in a schema of its own in the tenant's database. The engine does not separate the services of one product, because ADR 0014 gives one login per release; the check is that each service's tests run on a database that holds only its schema (not done in the runnable piece).
- **Events also inside one product.** Where two services share a database, one transaction could change the tables of both, with no outbox. It is not used: one service would have to know and write the other's tables, and [sharing tables is the problem, not sharing a server](https://learn.microsoft.com/azure/architecture/microservices/design/data-considerations). Those tables would be a contract that no file states and no check compares, and the tests on a database with one schema would fail (inference). Data that must agree at every moment belong in one service, with a local transaction; two services that [continually exchange data](https://learn.microsoft.com/azure/architecture/microservices/design/data-considerations) may have the wrong boundary.
- **Versions.** One major version: in the path of an API, as [Google](https://google.aip.dev/185) and [Kubernetes](https://kubernetes.io/docs/reference/using-api/) do, and at the end of an event's `type`, in a [CloudEvents](https://github.com/cloudevents/spec/blob/v1.0.2/cloudevents/spec.md) envelope with `specversion`, `id`, `source`, `type`, `subject`, `time`, `dataschema`, the tenant and the version of the entity. It changes only for a breaking change: [removing, renaming, another type, a new required field, another default or meaning](https://google.aip.dev/180). A new optional field is compatible, except where a receiver stores a message and sends it on: that service [has to keep the fields it does not know](https://learn.microsoft.com/azure/service-fabric/service-fabric-work-with-reliable-collections). The position of the version at the end of `type` is a proposal, and sources are split on the path of an API: Azure services use [a query parameter](https://raw.githubusercontent.com/microsoft/api-guidelines/vNext/azure/Guidelines.md).
- **Reader first.** What a release sends is understood by the release before it, and what the last six releases sent is understood by this one. A new version, a new value of a known field, a new event somebody must act on and a new operation are understood in release N and sent from N+1. It is Kubernetes' rule for its own versions, made so that users can [go back to a previous release](https://kubernetes.io/docs/reference/using-api/deprecation-policy/). The sources disagree on a new value: compatible for [Microsoft Graph](https://learn.microsoft.com/graph/versioning-and-support), not for [Kubernetes](https://github.com/kubernetes/community/blob/master/contributors/devel/sig-architecture/api_changes.md); the stricter reading is taken. The old reader stays for six more releases (proposed), because after a withdrawal the fleet can hold six.
- **Messages of N when a tenant goes back to N-1** stay in the queue, the log or the outbox, and N-1 reads them. They are not taken back; a wrong one is followed by a new event. Between products, a new major version is not sent until every tenant's receiving product, the slowest included, is one release past the first that reads it; a script is to check this before the sending release is cut; it is not written.
- **The outbox.** The event is written [in the transaction of the change](https://microservices.io/patterns/data/transactional-outbox.html). One relay for each service and tenant sends rows that are marked as not sent. It holds a lease, a row with an owner and an end, and keeps no transaction open while it sends. It never goes by "the last number", because [an open transaction can still commit a lower one](https://learn.microsoft.com/sql/t-sql/functions/min-active-rowversion-transact-sql?view=sql-server-ver17). It publishes with the broker's open client, or with Dapr where ADR 0003 puts Dapr. A row that the broker refuses waits longer after each try and lets the others pass; after five tries it is marked, with an alert. A later event of the same entity can then leave first, and the version settles it; the age of the oldest unsent row has an alert too. The lease and the version from the clock are our own; they passed on PostgreSQL and are unproven on SQL Server and MongoDB, where transactions need [a replica set](https://www.mongodb.com/docs/manual/core/transactions-production-consideration/): **no outbox there before the tests of crash, duplicate and order pass on that engine.**
- **The receiver** asks five things in one transaction. Is it my tenant? If not, it is refused and its content is not stored; its id goes to a table of its own, because among the messages set aside it would count as had. [Have I had it](https://learn.microsoft.com/azure/architecture/patterns/idempotent-consumer)? A unique key on source, id and receiver answers. Is it for me? A declared list names the types it ignores; there is no filter in the broker, because on Pub/Sub [a filter cannot be changed and drops what does not match](https://docs.cloud.google.com/pubsub/docs/subscription-message-filter). Can I read it? If not, it goes to a set-aside table with a key of its own, with an alert, and is tried again at every start of the service, so by each new release too. Is it newer than my copy? The version of the entity answers, taken from the database's clock and never lower than the last, because after a restore a counter repeats itself and every later change would be refused in silence (seen in case B6 with a counter).
- **Tenants.** [A shared topic is not a boundary](https://cheatsheetseries.owasp.org/cheatsheets/Multi_Tenant_Security_Cheat_Sheet.html). Each tenant has, for each product, its own space and credential in the broker, which the broker enforces, and the receiver checks again. One topic per product, not per type of event, keeps hundreds of tenants inside [Pub/Sub's 10,000 topics and subscriptions per project](https://docs.cloud.google.com/pubsub/quotas). The strength differs by product: on Service Bus separate entities are rated [medium and a namespace per tenant high](https://learn.microsoft.com/azure/architecture/guide/multitenant/service/service-bus).
- **Whole state.** An event that feeds a copy carries [the whole state](https://learn.microsoft.com/azure/architecture/patterns/idempotent-consumer) that the copy keeps, never only what changed; otherwise the check of the version discards a change in silence. It is a rule for authors, which the contract check helps and the test of order shows.
- **One list per receiver.** For each receiver: every sent row of a type it accepts, sent since it began to accept it, that is neither in its inbox nor set aside. It is made every day, with an alert, and before every opening of a tenant: a resume after any suspension, a change of tier, a restore. The usual answer is to send again, which is harmless because receivers recognise the id. The broker's own dead-letter place, where there is one, is watched too.
- **Retention** (proposed). The content of a sent event stays 14 days, so that a person can act on the list; identifiers stay 45 days in the outbox ([35, the longest restore window found](https://docs.cloud.google.com/sql/docs/postgres/backup-recovery/configure-pitr), and 10 more) and 100 in the inbox, because a restored outbox can hold rows 80 days old and an answer to the list can come late. What is unsent, refused or set aside stays until it is sent or its owner settles it.
- **Restore of one tenant: a list and a person.** A restore loses what was written after the moment, by definition. Nothing in the broker is deleted and nothing is sent again automatically. Before the tenant is opened, the same list is made twice: on the databases as they are, and with the outbox of the damaged database, which ADR 0014 keeps, as a second source. A person decides case by case or type by type and signs, and the tenant's owner is told. One approved platform Job, with the data-change level of [ADR 0008](/adr/0008-operator-access-to-tenant-data.md), carries the decision out. The decision covers every line of the second source: a lost event that nobody refuses still arrives if it is in the broker (seen), and a refusal holds for one receiver, so it is written for every receiver that accepts the type. **The list covers events between our services only**: calls are shown as far as receivers recorded them, and payments, mails and other effects outside are on no list. This is a reconciliation by hand: no source was found for an automatic one, and services with separate backups cannot be [both available and consistent](https://design.inf.usi.ch/sites/default/files/biblio/bac-theorem.pdf). It is bearable because of the identifiers, the inbox and the damaged database. Where the broker keeps a log, a person may have a restored receiver [read it again](https://learn.microsoft.com/azure/event-hubs/event-hubs-federation-patterns).
- **Suspension and change of tier.** The relay stops first and the receivers empty the tenant's space for some minutes; then the workload stops, and the list is made before the opening. Subscriptions are set never to expire, because on Pub/Sub [an idle one ends after 31 days by default](https://docs.cloud.google.com/pubsub/docs/subscription-properties). In a change of tier the old space is deleted only when the list is empty.
- **Saga.** Only when one business act changes data of two or more services and a later step can be refused. Orchestration, [advised across services where a rollback is needed](https://docs.aws.amazon.com/prescriptive-guidance/latest/modernization-integrating-microservices/choosing-approach.html), in the service that owns the act, with a state row and the same outbox. Choreography only informs. Steps that [cannot be undone](https://learn.microsoft.com/azure/architecture/patterns/compensating-transaction) come after every check that can refuse. A compensation is a new fact and [does not bring back the state before](https://www.cs.cornell.edu/andru/cs711/2002fa/reading/sagas.pdf); one that fails goes to a person. After a suspension a passed due time makes the saga ask first. Open sagas are ended, or listed and signed, before an offboarding.
- **Checks.** In the pull request: what this release sends is accepted by the release before, and what any of the last six tagged releases sent is accepted by this one; [oasdiff](https://github.com/oasdiff/oasdiff/blob/main/docs/BREAKING-CHANGES.md) compares the OpenAPI files and also fails on what it cannot confirm; examples written by the sender's tests are read by the receiver's. Before a release is cut: the neighbour test of ADR 0014, with messages.
- **A messaging product**, chosen in a later topic, must offer: at-least-once delivery with acknowledgement; a space with its own credential for each tenant and product, which can be deleted alone; separate rights to publish and to read; unread messages kept 7 days and subscriptions that never expire; messages of 64 KiB with attributes readable without the content; an open client in the three languages or a stable Dapr component; a local form. Order, replay, filters and a dead-letter place are not required.
- **Not done**: tables read by another service, [distributed transactions](https://learn.microsoft.com/dotnet/architecture/microservices/architect-microservice-container-applications/distributed-data-management), [event sourcing by default](https://learn.microsoft.com/azure/architecture/patterns/event-sourcing), a registry before it is needed, publishing after the commit without an outbox, [database entities as events](https://learn.microsoft.com/azure/architecture/guide/architecture-styles/microservices), long chains of calls, shared classes of events.

**How the scores read.** Outbox: own table 380, engine's log 295, Dapr 290, framework 280. Checks: files 380, Pact files 330, Pact with a broker 310, registry 270. The second lead falls to 20 when ten points move from effort to findings, and to a tie, with Pact ahead by 10, when twenty do. Weights and scores are the author's proposal.

### Consequences

- Good, because a tenant can go back one release with messages waiting, and no broker feature is needed for it.
- Good, because the messaging product can change without changing the rules.
- Good, because a breaking change stops in the pull request and names the receiver that would break.
- Bad, because a new version or value takes one release more, and old readers stay in the code for months.
- Bad, because relay, receiver, list and the check of event schemas are code of our own; three languages on three engines would be nine forms of it, which is why it starts with one.
- Bad, because two services that share a database still need outbox, inbox and list for what one transaction could do, and their data agree only after a delay.
- Bad, because a row that the broker refuses can leave after a later one of the same entity, so a receiver that adds up must not depend on the order.
- Bad, because somebody has to answer the daily list: after 14 days the content is gone, after 45 the line too.
- Bad, because the outbox holds business data, personal data included, for 14 days after the sending, and unsent, refused or set-aside messages without an upper limit until somebody settles them.
- Bad, because after a restore other services keep facts that the tenant lost until a person decides, and a busy tenant's list can have thousands of lines.
- Bad, because a change of meaning is seen by no tool, and an effect outside the database can happen twice if the other side takes no key.
- Bad, because a type that a receiver did not yet accept when it was sent is on no list; only the check in the pull request stops that.
- Bad, because a tenant that goes through more than six releases in one day with an old message unread keeps that message set aside; nothing prevents it.
- Neutral, because this record asks for changes to ADR 0006, ADR 0008, ADR 0011, ADR 0012, ADR 0013 and ADR 0014. None is made; the texts are below, under [Changes this decision asks for](#changes-this-decision-asks-for).

### Confirmation

- The program that explored the rules for this design: one sender with two event types, one or two receivers, releases and a return, duplicates, any order, messages dropped by the broker, suspensions, a change of tier and restores. On 2026-12-24 its eight scenarios ended and found nothing, and each of fourteen rules, taken away alone, led to a failure. It says nothing about engines, brokers or our code, and is not part of the runnable piece. It cannot be repeated from this repository.
- `task service-contracts:check` (offline, part of `task verify`), 2026-12-24, exit 0, 27 tests passed and **11 skipped**: refused and accepted changes of contracts, an old reader removed too early, examples of one release read by its neighbour, unknown fields kept by a service that sends a message on. The 11 are the cases with oasdiff, which runs there only when it is installed.
- `task ref:service-contracts` (on the machine `cad`; Node.js, with PostgreSQL and NATS in containers), 2026-12-24, exit 0 in 127 s, 46 of 46 cases and the 11 with oasdiff: order, with two event types in reverse and two events of one transaction; the list, with two receivers of which one has the message, a message set aside, one older than the broker's retention, an emptied space and a database put back from a copy, not by a restore to a moment; a return with messages in flight, crashes around the sending, 150 rows the broker refuses in front of good ones, another tenant's message and a saga. For the main rules the same case also ran with the rule broken, and the failure showed. The suite is what another language or engine has to pass. It drives the sample: its calls, names and tables, with points to stop at and rules to break inside the service. Another language has to write the sample's two services again; a team's own service needs the suite adapted to it; another engine also needs its own queries. None of this was done, and the effort is not estimated. Results and limits: `reference/service-contracts/RESULTS.md`.
- Not built: the check in a real pull request, the neighbour test with messages, the script on the slowest tenant, the daily schedule of the list.
- `task content:lint` passes on this ADR.

## Pros and Cons of the Options

### An outbox table of our own with a polling relay

- Good, because it [works with any SQL database](https://microservices.io/patterns/data/polling-publisher.html), and on MongoDB with a transaction.
- Good, because the identifiers stay in the tenant's database, for the list after a restore.
- Bad, because the relay is ours to write, and order [is tricky](https://microservices.io/patterns/data/polling-publisher.html).

### The Dapr outbox

- Good, because there is no relay to write.
- Bad, because it covers [state saved through Dapr's own API](https://docs.dapr.io/developing-applications/building-blocks/state-management/howto-outbox/), while ADR 0003 uses PostgreSQL directly.

### Reading the engine's log

- Good, because the order is that of the log.
- Bad, because it needs [logical decoding and a connector](https://debezium.io/documentation/reference/stable/connectors/postgresql.html), and on Cloud SQL its state [is not restored](https://docs.cloud.google.com/sql/docs/postgres/replication/configure-logical-replication).

### A messaging framework

- Good, because [Microsoft advises one](https://learn.microsoft.com/azure/architecture/guide/architecture-styles/microservices) over custom logic.
- Bad, because the ones it names are for .NET, and [MassTransit v9 is commercial](https://masstransit.massient.com/introduction/v9-announcement).

### Contract files compared in the pull request, with example messages

- Good, because in one repository the files of all sides are already together, and no server is needed.
- Bad, because the tools found for JSON Schema are [alpha](https://docs.rs/crate/jsoncompat/0.4.2) or undated, so a small script is ours, on a limited part of the language.

### Pact files without a server

- Good, because they test [what receivers really use](https://docs.pact.io/), and exchange [by any means](https://docs.pact.io/pact_broker).
- Bad, because it is one more layer to learn, and it [does not suit receivers that cannot be identified](https://docs.pact.io/getting_started/what_is_pact_good_for).

### Pact with a broker

- Good, because it answers [whether a version may be deployed](https://docs.pact.io/pact_broker/can_i_deploy).
- Bad, because it is a service with a database, and a record of every deployment.

### A schema registry

- Good, because it is meant for many teams on one log.
- Good, because it compares a new schema with [earlier versions, in modes that include reader first](https://docs.confluent.io/platform/current/schema-registry/fundamentals/schema-evolution.html).
- Bad, because it refuses at run time, after the change is committed (inference), has no calls, and on Azure compatibility covers [Avro only](https://learn.microsoft.com/azure/event-hubs/schema-registry-concepts).

### A change that concerns two services of one product

- *Each changes its own tables, and an event tells the other* (chosen). Good, because each service can be tested and changed alone, and the same way works between products. Bad, because the other learns it later, and code of our own carries it.
- *One transaction across the tables of both*. Good, because both agree at once, and data [kept in one database and backed up together](https://design.inf.usi.ch/sites/default/files/biblio/bac-theorem.pdf) also come back together after a restore. Bad, because it couples the two, and it works only where they share a database.
- *One service for both*. Good, because the transaction is local and no table is shared. Bad, because two parts that have little to do with each other become one (inference). It is the answer where the data must agree at every moment.

### Change of an event

- *Reader first, one version sent* (chosen). Good, because each fact is one message. Bad, because the sender waits for its receivers.
- *Both versions sent for a time*, which [CloudEvents encourages](https://github.com/cloudevents/spec/blob/v1.0.2/cloudevents/primer.md). Good, because unknown receivers are not broken. Bad, because a receiver that changes release between the two can lose or repeat the fact, unless the two share a key (inference).

### Version of an API

- *In the path* (chosen). Good, because a router and a reviewer see it. Bad, because it is [unwieldy as versions add up](https://learn.microsoft.com/azure/architecture/best-practices/api-design).
- *In a query parameter*, [as Azure services do](https://raw.githubusercontent.com/microsoft/api-guidelines/vNext/azure/Guidelines.md), or *in a header or media type*, which one company's [guideline](https://opensource.zalando.com/restful-api-guidelines/) prefers (only its rule titles were read). Bad, because routers and reviewers see it less easily (inference).

### Format of an event

- *JSON Schema* (chosen). Good, because a person can read a message without a schema. Bad, because the check is ours to write.
- *AsyncAPI*. Good, because it describes [the whole message API](https://www.asyncapi.com/docs/reference/specification/v3.0.0). Bad, because it adds a document around the same schemas.
- *Protobuf with `buf`*. Good, because [`buf breaking`](https://buf.build/docs/breaking/) works offline. Bad, because its JSON form [does not keep unknown fields](https://protobuf.dev/programming-guides/json/), and its binary form is not readable without the schema (inference).
- *Avro*. Bad, because a message needs [the schema that wrote it](https://docs.cloud.google.com/pubsub/docs/schemas-valid) to be read.

### Tenants in the broker

- *A space per tenant and product* (chosen). Good, because the broker's credential separates tenants. Bad, because the number of objects grows with the tenants.
- *A shared topic with the tenant in the message*. Good, because it needs fewer topics. Bad, because only our receiver separates tenants, and each tenant's processes still need a subscription (inference).

### After the restore of one tenant

- *A list and a person* (chosen). Good, because it says what is lost and rests on nothing unproven. Bad, because it takes a person's time.
- *Bringing the other services back in line automatically*. Bad, because no source was found for it, and a review of the first design found ways in which it lost or repeated events.

### Saga

- *Orchestration in the owning service* (chosen). Good, because one table shows where each case stands. Bad, because it is [a point of failure](https://learn.microsoft.com/azure/architecture/patterns/saga) and code of our own.
- *Dapr Workflow*. Good, because it is [made for it](https://docs.dapr.io/developing-applications/building-blocks/workflow/workflow-patterns/). Bad, because its state store has to be restored with the rest (inference).
- *Choreography*. Good, because it is simple for few services. Bad, because it is [hard to see who reacts to what](https://learn.microsoft.com/azure/architecture/patterns/saga).

## More Information

- Chapter: [Contracts and events between services](/03-database-releases/service-contracts-and-events.mdx).
- Related: [ADR 0014](/adr/0014-schema-change-and-rollback.md) (proposed; the four releases for stored data, the neighbour test, the restore of one tenant), [ADR 0003](/adr/0003-agnostic-or-native-per-capability.md) (Dapr, scoring), [ADR 0005](/adr/0005-tenant-data-isolation-model.md) (a database per tenant), [ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md) (suspension, change of tier and purge), [ADR 0008](/adr/0008-operator-access-to-tenant-data.md) (the approved Job), [ADR 0007](/adr/0007-tenant-identity-and-routing.md) (the tenant claim), [ADR 0009](/adr/0009-tenant-release-rings-and-version-policy.md) (releases in flight), [ADR 0011](/adr/0011-repository-strategy.md) (a repository of its own for what several products use), [ADR 0012](/adr/0012-packaging-gitops-and-promotion.md) (release files), [ADR 0013](/adr/0013-pipelines-and-software-supply-chain.md) (where the checks run).
- Open for the decider: whether products exchange events today, and with receivers outside the group; how long personal data may stay in messages; who decides on the lists after a restore, and who signs the open sagas before a purge.
- Revisit when:
  - two services turn out to need data that agree at every moment (one service for both);
  - receivers appear that cannot be listed (both versions of an event, with a shared key);
  - a pair of teams in different repositories needs more than a check of shapes (Pact for that pair);
  - several teams publish to one log, or a binary format is used (a registry);
  - polling costs too much on a tenant's database, measured;
  - many long sagas with timers are needed (Dapr Workflow).
- UNVERIFIED: the lease and the version taken from the clock on SQL Server and MongoDB; the limits on identities and accounts in each messaging product for hundreds of tenants; how libraries for Node.js treat unknown fields; the cost of idle polling and of the daily list for hundreds of tenants; how long a person needs for a busy tenant's list.

### Changes this decision asks for

**X1 to X5 are proposals. None of them is made**, and no other record was edited for this one. Each text in the third column was found once in its file on 2026-12-24. The decider can take or leave each row.

| Id | Where | Text now | Text proposed |
|---|---|---|---|
| X1a | [ADR 0014](/adr/0014-schema-change-and-rollback.md) | and forward one release at a time. SQL Server restores | and forward one release at a time. Before the tenant is opened, the list of ADR 0015 is made twice, a person decides and signs, and one approved Job carries the decision out. SQL Server restores |
| X1b | [ADR 0014](/adr/0014-schema-change-and-rollback.md) | A pipeline that tests the neighbours as separate images is still to be built. | *The same, then:* There the neighbours also exchange the messages that each of them sends (ADR 0015). |
| X2a | [ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md) | A suspension is one commit for both Applications, in no order: the workload goes to zero in every tier, and the login closes without waiting for it. (new wording since 2026-12-26, [ADR 0012](/adr/0012-packaging-gitops-and-promotion.md)) | A suspension first stops the product's relays and gives the receivers at most 10 minutes to empty the tenant's space in the broker, except in an emergency; then it is one commit for both Applications, in no order: the workload goes to zero in every tier, and the login closes without waiting for it. Every opening of a tenant waits for the list of ADR 0015; an empty list needs no person. |
| X2b | [ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md) | retire the source after a rollback window. | *The same, then:* The relays stop first. The new placement gets a new space in the broker, and the old one is deleted only when the list of ADR 0015 is empty and nothing older is unsent. |
| X2c | [ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md) | their statement limit and check for a lost client, key-manager and identity objects) | their statement limit and check for a lost client, key-manager and identity objects, the tenant's spaces and credentials in the broker) |
| X2d | [ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md) | `suspended` for a grace period of 30 days; then a purge commit | the open sagas ended, or listed and signed by the second `offboarder`; `suspended` for a grace period of 30 days; then a purge commit |
| X2e | [ADR 0006](/adr/0006-tenant-control-plane-as-a-service-writing-to-git.md) | deletes the tenant's key-manager and identity objects; then removal | deletes the tenant's key-manager and identity objects, its spaces and credentials in the broker, and what other products hold of it; then removal |
| X3a | [ADR 0008](/adr/0008-operator-access-to-tenant-data.md) | Tenant data change: a read-write role on that database. | *The same, then:* The platform Job of ADR 0015 works at this level, on a suspended tenant only: it marks events unsent, writes and renews identifiers, and reads no content. Each decision that it carries out is approved; renewing identifiers has a standing approval. |
| X3b | [ADR 0008](/adr/0008-operator-access-to-tenant-data.md) | No level below break-glass reads Kubernetes Secrets. | *The same, then:* The daily list of ADR 0015 uses a login of the platform that sees identifiers of messages and no content. |
| X4a | [ADR 0011](/adr/0011-repository-strategy.md) | an automated updater and one supported version at a time: Google | an automated updater and one supported version at a time (messages between products are published as schemas, not as classes, and two major versions of a message can stand side by side, ADR 0015): Google |
| X4b | `reference/multirepo-sample/repos/lib-contracts/README.md` | The message formats that components in different repositories exchange, published as the package `@example/contracts`. | The message formats that components in different repositories exchange, as schemas and lists of what each receiver accepts, not as classes, published as the package `@example/contracts`. |
| X4c | `reference/multirepo-sample/repos/lib-contracts/README.md` | One version is supported at a time. | One version of the package is supported at a time. It can hold two major versions of a message. |
| X5a | [ADR 0013](/adr/0013-pipelines-and-software-supply-chain.md) | - **Build once.** A tag builds the whole product | - **Contracts.** Every pull request compares the contract files with those of the release before and of the last six releases, at their tags, which the pipeline fetches (ADR 0015). A missing tag is a failure. *Then, as before:* - **Build once.** A tag builds the whole product |
| X5b | [ADR 0012](/adr/0012-packaging-gitops-and-promotion.md) | The release writer is the only writer, with a key for each repository. | *The same, then:* Before a release is cut that sends another product a new major version of a message, a script reads these files: every tenant's receiving product has to be one release past the first that reads it (ADR 0015; not written). |

What they mean for the platform, none of it built: the tenant chart and `tenant-manager` make and delete the spaces in the broker, stop the relays before the workload, and hold an opening until the list is settled; the pipeline runs the check of contracts with oasdiff at a pinned release and its checksum; and the script on the slowest tenant is written.
