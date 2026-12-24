// B1 to B7 of design.md. A case runs with the rules, and then with one rule broken on purpose, where the failure must show.
import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import { jetstream } from '@nats-io/jetstream';
import { broker } from '../service/broker.mjs';
import { envelope } from '../service/message.mjs';
import { databaseOf, spaceOf } from '../service/names.mjs';
import { orderEvent } from '../service/shapes.mjs';
import { pool } from '../service/store.mjs';
import { clean, job } from '../platform/job.mjs';
import { list, lost } from '../platform/list.mjs';
import { admin, copyOf, count, fresh, leave, messages, newSpace, one, orderOf, platform, quiet, reorder, resume, sleep, sql, start, stopAll, suspend, until } from './harness.mjs';

const { env } = process; const A = 'acme'; const G = 'globex'; const same = assert.deepEqual;
const as = (user, password, database = databaseOf(A)) => pool({ database, user, password, max: 2 });
const listed = async (opts) => { const db = as('cad_list', env.SC_LIST_PASSWORD); try { return await list(db, opts); } finally { await db.end(); } };
const pairs = (rows) => rows.map((r) => `${r.receiver} ${r.id}`).toSorted();
const put = async (from, to) => { await admin.query(`create database ${to} template ${from}`); await admin.query(`revoke connect on database ${to} from public`); }; // a copy does not take over who may connect
const work = async (decision) => { const db = as('cad_job', env.SC_JOB_PASSWORD); try { return await job(db, A, decision); } finally { await db.end(); } };
const eventOf = (order, kind = 'placed') => one(A, "select id from orders.outbox where subject = $1 and type like 'orders.order-' || $2 || '.%' order by seq desc limit 1", [order, kind]);
const both = (id) => [`billing.copy ${id}`, `billing.ledger ${id}`];
const ledger = (order) => count(A, 'billing.ledger', order ? 'order_id = $1' : 'true', order ? [order] : []);

export const cases = [];
const add = (name, run) => cases.push({ name, run });

// ---- B3 and B6 first: their failures are silent.
for (const brk of ['', 'last-number']) add(`B3 a lower number commits last${brk ? ': LOST when the relay remembers the last number' : ''}`, async () => {
  await fresh(); await start('billing', A); const o = await start('orders', A, { SC_BREAK: brk }); const low = randomUUID();
  const slow = as(databaseOf(A), env.SC_APP); const c = await slow.connect(); const e = orderEvent('order-placed', { order: low, address: 'Via Po 2', status: 'placed', amount: 100 }, '1.2.0');
  await c.query('begin'); await c.query('insert into orders.outbox (id, type, subject, version, data) values ($1, $2, $3, 1, $4)', [randomUUID(), e.type, low, JSON.stringify(e.data)]);
  const high = await o.place(); await until('the higher number arrives', () => ledger(high.order));
  assert.ok(await one(A, 'select max(seq) from orders.outbox where subject = $1', [high.order]) > 1, 'the open transaction holds the lower number');
  await c.query('commit'); c.release(); await slow.end();
  if (!brk) await until('the lower number arrives', () => ledger(low));
  else { const next = await o.place(); await until('a later one arrives', () => ledger(next.order)); await sleep(500); same(await ledger(low), 0); same(await count(A, 'orders.outbox', 'sent_at is null'), 1); }
});
for (const brk of ['', 'no-version']) add(`B3 an older event arrives later${brk ? ': the copy GOES BACK without the check of the version' : ''}`, async () => {
  await fresh(); const o = await start('orders', A); const { order } = await o.place(); await o.change(order, { address: 'Via Po 2' }); await o.change(order, { address: 'Via Po 3' });
  await until('three are sent', async () => await count(A, 'orders.outbox', 'sent_at is not null') === 3); same(await reorder(A, (m) => m.toReversed()), 3);
  await start('billing', A, { SC_BREAK: brk }); await quiet(A);
  same((await copyOf(A, order)).address, brk ? 'Via Roma 1' : 'Via Po 3'); same(await ledger(order), 1);
});
for (const brk of ['', 'partial']) {
  add(`B3 two event types of one order in reverse${brk ? ': the address is LOST when events carry only what changed' : ': nothing is missing'}`, async () => {
    await fresh(); const o = await start('orders', A, { SC_BREAK: brk }); const { order } = await o.place(); await o.change(order, { address: 'Via Po 2' }); await o.change(order, { status: 'packed' });
    await until('three are sent', async () => await count(A, 'orders.outbox', 'sent_at is not null') === 3); await reorder(A, (m) => m.toReversed());
    await start('billing', A, { SC_BREAK: brk }); await quiet(A); const c = await copyOf(A, order); same(c.status, 'packed');
    if (brk) assert.notEqual(c.address, 'Via Po 2'); else same(c, await orderOf(A, order));
  });
  add(`B3 two events of one transaction${brk ? ': the second is LOST when events carry only what changed' : ': nothing is missing'}`, async () => {
    await fresh(); await start('billing', A, { SC_BREAK: brk }); const o = await start('orders', A, { SC_BREAK: brk }); const { order } = await o.place(); await o.change(order, { address: 'Via Po 2', status: 'packed' }); await quiet(A);
    same(await count(A, 'orders.outbox', 'subject = $1', [order]), 3); const c = await copyOf(A, order); same(c.address, 'Via Po 2');
    if (brk) same(c.status, 'placed'); else same(c, await orderOf(A, order));
  });
}

