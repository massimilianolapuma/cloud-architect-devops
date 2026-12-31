// The outbox: `add` inside the transaction of the change, and the relay, one per service and tenant, held by a lease.
import { randomUUID } from 'node:crypto';
import { performance } from 'node:perf_hooks';
import { envelope } from './message.mjs';
import { service as known, spaceOf } from './names.mjs';
import { alert, broken, point } from './proof.mjs';

const sleep = (ms) => new Promise((r) => { setTimeout(r, ms); });
export const add = (c, service, { type, data, subject, version }) =>
  c.query(`insert into ${known(service)}.outbox (id, type, subject, version, data) values ($1, $2, $3, $4, $5)`, [randomUUID(), type, subject, String(version), JSON.stringify(data)]);

// The broker answered and said no, or the client did because of the size. Anything else means that nothing gets through.
const refusal = (e) => (e.name === 'JetStreamApiError' || /max_payload|maximum payload/i.test(e.message) ? e.message.slice(0, 200) : null);

export async function relay({ db, js, tenant, service, lease = 30000, margin = 10000, idle = 1000, longest = 60000, late = 600000, tries = 5 }) {
  const s = known(service); const me = randomUUID(); const { prefix } = spaceOf(tenant); const failed = new Map(); let passed = 0; let last = 0; let told = 0;
  for (;;) {
    let sent = 0;
    try { sent = await turn(); } catch (e) { alert('relay', { service, code: e.code ?? e.name }); }
    if (!sent) await sleep(idle);
  }
  async function turn() {
    const began = performance.now();
    const got = await db.query(`update ${s}.lease set owner = $1, until = clock_timestamp() + $2 * interval '1 millisecond' where owner = $1 or until < clock_timestamp()`, [me, lease]);
    if (!got.rowCount) return 0; // another relay works
    if (Date.now() - told > late) { // The version is the time of the change, so the oldest unsent row, waiting or not, tells how late the relay is.
      const { rows: [{ oldest }] } = await db.query(`select min(version) as oldest from ${s}.outbox where sent_at is null and refused is null`); const age = oldest === null ? 0 : Date.now() - Number(oldest);
      if (age > late) { told = Date.now(); alert('unsent', { service, seconds: Math.round(age / 1000) }); }
    }
    // A row that the broker refused waits, and comes after every row that was refused less often: however many there are, they
    // do not keep a good one from leaving. So a later event of an entity may leave first; the version tells the receiver.
    const next = broken('no-wait') ? 'order by seq' : 'and (next_try is null or next_try < clock_timestamp()) order by tries, seq';
    const { rows } = await db.query(`select seq, id, type, subject, version, data from ${s}.outbox where sent_at is null and refused is null and seq > $1 ${next} limit 100`, [broken('last-number') ? last : 0]);
    const before = passed; const done = []; const no = [];
    for (const r of rows) {
      if (performance.now() - began > lease - margin) break; // the lease must outlive the sending
      const text = envelope({ id: r.id, service, type: r.type, subject: r.subject, version: r.version, tenant, data: r.data, time: new Date(Number(r.version)) });
      try { await js.publish(`${prefix}${r.type}`, text, { timeout: 5000 }); done.push(r); } catch (e) {
        const why = refusal(e); if (!why) { alert('broker', { service, error: e.name }); break; }
        no.push([r, why]);
      }
    }
    if (done.length) {
      point('relay:sent');
      // Only the holder of the lease marks: a relay that was frozen leaves the rows to the one that took over.
      await db.query(`update ${s}.outbox set sent_at = clock_timestamp() where id = any($1::uuid[]) and sent_at is null and exists (select 1 from ${s}.lease where owner = $2 and until > clock_timestamp())`, [done.map((r) => r.id), me]);
      last = Number(done.at(-1).seq); passed += done.length; for (const r of done) failed.delete(r.id);
    }
    // It waits longer after each try: 1, 2, 4 … times `idle`, up to `longest`.
    if (no.length) await db.query(`update ${s}.outbox set tries = tries + 1, next_try = clock_timestamp() + least($2, $3 * power(2, least(tries, 20))) * interval '1 millisecond' where id = any($1::uuid[]) and sent_at is null`, [no.map(([r]) => r.id), longest, idle]);
    for (const [r, why] of no) { // a try counts only if another row has passed since the one before it
      const f = failed.get(r.id) ?? { n: 0, passed: before }; failed.set(r.id, { n: f.n + (passed > f.passed ? 1 : 0), passed }); if (failed.get(r.id).n < tries) continue;
      await db.query(`update ${s}.outbox set refused = $2, tries = 0, next_try = null where id = $1 and sent_at is null`, [r.id, why]); failed.delete(r.id); alert('refused', { service, id: r.id, type: r.type });
    }
    return done.length;
  }
}
