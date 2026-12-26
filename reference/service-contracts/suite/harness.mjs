// Drives the services as processes of this machine, through their tables, the broker and their calls. The same two
// services in another language join by giving their own command in SC_COMMAND; another service or engine needs this file and
// cases.mjs adapted. PostgreSQL is what the assertions read.
import { spawn } from 'node:child_process';
import { once } from 'node:events';
import { createInterface } from 'node:readline';
import { fileURLToPath } from 'node:url';
import { jetstream, jetstreamManager, StorageType } from '@nats-io/jetstream';
import { broker } from '../service/broker.mjs';
import { databaseOf, loginsOf, spaceOf } from '../service/names.mjs';
import { pool } from '../service/store.mjs';
import { database, dropSpace, space } from '../platform/provision.mjs';

const { env } = process; const MAIN = fileURLToPath(new URL('../service/main.mjs', import.meta.url));
export const sleep = (ms) => new Promise((r) => { setTimeout(r, ms); });
export const TENANTS = ['acme', 'globex']; export const NOW = '1.2.0';
/** Waits for a value that is true. Thirty seconds is the limit of every wait of the suite. */
export async function until(what, f, ms = 30000) {
  const end = Date.now() + ms; let last;
  for (;;) { try { last = await f(); if (last) return last; } catch (e) { last = e.message; } if (Date.now() > end) throw new Error(`waited ${ms / 1000} s for: ${what} (last: ${JSON.stringify(last)})`); await sleep(50); }
}

const live = new Set();
export class Service {
  constructor(service, tenant, { build = NOW, ...more } = {}) {
    const T = tenant.toUpperCase(); const own = Object.fromEntries(Object.entries(env).filter(([k]) => ['PATH', 'HOME', 'TMPDIR'].includes(k) || /^SC_(DB|NATS)_(HOST|PORT|CA)$/.test(k)));
    const [cmd, ...args] = env.SC_COMMAND ? env.SC_COMMAND.split(' ') : ['node', MAIN];
    this.p = spawn(cmd, args, { stdio: ['ignore', 'pipe', 'pipe'], env: { ...own, SC_SERVICE: service, SC_TENANT: tenant, SC_BUILD: build, SC_DB_PASSWORD: env.SC_APP, SC_NATS_SEND: env[`SC_SEND_${T}`], SC_NATS_READ: env[`SC_READ_${T}`], SC_IDLE_MS: '100', SC_LEASE_MS: '3000', SC_MARGIN_MS: '1000', SC_RETRY_MS: '1000', ...more } });
    live.add(this); this.tenant = tenant; this.lines = []; this.err = ''; this.p.stderr.on('data', (d) => { this.err += d; });
    createInterface({ input: this.p.stdout }).on('line', (l) => { try { this.lines.push(JSON.parse(l)); } catch { this.err += l; } });
    this.over = once(this.p, 'close').then(() => { live.delete(this); this.ended = true; });
  }
  line(what, f) { return until(what, () => { const l = this.lines.find(f); if (!l && this.ended) throw new Error(`the process ended: ${this.err}`); return l; }); }
  async ready() { this.port = (await this.line('ready', (l) => l.ready)).port; return this; }
  paused(point) { return this.line(`paused at ${point}`, (l) => l.paused === point); }
  alerted(what) { return this.line(`the alert "${what}"`, (l) => l.alert === what); }
  wake() { this.p.kill('SIGCONT'); }
  async kill() { this.p.kill('SIGKILL'); await this.over; }
  async call(method, path, body, headers = {}) {
    const r = await fetch(`http://127.0.0.1:${this.port}${path}`, { method, headers: { 'content-type': 'application/json', ...headers }, ...(body ? { body: JSON.stringify(body) } : {}) });
    if (r.status !== 200) throw new Error(`${method} ${path}: ${r.status}`); return r.json();
  }
  place(amount = 4200, address = 'Via Roma 1', request = crypto.randomUUID()) { return this.call('POST', '/v1/orders', { address, amount }, { 'request-id': request }); }
  change(order, body) { return this.call('PATCH', `/v1/orders/${order}`, body); }
}
export const start = (service, tenant, more) => new Service(service, tenant, more).ready();
export const stopAll = async (tenant) => { await Promise.all([...live].filter((s) => !tenant || s.tenant === tenant).map((s) => s.kill())); };

