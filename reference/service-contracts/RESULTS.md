# Contracts and events between services: results

Run on 2026-12-24 on this Mac (arm64) and machine `cad`. Only what was seen; what was not run is at the end.

Versions: Node 26.15.1 on the Mac, `pg` 8.23.1, `@nats-io/transport-node` and `@nats-io/jetstream` 3.5.0; PostgreSQL 17.12 (`postgres:17`), NATS 2.15.4 (image by digest), oasdiff 1.46.0 (`tufin/oasdiff`, image by digest; it ran only in a container without network on machine `cad`, never on the Mac). The services are processes of the Mac; the engine and the broker are containers with TLS and their data in memory.

## Commands

| Command | Result |
|---|---|
| `task service-contracts:check` | exit 0 in 4 to 5 s: 27 tests passed, **11 skipped**: K4 with oasdiff, which is not installed on this Mac |
| `task ref:service-contracts` | exit 0 in 127 s, 23:12 to 23:15, from a clean state: K4 11 of 11, 20 checks of the connection, 46 of 46 cases (107.7 s). Also at 14:50, before the correction below: 125.9 s |

The first live run of the piece had 30 of 33 cases. The three failures were faults of the suite: its wait for "everything is read" could end too early, and two cases waited for a service that they had not started. A full run at 14:35 had 42 of 43: the case with 150 refused rows counted the unsent rows before the relay had marked those of its turn. Its wait was corrected; the case then passed in the two full runs after it and three times alone.

**Corrected after a security review, before the run of 23:12.** The clean-up's login, `cad_job`, may empty a content, and for that it had the right to update the column. The same right let it put another text in its place and mark the row unsent, so that the relay sent it as the service's own message. A trigger now lets nobody replace a content, only empty it. In the case B6 of the platform's logins both `cad_job` and the tenant's login are refused, and the rows stay as they were.

## What was seen

**K1 to K5, the contract files.** Every release of the sample passes, 1.8 included, which drops the v1 reader.

- *K1.* Refused: a field that billing reads removed, renamed or retyped in v1. Also when no reader requires it, and the same for a new required field, a required one made optional and a removed value. A new optional field passes.
- *K2.* Refused: v2, or a new value, that the release before does not accept. It passes one release later.
- *K3.* Refused: the v1 reader removed in 1.3 although 1.2 sends v2 (1.1 sent v1); a missing tag; a manifest that does not reach back far enough; a closed reader; an unknown keyword; a type neither accepted nor ignored, by this release or the one before; two files that feed one copy and require different fields. A withdrawn release counts among the six.
- *K4.* oasdiff with `--fail-on WARN` refused an operation removed, a field of a response removed or retyped, a new required field in a request, a minimum for a field that had none, and **a new value in a response of a plain enumeration**. It let pass a new optional field in a request, a new field in a response and a new refusal among the answers of a call. With `--allow-external-refs=false` it did not follow a reference to the file beside it; without the option it did. Our script refused a call that the release before lacks, a call whose method is not one, a file with callbacks, and a `$ref` that leads out of the file, where a change would not be seen.
- *The command.* oasdiff got no file of a build that our script had refused, neither the one under check nor a tag, and ran outside the repository. An alias of YAML in `openapi.yaml` is refused. A contract file or folder that is a symbolic link is refused. A YAML file whose aliases multiply is read at once.
- *K5.* What each release sends fits its own contract, and the release before and the six after read it. A stored message sent on from its text keeps an unknown field; sent on from the typed object it loses it.

**The connection.** 16 checks of the two drivers against small servers of the proof, 4 against the real ones. The password was given on loopback without a CA file, and to the right CA. It was not given to an unknown CA, another CA, a certificate for another name, or a server without TLS where TLS was due.

**B1 to B7.**

