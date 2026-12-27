// Checks F5, F8 and F9 of `task release-files:check`: each refusal with a control that passes.
// Real Git, GnuPG and Helm on throwaway repositories; no network, no cluster.
import { after, before, test } from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { mkdirSync, writeFileSync } from 'node:fs';
import { COMMIT, STEPS, build, builds, cleanup, commit, git, keys, step, tenantFile, world, writesNothing } from './testkit.mjs';
import { parseRelease, parseWaves } from './format.mjs';
import { Repo } from './repo.mjs';
import { adopt, approve, assertLive, follow, seal } from './release-writer.mjs';

after(cleanup);
before(() => { for (const v of ['1.6.1', '1.6.2', '1.7.0', '1.8.0']) build(v); });

const rollout = async (w, version) => { for (const s of STEPS) await step(w, 'prod', version, s); };

// --- F5 ----------------------------------------------------------------------------------------
const HQ = 'prod/releases/local/hq.yaml';
test('F5 follow writes the first file of a tenant that arrives after its wave, and nothing for a wave still closed', async () => {
  const w = world(); w.record('1.6.1');
  await step(w, 'prod', '1.6.1', 'internal');
  commit(w.tenants, keys['tenant-manager'], 'two more', {
    'tenants/late.yaml': tenantFile({ id: 'late', env: 'prod', ring: 'internal' }), 'tenants/later.yaml': tenantFile({ id: 'later', env: 'prod', ring: 'early' }),
  });
  const from = w.head('prod');
  await follow(w.opts('prod'));
  assert.deepEqual(w.changed('prod', from), ['prod/releases/local/late.yaml']);
  assert.match(git(w.prod, 'log', '-1', '--format=%B', 'origin/main'), /Allowed-by-step: internal/);
  const now = w.head('prod');
  await follow(w.opts('prod'));
  assert.equal(w.head('prod'), now, 'nothing to do: no commit');
});
test('F5 follow restores a lost release file as it was, attempt included', async () => {
  const w = world(); w.record('1.6.1');
  await step(w, 'prod', '1.6.1', 'internal');
  await step(w, 'prod', '1.6.1', 'internal', { again: 'hq' });
  const was = w.read('prod', HQ);
  assert.match(was, /attempt: 2/);
  commit(w.prod, keys['writer-prod'], 'lost', { [HQ]: null });
  await follow(w.opts('prod'));
  assert.equal(w.read('prod', HQ), was);
});
test('F5 a file in the history that is signed but not valid is passed over', async () => {
  const w = world(); w.record('1.6.1'); w.record('1.6.2');
  await step(w, 'prod', '1.6.1', 'internal');
  const was = w.read('prod', HQ);
  commit(w.prod, keys['writer-prod'], 'by hand', { [HQ]: `${was}product: {}\n` });
  commit(w.prod, keys['writer-prod'], 'lost', { [HQ]: null });
  await follow(w.opts('prod'));
  assert.equal(w.read('prod', HQ), was);
  for (const s of STEPS.slice(1)) await step(w, 'prod', '1.6.1', s);
  await step(w, 'prod', '1.6.2', 'internal');
});
test('F5 a lost tenant file changes nothing; only a signed offboard removes the release file', async () => {
  const w = world(); w.record('1.6.1');
  await step(w, 'prod', '1.6.1', 'internal');
  const from = w.head('prod');
  commit(w.tenants, keys['tenant-manager'], 'a mistake', { 'tenants/hq.yaml': null });
  await follow(w.opts('prod'));
  assert.equal(w.head('prod'), from);
  commit(w.tenants, keys['tenant-manager'], 'back', { 'tenants/hq.yaml': tenantFile({ id: 'hq', env: 'prod', ring: 'internal' }) });
  await follow(w.opts('prod'));
  assert.equal(w.head('prod'), from);
  commit(w.tenants, null, 'tenant(hq): offboard', { 'tenants/hq.yaml': null });
  await writesNothing(w, 'prod', () => follow(w.opts('prod')), /tenants repository/);
  git(w.tenants, 'push', '-q', '-f', 'origin', 'HEAD~1:main');
  commit(w.tenants, keys['tenant-manager'], 'tenant(hq): offboard', { 'tenants/hq.yaml': null });
  await follow(w.opts('prod'));
  assert.deepEqual(w.changed('prod', from), [HQ]);
  assert.equal(w.read('prod', HQ), null);
});
test('F5 an id that returns gets the build of its wave with the new generation, not the old file', async () => {
  const w = world(); w.record('1.6.1');
  await step(w, 'prod', '1.6.1', 'internal');
  await step(w, 'prod', '1.6.1', 'internal', { again: 'hq' });
  commit(w.tenants, keys['tenant-manager'], 'generation 2', { 'tenants/hq.yaml': tenantFile({ id: 'hq', env: 'prod', ring: 'internal', generation: 2 }) });
  await follow(w.opts('prod'));
  const f = parseRelease(HQ, w.read('prod', HQ));
  assert.deepEqual([f.generation, f.release.build, f.release.attempt], [2, '1.6.1', 1]);
});
test('F5 a premium tenant moves only in an open window, after the last step, one release at a time', async () => {
  const w = world(); for (const v of ['1.6.1', '1.7.0', '1.8.0']) w.record(v);
  const P = 'prod/releases/local/prime.yaml';
  await step(w, 'prod', '1.6.1', 'internal');
  await follow(w.opts('prod', { openWindows: ['prime'] }));
  assert.equal(w.read('prod', P), null, 'a build still in rollout never reaches a premium tenant');
  for (const s of STEPS.slice(1)) await step(w, 'prod', '1.6.1', s);
  await follow(w.opts('prod'));
  assert.match(w.read('prod', P), /build: "1\.6\.1"/);
  await rollout(w, '1.7.0'); await rollout(w, '1.8.0');
  await follow(w.opts('prod'));
  assert.match(w.read('prod', P), /build: "1\.6\.1"/, 'window closed');
  await follow(w.opts('prod', { openWindows: ['prime'] }));
  assert.match(w.read('prod', P), /build: "1\.7\.0"/);
});

