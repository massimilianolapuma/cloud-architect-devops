// K5 of design.md, the envelope, the names and the rule of the connection: what can be seen without an engine or a broker.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { MANIFEST } from '../contracts/releases.mjs';
import { validate } from '../contracts/schema.mjs';
import { contractOf, envelope, open, passOn } from './message.mjs';
import { orderEvent, readOrder } from './shapes.mjs';
import { copyBeside, databaseOf, loginsOf, source, spaceOf, tenant } from './names.mjs';
import { tls } from './tls.mjs';

const ORDER = { order: '0b0e6b1e-6a51-4c3f-9f7e-2f6f3f0f5a10', address: 'Via Roma 1', status: 'placed', amount: 4200 };
const KINDS = ['order-placed', 'order-address-changed', 'order-status-changed'];
const builds = Object.keys(MANIFEST); const number = (b) => Number(b.split('.')[1]);

test('K5 real messages: what each release sends is what its contract says, and the release before and the six after read it', () => {
  for (const from of builds) for (const kind of KINDS) {
    const { type, data } = orderEvent(kind, ORDER, from); const sends = contractOf(from).sends.get(type);
    assert.ok(sends, `${from} has a contract for ${type}`); assert.deepEqual(validate(sends, data, { strict: true }), []);
    const text = envelope({ id: ORDER.order, service: 'orders', type, subject: ORDER.order, version: 7n, tenant: 'acme', data });
    for (const to of builds.filter((b) => number(b) >= number(from) - 1 && number(b) <= number(from) + 6)) {
      const m = open(text); const reader = contractOf(to).accepts.get('billing').get(m.type);
      assert.ok(reader, `${to} accepts ${type} of ${from}`); assert.deepEqual(validate(reader, m.data), []); assert.deepEqual(readOrder(m.type, m.data), ORDER);
    }
  }
});
test('K5 v2 is unreadable two releases back, so the case above can fail', () => assert.equal(contractOf('1.0.0').accepts.get('billing').get(orderEvent('order-placed', ORDER, '1.2.0').type), undefined));

test('K5 a stored message that is sent on keeps a field that this service does not know; sent on from the typed object it loses it', () => {
  const { type, data } = orderEvent('order-placed', ORDER, '1.2.0');
  const text = envelope({ id: ORDER.order, service: 'orders', type, subject: ORDER.order, version: 7n, tenant: 'acme', data: { ...data, gift: { wrap: 'red' } } });
  assert.equal(passOn(text), text, 'the text itself');
  const changed = JSON.parse(passOn(text, { address: 'Via Po 2' })); assert.deepEqual(changed.data, { ...data, address: 'Via Po 2', gift: { wrap: 'red' } });
  const typed = readOrder(type, open(text).data); assert.equal('gift' in orderEvent('order-placed', typed, '1.2.0').data, false, 'the broken way: from the typed object');
});

test('an envelope that is not one is refused, never half read', () => {
  const good = JSON.parse(envelope({ id: ORDER.order, service: 'orders', type: 'orders.order-placed.v1', subject: ORDER.order, version: 1n, tenant: 'acme', data: {} }));
  assert.equal(open(JSON.stringify(good)).version, 1n);
  for (const [k, v] of [['specversion', '0.3'], ['id', "x'; drop"], ['source', '/shop/../orders'], ['source', '/shop/billing'], ['type', 'orders.order-placed'], ['type', 'orders.>'], ['tenantid', 'acme.>'], ['entityversion', 1], ['entityversion', '-1'], ['entityversion', '99999999999999999999'], ['data', null], ['data', []], ['subject', 3]])
    assert.throws(() => open(JSON.stringify({ ...good, [k]: v })), undefined, `${k} = ${v}`);
  for (const t of ['', 'null', '[]', '{']) assert.throws(() => open(t));
});

test('names: a tenant, a service and a space are matched in full before they reach a subject or a statement', () => {
  assert.deepEqual(spaceOf('acme'), { subjects: 't.acme.shop.>', stream: 'T_acme_shop', prefix: 't.acme.shop.' }); assert.equal(source('orders'), '/shop/orders');
  for (const n of ['', 'Acme', 'acme.*', 'acme.>', 'acme x', 'a'.repeat(33), '../acme', 'acme\n', 'acme;drop', '-acme', 'acme_shop', 'acme-', 'acme--shop', 'ab', 'a'.repeat(31)]) assert.throws(() => tenant(n), undefined, JSON.stringify(n));
});

test('names: no tenant and product share a database, a login, a stream or a subject with another pair, or with the platform', () => {
  const owner = new Map([['postgres', 'the engine'], ['cad_list', 'the platform'], ['cad_job', 'the platform']]); const shared = [];
  for (const t of ['acme', 'acme-web', 'acme-shop', 'acme-shop-send', 'acme-platform', 'cad']) for (const p of ['shop', 'web-shop', 'shop-shop', 'platform', 'list', 'job']) {
    const s = spaceOf(t, p); for (const n of [databaseOf(t, p), s.stream, s.subjects, loginsOf(t, p).send, loginsOf(t, p).read]) { if (owner.has(n)) shared.push(`${n}: ${owner.get(n)} and ${t} ${p}`); owner.set(n, `${t} ${p}`); }
  }
  for (const t of ['acme', 'acme-web', 'acme-shop']) { const n = loginsOf(t).platform; if (owner.has(n)) shared.push(n); owner.set(n, t); }
  assert.ok(Math.max(...[...owner.keys()].map((n) => n.length), copyBeside('a'.repeat(30), `${'a'.repeat(30)}__shop__damaged`).length) <= 63);
  assert.deepEqual(shared, []); for (const p of ['Shop', 'shop.>', 'a--b', 'a_b', '']) assert.throws(() => databaseOf('acme', p), undefined, p);
});
test('names: the damaged database is one beside this tenant\'s, never another tenant\'s', () => {
  assert.equal(copyBeside('acme', 'acme__shop__damaged'), 'acme__shop__damaged');
  for (const n of ['globex__shop', 'globex__shop__damaged', 'acme__shop', 'acme__shop_x', 'acme_shop_damaged', 'acme-shop__shop', 'acme__shop__', 'acme__shop__x;drop', 'postgres', undefined]) assert.throws(() => copyBeside('acme', n), undefined, String(n));
});

const LOOPBACK = ['127.0.0.1', '::1', 'localhost'];
const OTHERS = ['db.example.com', '10.0.0.7', '127.0.0.1.example.com', 'localhost.example.com', 'example.com.localhost', '127.0.0.11', '127.0.0.2', '127.1', '0.0.0.0', 'localhost.', 'LOCALHOST', ' 127.0.0.1', '127.0.0.1 ', '127.0.0.1\n',
  '127.0.0.1,db.example.com', '127.0.0.1@db.example.com', '127.0.0.1:5432', '[::1]', '::ffff:127.0.0.1', ''];
test('the connection: every host but three exact names is verified; with a CA file those too', () => {
  for (const h of LOOPBACK) { assert.equal(tls(h, ''), null); assert.deepEqual(tls(h, 'CA', () => 'pem'), { rejectUnauthorized: true, ca: 'pem' }); }
  for (const h of OTHERS) { assert.deepEqual(tls(h, ''), { rejectUnauthorized: true }, JSON.stringify(h)); assert.deepEqual(tls(h, 'CA', () => 'pem'), { rejectUnauthorized: true, ca: 'pem' }); }
});
