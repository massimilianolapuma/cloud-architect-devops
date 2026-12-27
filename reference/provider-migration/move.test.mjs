// What move.mjs hands over of the logins of a tenant's releases (ADR 0014). The two services are a stand-in here; the
// whole of move.sh runs against the real ones in stage-a/records.mjs.
import assert from 'node:assert/strict';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { Move, openMove } from './move.mjs';

const BUILD = `sha256:${'a'.repeat(64)}`;
async function moving(t, source) {
  const dir = mkdtempSync(join(tmpdir(), 'cad-pm-move-')); t.after(() => rmSync(dir, { recursive: true, force: true }));
  const token = join(dir, 'token'); writeFileSync(token, 'x', { mode: 0o600 });
  const state = await openMove(join(dir, 'moves'), 'one', { fresh: true }); const asked = [];
  Object.assign(state.data, { tenant: 'acme', from: 'site-a', to: 'site-b', build: BUILD, columns: [], was: { displayName: 'Acme', env: 'prod', tier: 'standard', class: 'customer', ring: 'standard', state: 'ready', generation: 1 }, agreed: {} });
  const at = { a: { id: 'acme', state: 'ready', generation: 1, product: { chart: BUILD }, logins: null, loginsWait: false, ...source }, b: null };
  const answer = (hub, method, path, body) => {
    if (path === '/tenants/acme') return at[hub];
    if (path.endsWith('/highest-generation')) return { highestGeneration: 1 };
    if (path.startsWith('/move-records')) return method === 'POST' ? {} : 'a record';
    if (path === '/tenants/acme/move/arrival') { at.b = { state: 'arriving', generation: 2, move: { hub: 'site-a' } }; return at.b; }
    if (path === '/tenants/acme/move/stop') return { move: { stop: 7 } };
    throw new Error(`not expected: ${method} ${path} ${JSON.stringify(body)}`);
  };
  const fetch = async (url, { method, body }) => {
    const hub = url.hostname, given = body && JSON.parse(body); asked.push([method, url.pathname, given]);
    const said = answer(hub, method, url.pathname, given);
    return said === null ? new Response('', { status: 404 }) : new Response(typeof said === 'string' ? said : JSON.stringify(said));
  };
  const hub = (api) => ({ api, kubectl: ['false'], exec: 'nobody', erasures: { get: ['false'], put: ['false'] } });
  const move = new Move(state, { 'site-a': hub('http://a'), 'site-b': hub('http://b') }, { me: { 'site-a': token, 'site-b': token }, fetch, wait: 0, pause: 0 });
  return { move, at, asked, data: state.data, arrival: () => asked.filter(([m, p]) => m === 'POST' && p.endsWith('/move/arrival')).map(([, , b]) => b) };
}
const SEEN = { 'images-seen-by': 'Leo' }, STOP = { unsent: '0', 'seen-by': 'Leo' };

test('step 2 hands the list of the source over as it is, and leaves the field out where there is none', async (t) => {
  const listed = await moving(t, { logins: ['1.8', '1.7', 'owner'] });
  assert.match(await listed.move.prepare(SEEN), /logins 1\.8, 1\.7, owner/);
  assert.deepEqual(listed.arrival().map((b) => b.logins), [['1.8', '1.7', 'owner']]); assert.deepEqual(listed.data.logins, ['1.8', '1.7', 'owner']);
  for (const none of [{ logins: null }, { logins: undefined }]) {
    const without = await moving(t, none); await without.move.prepare(SEEN);
    assert.ok(!('logins' in without.arrival()[0])); assert.equal(without.data.logins, null);
  }
});
test('step 2 waits for a list that is not settled: the source would not stop with it either', async (t) => {
  const m = await moving(t, { logins: ['1.8'], loginsWait: true });
  await assert.rejects(m.move.prepare(SEEN), /its logins are being changed/); assert.deepEqual(m.arrival(), []);
});
test('step 2 again names the list of the first time: another one would be another arrival', async (t) => {
  const m = await moving(t, { logins: ['1.8'] }); await m.move.prepare(SEEN);
  m.at.a.logins = ['1.9', '1.8']; await m.move.prepare(SEEN);
  assert.deepEqual(m.arrival().map((b) => b.logins), [['1.8'], ['1.8']]);
});
test('step 5 does not stop a tenant whose owner has left since: at the target an old build could be the owner again', async (t) => {
  const m = await moving(t, { logins: ['1.8', '1.7', 'owner'] }); await m.move.prepare(SEEN);
  m.at.a.logins = ['1.8', '1.7'];
  await assert.rejects(m.move.stop(STOP), /`owner`.*refuse this arrival at site-b/s); assert.ok(!m.asked.some(([, p]) => p.endsWith('/stop')));
});
test('step 5 says which logins the target does not have yet, and stops', async (t) => {
  const m = await moving(t, { logins: ['1.8', '1.7'] }); await m.move.prepare(SEEN);
  assert.doesNotMatch(await m.move.stop(STOP), /LOGINS/);
  const later = await moving(t, { logins: ['1.8', '1.7'] }); await later.move.prepare(SEEN);
  later.at.a.logins = ['1.9', '1.8', '1.7'];
  assert.match(await later.move.stop(STOP), /LOGINS.*1\.9, 1\.8, 1\.7.*arrival.*1\.8, 1\.7/s);
  // A move that was opened by an older script says nothing of them.
  const old = await moving(t, { logins: ['1.8'] }); await old.move.prepare(SEEN); delete old.data.logins; old.at.a.logins = ['1.8', 'owner'];
  assert.match(await old.move.stop(STOP), /LOGINS/);
});