add('B6 two receivers, one has the message: the list names the other, and nothing else; "in no inbox" names NOBODY', async () => {
  await fresh(); const o = await start('orders', A); let b = await start('billing', A); const had = await o.place(); await quiet(A); await b.kill();
  b = await start('billing', A, { SC_RECEIVERS: 'billing.copy' }); const { order } = await o.place(); await until('the copy has it', () => copyOf(A, order));
  await until('it is marked as sent', async () => await count(A, 'orders.outbox', 'sent_at is null') === 0); const { m } = await platform(A); await m.streams.purge(spaceOf(A).stream); // the broker loses it
  const id = await eventOf(order); same(pairs(await listed()), [`billing.ledger ${id}`]); same(pairs(await listed({ any: true })), []);
  same(pairs(await listed({ olderThan: 60 })), [], 'the daily list waits an hour');
  await assert.rejects(work({ signedBy: 'on call', again: [{ source: '/shop/orders', id }] }), /not suspended/);
  await suspend(A); await assert.rejects(work({ again: [{ source: '/shop/orders', id }] }), /signed/); same((await work({ signedBy: 'on call', again: [{ source: '/shop/orders', id }] })).again, 1); await resume(A);
  await start('billing', A); await start('orders', A); await until('the ledger has it', () => ledger(order)); await quiet(A);
  same(pairs(await listed()), []); same([await ledger(order), await ledger(had.order)], [1, 1]);
});
for (const [name, empty] of [
  ['a short suspension, a message older than the broker keeps', async () => { const { m } = await platform(A); const { stream } = spaceOf(A); await m.streams.update(stream, { max_age: 1e9, duplicate_window: 1e9 }); await until('the broker drops it', async () => await messages(A) === 0); await m.streams.update(stream, { max_age: 7 * 86400e9 }); }],
  ['an emptied space, as in a change of tier', () => newSpace(A)],
]) add(`B6 ${name}: on the list for both receivers, sent again, one effect`, async () => {
  await fresh(); const o = await start('orders', A); const b = await start('billing', A); const had = await o.place(); await quiet(A); await b.kill();
  const { order } = await o.place(); await until('it is sent', async () => await count(A, 'orders.outbox', 'sent_at is null') === 0); const id = await eventOf(order);
  await suspend(A); await empty(); same(pairs(await listed()), both(id));
  await sql(A, "update billing.inbox set last_seen = now() - interval '99 days'");
  same(await work({ signedBy: 'on call', again: [{ source: '/shop/orders', id }] }), { again: 1, refused: 0, renewed: await count(A, 'billing.inbox') + await count(A, 'orders.inbox') });
  same(await count(A, 'billing.inbox', "last_seen < now() - interval '1 day'"), 0, 'every id is renewed');
  await resume(A); await start('billing', A); await start('orders', A); await until('it arrives', () => ledger(order)); await quiet(A);
  same([await ledger(order), await ledger(had.order)], [1, 1]); same(await copyOf(A, order), await orderOf(A, order)); same(pairs(await listed()), []);
});
for (const brk of ['', 'counter']) add(`B6 the database of acme is put back${brk ? ': a later change is REFUSED IN SILENCE when the version is a counter' : ': the list, the decision, later changes, globex untouched'}`, async () => {
  await fresh(); const e = { SC_BREAK: brk }; const d = databaseOf(A);
  await start('billing', G); const og = await start('orders', G); const g = await og.place(); await until('globex has its order', async () => await count(G, 'billing.ledger') === 1 && await count(G, 'billing.order_copy') === 1);
  const digest = async () => { const out = [await messages(G)]; for (const t of ['orders.orders', 'orders.outbox', 'orders.inbox', 'billing.outbox', 'billing.inbox', 'billing.set_aside', 'billing.foreign_mark', 'billing.ledger', 'billing.order_copy']) out.push(await one(G, `select md5(coalesce(string_agg(x::text, '|' order by x::text), '')) from ${t} x`)); return out; };
  const before = await digest();
  // Until the moment: one order read by all, one that is sent and that nobody has read.
  let o = await start('orders', A, e); let b = await start('billing', A, e); const old = await o.place(); await quiet(A); await b.kill();
  const o1 = await o.place(); await until('it is sent', async () => await count(A, 'orders.outbox', 'sent_at is null') === 0); const e1 = await eventOf(o1.order);
  await suspend(A); await leave(A); await admin.query(`drop database if exists ${d}__moment with (force)`); await put(d, `${d}__moment`); const moment = (await admin.query('select clock_timestamp() t')).rows[0].t; await resume(A);
  // After it: a release that cannot read v2 sets the message aside; another order; one that stays in the broker; two changes.
  o = await start('orders', A, e); b = await start('billing', A, { ...e, build: '1.0.0' }); const o2 = await o.place(); await until('both are set aside, twice', async () => await count(A, 'billing.set_aside') === 4); await b.kill();
  const o3 = await o.place(); await o.change(old.order, { address: 'Via Po 2' }); await o.change(old.order, { address: 'Via Po 3' }); await until('all is sent', async () => await count(A, 'orders.outbox', 'sent_at is null') === 0);
  const [e2, e3] = [await eventOf(o2.order), await eventOf(o3.order)]; const moved = (await sql(A, "select id from orders.outbox where type like '%address-changed%' order by seq")).map((r) => r.id);
  await suspend(A); await leave(A); await admin.query(`alter database ${d} rename to ${d}__damaged`); await put(`${d}__moment`, d); await admin.query(`grant connect on database ${d} to ${d}, cad_list, cad_job`); await admin.query(`grant connect on database ${d}__damaged to cad_list`);
  for (const x of [d, `${d}__moment`, `${d}__damaged`]) { const p = as(databaseOf(G), env.SC_APP, x); await assert.rejects(p.query('select 1'), /permission denied for database/, `globex at the door of ${x}`); await p.end(); }
  if (!brk) {
    same(pairs(await listed()), both(e1), 'only the message that was set aside after the moment');
    const [now, bad] = [as('cad_list', env.SC_LIST_PASSWORD), as('cad_list', env.SC_LIST_PASSWORD, `${d}__damaged`)]; const l = await lost(now, bad, moment); await now.end(); await bad.end();
    same(l.facts.map((f) => f.id), [e2, e3, ...moved]); same(l.calls.map((c) => c.result), [o2.order, o3.order]);
  }
  await work({ signedBy: 'the owner of shop', again: [{ source: '/shop/orders', id: e1 }], refuse: ['billing.ledger', 'billing.copy'].map((receiver) => ({ receiver, source: '/shop/orders', id: e3, type: 'orders.order-placed.v2' })) });
  await resume(A); await start('billing', A, e); o = await start('orders', A, e); await until('it arrives', () => ledger(o1.order)); await quiet(A);
  // The two changes that nobody refused still arrive: the copy is ahead of the restored order, until the order changes again.
  same((await copyOf(A, old.order)).address, 'Via Po 3'); same((await orderOf(A, old.order)).address, 'Via Roma 1');
  await o.change(old.order, { status: 'packed' }); await quiet(A);
  if (brk) { same((await copyOf(A, old.order)).status, 'placed'); return; }
  same(await copyOf(A, old.order), await orderOf(A, old.order)); same([await ledger(old.order), await ledger(o1.order), await ledger(o2.order), await ledger(o3.order)], [1, 1, 0, 0]); same(await copyOf(A, o3.order), undefined);
  same(pairs(await listed()), []); same(await digest(), before); same((await og.call('GET', `/v1/orders/${g.order}`)).order, g.order);
});
add('B6 the platform logins see no content; the clean-up keeps ids 45 and 100 days; a row without content is entered by hand', async () => {
  await fresh(); const o = await start('orders', A); await start('billing', A); const [x, y, z] = [await o.place(), await o.place(), await o.place()]; await quiet(A);
  const [l, j] = [as('cad_list', env.SC_LIST_PASSWORD), as('cad_job', env.SC_JOB_PASSWORD)];
  for (const db of [l, j]) for (const q of ['select data from orders.outbox', 'select message from billing.set_aside', 'select * from orders.orders']) await assert.rejects(db.query(q), /permission denied/);
  await assert.rejects(l.query('update orders.outbox set sent_at = null'), /permission denied/);
  const [ex, ey, ez] = [await eventOf(x.order), await eventOf(y.order), await eventOf(z.order)];
  const before = await sql(A, 'select id, data, sent_at from orders.outbox order by seq');
  const app = as(databaseOf(A), env.SC_APP);
  for (const db of [j, app]) await assert.rejects(db.query("update orders.outbox set data = '{}', sent_at = null where id = $1", [ez]), /only emptied, never replaced/);
  await app.end();
  await assert.rejects(j.query("insert into orders.outbox (id, type, subject, version, data) values (gen_random_uuid(), 'x', 'x', 1, '{}')"), /permission denied/);
  same(await sql(A, 'select id, data, sent_at from orders.outbox order by seq'), before);
  const age = (id, days) => sql(A, "update orders.outbox set sent_at = now() - $2 * interval '1 day' where id = $1", [id, days]); await age(ex, 15); await age(ey, 46);
  const seen = (id, days) => sql(A, "update billing.inbox set last_seen = now() - $2 * interval '1 day' where id = $1", [id, days]); await seen(ey, 99); await seen(ez, 101);
  await clean(j); same(await sql(A, 'select id, data is not null as has from orders.outbox order by seq'), [{ id: ex, has: false }, { id: ez, has: true }]);
  same((await sql(A, 'select distinct id from billing.inbox')).map((r) => r.id).toSorted(), [ex, ey].toSorted()); await l.end(); await j.end();
  await suspend(A); await assert.rejects(work({ signedBy: 'on call', again: [{ source: '/shop/orders', id: ex }] }), /by hand/);
});

