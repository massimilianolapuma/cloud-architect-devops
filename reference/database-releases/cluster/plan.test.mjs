// L5 of `task db-releases:check`: the way of the proof on the platform (check.sh, L8 and L9), with its own builds and the platform's
// release writer on throwaway repositories. The service, Argo CD and the databases are played: this shows what is asked for,
// written and refused at each step, before a cluster spends an hour on it.
import { after, before, test } from 'node:test';
import assert from 'node:assert/strict';
import { join } from 'node:path';
import { IMAGE, cleanup, commit, keys, layout, root, tenantFile, world } from '../../gitops-promotion/writer/testkit.mjs';
import { writeLayout } from '../../gitops-promotion/writer/oci.mjs';
import { parseRelease } from '../../gitops-promotion/writer/format.mjs';
import { logins } from '../../gitops-promotion/writer/logins.mjs';
import { follow, giveBack, promote } from '../../gitops-promotion/writer/release-writer.mjs';
import { makeBuilds } from './builds.mjs';

after(cleanup); const evidence = join(root, 'dr-evidence'); let digests;
before(async () => { digests = await makeBuilds({ out: join(root, 'dr'), evidence, store: (c) => { writeLayout(layout, c); return c.digest; }, imageDigest: IMAGE, localImage: 'localhost/cad/dbrel:0.1.0' }); });

/** One tenant in an environment of its own, as in check.sh. `list` is what the service has written into its file. */
function tenant(id, env) {
  const w = world(); const T = { id, list: undefined, w }; const path = `${env}/releases/local/${id}.yaml`;
  const others = { dev: ['devone', 'snap'], test: ['qa'] }[env];
  commit(w.tenants, keys['tenant-manager'], 'tenants', Object.fromEntries(others.map((x) => [`tenants/${x}.yaml`, null])));
  const put = () => commit(w.tenants, keys['tenant-manager'], `tenant(${id})`, { [`tenants/${id}.yaml`]: tenantFile({ id, env, ...(T.list ? { logins: T.list } : {}) }) }); put();
  const o = (more) => w.opts(env, { evidence, state: w.state(env, T.hub), ...more });
  T.release = () => { const t = w.read(env, path); return t && parseRelease(path, t).release; }; T.on = () => { const r = T.release(); return r && `${r.build}/${r.attempt}`; };
  T.ask = async (build) => {
    const r = await logins(o({ ...(build === 'owner-leaves' ? { ownerLeaves: true } : { build }), tenant: id, ask: async (_, __, list) => { T.list = list; return { status: 202 }; } }));
    if (r.passed.length) return r.passed[0].why; put(); return T.list;
  };
  T.promote = (build, more = {}) => promote(o({ build, step: 'all', approval: w.approval(env, build, 'all'), ...more }));
  T.urgent = (build) => T.promote(build, { approval: undefined, emergency: true, reason: 'one release back' });
  T.refusedOn = (build) => { T.hub = { [id]: { product: { chart: digests[build], applied: false } } }; };
  T.back = () => giveBack(o({ tenant: id })); T.follow = () => follow(o({}));
  return T;
}

test('L5 L8: a new tenant goes 1.5 to 1.7, one release refused and returned; the oldest login leaves with the request for 1.8', async () => {
  const t = tenant('dr', 'test');
  await assert.rejects(t.promote('1.5.1'), /nobody/, 'its login is not there'); assert.deepEqual(await t.ask('1.5.1'), ['1.5']); await t.promote('1.5.1'); assert.equal(t.on(), '1.5.1/1');
  assert.deepEqual(await t.ask('1.6.1'), ['1.6', '1.5']); await t.promote('1.6.1'); assert.match(await t.ask('1.6.2'), /has the login of 1\.6/); await t.promote('1.6.2');
  assert.deepEqual(await t.ask('1.7.0'), ['1.7', '1.6', '1.5']); await t.promote('1.7.0');
  t.refusedOn('1.6.2'); await t.back(); assert.equal(t.on(), '1.6.2/2'); const head = t.w.head('test'); await t.follow(); t.hub = undefined; await t.follow(); assert.equal(t.w.head('test'), head, 'follow leaves the returned tenant alone');
  await t.promote('1.7.1'); assert.deepEqual(await t.ask('1.8.1'), ['1.8', '1.7', '1.6'], '1.5 leaves');
  await t.urgent('1.6.2'); assert.equal(t.on(), '1.6.2/3'); await t.promote('1.7.1'); assert.equal(t.on(), '1.7.1/2');
});
test('L5 L9: a tenant that works as the owner is changed over, line by line; nobody goes back to a build that works as the owner', async () => {
  const t = tenant('dr-old', 'dev'); await t.promote('1.3.1');
  assert.match(await t.ask('1.4.1'), /1\.3\.1 does not accept.*patch build/); await t.promote('1.3.2'); // 0, 1
  assert.deepEqual(await t.ask('1.4.1'), ['1.4', 'owner']); await t.promote('1.4.1'); // 2, 3
  assert.match(await t.ask('owner-leaves'), /one release back, 1\.3\.2 works as the owner/);
  await t.urgent('1.3.2'); assert.equal(t.on(), '1.3.2/2', 'control: one release back while the owner is there'); await t.promote('1.4.1');
  assert.deepEqual(await t.ask('1.5.1'), ['1.5', '1.4', 'owner']); await t.promote('1.5.1'); // 4, 5
  await t.urgent('1.4.1'); await t.promote('1.5.1');
  assert.deepEqual(await t.ask('owner-leaves'), ['1.5', '1.4']); // 6
  await assert.rejects(t.urgent('1.3.2'), /one release at most/); await t.urgent('1.4.1'); await assert.rejects(t.urgent('1.3.2'), /works as the owner of the database, which has left/);
  await t.promote('1.5.1'); assert.deepEqual(await t.ask('1.6.1'), ['1.6', '1.5', '1.4']); // 7
  await t.urgent('1.4.1'); await t.promote('1.5.1'); await t.promote('1.6.1'); assert.equal(t.on(), '1.6.1/1'); // 8
});
