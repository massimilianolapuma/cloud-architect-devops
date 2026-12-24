# Contracts and events between services

The runnable piece of the chapter "Contracts and events between services" (ADR 0015). Two small services of one product, `orders` and `billing`, in Node.js on PostgreSQL and NATS: contract files checked against older releases, an outbox with a relay, a receiver, the list of what a receiver has not had, and a saga. What was seen, and what was not run, is in `RESULTS.md`.

| Command | What it does | Needs |
|---|---|---|
| `task service-contracts:check` | Offline: K1 to K3 and K5, the envelope, the names, the rule of the connection. K4 with oasdiff only if the command is on the PATH; otherwise it prints that K4 was skipped, which is not a pass | Node, Git, `pnpm install` in this repository |
| `task ref:service-contracts` | K4 with oasdiff from its image, the connection, B1 to B7. `-- B3 B6` runs some cases, without K4 | Machine `cad`, 3 GB of free disk in it, Node, npm, OpenSSL |

`down.sh` removes what the task made, also after a run that was stopped.

## What is where

| Path | Holds |
|---|---|
| `components/*/contract/` | The contracts: `openapi.yaml`, `sends/`, `accepts/`, `ignores.yaml`, `calls.yaml` |
| `releases.json` | The manifest of the builds, with `previous`, and which major versions each release sends and accepts |
| `contracts/` | The check of the pull request: `check.mjs` is the command, `checker.mjs` and `schema.mjs` the rules, `calls.mjs` hands the OpenAPI files to oasdiff |
| `service/schema.sql` | The tables: outbox, lease, inbox, set aside, and the views that the platform reads |
| `service/outbox.mjs`, `service/inbox.mjs` | The relay and the receiver |
| `service/orders.mjs`, `service/billing.mjs` | The two services; the saga is in `orders.mjs` |
| `service/tls.mjs` | The rule of the connection, for PostgreSQL and for NATS |
| `platform/` | What the platform does: `provision.mjs` (database, space, credentials), `list.mjs` (the list, read only), `job.mjs` (the approved Job, and the clean-up) |
| `suite/` | B1 to B7. They drive this sample: its calls, names and tables. `SC_COMMAND` starts the same two services written in another language, on PostgreSQL, with the points of `SC_PAUSE` and the broken rules of `SC_BREAK`. A service of your own needs `harness.mjs` and `cases.mjs` adapted to it; another engine also needs its own tables and queries, those of `platform/` included |

## The check in a pull request

```text
node contracts/check.mjs --repo . --manifest <manifest of the builds> --build 1.8.1
```

It compares the working tree with the release tags `v<build>`: the builds of the release named in `previous`, and those of the last six releases. A missing tag, a manifest that does not reach back far enough and a missing oasdiff are failures. `--without-calls` goes without oasdiff and says so. oasdiff gets nothing of a build that our script has refused, runs outside the repository, so that no `.oasdiff` file of a pull request counts, and follows no reference out of a file. `OASDIFF` names another command, by its whole path. Exit 0: nothing found; 1: refused; 2: wrong use.

## The releases of the sample

| Release | Sends | Accepts |
|---|---|---|
| 1.0 (R0) | v1 | v1 |
| 1.1 (R1) | v1 | v1, v2 |
| 1.2 to 1.7 (R2 to R7) | v2 | v1, v2 |
| 1.8 (R8) | v2 | v2 |

## The connection

Encrypted, with the server's certificate and host name verified, to PostgreSQL and to NATS. Only a host that is exactly `127.0.0.1`, `::1` or `localhost` may go without. `SC_DB_CA` and `SC_NATS_CA` name a file with the CA to trust, and with it loopback is verified too. There is no switch to turn the check off. Passwords come from the environment.

## The relay and a row that the broker refuses

A refused row waits longer after each try, 1, 2, 4 … seconds up to a minute (`SC_RETRY_MS`), and comes after every row that was refused less often. So refused rows, however many, do not keep good ones from leaving. After five tries, each with another row sent since the one before, it is marked `refused`, with an alert; it stays in the outbox until a person sends it again or settles it. A later event of the same entity can therefore leave first: the receiver ends right because an event carries the whole state and a version. A receiver that adds up must not depend on the order.

## The checkout

An order has one checkout and one invoice. A checkout that is refused cancels the order, and nothing leaves `cancelled`.

- *It starts* for an order that is `placed` or `packed`. A packed order has not left, so a refusal can still cancel it; a shipped one cannot come back. Otherwise the call starts nothing and answers with the order as it is, so a caller has to read the status: 200 alone does not say that a checkout began.
- *The status* goes from `placed` to `packed`, `shipped` or `cancelled`, and from `packed` to `shipped` or `cancelled`. Nothing leaves `shipped` or `cancelled`, and the address of such an order stays too, because the goods have left or nothing will be sent. Any other change gets 409, and a call with an address and a status is applied whole or not at all.
- *A repeated call* with what the order already is gets 200 and the order, and sends no event. It carries no request id, so a late repetition, after another change, is a change like any other.
- *While it is open*, a call that would cancel or ship the order gets 409, because the answer of the checkout decides that.
- *billing* gives an order one invoice, whichever saga asks. A second saga of the same order is told of the invoice that exists, and gives back a reservation of its own.
- *An amount* is a positive whole number of cents: the call answers 400, billing answers `refused`, and the tables refuse it too.

The unique indexes and the checks are in `service/schema.sql`.

`minimum: 1` for the amount is a breaking change for oasdiff, and rightly: a caller of the release before may send 0. The sample has one `openapi.yaml` for all its releases, so the line counts from 1.0 on and no release of it is compared with one without. In a service that is already released, find out first that nobody sends such values, or take a new path.

## Names

An id never has two hyphens in a row (ADR 0006), so what follows an id begins with two: `acme__shop` is the database and the login, `acme--shop-send`, `acme--shop-read` and `acme--platform` are the credentials in the broker, `acme__shop__damaged` is a database kept beside it. With one sign, tenant `acme` of a product `web-shop` and tenant `acme-web` of the product `shop` would have the same login. All names are made in `service/names.mjs`.

## Simplifications

- One program holds every release and `SC_BUILD` picks one. A real image holds the files of its own release only.
- `SC_BREAK` and `SC_PAUSE` (`service/proof.mjs`) exist for the proof: they switch a rule off or stop the process at a point. The suite needs them: keep them in a build for tests, and leave them out of the image that is released.
- Both services use one login of the tenant. ADR 0014 gives one for each release.
- The calls are not authenticated: that is the token of ADR 0007.
- `foreign_mark` is a table that the design does not have: ids of messages with another tenant's mark. In `set_aside` such an id would count as "had", and hide the right message with the same id.