for (const brk of ['', 'after-commit']) add(`B1 killed before the commit${brk ? ': a change WITHOUT its event when the event comes after the commit' : ': neither change nor event'}`, async () => {
  await fresh(); const o = await start('orders', A, { SC_PAUSE: 'change:before-commit', SC_BREAK: brk }); o.place().catch(() => {}); await o.paused('change:before-commit'); await o.kill();
  await until('the engine ends its session', async () => !(await admin.query('select 1 from pg_stat_activity where usename = $1', [databaseOf(A)])).rowCount);
  same([await count(A, 'orders.orders'), await count(A, 'orders.outbox')], brk ? [1, 0] : [0, 0]);
  if (!brk) { const again = await start('orders', A); await again.place(); same([await count(A, 'orders.orders'), await count(A, 'orders.outbox')], [1, 1]); }
});

for (const brk of ['', 'no-inbox']) add(`B2 killed between sending and mark${brk ? ': TWO effects without an inbox' : ': sent twice, one effect'}`, async () => {
  await fresh(); await start('billing', A, { SC_BREAK: brk }); const o = await start('orders', A, { SC_PAUSE: 'relay:sent' }); const { order } = await o.place(); await o.paused('relay:sent'); await o.kill();
  same(await count(A, 'orders.outbox', 'sent_at is null'), 1); await start('orders', A); await quiet(A); same(await messages(A), 2); same(await ledger(order), brk ? 2 : 1);
});
add('B2 a relay frozen past its lease: another waits for the lease, then takes over; the first one wakes up and marks nothing; one effect', async () => {
  await fresh(); await start('billing', A); const lease = { SC_LEASE_MS: '6000' }; const frozen = await start('orders', A, { ...lease, SC_PAUSE: 'relay:sent' }); const { order } = await frozen.place(); await frozen.paused('relay:sent');
  const unsent = () => count(A, 'orders.outbox', 'sent_at is null'); const other = await start('orders', A, lease); await sleep(1000); same([await messages(A), await unsent()], [1, 1], 'while the lease holds, the other does nothing');
  await until('the other relay sends it', async () => await unsent() === 0); same(await messages(A), 2); await other.kill();
  // Marked unsent, as the approved Job does, while the first relay still believes that its sending counts.
  await sql(A, 'update orders.outbox set sent_at = null'); frozen.wake(); await until('it sends it again, once it has the lease', async () => await unsent() === 0); same(await messages(A), 3, 'it did not mark what it had sent before');
  const next = await frozen.place(); await quiet(A); same([await ledger(order), await ledger(next.order)], [1, 1]);
});
const limit = async (bytes) => { const { m } = await platform(A); await m.streams.update(spaceOf(A).stream, { max_msg_size: bytes }); }; const BIG = 'x'.repeat(5000);
const waiting = (where = 'true') => count(A, 'orders.outbox', `sent_at is null and refused is null and ${where}`);
for (const brk of ['', 'no-wait']) add(`B2 150 rows that the broker refuses stand first, more than a batch${brk ? ': NOTHING leaves when they do not wait' : ': the next rows leave, nothing is dropped, the alert comes'}`, async () => {
  await fresh(); await limit(2000); await start('billing', A); const o = await start('orders', A, { SC_BREAK: brk, SC_LATE_MS: '1000', SC_RETRY_MS: '50' }); // they are due again at every turn
  for (let i = 0; i < 150; i++) await o.place(100, BIG); const { order } = await o.place();
  if (brk) { await o.alerted('unsent'); await sleep(5000); same([await waiting(), await ledger()], [151, 0]); return; }
  await until('the row behind them leaves', () => ledger(order)); await o.alerted('unsent');
  for (let i = 0; i < 3; i++) { await sleep(700); const next = await o.place(); await until('so does a later one, while the others are tried again', () => ledger(next.order), 3000); }
  // The relay marks at the end of its turn, after the receivers may have the message.
  await until('the four that left are marked, and every refused row is still there', async () => await count(A, 'orders.outbox', 'sent_at is null') === 150); same(await count(A, 'orders.outbox'), 154);
  await limit(65536); await quiet(A); same([await ledger(), await messages(A)], [154, 154], 'the broker takes them: each arrives once');
});
for (const brk of ['', 'no-version']) add(`B2 a refused event leaves after a later one of the same order${brk ? ': the copy GOES BACK without the check of the version' : ': the copy ends right'}`, async () => {
  await fresh(); await limit(2000); await start('billing', A, { SC_BREAK: brk }); const o = await start('orders', A); const { order } = await o.place(); await o.change(order, { address: BIG }); await until('it is refused, and waits', () => waiting('tries > 0'));
  await o.change(order, { address: 'Via Po 3', status: 'packed' }); await until('the later ones pass it', async () => (await copyOf(A, order))?.status === 'packed'); same(await waiting(), 1); same(await copyOf(A, order), await orderOf(A, order));
  await limit(65536); await quiet(A); same(await messages(A), 4); same((await copyOf(A, order)).address, brk ? BIG : 'Via Po 3'); if (!brk) same(await copyOf(A, order), await orderOf(A, order));
});
add('B2 a row that the broker always refuses: alone it waits; while others pass it is marked after five tries, with an alert; a person sends it again', async () => {
  await fresh(); await limit(2000); await start('billing', A); const o = await start('orders', A);
  const big = await o.place(100, BIG); await until('it was tried more than five times', () => waiting('tries > 5')); same(await waiting(), 1, 'alone it only waits: it may be the broker');
  await until('it waits longer than at first, 0.1 s', () => waiting("next_try > clock_timestamp() + interval '0.5 seconds'"));
  let n = 0; await until('it is marked', async () => { const { order } = await o.place(); n++; await until('the others pass', () => ledger(order)); await sleep(200); return o.lines.some((l) => l.alert === 'refused'); });
  const id = await eventOf(big.order); same((await o.alerted('refused')).id, id); assert.match(await one(A, 'select refused from orders.outbox where subject = $1', [big.order]), /size/i); same([await ledger(big.order), await ledger()], [0, n]);
  await quiet(A); await limit(65536); await suspend(A); await work({ signedBy: 'on call', again: [{ source: '/shop/orders', id }] }); await resume(A); await start('billing', A); await start('orders', A); await until('it arrives', () => ledger(big.order)); await quiet(A); same(await ledger(), n + 1);
});
add('B2 a call with the same request id makes one order and gets its present state', async () => {
  await fresh(); const o = await start('orders', A); const id = randomUUID(); const [x, y] = await Promise.all([o.place(100, 'Via Po 2', id), o.place(100, 'Via Po 2', id)]); same(x, y); await o.change(x.order, { status: 'packed' });
  same((await o.place(100, 'Via Po 2', id)).status, 'packed'); same([await count(A, 'orders.orders'), await count(A, 'orders.outbox')], [1, 2]);
});
add('B2 an unsent row that is too old raises the alert', async () => {
  await fresh(); const { m } = await platform(A); const o = await start('orders', A, { SC_LATE_MS: '1000' }); await m.streams.delete(spaceOf(A).stream); await o.place(); await o.alerted('unsent'); same(await count(A, 'orders.outbox', 'sent_at is null and refused is null'), 1);
});

