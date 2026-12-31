#!/usr/bin/env node
// The one approved Job (login cad_job): carries out what a person decided on the list, while the tenant is suspended.
//   SC_JOB_PASSWORD=… node job.mjs <tenant> <decision.json>
//   { "signedBy": "…", "again": [{ "source", "id" }], "refuse": [{ "receiver", "source", "id", "type" }] }
// Again: the row is marked unsent, and receivers that had it recognise its id. Refuse: the id is written into the inbox.
// An empty decision still renews every id of the tenant's inboxes, which every opening needs.
import { readFileSync } from 'node:fs';
import { databaseOf, SERVICES, source } from '../service/names.mjs';
import { pool, tx } from '../service/store.mjs';

const UUID = /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/; const TYPE = /^[a-z0-9-]+\.[a-z0-9-]+\.v[0-9]+$/;
const owner = (path) => { const s = SERVICES.find((x) => source(x) === path); if (!s) throw new Error('not a source of this product'); return s; };
export async function job(db, tenant, { signedBy, again = [], refuse = [] }) {
  if ((again.length || refuse.length) && !(typeof signedBy === 'string' && signedBy.trim())) throw new Error('a decision needs the name of who signed it');
  for (const x of [...again, ...refuse]) { owner(x.source); if (!UUID.test(x.id)) throw new Error('not an id'); }
  for (const x of refuse) if (!SERVICES.includes(x.receiver?.split('.')[0]) || !/^[a-z]+\.[a-z]+$/.test(x.receiver) || !TYPE.test(x.type)) throw new Error('not a receiver or a type');
  return tx(db, async (c) => {
    const login = databaseOf(tenant); const { rows: [at] } = await c.query('select current_database() as d, exists (select 1 from pg_stat_activity where datname = current_database() and usename = $1) as busy, (select rolcanlogin from pg_roles where rolname = $1) as open', [login]);
    if (at.d !== login) throw new Error(`this is not the database of ${tenant}`);
    if (at.busy || at.open) throw new Error('the tenant is not suspended');
    for (const x of again) if (!(await c.query(`update ${owner(x.source)}.outbox set sent_at = null, refused = null where id = $1 and exists (select 1 from ${owner(x.source)}.outbox_ids i where i.id = $1 and i.has_content)`, [x.id])).rowCount) throw new Error(`${x.id} has no content any more: enter the fact by hand`);
    for (const x of refuse) await c.query(`insert into ${x.receiver.split('.')[0]}.inbox (source, id, receiver, type, result) values ($1, $2, $3, $4, $5) on conflict do nothing`, [x.source, x.id, x.receiver, x.type, `refused by ${signedBy.trim()}`]);
    let renewed = 0; for (const s of SERVICES) { renewed += (await c.query(`update ${s}.inbox set last_seen = now()`)).rowCount; await c.query(`update ${s}.set_aside set since = now() where settled is not null`); }
    return { again: again.length, refused: refuse.length, renewed };
  });
}
/** Daily, and after each opening. Unsent, refused and set-aside messages stay until somebody settles them. */
export async function clean(db) {
  for (const s of SERVICES) {
    await db.query(`update ${s}.outbox set data = null where sent_at < now() - interval '14 days' and id in (select id from ${s}.outbox_ids where has_content)`);
    await db.query(`delete from ${s}.outbox where sent_at < now() - interval '45 days'`);
    await db.query(`delete from ${s}.inbox where last_seen < now() - interval '100 days'`);
    await db.query(`delete from ${s}.set_aside where settled is not null and since < now() - interval '100 days'`);
  }
}
if (import.meta.main) {
  const [t, file] = process.argv.slice(2); const db = pool({ database: databaseOf(t), user: 'cad_job', password: process.env.SC_JOB_PASSWORD, max: 1 });
  try { console.log(JSON.stringify(await job(db, t, JSON.parse(readFileSync(file, 'utf8'))))); } finally { await db.end(); }
}
