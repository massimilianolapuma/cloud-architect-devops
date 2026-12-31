// The other hub of the one-hub trial. Always: the real tenant-manager of stage A as a process on this computer, with a
// registry in memory, a record store in a folder, and a cluster that is only what this file says. With SIDE=b besides one
// side of K2 to K4 (jobs/side.mjs): PostgreSQL, OpenBao and the provisioner's real image in containers, so that the files
// that leave this hub are real.
//   peer.mjs <folder> <file with the peer's name, fingerprint and public key> <file for what the script needs>
// Commands come as one JSON a line on standard input, answers go to standard output: { do, ... } -> { ok, ... } or { error }.
import { createInterface } from 'node:readline';
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { generateKeyPairSync } from 'node:crypto';
import { World } from '../stage-a/world.mjs';

const [folder, peerFile, ports] = process.argv.slice(2);
const w = await World.up({ local: 'site-b', peer: JSON.parse(readFileSync(peerFile, 'utf8')) });
const hub = w.b;
let side; let is; // the containers, when they are asked for
if (process.env.SIDE) {
  const { Side, is: same } = await import('../jobs/side.mjs');
  is = same; side = new Side(process.env.SIDE, process.env.SIDE_WORK);
  await side.open(); await side.configure();
  await side.sql('postgres', 'REVOKE CONNECT ON DATABASE postgres FROM PUBLIC;');
}
const FILES = ['lists', 'sealed', 'dump', 'result'];
const erasures = JSON.stringify({ since: '2026-01-01T00:00:00Z', lines: [{ at: '2026-02-01T00:00:00Z', table: 'persons', column: 'id', value: 'erased-at-the-source' }] });
/** Runs `mode` for a tenant in the containers and puts its files into <folder>/files/<name>. */
async function files(mode, id, name, more) {
  const f = await side.folder(name);
  await side.put(f, 'erasures.json', erasures);
  const r = await side.good(mode, { id, account: `tenant-${id}`, folder: f.volume, more });
  mkdirSync(join(folder, 'files', name), { recursive: true, mode: 0o700 });
  for (const n of FILES) writeFileSync(join(folder, 'files', name, n), await side.get(f, n), { mode: 0o600 });
  return r.said.line;
}
const provision = (id, more) => side.good('provision', { id, account: 'provisioner', more });

const does = {
  // ---- only said, by a hub without a cluster
  pair: ({ id, generation }) => { const { publicKey } = generateKeyPairSync('rsa', { modulusLength: 4096 }); hub.job(id, generation, 'pair', null, { publicKey: publicKey.export({ type: 'spki', format: 'der' }).toString('base64') }); },
  job: ({ id, generation, mode, number, result }) => hub.job(id, generation, mode, number, result),
  async onboard({ id }) {
    const r = await hub.ask('POST', '/tenants', { id, displayName: `Test ${id}`, env: 'test', tier: 'standard' });
    if (r.status !== 202) throw new Error(`${id} is not onboarded: ${r.status} ${r.detail}`);
    await hub.becomes(id, 'ready');
  },

  /** The Jobs of an acceptance and the first sync are only said: the tenant is at work there. */
  ready: ({ id }) => hub.becomes(id, 'ready'),

  /** The product's chart that its Argo CD would show: a departure names it. */
  build: ({ digest }) => { hub.cluster.build = digest; hub.say(); },

  // ---- really made, in containers
  /** Role, database, key and data of a tenant: rows, 1,001 encrypted fields, a sequence that was set and not used, a large object. */
  async tenant({ id }) {
    await side.tenant(id); await side.account(`tenant-${id}`); await provision(id, {});
    const cards = [];
    for (let i = 0; i < 1001; i += 400) {
      const batch = Array.from({ length: Math.min(400, 1001 - i) }, (_, k) => ({ plaintext: Buffer.from(`card ${i + k + 1} é`).toString('base64') }));
      cards.push(...(await side.baoOk('POST', `transit/encrypt/tenant-${id}`, { batch_input: batch })).data.batch_results.map((x) => x.ciphertext));
    }
    await side.login(`
      CREATE TABLE orders (id bigint PRIMARY KEY, who text NOT NULL, body text, amount numeric(12,3), at timestamptz, card text);
      INSERT INTO orders SELECT g, 'x', 'è ' || md5(g::text), g / 7.0, '2026-01-01Z'::timestamptz + g * interval '61 s' FROM generate_series(1, 100000) g;
      CREATE SEQUENCE invoice_no; SELECT setval('invoice_no', 4711, false);
      SELECT lo_from_bytea(4242, decode(repeat('ab', 1500000), 'hex'));
      CREATE TEMP TABLE c (id bigint, card text);
COPY c FROM stdin;
${cards.map((card, i) => `${i + 1}\t${card}`).join('\n')}
\\.
UPDATE orders o SET card = c.card FROM c WHERE o.id = c.id;`, { id });
  },
  /** A rehearsal: the tenant goes on. `to` is the generation at the target. */
  async rehearse({ id, generation, to, number, publicKey, name }) {
    const line = await files('rehearsal', id, name, { generation, rehearsal: number, 'move-key': `tenant-${id}--move-${to}`, 'move-public-key': publicKey });
    hub.job(id, generation, 'rehearsal', number, { line });
    return { line };
  },
  async out({ id, generation, to, number, publicKey, name }) {
    await provision(id, { 'move-state': 'departing', generation, stop: number });
    const line = await files('out', id, name, { generation, stop: number, 'move-entry': `moves/tenant-${id}`, 'move-key': `tenant-${id}--move-${to}`, 'move-public-key': publicKey });
    is((await side.login('SELECT 1;', { id, quiet: true })).code !== 0, true, 'the login at the source is closed');
    hub.job(id, generation, 'out', number, { line });
    return { line };
  },
  /** What must not be found at the target later, in a file that only this user reads: it goes with the run. */
  async traces({ id }) {
    writeFileSync(join(folder, 'traces.json'), JSON.stringify({
      url: hub.url, address: new URL(hub.url).host, fingerprint: w.keys.of['site-b'], password: side.passwords[id], root: side.root,
      ca: readFileSync(join(process.env.SIDE_WORK, `${process.env.SIDE}-db-ca.crt`), 'utf8').split('\n')[1], field: await side.sql(`tenant_${id}`, 'SELECT card FROM orders WHERE id = 7'),
    }), { mode: 0o600 });
  },
  async sql({ id, sql }) { return { out: await side.sql(`tenant_${id}`, sql) }; },
};
writeFileSync(ports, JSON.stringify({ url: hub.url, fingerprint: w.keys.of['site-b'], publicKey: w.keys.publicKey('site-b'), emergency: { fingerprint: w.keys.of.emergency, publicKey: w.keys.publicKey('emergency') }, operator: w.jwt('operator', 'omar-b'), reader: w.jwt('reader', 'rob-b') }), { mode: 0o600 });
console.log(JSON.stringify({ ok: 'ready' }));
for await (const line of createInterface({ input: process.stdin })) {
  if (line === 'end') break; // the pipe itself stays open: the script's port-forwards have it too
  try { const c = JSON.parse(line); const r = await (does[c.do] ?? (() => { throw new Error(`no command ${c.do}`); }))(c); console.log(JSON.stringify({ ok: c.do, ...(r ?? {}) })); } catch (e) { console.log(JSON.stringify({ error: e.message })); }
}
await w.down();
process.exit(0);