add("B4 acme's credential on globex's space is refused by the broker, to send and to read", async () => {
  await fresh(); const id = randomUUID(); const mine = spaceOf(A); const theirs = spaceOf(G); const text = 'x';
  const [send, read] = await Promise.all([broker({ user: 'acme--shop-send', pass: env.SC_SEND_ACME }), broker({ user: 'acme--shop-read', pass: env.SC_READ_ACME })]);
  try {
    await assert.rejects(jetstream(send).publish(`${theirs.prefix}orders.order-placed.v2`, text, { timeout: 3000 }), /permission/i);
    await assert.rejects(jetstream(read).consumers.get(theirs.stream, 'billing_copy'), /permission|timeout/i);
    await assert.rejects(jetstream(read).publish(`${mine.prefix}orders.order-placed.v2`, text, { timeout: 3000 }), /permission/i, 'the credential that reads cannot send');
    await assert.rejects(jetstream(send).consumers.get(mine.stream, 'billing_copy'), /permission|timeout/i, 'the credential that sends cannot read');
    same([await messages(G), await messages(A)], [0, 0]);
    await jetstream(send).publish(`${mine.prefix}orders.order-placed.v2`, envelope({ id, service: 'orders', type: 'orders.order-placed.v2', subject: id, version: 1, tenant: A, data: {} })); same(await messages(A), 1, 'control: its own space');
  } finally { await send.close(); await read.close(); }
  await assert.rejects(broker({ user: 'globex--shop-send', pass: env.SC_SEND_ACME, wait: false }), /authori/i);
});
add("B4 acme's credential fills the broker: only acme is refused, globex still sends and reads", async () => {
  await fresh(); const nc = await broker({ user: 'acme--shop-send', pass: env.SC_SEND_ACME }); const js = jetstream(nc); const text = 'x'.repeat(60000); let full;
  try { for (let i = 0; i < 3000 && !full; i++) await js.publish(`${spaceOf(A).prefix}orders.order-placed.v2`, text).catch((e) => { full = e; }); } finally { await nc.close(); }
  assert.match(full?.message ?? 'never full', /resources|exceeded/i); await start('billing', G); const { order } = await (await start('orders', G)).place(); await until('globex has its order', () => count(G, 'billing.ledger', 'order_id = $1', [order]));
});
for (const brk of ['', 'no-tenant']) add(`B4 a message marked globex in acme's space${brk ? ': STORED when the check is off' : ': refused by the receiver, only its id is kept'}`, async () => {
  await fresh(); await start('orders', A); const b = await start('billing', A, { SC_BREAK: brk }); const { js } = await platform(A); const id = randomUUID(); const e = orderEvent('order-placed', { order: id, address: 'a secret street', status: 'placed', amount: 1 }, '1.2.0');
  const text = (tenant) => envelope({ id, service: 'orders', type: e.type, subject: id, version: 5, tenant, data: e.data });
  await js.publish(`${spaceOf(A).prefix}${e.type}`, text(G)); await quiet(A); if (brk) { same(await ledger(id), 1); return; }
  await b.alerted('another tenant'); same([await ledger(), await count(A, 'billing.set_aside'), await count(A, 'billing.inbox'), await count(A, 'billing.foreign_mark')], [0, 0, 0, 1]); assert.ok(!JSON.stringify(b.lines).includes('secret'));
  await js.publish(`${spaceOf(A).prefix}${e.type}`, text(A)); await quiet(A); same(await ledger(id), 1, 'the same id with the right mark is not taken for a duplicate');
});

