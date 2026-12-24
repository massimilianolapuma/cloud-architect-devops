#!/usr/bin/env node
// The list: every pair of an event and a receiver where the event was sent, the receiver accepts its type, and it has the
// event neither in its inbox nor set aside. Reads identifiers only, with the login cad_list. Daily, and before every opening.
//   SC_LIST_PASSWORD=… node list.mjs <tenant> [--older-than <minutes>] [--damaged <its database>__<word> --moment <time>]
import { parseArgs } from 'node:util';
import { copyBeside, databaseOf, SERVICES, source } from '../service/names.mjs';
import { pool } from '../service/store.mjs';

const all = async (work) => (await Promise.all(SERVICES.flatMap((from) => SERVICES.filter((to) => to !== from).map((to) => work(from, to))))).flat();
/** `any` is the broken rule, for the proof: "in no inbox" instead of "not in this receiver's". */
export async function list(db, { olderThan = 0, any = false } = {}) {
  const has = (t, to) => `exists (select 1 from ${to}.${t} h where h.source = $1 and h.id = o.id ${any ? '' : 'and h.receiver = a.receiver'})`;
  return all(async (from, to) => (await db.query(`select a.receiver, $1::text as source, o.id, o.type, o.subject, o.sent_at, o.has_content
    from ${from}.outbox_ids o join ${to}.accepted a on a.type = o.type and o.sent_at >= a.since
    where o.sent_at <= now() - $2 * interval '1 minute' and not ${has('inbox', to)} and not ${has('set_aside_ids', to)} order by o.seq, a.receiver`, [source(from), olderThan])).rows);
}
/** After a restore, with the damaged database as second source: events that it had sent or not yet sent and the restored one
 *  does not know, who had them there; and the calls recorded there after the moment. */
export async function lost(db, damaged, moment) {
  const facts = []; const calls = [];
  for (const from of SERVICES) {
    const known = new Set((await db.query(`select id from ${from}.outbox_ids`)).rows.map((r) => r.id));
    for (const r of (await damaged.query(`select id, type, subject, sent_at from ${from}.outbox_ids order by seq`)).rows) if (!known.has(r.id)) {
      const had = []; for (const to of SERVICES) had.push(...(await damaged.query(`select receiver from ${to}.inbox where source = $1 and id = $2 order by receiver`, [source(from), r.id])).rows.map((x) => x.receiver));
      facts.push({ source: source(from), ...r, had });
    }
    calls.push(...(await damaged.query(`select receiver, id, type, result, first_seen from ${from}.inbox where source = 'call' and first_seen > $1 order by first_seen`, [moment])).rows);
  }
  return { facts, calls };
}
if (import.meta.main) {
  const { values: v, positionals: [t] } = parseArgs({ allowPositionals: true, options: { 'older-than': { type: 'string', default: '60' }, damaged: { type: 'string' }, moment: { type: 'string' } } });
  if (v.damaged !== undefined) { copyBeside(t, v.damaged); if (!v.moment) throw new Error('--damaged needs --moment'); }
  const open = (database) => pool({ database, user: 'cad_list', password: process.env.SC_LIST_PASSWORD, max: 2 });
  const db = open(databaseOf(t)); const rows = await list(db, { olderThan: Number(v['older-than']) }); for (const r of rows) console.log(JSON.stringify({ missing: r }));
  let more = 0;
  if (v.damaged) { const d = open(v.damaged); const l = await lost(db, d, v.moment); await d.end(); for (const f of l.facts) console.log(JSON.stringify({ lost: f })); for (const c of l.calls) console.log(JSON.stringify({ call: c })); more = l.facts.length + l.calls.length; }
  await db.end(); process.exitCode = rows.length + more ? 1 : 0; // 1: a person has to decide
}
