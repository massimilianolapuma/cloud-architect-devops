// Check F12 of `task release-files:check`: one release at a time, ten tenants at a time, and none before the hub shows
// its login and the release before; the way back of a refused and of a restored tenant; no build that works as the owner
// once the owner has left (ADR 0014). Real Git, GnuPG and Helm on throwaway repositories; no network, no cluster.
// The environment is `test`, whose only step is `all`: each promotion is a whole rollout.
import { after, before, test } from 'node:test';
import assert from 'node:assert/strict';
import { STEPS, build, builds, cleanup, commit, git, keys, productSchema, step, tenantFile, withSchema, world, writesNothing } from './testkit.mjs';
import { chmodSync, writeFileSync } from 'node:fs';
import { parseRelease, renderRelease } from './format.mjs';
import { Repo } from './repo.mjs';
import { logins } from './logins.mjs';
import { adopt, approve, follow, giveBack, snapshot } from './release-writer.mjs';

after(cleanup);
const OWN = ['1.5.0', '1.6.0', '1.7.0', '1.7.1', '1.8.0', '1.8.1', '1.9.0'];
before(() => { for (const v of OWN) build(v, { ownLogin: true }); for (const v of ['1.6.1', '1.6.2', '1.7.5', '1.7.6']) build(v); }); // the last four work as the owner

const pathOf = (id, env = 'test') => `${env}/releases/local/${id}.yaml`;
const file = (w, id, env) => { const t = w.read(env ?? 'test', pathOf(id, env)); return t && parseRelease(pathOf(id, env), t).release; };
const buildOf = (w, id) => file(w, id)?.build ?? null;
const ALL_LOGINS = ['1.8', '1.7', '1.6', '1.5'];
const put = (w, ...tenants) => commit(w.tenants, keys['tenant-manager'], 'tenants', Object.fromEntries(tenants.map((t) => [`tenants/${t.id}.yaml`, tenantFile(Object.fromEntries(Object.entries({ env: 'test', logins: ALL_LOGINS, ...t }).filter(([, v]) => v !== undefined)))])));
/** A world with these tenants in `test`, and every build recorded. */
const start = (...tenants) => { const w = world(); for (const v of [...OWN, '1.6.2', '1.7.5']) w.record(v); commit(w.tenants, keys['tenant-manager'], 'tenant(qa): offboard', { 'tenants/qa.yaml': null }); put(w, ...tenants); return w; };
const go = (w, v, more = {}) => step(w, 'test', v, 'all', more);
const again = (w, v, id, more = {}) => go(w, v, { again: id, ...more });
const run = (w, hub, more = {}) => { const said = []; return follow(w.opts('test', { state: w.state('test', hub), log: (l) => said.push(l), ...more })).then(() => said.join('\n')); };
/** The hub of a tenant that was refused: it still runs the build before. */
const refused = (w, id, before_) => ({ [id]: { product: { chart: builds[before_].chart, applied: false } } });
const back = (w, id, before_) => giveBack(w.opts('test', { tenant: id, state: w.state('test', refused(w, id, before_)) }));
const urgent = { approval: undefined, emergency: true, reason: 'fix' };