test('F5 follow brings a premium tenant no build whose emergency is still pending, overdue or refused', async () => {
  const P = 'prod/releases/local/prime.yaml';
  const open = (w, more) => follow(w.opts('prod', { openWindows: ['prime'], ...more }));
  const w = world(); w.record('1.6.1'); w.record('1.6.2');
  await rollout(w, '1.6.1'); await open(w);
  assert.match(w.read('prod', P), /build: "1\.6\.1"/);
  for (const s of STEPS) await step(w, 'prod', '1.6.2', s, { approval: undefined, emergency: true, reason: 'critical fix' });
  await open(w);
  assert.match(w.read('prod', P), /build: "1\.6\.1"/, 'pending');
  await open(w, { now: new Date('2027-01-10T10:00:00Z') });
  assert.match(w.read('prod', P), /build: "1\.6\.1"/, 'overdue');
  const decide = (decision) => approve(w.opts('prod', { build: '1.6.2', decision, approval: { action: 'approve', env: 'prod', build: '1.6.2', startedBy: 'sara', approvedBy: 'piero', url: 'https://x.invalid' }, actor: 'sara' }));
  // The person who asked for the emergency starts this run too: allowed, only the approver has to be another.
  await decide('approved');
  await open(w);
  assert.match(w.read('prod', P), /build: "1\.6\.2"/, 'control: approved');
});
test('F5 a tenant that arrives gets no refused build, and a lost file is restored as it was, never moved back', async () => {
  const w = world(); w.record('1.6.1'); w.record('1.6.2');
  await rollout(w, '1.6.1');
  await step(w, 'prod', '1.6.2', 'internal');
  await step(w, 'prod', '1.6.2', 'early', { approval: undefined, emergency: true, reason: 'critical fix' });
  await approve(w.opts('prod', { build: '1.6.2', decision: 'refused', approval: { action: 'approve', env: 'prod', build: '1.6.2', startedBy: 'sara', approvedBy: 'piero', url: 'https://x.invalid' } }));
  commit(w.tenants, keys['tenant-manager'], 'one more', { 'tenants/late.yaml': tenantFile({ id: 'late', env: 'prod', ring: 'internal' }) });
  const was = w.read('prod', HQ);
  commit(w.prod, keys['writer-prod'], 'lost', { [HQ]: null });
  await follow(w.opts('prod'));
  assert.match(w.read('prod', 'prod/releases/local/late.yaml'), /build: "1\.6\.1"/);
  assert.equal(w.read('prod', HQ), was);
});
test('F8 a trailer over several lines cannot pass for a trusted commit', async () => {
  const w = world(); w.record('1.6.1');
  await step(w, 'prod', '1.6.1', 'internal');
  const trusted = git(w.prod, 'rev-parse', 'origin/main');
  const evil = commit(w.prod, null, 'content of the thief', { [HQ]: w.read('prod', HQ).replace('attempt: 1', 'attempt: 7') });
  const forged = [evil, 'G', keys.emergency, '', 'seal', 'x'].join('\t');
  commit(w.prod, null, `x\n\nArgocd-gpg-seal: a\n ${forged}\n`);
  commit(w.prod, null, `x\n\nArgocd-gpg-seal: a\n\t${forged}\n`);
  const t = new Repo(w.prod).fetch().trust(keys['writer-prod'], keys.emergency);
  assert.equal(t.trusted, false);
  assert.equal(t.last.sha, trusted);
  await seal(w.opts('prod', two));
  assert.match(w.read('prod', HQ), /attempt: 1/);
});