add('B5 the product goes back one release: v2 in the stream and v2 in the outbox are read', async () => {
  await fresh(); let o = await start('orders', A); const x = await o.place(); await until('it is sent', async () => await count(A, 'orders.outbox', 'sent_at is null') === 0); await o.kill();
  o = await start('orders', A, { SC_RELAY: 'off' }); const y = await o.place(); await stopAll(A); same([await messages(A), await count(A, 'orders.outbox', "sent_at is null and type like '%.v2'")], [1, 1]);
  await start('billing', A, { build: '1.1.0' }); o = await start('orders', A, { build: '1.1.0' }); await o.change(x.order, { status: 'packed' }); await quiet(A);
  same([await ledger(x.order), await ledger(y.order), await count(A, 'billing.set_aside')], [1, 1, 0]); same(await count(A, 'orders.outbox', "type like '%status-changed.v1'"), 1); for (const i of [x, y]) same(await copyOf(A, i.order), await orderOf(A, i.order));
});
for (const brk of ['', 'skip-unknown']) add(`B5 v2 sent a release early, then the product goes back${brk ? ': LOST when unknown types are skipped' : ': SET ASIDE with an alert, read by the next release that can'}`, async () => {
  await fresh(); let o = await start('orders', A, { build: '1.1.0', SC_BREAK: 'early' }); const { order } = await o.place(); await until('it is sent', async () => await count(A, 'orders.outbox', 'sent_at is null') === 0); await stopAll(A);
  const b = await start('billing', A, { build: '1.0.0', SC_BREAK: brk }); o = await start('orders', A, { build: '1.0.0' }); const v1 = await o.place(); await quiet(A); same([await ledger(order), await ledger(v1.order)], [0, 1]);
  same(await count(A, 'billing.set_aside'), brk ? 0 : 2); if (!brk) await b.alerted('set aside'); await stopAll(A); await start('billing', A, { build: '1.1.0' }); await quiet(A);
  if (brk) { same(await ledger(order), 0); return; }
  same([await ledger(order), await count(A, 'billing.set_aside')], [1, 0]); same(pairs(await listed()), []);
});
add('B5 a message that is no envelope, or does not fit, is set aside and the next one is read', async () => {
  await fresh(); await start('billing', A); const { js } = await platform(A); const to = `${spaceOf(A).prefix}orders.order-placed.v2`; const id = randomUUID();
  await js.publish(to, '{"half":'); await js.publish(to, envelope({ id, service: 'orders', type: 'orders.order-placed.v2', subject: id, version: 1, tenant: A, data: { order: id } })); const o = await start('orders', A); const { order } = await o.place(); await quiet(A);
  same([await ledger(order), await ledger(), await count(A, 'billing.set_aside')], [1, 1, 4]);
});
add('B5 a step that keeps failing is set aside after five attempts', async () => {
  await fresh(); await sql(A, 'alter table billing.ledger add check (amount <> 13)'); await start('billing', A); const o = await start('orders', A); const { order } = await o.place(13); const next = await o.place(); await quiet(A);
  same([await ledger(order), await ledger(next.order)], [0, 1]); same(await sql(A, 'select receiver, reason from billing.set_aside'), [{ receiver: 'billing.ledger', reason: 'failed 5 times: 23514' }]);
  same(pairs(await listed()), [], 'what is set aside is not missing');
});