| | With the rules | One rule broken on purpose |
|---|---|---|
| B1 | Killed before the commit: neither order nor event | Event after the commit: an order without its event |
| B2 | Killed between sending and mark: two messages in the stream, one effect | No inbox: two effects |
| B2 | A frozen relay: another waits for the end of the lease and takes over; the first one marks nothing when it wakes up | - |
| B2 | 150 rows that the broker refuses stand first, more than a batch of 100: the row behind them left, and so did three later ones; the alert came; all 150 were still there, and each arrived once when the broker took them | Refused rows do not wait: nothing left in 5 seconds and more, only the alert |
| B2 | A refused event, then a later one of the same order: the later one left first, the refused one after it, and the copy equals the order | No check of the version: the copy goes back |
| B2 | One refused row: alone it waits, each time longer; marked `refused` after five tries with others sent in between, with an alert; sent again by the Job, it had one effect. An old unsent row raises an alert. A call repeated with its request id makes one order | - |
| B3 | A lower number that commits last is sent | Last number remembered: never sent |
| B3 | Three events in reverse: the copy ends at the newest | No check of the version: the copy ends at the oldest |
| B3 | Two event types in reverse, and two events of one transaction: the copy equals the order | Only what changed: the address is lost in the first case, the status in the second |
| B4 | acme's credentials on globex's space: refused by the broker, to send and to read. The credential that sends cannot read; the one that reads cannot send a message of its own | - |
| B4 | acme's credential fills the broker with messages of 60 KB until it is refused: globex still sends and reads, because each account has a limit | - |
| B4 | A message marked globex in acme's space: refused, only id and source kept; the same id with the right mark is then accepted | Check off: stored |
| B5 | Back from 1.2 to 1.1 with v2 in the stream and in the outbox: both read | v2 sent a release early: set aside twice with an alert, applied once by the next release that reads it. Unknown types skipped: lost |
| B5 | No envelope, a wrong shape, a step that fails five times: set aside, and the next message is read | - |
| B6 | Two receivers, one has the message; a message older than the broker's retention; an emptied space: the list names exactly the missing pairs, sent again, one effect | "In no inbox": the list is empty although one receiver lacks the event |
| B6 | acme's database put back: see below | A counter as version: a later change never reaches the copy, and nothing says so |
| B7 | Accepted, refused at the first step, refused after it: compensated once, also when killed at each step. Past its due time after a suspension: it asks billing first, and ends done with one reservation | - |
| B7 | Two calls at once, and calls after the end: one saga, one invoice, the present state as answer. Started for a placed and a packed order, not for a shipped or cancelled one. While it is open, a call to cancel or ship gets 409 | - |
| B7 | A shipped or cancelled order: every other status, and another address, gets 409 and changes nothing, no version and no event; no checkout starts afterwards. The ways that are open work; the same call again gets the same answer and sends nothing | - |
| B7 | An order packed while its checkout is open: a refusal still cancels it, with one event, and it cannot be packed again | - |
| B7 | billing, asked by a second saga of an order that has an invoice, and by two sagas that had both reserved: one invoice, the second reservation given back. A repeated question changes nothing | - |
| B7 | An amount of 0, below 0, with decimals, as text or too large: 400, no order. The same in a question to billing (0 and -5): `refused`, no row. The tables refuse 0 and -5 | - |

**B6, acme's database put back.** The list named only the message that had been set aside after the moment, for both receivers. The second source, the damaged database, named two orders and two changes that the restored one does not know, and the two calls that made the orders. The Job sent one event again and refused one order, whose message was still in the broker: it was not applied. The two changes that nobody refused **did arrive**: billing's copy showed the lost address until the order changed again, and that change was accepted. Nine tables of globex and its count of messages were the same before and after. globex's login could connect neither to acme's restored database nor to the two copies beside it.

The Job refuses to run while the tenant's login is on or connected, without a signature, and for a row whose content is gone. The platform's two logins could read no content.

## Rules broken by hand

- Offline, 17 breaks of the checker, the names, the envelope and the rule of the connection: all noticed.
- Live, 10 breaks in the outbox, the inbox, the saga, the list, the Job and the broker's permissions: 7 noticed at once. Three were not: a list that ignores `set_aside`, a relay that marks without holding the lease, and no lease at all. The cases were extended, and now all three are noticed.

## Faults found and repaired

Each check failed first, on the code as it was.

| Fault | Before | Now |
|---|---|---|
| The relay read the first 100 unsent rows only | With 150 refused rows in front, a good row had not left after 30 s | A refused row waits, and comes after rows refused less often |
| No limit on a tenant's account in the broker | acme filled the server; globex's order did not arrive in 30 s | A limit for each account |
| A restored database is a copy, and a copy lets every login connect | globex's login got into acme's restored database (only the connection was tried, not its tables) | The right is taken away from everybody first |
| Names with one sign between id and product | Tenant `acme` of a product `web-shop` and tenant `acme-web` of `shop` had the same database, login and credentials; tenant `cad` of a product `list` had the platform's login | Two signs; an id with two hyphens in a row, or over 30 characters, is refused |
| `list.mjs --damaged` took any database | Another tenant's identifiers would be listed as acme's | Only a database beside the tenant's own |
| A checkout that was done could start again | A second saga and a second invoice for one order; also for a shipped and a cancelled one. An order could be cancelled while its checkout was open | One for an order, held by the state, by billing and by two unique indexes |
| A cancelled or shipped order could be set to `packed` | The call was taken, and a packed order may start a checkout | 409: nothing leaves shipped or cancelled |
| Amounts of 0 and below were taken | Orders of 0, -1 and -4200 cents were made | Refused by the call, by billing and by the tables |
| oasdiff got files that the check had refused | It follows references to files and addresses by default, and reads a `.oasdiff` file where it runs (both from its help) | It gets nothing after a refusal, no reference leads out, and it runs in an empty folder |
| The check of the contracts | It let pass a call with the method `constructor` or `parameters`, a `$ref` to another file or site, and a symbolic link; aliases doubled its work with each level | Refused; read once |