// --- F8 ----------------------------------------------------------------------------------------
const two = { actor: 'sara', second: 'piero', reason: 'unsigned commit removed' };
const adoption = (w, more) => adopt(w.opts('prod', { approval: { action: 'adopt', env: 'prod', head: w.head('prod'), startedBy: 'sara', approvedBy: 'piero', url: 'https://x.invalid', ...more } }));

test('F8 after a seal the writer accepts only adopt, and then makes its next promotion', async () => {
  const w = world(); w.record('1.6.1');
  await step(w, 'prod', '1.6.1', 'internal');
  const trusted = git(w.prod, 'rev-parse', 'origin/main^{tree}');
  await writesNothing(w, 'prod', () => seal(w.opts('prod', two)), /nothing to seal/);
  commit(w.prod, null, 'unsigned', { [HQ]: w.read('prod', HQ).replace('attempt: 1', 'attempt: 7') });
  await writesNothing(w, 'prod', () => adoption(w), /emergency key/);
  await writesNothing(w, 'prod', () => seal(w.opts('prod', { ...two, second: 'sara' })), /two people/);
  await seal(w.opts('prod', two));
  assert.equal(git(w.prod, 'rev-parse', `${w.head('prod')}^{tree}`), trusted);
  assert.equal(w.signer('prod'), keys.emergency);
  assert.match(git(w.prod, 'log', '-1', '--format=%(trailers:key=Argocd-gpg-seal)', 'origin/main'), /Argocd-gpg-seal: ./);
  await writesNothing(w, 'prod', () => step(w, 'prod', '1.6.1', 'early'), /only adopt/);
  await writesNothing(w, 'prod', () => follow(w.opts('prod')), /only adopt/);
  await writesNothing(w, 'prod', () => adoption(w, { approvedBy: 'sara' }), /started/);
  await writesNothing(w, 'prod', () => adoption(w, { head: COMMIT }), /another run/);
  await adoption(w);
  assert.equal(w.signer('prod'), keys['writer-prod']);
  await step(w, 'prod', '1.6.1', 'early');
});
test('F8 after an offline emergency release the writer accepts only adopt, and then makes its next promotion', async () => {
  const w = world(); w.record('1.6.1'); w.record('1.6.2');
  await step(w, 'prod', '1.6.1', 'internal');
  const fix = { approval: undefined, emergency: true, reason: 'critical fix', offline: true };
  await writesNothing(w, 'prod', () => step(w, 'prod', '1.6.2', 'internal', fix), /two people/);
  await step(w, 'prod', '1.6.2', 'internal', { ...fix, second: 'piero' });
  assert.equal(w.signer('prod'), keys.emergency);
  await writesNothing(w, 'prod', () => step(w, 'prod', '1.6.2', 'early'), /only adopt/);
  await adoption(w);
  assert.equal(parseWaves('prod', w.read('prod', 'prod/waves.yaml')).steps.at(-1).approval.state, 'pending');
  await step(w, 'prod', '1.6.2', 'early');
});
test('F8 adopt refuses an emergency commit whose files do not match their chart', async () => {
  const w = world(); w.record('1.6.1');
  await step(w, 'prod', '1.6.1', 'internal');
  commit(w.prod, keys.emergency, 'by hand', { [HQ]: w.read('prod', HQ).replace(builds['1.6.1'].chart, builds['1.6.2'].chart) });
  await writesNothing(w, 'prod', () => adoption(w), /chart or commit differ/);
});

