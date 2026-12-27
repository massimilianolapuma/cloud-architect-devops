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
    if (path === '/tenants/acme/move/arrival') {
      if (at.b) return at.b; // the same preparation again
      at.b = { state: 'arriving', generation: 2, move: { hub: 'site-a', record: 'acme/2/arrival' }, logins: body.logins ?? null, loginsWait: false }; return at.b;
    }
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
  return { move, at, asked, data: state.data, stops: () => asked.filter(([, p]) => p.endsWith('/stop')).length, arrival: () => asked.filter(([m, p]) => m === 'POST' && p.endsWith('/move/arrival')).map(([, , b]) => b) };
}
const SEEN = { 'images-seen-by': 'Leo' }, STOP = { unsent: '0', 'seen-by': 'Leo' };

test('step 2 hands the list of the source over as it is, and leaves the field out where the source says that there is none', async (t) => {
  const listed = await moving(t, { logins: ['1.8', '1.7', 'owner'] });
  assert.match(await listed.move.prepare(SEEN), /logins 1\.8, 1\.7, owner/);
  assert.deepEqual(listed.arrival().map((b) => b.logins), [['1.8', '1.7', 'owner']]);
  const without = await moving(t, { logins: null }); assert.match(await without.move.prepare(SEEN), /no logins of releases/);
  assert.ok(!('logins' in without.arrival()[0]));
});
test('step 2 waits for a list that is not settled, and for a source that does not say whether it is, or which it has', async (t) => {
  for (const [source, why] of [[{ logins: ['1.8'], loginsWait: true }, /are being changed/], [{ logins: ['1.8'], loginsWait: undefined }, /site-a does not say/], [{ logins: undefined }, /site-a does not say/]]) {
    const m = await moving(t, source); await assert.rejects(m.move.prepare(SEEN), why); assert.deepEqual(m.arrival(), []);
  }
});
test('step 2 again, with the arrival there: what the target has is asked of the target, never taken from the source', async (t) => {
  // Equal lists, whether or not the state of the move was lost: it goes on, and posts nothing.
  const same = await moving(t, { logins: ['1.8', 'owner'] }); await same.move.prepare(SEEN); await same.move.prepare(SEEN);
  assert.equal(same.arrival().length, 1); assert.match(await same.move.stop(STOP), /stop 7$/);
  // The source has changed since: both are named, and nothing is written as if it had been handed over.
  const other = await moving(t, { logins: ['1.8', '1.7', 'owner'] }); await other.move.prepare(SEEN); other.at.a.logins = ['1.8', '1.7'];
  await assert.rejects(other.move.prepare(SEEN), /site-a has 1\.8, 1\.7.*site-b.*1\.8, 1\.7, owner/s);
  assert.ok(!('logins' in other.data)); await assert.rejects(other.move.stop(STOP), /`owner`/); assert.equal(other.stops(), 0);
  // An arrival from before the lists: none, or a service that does not know the field.
  for (const [row, why] of [[{ logins: null }, /site-b was given none/], [{ logins: undefined }, /site-b does not say/]]) {
    const old = await moving(t, { logins: ['1.8'] }); await old.move.prepare(SEEN); Object.assign(old.at.b, row);
    await assert.rejects(old.move.prepare(SEEN), why); await assert.rejects(old.move.stop(STOP), /`owner`|does not say/); assert.equal(old.stops(), 0);
  }
});
test('no list is the owner alone, whichever way a hub says it', async (t) => {
  const m = await moving(t, { logins: null }); await m.move.prepare(SEEN); m.at.b.logins = ['owner'];
  await m.move.prepare(SEEN); assert.match(await m.move.stop(STOP), /stop 7$/);
});
test('a second try of step 5 that knows of no comparison says so', async (t) => {
  const m = await moving(t, { logins: ['1.8'] }); await m.move.prepare(SEEN);
  Object.assign(m.at.a, { state: 'departing', move: { stop: 7 } });
  assert.match(await m.move.stop(STOP), /stop 7.*THE LOGINS WERE NOT COMPARED/); assert.equal(m.stops(), 0);
  Object.assign(m.data, { loginsAtTheStop: '' }); assert.match(await m.move.stop(STOP), /stop 7$/);
});
test('step 5 does not stop a tenant whose owner has left since: at the target an old build could be the owner again', async (t) => {
  const m = await moving(t, { logins: ['1.8', '1.7', 'owner'] }); await m.move.prepare(SEEN);
  m.at.a.logins = ['1.8', '1.7'];
  await assert.rejects(m.move.stop(STOP), /`owner`.*Refuse this arrival at site-b/s); assert.equal(m.stops(), 0);
});
test('step 5 says which logins the target does not have yet, and stops', async (t) => {
  const m = await moving(t, { logins: ['1.8', '1.7'] }); await m.move.prepare(SEEN);
  assert.doesNotMatch(await m.move.stop(STOP), /LOGINS/);
  const later = await moving(t, { logins: ['1.8', '1.7'] }); await later.move.prepare(SEEN);
  later.at.a.logins = ['1.9', '1.8', '1.7'];
  assert.match(await later.move.stop(STOP), /LOGINS.*1\.9, 1\.8, 1\.7.*site-b was given 1\.8, 1\.7/s);
});
test('step 5 stops nobody while one of the two hubs does not say its list, or the target does not wait for this tenant', async (t) => {
  for (const [change, why] of [[(at) => { delete at.a.logins; }, /site-a does not say/], [(at) => { delete at.b.logins; }, /site-b does not say/], [(at) => { at.b = null; }, /site-b does not wait/],
    [(at) => { at.b.state = 'refused'; }, /site-b does not wait/], [(at) => { at.b.generation = 3; }, /site-b does not wait/]]) {
    const m = await moving(t, { logins: ['1.8'] }); await m.move.prepare(SEEN); change(m.at);
    await assert.rejects(m.move.stop(STOP), why); assert.equal(m.stops(), 0);
  }
});
