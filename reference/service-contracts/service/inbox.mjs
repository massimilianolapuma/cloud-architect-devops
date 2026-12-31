// The receiver: everything in one transaction, then the acknowledgement.
import { createHash } from 'node:crypto';
import { validate } from '../contracts/schema.mjs';
import { contractOf, open } from './message.mjs';
import { consumerOf, service as known, source, spaceOf } from './names.mjs';
import { alert, broken } from './proof.mjs';
import { away, tx } from './store.mjs';

const TRIES = 5;
/** `receivers`: name -> { handles(type), apply(c, message) }. The name starts with the service's. */
export function inbox({ db, tenant, service, build, receivers }) {
  const s = known(service); const accepts = contractOf(build).accepts.get(service); const ignores = contractOf(build).ignores.get(service);
  const aside = async (c, key, receiver, text, reason) => {
    const r = await c.query(`insert into ${s}.set_aside (source, id, receiver, type, message, reason) values ($1, $2, $3, $4, $5, $6) on conflict do nothing`, [key.source, key.id, receiver, key.type, text, reason]);
    if (r.rowCount) alert('set aside', { receiver, id: key.id, type: key.type, reason });
  };
  // What to do with a message: 'skip', 'apply', or the reason why this release cannot read it.
  function judge(m, receiver) {
    if (m.source === source(service) || ignores.has(m.type)) return 'skip';
    const schema = accepts.get(m.type);
    if (!schema) return broken('skip-unknown') ? 'skip' : 'the type is neither accepted nor ignored';
    if (!receivers[receiver].handles(m.type)) return 'skip'; // for another receiver of this service
    const bad = broken('partial') ? [] : validate(schema, m.data);
    return bad.length ? `does not fit the contract: ${bad.join('; ')}`.slice(0, 500) : 'apply';
  }
  async function step(c, text, receiver) {
    let m;
    try { m = open(text); } catch { // no id that can be trusted: the text's own hash is the key
      const h = createHash('sha256').update(text).digest('hex'); const id = `${h.slice(0, 8)}-${h.slice(8, 12)}-${h.slice(12, 16)}-${h.slice(16, 20)}-${h.slice(20, 32)}`;
      await aside(c, { source: 'unknown', id, type: 'unknown' }, receiver, text.replaceAll('\0', ''), 'not an envelope'); return;
    }
    if (m.tenant !== tenant && !broken('no-tenant')) { // 1. my tenant? The space says whose it is, the mark must agree
      const r = await c.query(`insert into ${s}.foreign_mark (source, id) values ($1, $2) on conflict do nothing`, [m.source, m.id]);
      if (r.rowCount) alert('another tenant', { receiver, id: m.id, source: m.source }); return;
    }
    const key = [m.source, m.id, receiver];
    if (!broken('no-inbox')) { // 2. have I had it?
      if ((await c.query(`update ${s}.inbox set last_seen = now() where (source, id, receiver) = ($1, $2::uuid, $3)`, key)).rowCount) return;
      if ((await c.query(`select 1 from ${s}.set_aside where (source, id, receiver) = ($1, $2::uuid, $3)`, key)).rowCount) return;
    }
    const what = judge(m, receiver); // 3. is it for me? 4. can I read it?
    if (what === 'skip') return;
    if (what !== 'apply') { await aside(c, m, receiver, text, what); return; }
    const mine = await c.query(`insert into ${s}.inbox (source, id, receiver, type) values ($1, $2, $3, $4) on conflict do nothing`, [...key, m.type]);
    if (!mine.rowCount && !broken('no-inbox')) return; // another process was faster
    await receivers[receiver].apply(c, m); // 5. is it newer? asked by a receiver that keeps a copy
  }
  return {
    /** True: acknowledge. False: deliver it again later. */
    async receive(text, receiver, deliveries) {
      try { await tx(db, (c) => step(c, text, receiver)); return true; } catch (e) {
        if (away(e)) return false; // it is not the message's fault, so it does not count
        alert('receiver', { receiver, code: e.code, deliveries }); if (deliveries < TRIES) return false;
        try { const m = open(text); await tx(db, (c) => aside(c, m, receiver, text, `failed ${TRIES} times: ${e.code}`)); return true; } catch { return false; }
      }
    },
    /** At the start of a release: which types each receiver accepts, for the list; then a new try for what was set aside. */
    async start() {
      for (const receiver of Object.keys(receivers)) {
        for (const type of accepts.keys()) if (receivers[receiver].handles(type)) await db.query(`insert into ${s}.accepted (receiver, type) values ($1, $2) on conflict do nothing`, [receiver, type]);
        const { rows } = await db.query(`select source, id from ${s}.set_aside where receiver = $1 and settled is null order by since`, [receiver]);
        for (const k of rows) await tx(db, async (c) => {
          const key = [k.source, k.id, receiver];
          const r = await c.query(`select message from ${s}.set_aside where (source, id, receiver) = ($1, $2::uuid, $3) and settled is null for update skip locked`, key);
          let m; try { m = open(r.rows[0].message); } catch { return; }
          const what = m.tenant === tenant ? judge(m, receiver) : 'another tenant';
          if (what === 'skip') await c.query(`update ${s}.set_aside set settled = $4, message = null where (source, id, receiver) = ($1, $2::uuid, $3)`, [...key, `release ${build}: not for this receiver`]);
          if (what !== 'apply') return;
          await c.query(`delete from ${s}.set_aside where (source, id, receiver) = ($1, $2::uuid, $3)`, key);
          await c.query(`insert into ${s}.inbox (source, id, receiver, type) values ($1, $2, $3, $4)`, [...key, m.type]);
          await receivers[receiver].apply(c, m);
        }).catch((e) => alert('receiver', { receiver, id: k.id, code: e.code }));
      }
    },
    async listen(js, receiver, only) {
      if (only && !only.includes(receiver)) return;
      const consumer = await js.consumers.get(spaceOf(tenant).stream, consumerOf(receiver));
      for await (const d of await consumer.consume({ max_messages: 50 })) {
        if (await this.receive(d.string(), receiver, d.info.deliveryCount)) d.ack(); else d.nak(500);
      }
    },
  };
}
