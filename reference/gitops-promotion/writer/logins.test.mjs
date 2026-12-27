// Check F11 of `task release-files:check`: which logins the pipeline asks tenant-manager for, and when it does not ask
// (ADR 0014). Real Git, GnuPG and Helm on throwaway repositories; the service is a server in this process.
import { after, before, test } from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { createServer } from 'node:http';
import { rmSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { build, builds, cleanup, commit, keys, productSchema, step, tenantFile, withSchema, world } from './testkit.mjs';
import { renderRelease } from './format.mjs';
import { logins, wanted } from './logins.mjs';
import { giveBack, promote } from './release-writer.mjs';

after(cleanup);
before(() => {
  const schema = productSchema(); for (const f of ['logins', 'loginsLeave', 'loginsRequest']) delete schema.properties[f];
  build('1.6.1', { extra: withSchema(schema) }); // before the fields
  const half = productSchema(); delete half.properties.loginsRequest; build('1.6.3', { extra: withSchema(half) }); // knows the lists alone
  build('1.6.2'); for (const v of ['1.7.0', '1.7.1', '1.8.0', '1.9.0', '1.10.0']) build(v, { ownLogin: true });
});
const ALL = ['1.6.1', '1.6.2', '1.7.0', '1.7.1', '1.8.0', '1.9.0', '1.10.0'];
const put = (w, t) => commit(w.tenants, keys['tenant-manager'], `tenant(${t.id})`, { [`tenants/${t.id}.yaml`]: tenantFile({ env: 'test', ...t }) });
/** A world with one tenant, acme, in `test`: its only step is `all`, so each promotion is a whole rollout. */
const start = () => { const w = world(); for (const v of ALL) w.record(v); commit(w.tenants, keys['tenant-manager'], 'tenant(qa): offboard', { 'tenants/qa.yaml': null }); w.acme = (more = {}) => put(w, { id: 'acme', ...more }); w.acme(); return w; };
const roll = (w, v) => step(w, 'test', v, 'all');
/** What is asked for: the request as the service gets it. */
async function asked(w, more = {}) {
  const got = []; const r = await logins(w.opts('test', { state: w.state('test', more.hub), ask: async (target, id, list) => { got.push([target, id, list]); return { status: 202 }; }, ...more }));
  assert.deepEqual(r.asked.map((x) => [x.target, x.id, x.logins]), got); return { list: got.find(([, id]) => id === 'acme')?.[2] ?? null, why: r.passed.find((x) => x.id === 'acme')?.why ?? '' };
}

test('F11 wanted: the next release, and of the present list what a way back needs', () => {
  const w = (next, list, running, previous, cameFrom) => wanted({ next, list, running, previous, cameFrom });
  assert.deepEqual(w('1.6', undefined, null), ['1.6'], 'the first release of a new tenant: alone');
  assert.deepEqual(w('1.6', ['owner'], null), ['1.6'], 'nobody works there as the owner yet');
  assert.deepEqual(w('1.8', ['1.7', '1.6'], '1.7', '1.6'), ['1.8', '1.7', '1.6'], 'forward');
  assert.deepEqual(w('1.8', ['1.7', '1.6', '1.5'], '1.7', '1.6'), ['1.8', '1.7', '1.6'], 'the oldest leaves with the next request');
  assert.deepEqual(w('1.10', ['1.9', '1.8'], '1.9', '1.8'), ['1.10', '1.9', '1.8'], 'numbers, not texts');
  assert.deepEqual(w('1.9', ['1.8', '1.7', '1.6'], '1.7', '1.6', '1.8'), ['1.9', '1.8', '1.7', '1.6'], 'after a way back from 1.8, which is still in the recorded pair');
  assert.deepEqual(w('1.6', ['1.5', '1.4'], '1.5', '1.4'), ['1.6', '1.5', '1.4'], 'after a restore: the list of the operator');
  assert.throws(() => w('1.9', ['1.8', '1.7', '1.6', 'owner'], '1.7', '1.6', '1.8'), /five.*a person/);
  assert.throws(() => w('1.8', ['1.6'], '1.7', '1.6'), /1\.7.*not in its list/);
});
test('F11 a tenant that works as the owner, line by line (section 5 of the design)', async () => {
  const w = start(); await roll(w, '1.6.1');
  // 0: its chart does not know the fields. A file with a list would make its product unreadable, also the file that closes it.
  let r = await asked(w, { build: '1.7.0' }); assert.equal(r.list, null); assert.match(r.why, /1\.6\.1 does not accept.*patch build/);
  await roll(w, '1.6.2'); // 1
  r = await asked(w, { build: '1.7.0' }); assert.deepEqual(r.list, ['1.7', 'owner']); // 2
  w.acme({ logins: r.list }); assert.match((await asked(w, { ownerLeaves: true })).why, /1\.6\.2 works as the owner/);
  assert.match((await asked(w, { build: '1.7.0' })).why, /has the login of 1\.7/);
  await roll(w, '1.7.0'); // 3
  assert.match((await asked(w, { ownerLeaves: true })).why, /one release back.*1\.6\.2 works as the owner/);
  r = await asked(w, { build: '1.8.0' }); assert.deepEqual(r.list, ['1.8', '1.7', 'owner']); // 4
  w.acme({ logins: r.list }); assert.match((await asked(w, { ownerLeaves: true })).why, /1\.6\.2 works as the owner/);
  await roll(w, '1.8.0'); // 5
  assert.match((await asked(w, { ownerLeaves: true, hub: { acme: { product: { applied: false } } } })).why, /not seen applied/);
  r = await asked(w, { ownerLeaves: true }); assert.deepEqual(r.list, ['1.8', '1.7']); // 6
  w.acme({ logins: r.list }); assert.match((await asked(w, { ownerLeaves: true })).why, /has no owner/);
  r = await asked(w, { build: '1.9.0' }); assert.deepEqual(r.list, ['1.9', '1.8', '1.7']); // 7
  w.acme({ logins: r.list }); await roll(w, '1.9.0'); // 8
  assert.deepEqual((await asked(w, { build: '1.10.0' })).list, ['1.10', '1.9', '1.8']);
});
test('F11 after a refusal the login of the release that was left stays; a withdrawn release is skipped by the record', async () => {
  const w = start(); w.acme({ logins: ['1.7'] }); await roll(w, '1.7.0'); w.acme({ logins: ['1.8', '1.7'] }); await roll(w, '1.8.0');
  await giveBack(w.opts('test', { tenant: 'acme', state: w.state('test', { acme: { product: { chart: builds['1.7.0'].chart, applied: false } } }) }));
  w.record('1.9.0', { previous: '1.7' });
  assert.deepEqual((await asked(w, { build: '1.9.0' })).list, ['1.9', '1.8', '1.7']);
  w.record('1.9.0'); assert.match((await asked(w, { build: '1.9.0' })).why, /one release at a time/);
});
test('F11 nothing is asked for: a patch, a release as the owner, a tenant that is not ready, waits, moves, is closed or is premium', async () => {
  const w = start(); w.acme({ logins: ['1.7'] }); await roll(w, '1.7.0');
  assert.match((await asked(w, { build: '1.7.1' })).why, /has the login of 1\.7/);
  for (const [hub, why] of [[{ state: 'failed' }, /failed/], [{ loginsWait: true }, /waits/], [{ logins: ['1.7', '1.6'] }, /another list/]]) assert.match((await asked(w, { build: '1.8.0', hub: { acme: hub } })).why, why);
  for (const [more, why] of [[{ lifecycle: 'suspended' }, /suspended/], [{ productWaits: true }, /waiting/], [{ move: 'departing', stop: 1 }, /departing/], [{ tier: 'premium', ring: 'premium' }, /premium/]]) { w.acme({ logins: ['1.7'], ...more }); assert.match((await asked(w, { build: '1.8.0' })).why, why); }
  const v = start(); await roll(v, '1.6.2'); build('1.7.5'); v.record('1.7.5'); assert.match((await asked(v, { build: '1.7.5' })).why, /works as the owner.*no login/);
  await assert.rejects(logins(v.opts('test', { build: '1.7.0', ask: async () => ({ status: 202 }) })), /--state/);
});
// No release file is not "never had one": the file can be lost while the product runs, and the owner does not come back.
const both = async (w, more) => [(await asked(w, { build: '1.8.0', ...more })), (await asked(w, { ownerLeaves: true, ...more }))];
const lose = (w) => commit(w.nonprod, keys.writer, 'lost', { 'test/releases/local/acme.yaml': null });
test('F11 a release file that is missing: nothing is asked for a tenant that had one, with --owner-leaves neither', async () => {
  const w = start(); await roll(w, '1.6.2'); w.acme({ logins: ['1.7', 'owner'] }); lose(w);
  const gone = { hub: { acme: { product: { placeholder: true } } } }; // even if the hub shows no product any more
  for (const more of [{}, gone]) for (const r of await both(w, more)) { assert.equal(r.list, null); assert.match(r.why, /release file is missing: run follow first/); }
  // A file of an earlier generation is no file of this one; here this generation had one too.
  const f = renderRelease({ env: 'test', id: 'acme', generation: 1, release: { number: '1.6', build: '1.6.2', commit: builds['1.6.2'].commit, chart: builds['1.6.2'].chart, attempt: 1, config: { commit: builds['1.6.2'].commit, values: {} } } });
  const v = start(); await roll(v, '1.6.2'); v.acme({ generation: 2, logins: ['1.7', 'owner'] });
  assert.deepEqual((await both(v)).map((r) => r.list), [['1.8'], ['1.7']], 'control: generation 2 never had a release');
  commit(v.nonprod, keys.writer, 'generation 2', { 'test/releases/local/acme.yaml': f.replace('generation: 1', 'generation: 2') }); commit(v.nonprod, keys.writer, 'the older file again', { 'test/releases/local/acme.yaml': f });
  for (const r of await both(v)) assert.match(r.why, /missing: run follow first/);
});
test('F11 a truly new tenant: its first login, and the owner may go; not if the hub shows a product, or shows nothing', async () => {
  const w = start(); w.acme({ logins: ['1.7', 'owner'] }); assert.deepEqual((await both(w)).map((r) => r.list), [['1.8'], ['1.7']], 'control');
  for (const product of [{ placeholder: false }, { placeholder: undefined }]) for (const r of await both(w, { hub: { acme: { product } } })) assert.match(r.why, /hub does not show .* without a product/);
  // One that arrived ran at the other hub: its first file here is follow's.
  w.acme({ logins: ['1.7', 'owner'], arrivalChart: builds['1.7.0'].chart }); for (const r of await both(w)) assert.match(r.why, /arrived.*run follow first/);
});
test('F11 a history that is cut short or cannot be read proves nothing', async () => {
  const w = start(); await roll(w, '1.6.2'); w.acme({ logins: ['1.7', 'owner'] }); lose(w); const more = { hub: { acme: { product: { placeholder: true } } } };
  const shallow = join(w.dir, 'shallow'); execFileSync('git', ['clone', '-q', '--depth', '1', `file://${w.dir}/releases.git`, shallow]);
  for (const what of [{ build: '1.8.0' }, { ownerLeaves: true }]) await assert.rejects(asked(w, { ...what, ...more, releases: shallow }), /shallow/);
  // A version of the file that is signed and is no release file: of which generation, nobody can say.
  const v = start(); v.acme({ logins: ['1.7', 'owner'] }); commit(v.nonprod, keys.writer, 'by hand', { 'test/releases/local/acme.yaml': 'generation: ?\n' }); lose(v);
  for (const r of await both(v)) assert.match(r.why, /history.*cannot be read/);
});
test('F11 no list for a tenant whose chart knows the lists and not `loginsRequest`: it would refuse the file that closes the tenant too', async () => {
  const w = start(); w.record('1.6.3'); await roll(w, '1.6.3');
  const r = await asked(w, { build: '1.7.0' }); assert.equal(r.list, null); assert.match(r.why, /1\.6\.3 does not accept.*patch build.*loginsRequest/);
  build('1.6.4'); w.record('1.6.4'); await roll(w, '1.6.4'); assert.deepEqual((await asked(w, { build: '1.7.0' })).list, ['1.7', 'owner'], 'control: the patch build knows it');
});
test('F11 the owner stays while nobody can tell how the release before works: a tenant whose first file here is a later one', async () => {
  // It arrived with 1.7, or was restored: its history here begins there, and one release back is 1.6.
  const begins = async () => { const w = start(); w.acme({ logins: ['1.7', 'owner'] }); await roll(w, '1.7.0'); return w; };
  const w = await begins(); const stays = async (why) => { const r = await asked(w, { ownerLeaves: true }); assert.equal(r.list, null); assert.match(r.why, why); }; const forget = (v) => rmSync(join(w.evidence, `${v}.json`));
  await stays(/whether 1\.6\.1, one release back, works as the owner cannot be told/); forget('1.6.1'); await stays(/one release back, 1\.6\.2 works as the owner/); forget('1.6.2');
  await stays(/1\.6.*neither.*history.* nor.*evidence.*a person has to look/);
  build('1.6.9', { ownLogin: true }); w.record('1.6.9'); assert.deepEqual((await asked(w, { ownerLeaves: true })).list, ['1.7'], 'control: every build of 1.6 has its own login');
  w.record('1.7.0', { previous: null }); rmSync(join(w.evidence, '1.6.9.json')); assert.deepEqual((await asked(w, { ownerLeaves: true })).list, ['1.7'], 'control: the first release there is');
});
test('F11 one tenant, one step, and what the service refuses', async () => {
  const w = start(); await roll(w, '1.6.2'); put(w, { id: 'other' });
  const run = async (more) => { const got = []; const r = await logins(w.opts('test', { state: w.state('test'), build: '1.7.0', ask: async (_, id) => { got.push(id); return id === 'other' ? { status: 409, detail: 'a list waits' } : { status: 202 }; }, ...more })); return { got, ...r }; };
  assert.deepEqual((await run({ step: 'none' })).got, []); assert.deepEqual((await run({ step: 'all' })).got, ['acme', 'other']); assert.deepEqual((await run({ tenant: 'acme' })).got, ['acme']);
  const all = await run({}); assert.ok(all.got.includes('acme') && all.got.includes('other')); assert.deepEqual(all.refused, [{ target: 'local', id: 'other', why: '409: a list waits' }]);
  await assert.rejects(run({ tenant: 'nobody' }), /no such tenant/);
});
test('F11 the request: PUT with the token of the file, to the hub of the tenant', async () => {
  const w = start(); await roll(w, '1.6.2'); const seen = [];
  const server = createServer((q, r) => { let body = ''; q.on('data', (d) => { body += d; }); q.on('end', () => { seen.push([q.method, q.url, q.headers.authorization, JSON.parse(body)]); r.writeHead(seen.length > 1 ? 403 : 202, { 'content-type': 'application/problem+json' }); r.end(JSON.stringify({ detail: 'not for this role' })); }); });
  await new Promise((done) => { server.listen(0, '127.0.0.1', done); });
  try {
    const file = join(w.dir, 'token'); writeFileSync(file, 'the-token\n'); const o = () => w.opts('test', { state: w.state('test'), build: '1.7.0', tenant: 'acme', api: { local: `http://127.0.0.1:${server.address().port}/` }, token: { local: file } });
    assert.equal((await logins(o())).asked.length, 1); assert.deepEqual(seen[0], ['PUT', '/tenants/acme/logins', 'Bearer the-token', { logins: ['1.7', 'owner'] }]);
    assert.deepEqual((await logins(o())).refused, [{ target: 'local', id: 'acme', why: '403: not for this role' }]);
  } finally { server.close(); }
});
test('F11 the login that was asked for is what the writer then waits for', async () => {
  const w = start(); await roll(w, '1.6.2'); const { list } = await asked(w, { build: '1.7.0' });
  const go = (hub) => promote(w.opts('test', { build: '1.7.0', step: 'all', approval: w.approval('test', '1.7.0', 'all'), state: w.state('test', hub) }));
  await assert.rejects(go(), /nobody at step/); w.acme({ logins: list }); await assert.rejects(go({ acme: { loginsWait: true } }), /nobody at step/);
  await go(); assert.match(w.read('test', 'test/releases/local/acme.yaml'), /build: "1\.7\.0"/);
});
