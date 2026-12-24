// What the platform makes for one tenant and product: database, login, and the space in the broker. The product's own
// credentials can make none of it.
import { readFileSync } from 'node:fs';
import { AckPolicy, DeliverPolicy, jetstreamManager, RetentionPolicy, StorageType } from '@nats-io/jetstream';
import { consumerOf, databaseOf, spaceOf } from '../service/names.mjs';
import { pool } from '../service/store.mjs';

export const RECEIVERS = ['orders.checkout', 'billing.ledger', 'billing.copy'];
const SCHEMA = readFileSync(new URL('../service/schema.sql', import.meta.url), 'utf8');
const literal = (s) => `'${s.replaceAll("'", "''")}'`;

/** The platform's two logins, once per server. */
export async function platformLogins(admin, { list, job }) {
  for (const [n, p] of [['cad_list', list], ['cad_job', job]]) await admin.query(`create role ${n} login password ${literal(p)}`);
}
export async function database(admin, tenant, { password, superuser }) {
  const d = databaseOf(tenant);
  if (!(await admin.query('select 1 from pg_roles where rolname = $1', [d])).rowCount) await admin.query(`create role ${d} login password ${literal(password)}`);
  await admin.query(`create database ${d}`); await admin.query(`revoke connect on database ${d} from public`); await admin.query(`grant connect on database ${d} to ${d}, cad_list, cad_job`);
  const p = pool({ database: d, user: 'postgres', password: superuser, max: 1 });
  try { await p.query(SCHEMA.replaceAll('{{app}}', d)); } finally { await p.end(); }
}
/** Unread messages are kept seven days; a durable consumer without `inactive_threshold` never expires. No filter on it. */
export async function space(nc, tenant, { days = 7, ackWait = 30, storage = StorageType.File } = {}) {
  const m = await jetstreamManager(nc); const { stream, subjects } = spaceOf(tenant);
  await m.streams.add({ name: stream, subjects: [subjects], retention: RetentionPolicy.Limits, storage, max_age: days * 86400e9, max_msg_size: 65536 });
  for (const r of RECEIVERS) await m.consumers.add(stream, { durable_name: consumerOf(r), ack_policy: AckPolicy.Explicit, deliver_policy: DeliverPolicy.All, ack_wait: ackWait * 1e9, max_deliver: -1 });
}
export const dropSpace = async (nc, tenant) => { const m = await jetstreamManager(nc); await m.streams.delete(spaceOf(tenant).stream).catch((e) => { if (e.name !== 'StreamNotFoundError') throw e; }); };
