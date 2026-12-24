// One service of one tenant: SC_SERVICE, SC_TENANT, SC_BUILD. Passwords come from the environment only.
import { jetstream } from '@nats-io/jetstream';
import { billing } from './billing.mjs';
import { broker } from './broker.mjs';
import { inbox } from './inbox.mjs';
import { databaseOf, loginsOf, service as known, tenant as name } from './names.mjs';
import { orders } from './orders.mjs';
import { relay } from './outbox.mjs';
import { alert, say } from './proof.mjs';
import { pool } from './store.mjs';

const { env } = process; const service = known(env.SC_SERVICE); const tenant = name(env.SC_TENANT); const build = env.SC_BUILD;
const ms = (k, d) => (env[k] ? Number(env[k]) : d); const only = env.SC_RECEIVERS?.split(',');
const db = pool({ database: databaseOf(tenant), user: databaseOf(tenant), password: env.SC_DB_PASSWORD });
const user = loginsOf(tenant); const [send, read] = await Promise.all([broker({ user: user.send, pass: env.SC_NATS_SEND }), broker({ user: user.read, pass: env.SC_NATS_READ })]);
const app = { orders, billing }[service]({ db, build, due: ms('SC_DUE_MS', 60000) });
const box = inbox({ db, tenant, service, build, receivers: app.receivers });
await box.start();
const port = await app.start?.();
const dead = (e) => { alert('stopped', { error: e?.name, code: e?.code }); process.exit(1); };
if (env.SC_RELAY !== 'off') relay({ db, js: jetstream(send), tenant, service, lease: ms('SC_LEASE_MS', 30000), margin: ms('SC_MARGIN_MS', 10000), idle: ms('SC_IDLE_MS', 1000), longest: ms('SC_RETRY_MS', 60000), late: ms('SC_LATE_MS', 600000) }).catch(dead);
for (const r of Object.keys(app.receivers)) box.listen(jetstream(read), r, only).catch(dead);
say({ ready: service, port });
