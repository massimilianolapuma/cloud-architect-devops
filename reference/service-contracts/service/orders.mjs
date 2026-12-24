// orders: owns the orders, offers calls, sends events, and runs the checkout, a saga over orders and billing.
import { randomUUID } from 'node:crypto';
import { createServer } from 'node:http';
import { add } from './outbox.mjs';
import { alert, broken, point } from './proof.mjs';
import { orderEvent, positive } from './shapes.mjs';
import { tx } from './store.mjs';

const NOW = '(extract(epoch from clock_timestamp()) * 1000)::bigint';
const UUID = '[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}';
const CONFLICT = Symbol('409');
const NEXT = { placed: ['packed', 'shipped', 'cancelled'], packed: ['shipped', 'cancelled'] }; // nothing leaves shipped or cancelled
const view = (r) => ({ order: r.id, address: r.address, status: r.status, amount: Number(r.amount) });

export function orders({ db, build, due = 60000 }) {
  // `early` is there for the proof: v2 sent by the release that should only read it.
  const event = (kind, r) => ({ ...orderEvent(kind, view(r), build, { partial: broken('partial'), ...(broken('early') ? { major: 2 } : {}) }), subject: r.id, version: r.version });
  async function change(work) { // the change and its events in one transaction
    if (!broken('after-commit')) return tx(db, async (c) => { const { row, events } = await work(c); for (const e of events) await add(c, 'orders', e); point('change:before-commit'); return row; });
    const { row, events } = await tx(db, work); point('change:before-commit'); for (const e of events) await add(db, 'orders', e); return row;
  }
  const place = (request, { address, amount }) => change(async (c) => {
    const id = randomUUID(); // the request's id decides: a second call gets the present state of what the first one made
    const first = await c.query(`insert into orders.inbox (source, id, receiver, type, result) values ('call', $1, 'orders.calls', 'call.placeOrder', $2) on conflict do nothing`, [request, id]);
    if (!first.rowCount) return { row: (await c.query(`select o.* from orders.orders o join orders.inbox i on i.result = o.id::text where i.source = 'call' and i.id = $1`, [request])).rows[0], events: [] };
    const { rows: [row] } = await c.query(`insert into orders.orders values ($1, $2, 'placed', $3, ${broken('counter') ? '1' : NOW}) returning *`, [id, address, amount]);
    return { row, events: [event('order-placed', row)] };
  });
  // The entity's row first, the events second: two changes of one order cannot overtake each other.
  // The version comes from the database's clock, so it is higher than any that receivers hold, after a restore too.
  async function update(c, id, { address, status }) {
    const { rows: [row] } = await c.query(`update orders.orders set address = coalesce($2, address), status = coalesce($3, status), version = ${broken('counter') ? 'version + 1' : `greatest(version + 1, ${NOW})`} where id = $1 returning *`, [id, address ?? null, status ?? null]);
    return { row, events: row ? [...(address === undefined ? [] : [event('order-address-changed', row)]), ...(status === undefined ? [] : [event('order-status-changed', row)])] : [] };
  }

  // The saga. Its state moves only through the outbox and the inbox: a step is a question to billing, which answers with all it holds.
  const ask = async (c, s, what) => add(c, 'orders', { type: 'orders.checkout-asked.v1', subject: s.order_id, version: Date.now(), data: { saga: s.id, order: s.order_id, amount: Number(s.amount), ask: what } });
  const LOAD = 'select s.*, o.amount from orders.saga s join orders.orders o on o.id = s.order_id';
  // The order's row is locked first, by a checkout and by a change of status, so they decide one after the other.
  const locked = async (c, id) => (await c.query('select * from orders.orders where id = $1 for update', [id])).rows[0];
  const has = async (c, id, states) => (await c.query('select 1 from orders.saga where order_id = $1 and state = any($2)', [id, states])).rowCount > 0;
  // One checkout for an order, unless it was cancelled. A packed order has not left, so a refusal can still cancel it; a
  // shipped one cannot come back. A call that starts nothing answers with the present state.
  const startCheckout = (id) => change(async (c) => {
    const row = await locked(c, id); if (!row || !['placed', 'packed'].includes(row.status) || await has(c, id, ['open', 'done'])) return { row, events: [] };
    const saga = { id: randomUUID(), order_id: id, amount: row.amount };
    await c.query(`insert into orders.saga values ($1, 'checkout', 1, 'reserve-credit', 'open', now() + $2 * interval '1 millisecond', $3)`, [saga.id, due, id]);
    await ask(c, saga, 'reserve-credit'); return { row, events: [] };
  });
  // A change by a call, whole or not at all. What the order already is counts as no change, so a call can be repeated: no
  // event, no new version. A shipped or cancelled order stays as it is, its address too. While a checkout is open its answer
  // decides whether the order is cancelled; a call that would decide too is refused.
  const patch = (id, body) => change(async (c) => {
    const row = await locked(c, id); if (!row) return { row, events: [] };
    const now = Object.fromEntries(['address', 'status'].filter((k) => body[k] !== undefined && body[k] !== row[k]).map((k) => [k, body[k]])); if (!Object.keys(now).length) return { row, events: [] };
    const may = Object.hasOwn(NEXT, row.status) && (now.status === undefined || NEXT[row.status].includes(now.status));
    if (!may || (['cancelled', 'shipped'].includes(now.status) && await has(c, id, ['open']))) return { row: CONFLICT, events: [] };
    return update(c, id, now);
  });
  async function answered(c, { data: { saga, credit, invoice } }) {
    const { rows: [s] } = await c.query(`${LOAD} where s.id = $1 and s.state = 'open' for update of s`, [saga]); if (!s) return;
    const go = async (step) => { await c.query(`update orders.saga set step = $2, due = now() + $3 * interval '1 millisecond' where id = $1`, [saga, step, due]); await ask(c, s, step); };
    const end = async (state) => { await c.query('update orders.saga set state = $2 where id = $1', [saga, state]); if (state === 'cancelled') for (const e of (await update(c, s.order_id, { status: 'cancelled' })).events) await add(c, 'orders', e); };
    if (s.step === 'reserve-credit') { if (credit === 'reserved') await go('make-invoice'); else if (credit === 'refused') await end('cancelled'); else await go(s.step); }
    else if (s.step === 'make-invoice') { if (invoice === 'made') await end('done'); else if (invoice === 'refused') await go('release-credit'); else await go(s.step); }
    else if (s.step === 'release-credit') { if (credit === 'released') await end('cancelled'); else await go(s.step); }
    point('saga:before-commit');
  }
  async function overdue() { // a due time that has passed says nothing about the other side: ask first
    await tx(db, async (c) => {
      const { rows } = await c.query(`${LOAD} where s.state = 'open' and s.due < now() order by s.due limit 20 for update of s skip locked`);
      for (const s of rows) { await ask(c, s, 'tell-state'); await c.query(`update orders.saga set due = now() + $2 * interval '1 millisecond' where id = $1`, [s.id, due]); alert('saga late', { saga: s.id, step: s.step }); }
    });
  }

  // Who may call is not checked here: that is the token of ADR 0007.
  async function call(method, path, headers, body) {
    const text = (v) => typeof v === 'string' && v.length > 0; const m = new RegExp(`^/v1/orders(?:/(${UUID})(/checkout)?)?$`).exec(path); if (!m) return [404];
    const answer = (row) => (row === CONFLICT ? [409] : row ? [200, view(row)] : [404]); const [, id, checkout] = m;
    if (method === 'POST' && !id) return new RegExp(`^${UUID}$`).test(headers['request-id'] ?? '') && text(body.address) && positive(body.amount) ? answer(await place(headers['request-id'], body)) : [400];
    if (method === 'GET' && id && !checkout) return answer((await db.query('select * from orders.orders where id = $1', [id])).rows[0]);
    if (method === 'POST' && checkout) return answer(await startCheckout(id));
    if (method === 'PATCH' && id && !checkout) return (body.address === undefined || text(body.address)) && (body.status === undefined || ['packed', 'shipped', 'cancelled'].includes(body.status)) && (body.address ?? body.status) ? answer(await patch(id, body)) : [400];
    return [405];
  }
  return {
    receivers: { 'orders.checkout': { handles: (t) => t === 'billing.checkout-answered.v1', apply: answered } },
    async start() {
      setInterval(() => overdue().catch((e) => alert('saga', { code: e.code })), Math.min(due, 1000));
      const server = createServer(async (req, res) => {
        let out; try { let b = ''; for await (const x of req) { b += x; if (b.length > 1e5) throw new SyntaxError('too long'); } out = await call(req.method, req.url, req.headers, b ? JSON.parse(b) : {}); } catch (e) { out = [e instanceof SyntaxError ? 400 : 503]; if (out[0] === 503) alert('call', { code: e.code }); }
        res.writeHead(out[0], { 'content-type': 'application/json' }); res.end(JSON.stringify(out[1] ?? {}));
      });
      await new Promise((r) => { server.listen(0, '127.0.0.1', r); }); return server.address().port;
    },
  };
}