export const admin = pool({ database: 'postgres', user: 'postgres', password: env.SC_ADMIN, max: 2 });
const pools = new Map(); const brokers = new Map();
/** Asks a tenant's database, as the engine's administrator. */
export async function sql(tenant, text, values) {
  if (!pools.has(tenant)) pools.set(tenant, pool({ database: databaseOf(tenant), user: 'postgres', password: env.SC_ADMIN, max: 3 }));
  return (await pools.get(tenant).query(text, values)).rows;
}
export const one = async (...a) => Object.values((await sql(...a))[0] ?? {})[0];
export const count = async (tenant, table, where = 'true', values = []) => Number(await one(tenant, `select count(*) from ${table} where ${where}`, values));
export const leave = async (tenant) => { await pools.get(tenant)?.end(); pools.delete(tenant); };
export async function platform(tenant) {
  if (!brokers.has(tenant)) { const nc = await broker({ user: loginsOf(tenant).platform, pass: env.SC_PLATFORM }); brokers.set(tenant, { nc, js: jetstream(nc), m: await jetstreamManager(nc) }); }
  return brokers.get(tenant);
}
export const messages = async (tenant) => (await (await platform(tenant)).m.streams.info(spaceOf(tenant).stream)).state.messages;
export const makeSpace = async (tenant) => space((await platform(tenant)).nc, tenant, { ackWait: 2, storage: StorageType.Memory });
export const newSpace = async (tenant) => { await dropSpace((await platform(tenant)).nc, tenant); await makeSpace(tenant); };
/** Everything new: both tenants, their databases and their spaces. */
export async function fresh() {
  await stopAll();
  for (const t of TENANTS) {
    await leave(t); await admin.query(`drop database if exists ${databaseOf(t)} with (force)`); await admin.query(`drop database if exists ${databaseOf(t)}__damaged with (force)`);
    await database(admin, t, { password: env.SC_APP, superuser: env.SC_ADMIN }); await admin.query(`alter role ${databaseOf(t)} login`); await newSpace(t);
  }
}
/** What the platform does at a suspension: the processes end, the login is off, its sessions are over. */
export async function suspend(tenant) {
  await stopAll(tenant); const d = databaseOf(tenant); await admin.query(`alter role ${d} nologin`); await admin.query('select pg_terminate_backend(pid) from pg_stat_activity where usename = $1', [d]);
  await until('no session of the tenant', async () => !(await admin.query('select 1 from pg_stat_activity where usename = $1', [d])).rowCount);
}
export const resume = (tenant) => admin.query(`alter role ${databaseOf(tenant)} login`);
/** Everything sent and everything read, by every receiver: both services have to run. The stream must not have grown meanwhile. */
export const quiet = (tenant) => until('everything is sent and read', async () => {
  const { m } = await platform(tenant); const { stream } = spaceOf(tenant); const last = async () => (await m.streams.info(stream)).state.last_seq;
  const unsent = async () => await count(tenant, 'orders.outbox', 'sent_at is null and refused is null') + await count(tenant, 'billing.outbox', 'sent_at is null');
  const before = await last(); if (await unsent()) return false;
  for await (const c of m.consumers.list(stream)) if (c.num_pending + c.num_ack_pending) return false;
  return await unsent() === 0 && await last() === before;
});
/** Takes every message out of the space and puts it back in another order, as a broker may. */
export async function reorder(tenant, order) {
  const { js, m } = await platform(tenant); const { stream } = spaceOf(tenant); const { state } = await m.streams.info(stream); const all = [];
  for (let i = state.first_seq; i <= state.last_seq; i++) all.push(await m.streams.getMessage(stream, { seq: i }));
  await m.streams.purge(stream); for (const x of order(all)) await js.publish(x.subject, x.data); return all.length;
}
/** The copy as billing holds it, and the order as orders holds it. */
export const copyOf = async (t, id) => (await sql(t, 'select address, status, amount::int from billing.order_copy where order_id = $1', [id]))[0];
export const orderOf = async (t, id) => (await sql(t, 'select address, status, amount::int from orders.orders where id = $1', [id]))[0];
export async function end() { await stopAll(); for (const t of [...pools.keys()]) await leave(t); await admin.end(); for (const { nc } of brokers.values()) await nc.close(); }