Two changes made on purpose in the new relay were noticed: refused rows not placed after the others (the good row did not leave), and a wait that does not grow.

**Tried with the tenant's own credentials, in a temporary case that is not in the suite.** A message sent with the broker's own command to empty or delete the space as its reply address was not stored, and the space stayed. The credential that reads **can** make the broker put a stored message into the same tenant's space once more, by naming that space as the reply address; it did not reach globex's. Receivers know the id.

## What this asks of the design

1. **A message with another tenant's mark needs a place of its own.** In `set_aside` its id counts as "had", and the right message with the same id would be skipped. Here it is the table `foreign_mark`.
2. **The list needs to know since when a receiver accepts a type**: a table `accepted`, written at the start of a release.
3. **The outbox has no time of creation**, so the alert on the oldest unsent row uses the version, which is a time. With another kind of version it needs a column.
4. **A read-only login "to identifiers" needs views**: the list must know whether a content is still there without reading it.
5. **After a restore, an event that nobody refuses still arrives** if it is in the broker. The person has to decide on every line of the second source, not only on the first list.
6. **The outbox needs two more columns**, `tries` and `next_try`, and its index begins with `tries`.
7. **A limit for each tenant in the broker**, or one tenant can stop the others' sending.

## Limits of this proof

- An order whose checkout is done can still be cancelled by a call; the invoice is not undone. If billing never answers, an order with an open checkout cannot be cancelled by a call. A change of an order carries no request id: a repetition that comes after another change can set an address back.
- The event schemas do not state that an amount is positive: our script knows no `minimum`, and a reader that began to ask for it would set aside older messages. The sender's table holds the rule; the ledger and the copy of billing do not check it.
- `minimum: 1` is in the one `openapi.yaml` of all releases, so no release of the sample is compared with one without it.
- Order: a later event of an entity can leave before a refused one. Seen right for a copy with a version; a receiver that adds up must not depend on the order.
- The count of five tries is in the relay's memory, so a restart begins it again; `tries` and the wait are in the table. The wait was 0.1 to 1 second instead of 1 to 60.
- A refused row leaves only when the rows refused less often leave room in the batch.
- One program holds every release. The neighbours are not images by digest.
- "Put back" is a copy of the database made while the tenant was suspended, not a point-in-time restore. Both services share that database, so they go back together.
- The lease is 3 or 6 seconds and a redelivery comes after 2, instead of 30 seconds. `fsync` is off. Ages of 15 to 101 days are written into the rows.
- The stream is changed by the suite to reverse the order, to lose messages and to refuse a size.
- A type that a receiver did not yet accept when it was sent is on no list (by reading): the check in the pull request has to stop it.
- The exploration of the rules (`model/` of the design) is not here: its eight scenarios with fourteen rules took 429 s in its author's run. Repeated on this Mac with Node's default memory it ended for lack of memory in the fifth scenario; the first four found nothing.

## Not exercised live

- SQL Server and MongoDB: **no outbox there until B1 to B3 have passed on them**. .NET and Python.
- Dapr; a cluster; cloud brokers, their quotas, their expiry of idle subscriptions and their dead-letter places.
- A real restore or change of tier; ADR 0008's approval of the Job; the daily schedule of the list and of the clean-up.
- Products released apart from each other, and **the script that reads the slowest tenant's release before the cut: it is not written**.
- Settling a set-aside message by hand, load, many tenants, several copies of a receiver at once.
- A suspension in which the relay stops first and the receivers empty the space (the suite kills the processes at once); the deletion of spaces and credentials in a purge; two products of one tenant kept apart in the broker (the sample has one product, `shop`).
- The checks in a real pull request, and K4 inside `task service-contracts:check`.
