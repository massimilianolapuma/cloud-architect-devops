// L5 of `task db-releases:check`: what the release writer decides for one tenant and for a wave.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { afterGroup, advance, cleanUp, groups, putBack, wayBack, parseFile, renderFile } from './writer.mjs';

const builds = JSON.parse(readFileSync(new URL('../builds.json', import.meta.url)));
const f = (build, result = 0, more = {}) => { const { healthy = result === 0, ...x } = more; return { file: { build, attempt: 1, previous: builds[build].previous, logins: [builds[build].release, builds[build].previous].filter(Boolean), ...x }, result, healthy }; };
const tenant = (runs, more = {}) => ({ id: 'acme', lifecycle: 'active', moving: false, synthetic: false, runs, ...more });
const ctx = (withdrawn = []) => ({ builds, withdrawn });

test('L5 control: an active, healthy tenant goes one release forward; the logins of both pairs are kept', () => {
  const r = advance(tenant([f('1.5.1'), f('1.6.1')]), '1.7.0', ctx());
  assert.deepEqual(r.file, { build: '1.7.0', attempt: 1, previous: '1.6', logins: ['1.7', '1.6', '1.5'] });
});
test('L5 a tenant that is not active is skipped; so is one with an open change of tier', () => {
  for (const more of [{ lifecycle: 'suspended' }, { lifecycle: 'purge' }, { moving: true }, { productWaits: true }]) {
    const r = advance(tenant([f('1.6.1')], more), '1.7.0', ctx()); assert.equal(r.file, undefined); assert.ok(r.skip);
    assert.equal(cleanUp(tenant([f('1.6.1', 0, { logins: ['1.6', '1.5', '1.4'] })], more)).file, undefined);
  }
});
test('L5 a tenant behind takes one release at a time, and only when the step before is healthy', () => {
  assert.equal(advance(tenant([f('1.6.1')]), '1.8.1', ctx()).file.build, '1.7.1');
  for (const last of [f('1.7.0', null), f('1.7.0', 0, { healthy: false }), f('1.7.0', 10)]) assert.ok(advance(tenant([f('1.6.1'), last]), '1.8.1', ctx()).wait);
});
test('L5 at resume a tenant on a withdrawn build goes first to the release before', () => {
  const t = tenant([f('1.5.1'), f('1.6.1'), f('1.7.1')]);
  const a = advance(t, '1.8.7', ctx(['1.7'])); assert.equal(a.file.build, '1.6.2'); assert.equal(a.back, true);
  t.runs.push({ file: a.file, result: 0, healthy: true, back: true });
  assert.equal(advance(t, '1.8.7', ctx(['1.7'])).file.build, '1.8.7');
  assert.equal(advance(tenant([f('1.6.1'), f('1.7.1')]), '1.8.1', ctx()).file.build, '1.8.1', 'control: not withdrawn');
});
test('L5 going back to a withdrawn release\'s previous takes a build that ran here, or the newest that the lists allow', () => {
  assert.equal(advance(tenant([f('1.6.1'), f('1.7.0')]), '1.8.7', ctx(['1.7'])).file.build, '1.6.1', '1.6.2 has a migration that 1.7.0 lacks');
});
test('L5 a second way back is not committed before the first has run', () => {
  const t = tenant([f('1.6.1'), f('1.7.1')]); const b = wayBack(t, '1.6.1', ctx()); assert.equal(b.file.attempt, 2);
  t.runs.push({ file: b.file, result: null, healthy: false, back: true });
  assert.throws(() => wayBack(t, '1.6.2', ctx()), /has not run/);
});
test('L5 a refused tenant gets back the last file that ended with 0, with the next attempt', () => {
  const r = putBack(tenant([f('1.6.1'), f('1.7.0', 10), f('1.7.1', 11)]));
  assert.deepEqual([r.file.build, r.file.attempt], ['1.6.1', 2]);
  assert.ok(['1.7', '1.6', '1.5'].every((l) => r.file.logins.includes(l)), 'takes no login out');
  assert.equal(putBack(tenant([f('1.6.1'), f('1.7.0', 10)])), null, 'control: a failure is left to a person');
});
test('L5 logins go out only after a move forward that ended with 0 and is healthy', () => {
  const l = { logins: ['1.7', '1.6', '1.5'] };
  assert.deepEqual(cleanUp(tenant([f('1.6.1'), f('1.7.0', 0, l)])).file.logins, ['1.7', '1.6']);
  assert.equal(cleanUp(tenant([f('1.6.1'), f('1.7.0', 0, l)])).file.attempt, 1, 'the same Job: no second migration');
  for (const last of [f('1.7.0', 0, { ...l, healthy: false }), f('1.7.0', 10, l), f('1.7.0', null, l), { ...f('1.6.1', 0, l), back: true }]) assert.equal(cleanUp(tenant([f('1.6.1'), last])).file, undefined);
});
test('L5 a fifth login is refused', () => {
  const four = f('1.7.0', 0, { logins: ['1.7', '1.6', '1.5', '1.4'] });
  assert.throws(() => advance(tenant([four]), '1.8.1', ctx()), /fifth login/);
  assert.equal(advance(tenant([f('1.7.0', 0, { logins: ['1.7', '1.6', '1.5'] })]), '1.8.1', ctx()).file.logins.length, 4, 'control');
});
test('L5 a wave is split into commits of ten at most', () => assert.deepEqual(groups([...Array(23).keys()]).map((g) => g.length), [10, 10, 3]));
test('L5 a wave stops at a failure, a refused synthetic tenant, or two refused in a group', () => {
  const ok = { result: 0 }, no = { result: 11 };
  assert.equal(afterGroup([ok, ok]).go, true); assert.deepEqual(afterGroup([ok, no]), { go: true, refused: 1 });
  assert.equal(afterGroup([ok, { result: 10 }]).go, false); assert.equal(afterGroup([ok, { result: 137 }]).go, false);
  assert.equal(afterGroup([ok, { result: 11, synthetic: true }]).go, false); assert.equal(afterGroup([no, no]).go, false);
  assert.equal(afterGroup([ok, { result: null }]).wait, true);
});
test('L5 the file: previous and logins are written and read back; both may be missing; more than four is refused', () => {
  const base = { env: 'prod', id: 'acme', generation: 1, release: { number: '1.7', build: '1.7.0', commit: 'c'.repeat(40), chart: `sha256:${'a'.repeat(64)}`, attempt: 1, config: { commit: 'c'.repeat(40), values: {} } } };
  const path = 'prod/releases/local/acme.yaml'; const more = { previous: '1.6', logins: ['1.7', '1.6'] };
  const back = parseFile(path, renderFile({ ...base, release: { ...base.release, ...more } })); assert.deepEqual([back.release.previous, back.release.logins], ['1.6', ['1.7', '1.6']]);
  assert.equal(parseFile(path, renderFile(base)).release.logins, undefined);
  assert.throws(() => parseFile(path, renderFile({ ...base, release: { ...base.release, previous: '1.6', logins: ['1', '2', '3', '4', '5'] } })), /logins/);
});
test('L7 the file: an id with two hyphens in a row or over 30 characters, and a login that is not a release number, are refused', () => {
  const file = (id, more = {}) => ({ env: 'prod', id, generation: 1, release: { number: '1.7', build: '1.7.0', commit: 'c'.repeat(40), chart: `sha256:${'a'.repeat(64)}`, attempt: 1, config: { commit: 'c'.repeat(40), values: {} }, previous: '1.6', logins: ['1.7', '1.6'], ...more } });
  const good = renderFile(file('acme-1-6')); assert.ok(parseFile('prod/releases/local/acme-1-6.yaml', good));
  for (const id of ['acme--r-1-6', 'a'.repeat(31)]) { assert.throws(() => renderFile(file(id)), /id/); assert.throws(() => parseFile(`prod/releases/local/${id}.yaml`, good.replaceAll('acme-1-6', id)), /id/); }
  for (const bad of ['1.6\n', '01.6', '1.6-db', '12345.1', '1.6.1']) { assert.throws(() => renderFile(file('acme', { logins: ['1.7', bad] })), /logins/, bad); assert.throws(() => renderFile(file('acme', { previous: bad })), /previous/, bad); }
});