// --- F9 ----------------------------------------------------------------------------------------
test('F9 writes only for a live, signed tenant file of the same env, id and generation', async () => {
  const w = world(); w.record('1.6.1');
  await step(w, 'prod', '1.6.1', 'internal');
  const f = parseRelease(HQ, w.read('prod', HQ));
  const live = [{ id: 'hq', env: 'prod', generation: 1, lifecycle: 'active' }];
  assertLive(live, f); // control
  for (const wrong of [{ env: 'test' }, { id: 'acme' }, { generation: 2 }]) assert.throws(() => assertLive(live, { ...f, ...wrong }), /live tenant/);
  assert.throws(() => assertLive([{ ...live[0], lifecycle: 'purge' }], f), /purge/);
  commit(w.tenants, null, 'unsigned');
  await writesNothing(w, 'prod', () => step(w, 'prod', '1.6.1', 'early'), /tenants repository/);
});
test('F9 the generation written is that of the tenant file', async () => {
  const w = world(); w.record('1.6.1');
  commit(w.tenants, keys['tenant-manager'], 'g3', { 'tenants/hq.yaml': tenantFile({ id: 'hq', env: 'prod', ring: 'internal', generation: 3 }) });
  await step(w, 'prod', '1.6.1', 'internal');
  assert.equal(parseRelease(HQ, w.read('prod', HQ)).generation, 3);
});

// --- what is kept for the length of a run ------------------------------------------------------
test('F8 what a run remembers of a clone is of the commit that it fetched: not of what the clone has checked out, not of before', async () => {
  const w = world(); w.record('1.6.1'); const repo = new Repo(w.prod); assert.throws(() => repo.read(HQ), /was not fetched/); assert.throws(() => repo.log(), /was not fetched|shallow/);
  repo.fetch(); assert.equal(repo.read(HQ), null); assert.equal(repo.log().length, 1);
  await step(w, 'prod', '1.6.1', 'internal'); // by another clone of this run: the same folder, another Repo
  assert.equal(repo.read(HQ), null, 'one round, one answer'); repo.fetch(); assert.match(repo.read(HQ), /1\.6\.1/); assert.equal(repo.log().length, 2);
  // Left behind by a run that was stopped: neither the commit of the next one nor what it checks takes it from there.
  git(w.prod, 'checkout', '-q', '--detach', 'HEAD~1'); writeFileSync(`${w.prod}/prod/waves.yaml`, 'x'); writeFileSync(`${w.prod}/left.yaml`, 'x'); git(w.prod, 'add', '-A');
  const from = w.head('prod'); await step(w, 'prod', '1.6.1', 'early'); assert.deepEqual(w.changed('prod', from), ['prod/releases/local/acme.yaml', 'prod/waves.yaml']);
});
test('F8 a signature by a key that is not known yet is asked for again; a good one stays', async () => {
  const w = world(); const [sha] = [commit(w.prod, keys.stranger, 'x')]; const signer = () => new Repo(w.prod).fetch().log()[0].signer;
  const ring = process.env.GNUPGHOME; const other = `${w.dir}/ring`; mkdirSync(other, { mode: 0o700 });
  try {
    process.env.GNUPGHOME = other; assert.equal(signer(), null, 'this keyring does not have it');
    execFileSync('gpg', ['--batch', '--quiet', '--import'], { input: execFileSync('gpg', ['--batch', '--export', keys.stranger], { env: { ...process.env, GNUPGHOME: ring } }), stdio: ['pipe', 'ignore', 'ignore'] }); assert.equal(signer(), keys.stranger);
  } finally { process.env.GNUPGHOME = ring; try { execFileSync('gpgconf', ['--homedir', other, '--kill', 'all'], { stdio: 'ignore' }); } catch { /* no agent */ } }
  assert.equal(signer(), keys.stranger); assert.equal(sha, w.head('prod'));
});
