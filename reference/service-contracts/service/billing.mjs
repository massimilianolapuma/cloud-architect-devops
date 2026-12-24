// billing: two receivers of the orders' events, one that adds up (ledger) and one that keeps a copy (copy), and its part of the checkout.
import { add } from './outbox.mjs';
import { broken } from './proof.mjs';
import { readOrder } from './shapes.mjs';

const CREDIT = 100000; const INVOICE = 50000; // cents: above these billing refuses
export function billing() {
  async function ledger(c, m) {
    if (m.type === 'orders.checkout-asked.v1') return checkout(c, m.data);
    const o = readOrder(m.type, m.data);
    return c.query('insert into billing.ledger (order_id, amount, event) values ($1, $2, $3)', [o.order, o.amount, m.id]);
  }
  // Keyed by the saga, not only by the message: a question may be asked again with a new id.
  async function checkout(c, { saga, order, amount, ask }) {
    const did = (what) => c.query('insert into billing.moves (saga, what) values ($1, $2)', [saga, what]); const load = async () => (await c.query('select * from billing.checkout where saga = $1 for update', [saga])).rows[0];
    let s = await load();
    if (ask === 'reserve-credit' && !s) {
      const credit = amount <= CREDIT ? 'reserved' : 'refused';
      if ((await c.query("insert into billing.checkout values ($1, $2, $3, $4, 'none') on conflict do nothing", [saga, order, amount, credit])).rowCount) await did(credit); s = await load();
    } else if (ask === 'make-invoice' && s?.credit === 'reserved' && s.invoice === 'none') {
      s.invoice = s.amount <= INVOICE ? 'made' : 'refused'; await did(`invoice ${s.invoice}`);
      if (s.invoice === 'made') await add(c, 'billing', { type: 'billing.invoice-made.v1', subject: order, version: Date.now(), data: { order } });
    } else if (ask === 'release-credit' && s?.credit === 'reserved') { s.credit = 'released'; await did('released'); }
    if (s) await c.query('update billing.checkout set credit = $2, invoice = $3 where saga = $1', [saga, s.credit, s.invoice]);
    await add(c, 'billing', { type: 'billing.checkout-answered.v1', subject: order, version: Date.now(), data: { saga, credit: s?.credit ?? 'none', invoice: s?.invoice ?? 'none' } });
  }
  function copy(c, m) {
    const o = readOrder(m.type, m.data);
    return c.query(`insert into billing.order_copy as o values ($1, $2, $3, $4, $5) on conflict (order_id) do update
      set address = coalesce(excluded.address, o.address), status = coalesce(excluded.status, o.status), amount = coalesce(excluded.amount, o.amount), version = excluded.version
      ${broken('no-version') ? '' : 'where o.version < excluded.version'}`, [o.order, o.address, o.status, o.amount, String(m.version)]);
  }
  const state = /^orders\.order-(placed|address-changed|status-changed)\.v[12]$/;
  return { receivers: {
    'billing.ledger': { handles: (t) => /^orders\.(order-placed\.v[12]|checkout-asked\.v1)$/.test(t), apply: ledger },
    'billing.copy': { handles: (t) => state.test(t), apply: copy },
  } };
}