test('F12 the next release goes only to a tenant that is ready, whose login is seen, and whose release before is seen applied', async () => {
  const w = start({ id: 'acme' }, { id: 'beta' }); await go(w, '1.5.0'); const said = [];
  for (const [what, hub, why] of [['failed', { state: 'failed' }, /it is failed/], ['a list waits', { loginsWait: true }, /1\.6 is not seen made yet/], ['no such login', { logins: ['1.5'] }, /1\.6 is not seen made/], ['a service that does not say', { loginsWait: undefined }, /not seen made/],
    ['not applied', { product: { applied: false } }, /1\.5\.0 is not seen applied/], ['another chart', { product: { chart: builds['1.6.0'].chart } }, /1\.5\.0 is not seen applied/], ['another generation', { generation: 2 }, /does not have it/]]) {
    said.length = 0; await writesNothing(w, 'test', () => go(w, '1.6.0', { state: w.state('test', { acme: hub, beta: hub }), log: (l) => said.push(l) }), /nobody at step all can take 1\.6\.0/); assert.match(said.join('\n'), why, what);
  }
  await writesNothing(w, 'test', () => go(w, '1.6.0', { state: undefined }), /nobody/);
  await go(w, '1.6.0', { state: w.state('test', { acme: { loginsWait: true } }), log: (l) => said.push(l) });
  assert.deepEqual([buildOf(w, 'acme'), buildOf(w, 'beta')], ['1.5.0', '1.6.0']); assert.match(said.join('\n'), /acme: passed over/);
});
test('F12 a login that is seen in a saved state and gone from the tenant file is not there', async () => {
  const w = start({ id: 'acme' }); await go(w, '1.7.0'); const saved = w.state('test'); put(w, { id: 'acme', logins: ['1.7', '1.6'] });
  const said = []; await writesNothing(w, 'test', () => go(w, '1.8.0', { state: saved, log: (l) => said.push(l) }), /nobody/); assert.match(said.join('\n'), /tenant file does not name the login of 1\.8/);
  await writesNothing(w, 'test', () => go(w, '1.8.0', { state: saved, ...urgent }), /nobody/);
});
test('F12 a release is not passed over, although its login is there', async () => {
  const w = start({ id: 'acme' }); await go(w, '1.5.0'); const said = [];
  await writesNothing(w, 'test', () => go(w, '1.8.0', { log: (l) => said.push(l) }), /nobody/); assert.match(said.join('\n'), /it has 1\.5, and before 1\.8\.0 comes 1\.7: one release at a time/);
  await writesNothing(w, 'test', () => go(w, '1.8.0', urgent), /nobody/);
  w.record('1.6.0', { previous: undefined }); await writesNothing(w, 'test', () => go(w, '1.6.0', { log: (l) => said.push(l) }), /nobody/); assert.match(said.join('\n'), /record of 1\.6\.0 does not say/);
});
test('F12 the first release waits for its login too; one that works as the owner has none, and needs no state', async () => {
  const w = start({ id: 'acme', logins: ['1.6'] }); await writesNothing(w, 'test', () => go(w, '1.6.0', { state: undefined }), /nobody/);
  await go(w, '1.6.0'); assert.equal(buildOf(w, 'acme'), '1.6.0');
  const v = start({ id: 'acme', logins: undefined }); await go(v, '1.6.2', { state: undefined }); assert.equal(buildOf(v, 'acme'), '1.6.2');
});
test('F12 a patch, an emergency one release back and a return ask for no login; two releases back is refused', async () => {
  const w = start({ id: 'acme' }); for (const v of ['1.6.0', '1.7.0', '1.8.0']) await go(w, v);
  await go(w, '1.8.1', { state: undefined }); assert.equal(buildOf(w, 'acme'), '1.8.1');
  await writesNothing(w, 'test', () => go(w, '1.6.0', { ...urgent, state: undefined }), /one release at most/);
  await go(w, '1.7.0', { ...urgent, state: undefined }); assert.deepEqual([file(w, 'acme').build, file(w, 'acme').attempt], ['1.7.0', 2]);
  const v = start({ id: 'acme' }); await go(v, '1.7.0'); await go(v, '1.8.0', { ...urgent, state: v.state('test', { acme: { product: { applied: false } } }) }); assert.equal(buildOf(v, 'acme'), '1.8.0', 'an emergency does not wait for the release before');
});
test('F12 a second way back waits until the first is seen to run', async () => {
  const w = start({ id: 'acme' }); for (const v of ['1.6.0', '1.7.0', '1.8.0']) await go(w, v);
  await go(w, '1.7.0', urgent); const waits = w.state('test', { acme: { product: { applied: false } } });
  await writesNothing(w, 'test', () => go(w, '1.6.0', { ...urgent, state: waits }), /way back to 1\.7\.0 is not seen applied/);
  await writesNothing(w, 'test', () => go(w, '1.6.0', { ...urgent, state: undefined }), /--state/);
  await go(w, '1.7.1', { ...urgent, state: waits }); assert.equal(buildOf(w, 'acme'), '1.7.1', 'control: a patch is no way back');
  await go(w, '1.6.0', { ...urgent, state: w.state('test') }); assert.equal(buildOf(w, 'acme'), '1.6.0');
});
test('F12 a build that works as the owner is never written once the owner has left: by no command, no emergency and no key', async () => {
  const shut = /works as the owner of the database, which has left/; const LEFT = ['1.7', '1.6'];
  const w = start({ id: 'acme', logins: ['1.7', 'owner'] }); await go(w, '1.6.2'); await go(w, '1.7.0');
  await go(w, '1.6.2', urgent); assert.equal(buildOf(w, 'acme'), '1.6.2', 'control: one release back while the owner is there');
  await go(w, '1.7.0', { state: w.state('test') }); put(w, { id: 'acme', logins: LEFT });
  for (const more of [urgent, { ...urgent, offline: true, second: 'piero' }]) await writesNothing(w, 'test', () => go(w, '1.6.2', more), shut);
  await writesNothing(w, 'test', () => back(w, 'acme', '1.6.2'), shut);
  await writesNothing(w, 'test', () => go(w, '1.7.5', {}), shut); // also a patch of the release that runs
  // Put there by hand with the emergency key: nobody takes over from it.
  const text = w.read('test', pathOf('acme')); const { commit: c, chart } = builds['1.6.2']; const f = parseRelease(pathOf('acme'), text);
  const waves = w.read('test', 'test/waves.yaml').replaceAll('"state":"given"', '"state":"pending"').replaceAll('"approvedBy"', '"reason":"x","deadline":"2030-01-01T00:00:00.000Z","approvedBy"');
  commit(w.nonprod, keys.emergency, 'by hand', { [pathOf('acme')]: renderRelease({ ...f, release: { ...f.release, build: '1.6.2', number: '1.6', commit: c, chart, attempt: 9 } }), 'test/waves.yaml': waves });
  await writesNothing(w, 'test', () => adopt(w.opts('test', { approval: { action: 'adopt', env: 'test', head: w.head('test'), startedBy: 'sara', approvedBy: 'piero', url: 'https://x.invalid' } })), shut);
  // follow: a lost file stays away and is named, and the others go on.
  const v = start({ id: 'acme', logins: ['1.6', 'owner'] }, { id: 'beta', logins: ['1.6', 'owner'] }); await go(v, '1.6.2'); put(v, { id: 'acme', logins: LEFT }, { id: 'beta', logins: ['1.6', 'owner'] }); commit(v.nonprod, keys.writer, 'lost', { [pathOf('acme')]: null, [pathOf('beta')]: null });
  assert.match(await run(v), new RegExp(`acme: passed over: .*${shut.source}`)); assert.deepEqual([buildOf(v, 'acme'), buildOf(v, 'beta')], [null, '1.6.2']);
  // snapshot
  const name = '1.7.0-snapshot.1'; build(name, { as: 'snap', commit: commit(v.product, null, 'merged') }); v.record('snap', { passed: {} });
  commit(v.tenants, keys['tenant-manager'], 'snap', { 'tenants/snap.yaml': tenantFile({ id: 'snap', env: 'dev', ring: 'snapshot', logins: ['1.7'] }) });
  await writesNothing(v, 'dev', () => snapshot(v.opts('dev', { build: name })), shut);
});
test('F12 ten tenants in a promotion; follow brings the others when those are seen to run', async () => {
  const ids = Array.from({ length: 12 }, (_, i) => `t${String(i).padStart(2, '0')}`); const w = start(...ids.map((id) => ({ id, logins: ['1.7', '1.6'] })));
  const on = (v) => ids.filter((id) => buildOf(w, id) === v); const said = [];
  await go(w, '1.6.0', { log: (l) => said.push(l) }); assert.equal(on('1.6.0').length, 10); assert.match(said.join('\n'), /2 more at this step/);
  await follow(w.opts('test')); assert.equal(on('1.6.0').length, 10, 'whose login is seen, nobody says without the state');
  await run(w); assert.equal(on('1.6.0').length, 12, 'control: the first release of two more');
  await go(w, '1.7.0'); assert.equal(on('1.7.0').length, 10);
  const from = w.head('test'); await follow(w.opts('test')); assert.equal(w.head('test'), from, 'without the state nobody is brought forward');
  assert.match(await run(w, { t03: { product: { applied: false } } }), /step all waits: t03 is not seen on 1\.7\.0/); assert.equal(on('1.7.0').length, 10);
  // One in ten may have to give it back; with two the release is the likely cause.
  await back(w, 't03', '1.6.0'); await back(w, 't04', '1.6.0');
  assert.match(await run(w), /step all stands: t03, t04 had to give 1\.7\.0 back/); assert.equal(on('1.7.0').length, 8);
  await again(w, '1.7.0', 't04'); await run(w); assert.deepEqual(ids.filter((id) => buildOf(w, id) !== '1.7.0'), ['t03']);
});
test('F12 a refused tenant gets the build before back, without an emergency; follow does not send it the same again', async () => {
  const w = start({ id: 'acme' }, ...Array.from({ length: 9 }, (_, i) => ({ id: `other${i}` }))); await go(w, '1.6.0'); await go(w, '1.7.0');
  await writesNothing(w, 'test', () => giveBack(w.opts('test', { tenant: 'acme', state: w.state('test') })), /does not show that it still runs 1\.6\.0/);
  await writesNothing(w, 'test', () => giveBack(w.opts('test', { tenant: 'acme' })), /--state/);
  await back(w, 'acme', '1.6.0'); assert.deepEqual([file(w, 'acme').build, file(w, 'acme').attempt], ['1.6.0', 2]); assert.equal(git(w.nonprod, 'log', '-1', '--format=%s', 'origin/main'), 'release(test): return acme');
  for (let i = 0; i < 2; i += 1) { await run(w); assert.equal(buildOf(w, 'acme'), '1.6.0'); }
  await writesNothing(w, 'test', () => back(w, 'acme', '1.6.0'), /no step forward/);
  await go(w, '1.7.1'); assert.equal(buildOf(w, 'acme'), '1.7.1', 'a newer build is another matter');
  await back(w, 'acme', '1.6.0'); await again(w, '1.7.1', 'acme'); assert.deepEqual([file(w, 'acme').build, file(w, 'acme').attempt], ['1.7.1', 2], 'a person sends the same again');
  await writesNothing(w, 'test', () => again(w, '1.7.0', 'acme'), /not in place/);
});
test('F12 a lost file of a returned tenant comes back as it was', async () => {
  const w = start({ id: 'acme' }); await go(w, '1.6.0'); await go(w, '1.7.0'); await back(w, 'acme', '1.6.0'); const was = w.read('test', pathOf('acme'));
  commit(w.nonprod, keys.writer, 'lost', { [pathOf('acme')]: null }); await run(w); assert.equal(w.read('test', pathOf('acme')), was);
});
test('F12 a tenant that is closed is passed over, and comes forward one release at a time once it is open', async () => {
  const w = start({ id: 'acme' }, { id: 'beta' }); await go(w, '1.6.0'); put(w, { id: 'acme', lifecycle: 'suspended' }); const said = [];
  await go(w, '1.7.0', { log: (l) => said.push(l) }); assert.match(said.join('\n'), /acme: suspended, passed over/); await go(w, '1.8.0'); await run(w); assert.equal(buildOf(w, 'acme'), '1.6.0');
  await writesNothing(w, 'test', () => again(w, '1.8.0', 'acme'), /suspended/); await writesNothing(w, 'test', () => back(w, 'acme', '1.6.0'), /needs --build/);
  put(w, { id: 'acme' }); for (const v of ['1.7.0', '1.8.0', '1.8.0']) { await run(w); assert.equal(buildOf(w, 'acme'), v); }
  // A lost file of a closed tenant is put back.
  put(w, { id: 'acme', lifecycle: 'suspended' }); commit(w.nonprod, keys.writer, 'lost', { [pathOf('acme')]: null }); await run(w); assert.equal(buildOf(w, 'acme'), '1.8.0');
});
test('F12 a restored tenant starts with the build of that moment and gets the later ones again, one at a time; it counts as no refusal', async () => {
  const w = start({ id: 'acme' }, { id: 'beta' }); for (const v of ['1.5.0', '1.6.0', '1.7.0', '1.8.0']) await go(w, v);
  const restore = (v, more = {}) => giveBack(w.opts('test', { tenant: 'acme', build: v, approval: { action: 'return', env: 'test', build: v, tenant: 'acme', startedBy: 'sara', approvedBy: 'piero', url: 'https://x.invalid', ...more } }));
  await writesNothing(w, 'test', () => restore('1.5.0'), /restored and is still suspended/); put(w, { id: 'acme', lifecycle: 'suspended' });
  await writesNothing(w, 'test', () => restore('1.5.0', { approvedBy: 'sara' }), /cannot approve/); await writesNothing(w, 'test', () => restore('1.5.0', { tenant: 'beta' }), /another run/); await writesNothing(w, 'test', () => restore('1.9.0'), /never had 1\.9\.0/);
  put(w, { id: 'acme', lifecycle: 'suspended', logins: ['1.8', '1.7'] }); await writesNothing(w, 'test', () => restore('1.5.0'), /does not name the login of 1\.5/); put(w, { id: 'acme', lifecycle: 'suspended' });
  await restore('1.5.0'); assert.deepEqual([file(w, 'acme').build, file(w, 'acme').attempt], ['1.5.0', 2]); assert.equal(git(w.nonprod, 'log', '-1', '--format=%s', 'origin/main'), 'release(test): restore acme');
  put(w, { id: 'acme' }); for (const v of ['1.6.0', '1.7.0', '1.8.0']) { await run(w); assert.equal(buildOf(w, 'acme'), v); }
  await back(w, 'acme', '1.7.0'); await run(w); assert.equal(buildOf(w, 'acme'), '1.7.0', 'control: a refusal after the restore counts');
});
test('F12 the state is a list for a hub of this run', async () => {
  const w = start({ id: 'acme' }); await go(w, '1.5.0');
  await writesNothing(w, 'test', () => go(w, '1.6.0', { state: { other: [] } }), /no hub here/); await writesNothing(w, 'test', () => go(w, '1.6.0', { state: { local: { detail: 'x' } } }), /not a list/);
});
test('F12 a lost release file is not a tenant without a release: a promotion goes on from what it had', async () => {
  const w = start({ id: 'acme' }); await go(w, '1.6.0'); await go(w, '1.7.0'); const lose = () => commit(w.nonprod, keys.writer, 'lost', { [pathOf('acme')]: null }); lose();
  const said = []; const o = { log: (l) => said.push(l), state: { local: w.state('test').local.map((t) => ({ ...t, product: { chart: builds['1.7.0'].chart, placeholder: false, applied: true } })) } };
  await writesNothing(w, 'test', () => go(w, '1.9.0', o), /nobody/); assert.match(said.join('\n'), /it has 1\.7, and before 1\.9\.0 comes 1\.8/);
  await writesNothing(w, 'test', () => go(w, '1.6.0', o), /going back to 1\.6\.0 is an emergency/); await writesNothing(w, 'test', () => go(w, '1.5.0', { ...o, ...urgent }), /one release at most/);
  await writesNothing(w, 'test', () => back(w, 'acme', '1.6.0'), /no release file/);
  put(w, { id: 'acme', logins: ['1.8', '1.7'] }); await go(w, '1.8.0', o); assert.equal(buildOf(w, 'acme'), '1.8.0', 'control: the next release');
});
test('F12 a first release does not go to a tenant whose product the hub shows', async () => {
  const w = start({ id: 'acme', logins: ['1.6'] }, { id: 'beta', logins: undefined }); const said = []; const hub = { product: { placeholder: false } };
  await writesNothing(w, 'test', () => go(w, '1.6.0', { state: w.state('test', { acme: hub, beta: hub }), log: (l) => said.push(l) }), /nobody/); assert.match(said.join('\n'), /acme: .*the hub shows a product/);
  await writesNothing(w, 'test', () => go(w, '1.6.2', { state: w.state('test', { acme: hub, beta: hub }) }), /works as the owner|nobody/);
});
test('F12 a clone that is cut short is refused by every command: its history would say that nothing ever happened', async () => {
  const w = start({ id: 'acme' }); await go(w, '1.6.0'); await go(w, '1.7.0'); await back(w, 'acme', '1.6.0');
  const cut = (name) => { const dir = `${w.dir}/shallow-${name}`; git(w.dir, 'clone', '-q', '--depth', '1', `file://${w.dir}/${name}.git`, dir); return dir; }; const releases = cut('releases'); const tenants = { local: { dir: cut('tenants'), key: keys['tenant-manager'] } };
  for (const more of [{ releases }, { tenants }]) for (const run_ of [() => go(w, '1.7.1', more), () => follow(w.opts('test', { state: w.state('test'), ...more })), () => giveBack(w.opts('test', { tenant: 'acme', state: w.state('test'), ...more }))]) await writesNothing(w, 'test', run_, /shallow/);
});
test('F12 a file that is there and cannot be read is not a file that is not there', async () => {
  const w = start({ id: 'acme' }); await go(w, '1.6.0'); const dir = `${w.dir}/damaged`; git(w.dir, 'clone', '-q', `${w.dir}/releases.git`, dir); const repo = new Repo(dir).fetch(); const blob = git(dir, 'rev-parse', `HEAD:${pathOf('acme')}`);
  assert.equal(repo.read(pathOf('nobody')), null); const at = `${dir}/.git/objects/${blob.slice(0, 2)}/${blob.slice(2)}`; chmodSync(at, 0o644); writeFileSync(at, 'x');
  assert.throws(() => repo.read(pathOf('acme')), /cannot be read/);
});