const moves = async (order) => (await sql(A, 'select m.what from billing.moves m join billing.checkout c using (saga) where c.order_id = $1 order by m.seq', [order])).map((r) => r.what);
const saga = (order) => one(A, 'select state from orders.saga where order_id = $1', [order]);
const finished = (order) => until('the checkout ends', async () => ((await saga(order)) === 'open' ? null : saga(order)));
add('B7 a checkout that is accepted, one refused at the first step, one refused after it: compensated once', async () => {
  await fresh(); await start('billing', A); const o = await start('orders', A); const want = [[4200, 'done', 'placed', ['reserved', 'invoice made']], [200000, 'cancelled', 'cancelled', ['refused']], [60000, 'cancelled', 'cancelled', ['reserved', 'invoice refused', 'released']]];
  for (const [amount, state, status, did] of want) { const { order } = await o.place(amount); await o.call('POST', `/v1/orders/${order}/checkout`); same(await finished(order), state); await quiet(A); same(await moves(order), did); same((await orderOf(A, order)).status, status); same((await copyOf(A, order)).status, status); }
});
add('B7 killed at each step before the commit: it goes on, and compensates once', async () => {
  await fresh(); await start('billing', A); let o = await start('orders', A, { SC_PAUSE: 'saga:before-commit' }); const { order } = await o.place(60000); await o.call('POST', `/v1/orders/${order}/checkout`);
  for (let i = 0; i < 3; i++) { await o.paused('saga:before-commit'); await o.kill(); o = await start('orders', A, i < 2 ? { SC_PAUSE: 'saga:before-commit' } : {}); }
  same(await finished(order), 'cancelled'); await quiet(A); same(await moves(order), ['reserved', 'invoice refused', 'released']); same(await count(A, 'orders.outbox', "type like '%status-changed%'"), 1);
});
add('B7 past its due time after a suspension: it asks first, cancels nothing, and ends once', async () => {
  await fresh(); let o = await start('orders', A, { SC_DUE_MS: '1000' }); const { order } = await o.place(); await o.call('POST', `/v1/orders/${order}/checkout`); await until('the question is sent', async () => await count(A, 'orders.outbox', 'sent_at is null') === 0);
  await suspend(A); await sleep(1200); await work({}); await resume(A); o = await start('orders', A, { SC_DUE_MS: '1000' }); await o.alerted('saga late');
  same([await saga(order), (await orderOf(A, order)).status], ['open', 'placed']); assert.ok(await count(A, 'orders.outbox', "data like '%tell-state%'") >= 1);
  await start('billing', A); same(await finished(order), 'done'); await quiet(A); same(await moves(order), ['reserved', 'invoice made']);
});
const checkout = (o, order) => o.call('POST', `/v1/orders/${order}/checkout`); const sagas = (order) => count(A, 'orders.saga', 'order_id = $1', [order]);
const invoices = (order) => count(A, 'billing.outbox', "type = 'billing.invoice-made.v1' and subject = $1", [order]);
// A question to billing as orders would send it, for a saga that orders does not have.
const question = async (id, order, ask, amount = 4200) => { const { js } = await platform(A); await js.publish(`${spaceOf(A).prefix}orders.checkout-asked.v1`, envelope({ id: randomUUID(), service: 'orders', type: 'orders.checkout-asked.v1', subject: order, version: Date.now(), tenant: A, data: { saga: id, order, amount, ask } })); await quiet(A); };
const answer = async (id) => { const { credit, invoice } = JSON.parse(await one(A, "select data from billing.outbox where type = 'billing.checkout-answered.v1' and data::jsonb->>'saga' = $1 order by seq desc limit 1", [id])); return [credit, invoice]; };
add('B7 a checkout that is done, or two calls at once: one saga, one invoice; a repeated call gets the present state', async () => {
  await fresh(); await start('billing', A); const o = await start('orders', A); const { order } = await o.place(); await Promise.all([checkout(o, order), checkout(o, order)]); same(await finished(order), 'done'); await quiet(A);
  same(await checkout(o, order), { order, address: 'Via Roma 1', status: 'placed', amount: 4200 }); await o.change(order, { status: 'packed' }); same((await checkout(o, order)).status, 'packed'); await quiet(A);
  same([await sagas(order), await invoices(order)], [1, 1]); same(await moves(order), ['reserved', 'invoice made']);
  for (const state of ['open', 'done']) await assert.rejects(sql(A, "insert into orders.saga values ($1, 'checkout', 1, 'reserve-credit', $3, now(), $2)", [randomUUID(), order, state]), /unique/, `the table refuses a second one that is ${state}`);
});
add('B7 a checkout starts for an order that is placed or packed, not for one that is shipped or cancelled', async () => {
  await fresh(); await start('billing', A); const o = await start('orders', A); const did = {};
  for (const status of ['packed', 'shipped', 'cancelled']) { const { order } = await o.place(); await o.change(order, { status }); same((await checkout(o, order)).status, status); await quiet(A); did[status] = [await sagas(order), await invoices(order)]; }
  same(did, { packed: [1, 1], shipped: [0, 0], cancelled: [0, 0] });
});
add('B7 while a checkout is open the order cannot be cancelled or shipped by a call; afterwards it can', async () => {
  await fresh(); const o = await start('orders', A); const { order } = await o.place(); await checkout(o, order);
  for (const status of ['cancelled', 'shipped']) await assert.rejects(o.change(order, { status, address: 'Via Po 9' }), /: 409/, status);
  same((await o.change(order, { address: 'Via Po 2', status: 'packed' })).address, 'Via Po 2'); await start('billing', A); same(await finished(order), 'done'); same((await o.change(order, { status: 'shipped' })).status, 'shipped');
});
add('B7 billing: a second saga of one order gets no second invoice; a repeated question changes nothing', async () => {
  await fresh(); await start('billing', A); const o = await start('orders', A); const { order } = await o.place(); await checkout(o, order); same(await finished(order), 'done'); await quiet(A); const first = await one(A, 'select id from orders.saga where order_id = $1', [order]);
  const second = randomUUID(); for (const ask of ['reserve-credit', 'make-invoice', 'tell-state']) { await question(second, order, ask); same(await answer(second), ['reserved', 'made'], 'it is told of the invoice that exists'); }
  for (const ask of ['reserve-credit', 'make-invoice']) { await question(first, order, ask); same(await answer(first), ['reserved', 'made']); } same(await invoices(order), 1); same(await moves(order), ['reserved', 'invoice made']);
  // Both reserve before either has an invoice: the later one gives its reservation back.
  const [x, y, other] = [randomUUID(), randomUUID(), randomUUID()]; for (const [id, ask] of [[x, 'reserve-credit'], [y, 'reserve-credit'], [x, 'make-invoice'], [y, 'make-invoice'], [y, 'make-invoice']]) await question(id, other, ask);
  same(await answer(y), ['reserved', 'made']); same(await invoices(other), 1); same(await sql(A, 'select saga, credit, invoice from billing.checkout where order_id = $1 order by invoice', [other]), [{ saga: x, credit: 'reserved', invoice: 'made' }, { saga: y, credit: 'released', invoice: 'none' }]);
  await assert.rejects(sql(A, "update billing.checkout set invoice = 'made' where saga = $1", [y]), /unique/);
});
add('B7 an amount that is not a positive whole number is refused by the call, by the tables and by billing', async () => {
  await fresh(); await start('billing', A); const o = await start('orders', A); const taken = [];
  for (const amount of [0, -1, -4200, 1.5, '5', 2 ** 53, null]) await o.place(amount).then(() => taken.push(amount), (e) => assert.match(e.message, /: 400/)); same(taken, []);
  for (const amount of [0, -5]) {
    await assert.rejects(sql(A, "insert into orders.orders values ($1, 'x', 'placed', $2, 1)", [randomUUID(), amount]), /check constraint/); await assert.rejects(sql(A, "insert into billing.checkout values ($1, $1, $2, 'reserved', 'none')", [randomUUID(), amount]), /check constraint/);
    const id = randomUUID(); for (const ask of ['reserve-credit', 'reserve-credit', 'make-invoice', 'tell-state']) { await question(id, id, ask, amount); same(await answer(id), ['refused', 'none'], ask); } same([await count(A, 'billing.checkout'), await count(A, 'billing.set_aside')], [0, 0]);
  }
  same((await o.place(1)).amount, 1, 'control');
});
const present = (order) => sql(A, 'select address, status, version from orders.orders where id = $1', [order]); const sent = (order) => count(A, 'orders.outbox', 'subject = $1', [order]);
add('B7 nothing leaves shipped or cancelled: such a call gets 409 and changes nothing, and no checkout starts afterwards', async () => {
  await fresh(); await start('billing', A); const o = await start('orders', A); const taken = [];
  for (const [end, others] of [['cancelled', ['packed', 'shipped']], ['shipped', ['packed', 'cancelled']]]) {
    const { order } = await o.place(); await o.change(order, { status: end }); const before = [await present(order), await sent(order)];
    for (const body of [...others.map((status) => ({ status })), { address: 'Via Po 9' }, { address: 'Via Po 9', status: others[0] }, { address: 'Via Po 9', status: end }]) await o.change(order, body).then(() => taken.push([end, body]), (e) => assert.match(e.message, /: 409/));
    same(taken, []); same([await present(order), await sent(order)], before); same((await checkout(o, order)).status, end); await quiet(A); same([await sagas(order), await invoices(order)], [0, 0]);
  }
});
add('B7 the ways that are open: placed, packed, shipped; packed, cancelled; a repeated call answers the same and sends nothing', async () => {
  await fresh(); await start('billing', A); const o = await start('orders', A);
  for (const way of [['packed', 'shipped'], ['packed', 'cancelled'], ['shipped'], ['cancelled']]) {
    const { order } = await o.place();
    for (const status of way) { const body = { address: `Via Po ${status}`, status }; const first = await o.change(order, body); const before = [await present(order), await sent(order)]; same(first.status, status);
      same(await o.change(order, body), first); same(await o.change(order, { status }), first); same([await present(order), await sent(order)], before, `${status}, repeated`); }
    await quiet(A); same(await copyOf(A, order), await orderOf(A, order));
  }
});
add('B7 an order packed while its checkout is open is still cancelled by a refusal, once; a call to pack it again gets 409', async () => {
  await fresh(); const o = await start('orders', A); const { order } = await o.place(60000); await checkout(o, order); await o.change(order, { status: 'packed' }); await start('billing', A); same(await finished(order), 'cancelled'); await quiet(A);
  same((await orderOf(A, order)).status, 'cancelled'); same(await copyOf(A, order), await orderOf(A, order)); same(await moves(order), ['reserved', 'invoice refused', 'released']); await assert.rejects(o.change(order, { status: 'packed' }), /: 409/);
  await checkout(o, order); await quiet(A); same([await sagas(order), await sent(order)], [1, 6], 'placed, packed, cancelled and three questions');
});