// --- what an emergency has taken back ----------------------------------------------------------
test('F12 follow brings nobody the release that an emergency has taken back: not those beyond the ten, not one that was closed', async () => {
  const ids = Array.from({ length: 12 }, (_, i) => `t${String(i).padStart(2, '0')}`); const w = start(...ids.map((id) => ({ id, logins: ['1.7', '1.6'] })), { id: 'zeta', logins: ['1.7', '1.6'] }); const on = (v) => ids.filter((id) => buildOf(w, id) === v).length;
  await go(w, '1.6.0'); await run(w); assert.equal(on('1.6.0'), 12); assert.equal(buildOf(w, 'zeta'), '1.6.0'); put(w, { id: 'zeta', logins: ['1.7', '1.6'], lifecycle: 'suspended' });
  await go(w, '1.7.0'); assert.equal(on('1.7.0'), 10); await go(w, '1.6.0', urgent); assert.equal(on('1.6.0'), 12); put(w, { id: 'zeta', logins: ['1.7', '1.6'] });
  const from = w.head('test'); for (let i = 0; i < 2; i += 1) await run(w); assert.equal(w.head('test'), from, `${on('1.7.0')} of twelve on 1.7.0, zeta on ${buildOf(w, 'zeta')}`);
  await go(w, '1.7.1'); await run(w); assert.deepEqual([on('1.7.1'), buildOf(w, 'zeta')], [12, '1.7.1'], 'control: a newer build of that release');
});
// Production has four steps, each its tenant: hq, acme, beta, gamma; and prime, which is premium. These builds work as the owner.
const PROD = ['1.6.1', '1.6.2', '1.7.5', '1.7.6']; const at = (w, id) => file(w, id, 'prod')?.build ?? null;
const prod = (w, v, steps = STEPS, more = {}) => steps.reduce((before_, s) => before_.then(() => step(w, 'prod', v, s, more)), Promise.resolve());
const follows = (w, more = {}) => follow(w.opts('prod', { state: w.state('prod'), ...more }));
const putProd = (w, ...ts) => commit(w.tenants, keys['tenant-manager'], 'tenants', Object.fromEntries(ts.map((t) => [`tenants/${t.id}.yaml`, tenantFile({ env: 'prod', ...t })])));
test('F12 what was taken back stays taken back in every step: the emergency begins at the first one, and a newer build too', async () => {
  const w = world(); for (const v of PROD) w.record(v); const acme = { id: 'acme', ring: 'early' };
  await prod(w, '1.6.2'); putProd(w, { ...acme, lifecycle: 'suspended' }); await prod(w, '1.7.5'); assert.deepEqual([at(w, 'acme'), at(w, 'beta')], ['1.6.2', '1.7.5']);
  await prod(w, '1.6.2', ['internal'], urgent); putProd(w, acme, { id: 'late' }); await follows(w);
  assert.deepEqual([at(w, 'acme'), at(w, 'late')], ['1.6.2', '1.6.2'], 'the emergency has not reached their steps yet, whose last build is 1.7.5');
  await prod(w, '1.6.2', STEPS.slice(1), urgent); await prod(w, '1.7.6', ['internal'], { now: new Date('2026-12-23T11:00:00Z') }); await follows(w);
  assert.deepEqual([at(w, 'hq'), at(w, 'acme'), at(w, 'late')], ['1.7.6', '1.6.2', '1.6.2'], '1.7.5 is older than the newest build, and no better than before');
});
test('F12 a promotion that has reached the first step only does not stop follow at the later ones', async () => {
  const w = world(); for (const v of PROD) w.record(v); const acme = { id: 'acme', ring: 'early' };
  await prod(w, '1.6.1'); putProd(w, { ...acme, lifecycle: 'suspended' }); await prod(w, '1.6.2'); await prod(w, '1.7.5', ['internal']); putProd(w, acme, { id: 'late' });
  await follows(w); assert.deepEqual([at(w, 'hq'), at(w, 'acme'), at(w, 'late'), at(w, 'beta')], ['1.7.5', '1.6.2', '1.6.2', '1.6.2']);
});
test('F12 a premium tenant in its window does not get what was taken back either', async () => {
  for (const state of [true, false]) {
    const w = world(); for (const v of PROD) w.record(v); const go_ = () => follows(w, { openWindows: ['prime'], ...(state ? {} : { state: undefined }) });
    await prod(w, '1.6.2'); await go_(); assert.equal(at(w, 'prime'), '1.6.2'); await prod(w, '1.7.5'); await prod(w, '1.6.2', ['internal'], urgent);
    await go_(); assert.equal(at(w, 'prime'), '1.6.2', `with the state: ${state}`);
  }
});
test('F12 an emergency way back passes over a tenant whose file does not name the login of that release, and says that it stays where it is', async () => {
  const w = start({ id: 'acme' }, { id: 'bare' }); await go(w, '1.6.0'); await go(w, '1.7.0'); put(w, { id: 'bare', logins: ['1.7'] }, { id: 'young', logins: ['1.7'] }); await run(w); assert.equal(buildOf(w, 'young'), '1.7.0', 'a new tenant: its first list has its first release alone');
  const said = []; const r = await go(w, '1.6.0', { ...urgent, log: (l) => said.push(l) });
  assert.deepEqual([buildOf(w, 'acme'), buildOf(w, 'bare'), buildOf(w, 'young'), r.stays], ['1.6.0', '1.7.0', '1.7.0', ['bare', 'young']]);
  for (const id of ['bare', 'young']) assert.match(said.join('\n'), new RegExp(`${id}: STAYS ON 1\\.7\\.0, a person has to act: .*does not name the login of 1\\.6`));
  assert.match(git(w.nonprod, 'log', '-1', '--format=%B', 'origin/main'), /Stays-behind: bare, young/);
  // Alone at its step: nothing is written, and the refusal says why.
  const v = start({ id: 'young', logins: ['1.7'] }); await go(v, '1.7.0'); await writesNothing(v, 'test', () => go(v, '1.6.0', urgent), /nobody at step all can take 1\.6\.0.*young: .*login of 1\.6/);
});
test('F12 an emergency takes a tenant along that arrived with the later release, or was restored to it', async () => {
  for (const [older, later, newer, logins] of [['1.6.0', '1.7.0', '1.7.1', ['1.7', '1.6']], ['1.6.2', '1.7.5', '1.7.6', undefined]]) {
    const w = start({ id: 'acme', logins }, { id: 'rest', logins }); w.record('1.7.6'); for (const v of [older, later, newer]) await go(w, v); put(w, { id: 'rest', logins, lifecycle: 'suspended' });
    await giveBack(w.opts('test', { tenant: 'rest', build: later, approval: { action: 'return', env: 'test', build: later, tenant: 'rest', startedBy: 'sara', approvedBy: 'piero', url: 'https://x.invalid' } }));
    put(w, { id: 'rest', logins }, { id: 'arr', logins, arrivalChart: builds[later].chart }, { id: 'young', logins: logins && ['1.7'] }); await run(w); assert.deepEqual(['rest', 'arr', 'young'].map((id) => buildOf(w, id)), [newer, later, newer]);
    const r = await go(w, older, urgent); assert.deepEqual([['acme', 'rest', 'arr', 'young'].map((id) => buildOf(w, id)), r.stays], [[older, older, older, newer], ['young']]);
  }
});
test('F12 an emergency back to a build that works as the owner is not held up by a tenant that the owner has left', async () => {
  const w = start({ id: 'acme', logins: ['1.7', 'owner'] }); await go(w, '1.6.2'); await go(w, '1.7.0'); put(w, { id: 'young', logins: ['1.7'] }); await run(w); assert.equal(buildOf(w, 'young'), '1.7.0');
  const r = await go(w, '1.6.2', urgent); assert.deepEqual([buildOf(w, 'acme'), buildOf(w, 'young'), r.stays], ['1.6.2', '1.7.0', ['young']]);
});
test('F12 a return with a state from before the promotion is refused: the release before was applied then', async () => {
  const w = start({ id: 'acme' }); await go(w, '1.6.0'); const saved = w.state('test'); await go(w, '1.7.0', { state: saved });
  await writesNothing(w, 'test', () => giveBack(w.opts('test', { tenant: 'acme', state: saved })), /shows 1\.6\.0 applied.*from before 1\.7\.0/);
  for (const applied of [undefined, null, 'false']) await writesNothing(w, 'test', () => giveBack(w.opts('test', { tenant: 'acme', state: w.state('test', { acme: { product: { chart: builds['1.6.0'].chart, applied } } }) })), /does not say whether/);
  await back(w, 'acme', '1.6.0'); assert.equal(buildOf(w, 'acme'), '1.6.0', 'control: refused, and not applied');
});
test('F12 a first release waits while the hub does not say that there is no product', async () => {
  const w = start({ id: 'acme', logins: ['1.6'] }, { id: 'beta', logins: ['1.6'] }); const said = [];
  const state = w.state('test'); state.local[0].product = null; delete state.local[1].product.placeholder;
  await writesNothing(w, 'test', () => go(w, '1.6.0', { state, log: (l) => said.push(l) }), /nobody/); assert.equal(said.filter((l) => /does not show it without a product|the hub shows a product/.test(l)).length, 2);
});
test('F12 a restored tenant whose file names no login at all does not get a build that needs one', async () => {
  const w = start({ id: 'acme', logins: ['1.6'] }); await go(w, '1.6.0'); put(w, { id: 'acme', logins: undefined, lifecycle: 'suspended' });
  await writesNothing(w, 'test', () => giveBack(w.opts('test', { tenant: 'acme', build: '1.6.0', approval: { action: 'return', env: 'test', build: '1.6.0', tenant: 'acme', startedBy: 'sara', approvedBy: 'piero', url: 'https://x.invalid' } })), /does not name the login of 1\.6/);
});
test('F12 a history that cannot be read is not taken for a first release', async () => {
  const w = start({ id: 'acme', logins: undefined }); commit(w.nonprod, keys.writer, 'odd', { [pathOf('acme')]: 'what: "is this"\n' }); commit(w.nonprod, keys.writer, 'gone', { [pathOf('acme')]: null });
  await writesNothing(w, 'test', () => go(w, '1.6.2', { state: undefined }), /nobody.*history of its release file cannot be read/);
});
const before_ = () => { const old = productSchema(); for (const f of ['logins', 'loginsLeave', 'loginsRequest']) delete old.properties[f]; return withSchema(old); };
test('F12 an emergency is not held up by a tenant whose file the older chart refuses', async () => {
  build('1.6.3', { extra: before_() }); const w = start({ id: 'acme', logins: undefined }, { id: 'ahead', logins: undefined }); w.record('1.6.3'); await go(w, '1.6.3'); await go(w, '1.7.5');
  // `ahead` had 1.6.3 and has got the list for 1.8 since: the pipeline asks for it although 1.6.3 would refuse the file, or no tenant would ever begin.
  let list; await logins(w.opts('test', { state: w.state('test'), build: '1.8.0', tenant: 'ahead', ask: async (_, __, l) => { list = l; return { status: 202 }; } })); assert.deepEqual(list, ['1.8', 'owner']);
  put(w, { id: 'ahead', logins: list }, { id: 'young', logins: ['1.7', 'owner'] }); await run(w); assert.equal(buildOf(w, 'young'), '1.7.5'); const said = [];
  const r = await go(w, '1.6.3', { ...urgent, log: (l) => said.push(l) }); assert.deepEqual([['acme', 'ahead', 'young'].map((id) => buildOf(w, id)), r.stays], [['1.6.3', '1.7.5', '1.7.5'], ['ahead', 'young']]);
  assert.match(said.join('\n'), /ahead: STAYS ON 1\.7\.5, a person has to act: the chart of 1\.6\.3 refuses its file .*logins/);
});
test('F12 nor by one on another build of the same release', async () => {
  build('1.7.4', { extra: before_() }); const w = start({ id: 'acme', logins: undefined }, { id: 'ahead', logins: undefined }); w.record('1.7.4'); await go(w, '1.7.4'); await go(w, '1.7.5'); put(w, { id: 'ahead', logins: ['1.8', 'owner'] });
  const r = await go(w, '1.7.4', urgent); assert.deepEqual([buildOf(w, 'acme'), buildOf(w, 'ahead'), r.stays], ['1.7.4', '1.7.5', ['ahead']]);
  await go(w, '1.7.5'); await writesNothing(w, 'test', () => go(w, '1.7.4', { ...urgent, again: 'ahead' }), /not in place/);
});
test('F12 what is wrong with the build itself still stops an emergency for everybody', async () => {
  const job = 'apiVersion: batch/v1\nkind: CronJob\nmetadata: {name: n}\nspec: {jobTemplate: {spec: {activeDeadlineSeconds: 60}}}\n';
  build('1.6.5', { extra: { 'later.yaml': `{{- if .Values.logins }}\n${job}{{- end }}\n` } }); // leaves a CronJob on, in the file of one tenant alone
  const w = start({ id: 'acme', logins: undefined }, { id: 'ahead', logins: ['1.8', 'owner'] }); w.record('1.6.5'); await go(w, '1.6.2'); await go(w, '1.7.5');
  await writesNothing(w, 'test', () => go(w, '1.6.5', urgent), /CronJob/);
  w.record('1.6.0', { chart: `sha256:${'0'.repeat(64)}` }); await writesNothing(w, 'test', () => go(w, '1.6.0', urgent), /./); w.record('1.6.0', { commit: 'd'.repeat(40) }); await writesNothing(w, 'test', () => go(w, '1.6.0', urgent), /commit/);
});
test('F12 an older build than the newest one is no ordinary promotion, although nobody at the first step has the newer; follow names what it withholds', async () => {
  const w = world(); for (const v of PROD) w.record(v); const hq = { id: 'hq', ring: 'internal' }; await prod(w, '1.6.1'); putProd(w, { ...hq, lifecycle: 'suspended' }); await prod(w, '1.7.5'); putProd(w, hq, { id: 'late' });
  await assert.rejects(prod(w, '1.6.2', ['internal']), /1\.6\.2 is older than 1\.7\.5.*emergency/s); assert.equal(at(w, 'hq'), '1.6.1');
  const said = []; const log = (l) => said.push(l); await follows(w, { log }); assert.deepEqual([at(w, 'hq'), at(w, 'late')], ['1.7.5', '1.7.5']); assert.equal(said.filter((l) => /withheld/.test(l)).length, 0, 'nothing is withheld');
  await prod(w, '1.7.6', ['internal']); assert.equal(at(w, 'hq'), '1.7.6', 'control: a newer build');
  // The emergency takes both back; whoever is behind them is told why nothing comes.
  await prod(w, '1.6.2', ['internal'], urgent); putProd(w, { id: 'later' }); await follows(w, { log }); assert.equal(at(w, 'later'), '1.6.1'); const held = said.filter((l) => /withheld/.test(l)).join('\n');
  for (const v of ['1.7.5', '1.7.6']) assert.match(held, new RegExp(`${v.replaceAll('.', '\\.')} is withheld: .*1\\.6\\.2.*internal`));
});
test('F12 follow names a build that was refused, and one that a premium tenant does not get yet', async () => {
  const w = world(); for (const v of PROD) w.record(v); await prod(w, '1.6.1'); await prod(w, '1.6.2', STEPS, urgent); const said = async (more) => { const l = []; await follows(w, { log: (x) => l.push(x), ...more }); return l.join('\n'); };
  putProd(w, { id: 'late' }); assert.match(await said({ openWindows: ['prime'] }), /1\.6\.2 is withheld from premium tenants: .*approval/); assert.equal(at(w, 'prime'), '1.6.1');
  await approve(w.opts('prod', { build: '1.6.2', decision: 'approved', approval: { action: 'approve', env: 'prod', build: '1.6.2', startedBy: 'sara', approvedBy: 'piero', url: 'https://x.invalid' } }));
  assert.doesNotMatch(await said({}), /withheld/, 'control: approved, and no premium window is open'); await prod(w, '1.7.5', ['internal'], urgent);
  await approve(w.opts('prod', { build: '1.7.5', decision: 'refused', approval: { action: 'approve', env: 'prod', build: '1.7.5', startedBy: 'sara', approvedBy: 'piero', url: 'https://x.invalid' } })); assert.match(await said({}), /1\.7\.5 is withheld: it was refused/);
});
test('F12 follow names a build whose approval is overdue', async () => {
  const w = world(); for (const v of PROD) w.record(v); await prod(w, '1.6.1'); await prod(w, '1.6.2', STEPS, urgent); const said = async (more) => { const l = []; await follows(w, { log: (x) => l.push(x), ...more }); return l.join('\n'); };
  putProd(w, { id: 'later' }); assert.match(await said({ now: new Date(Date.now() + 30 * 86400e3) }), /1\.6\.2 is withheld: .*overdue/); assert.equal(at(w, 'later'), '1.6.1');
});
