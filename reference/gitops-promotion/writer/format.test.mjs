// Check F1 of `task release-files:check`: the format of the release files.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { checkTree, parseRelease, renderRelease } from './format.mjs';

const COMMIT = 'c'.repeat(40);
const WAVES = 'env: "prod"\nsteps:\n';

// --- F1 ----------------------------------------------------------------------------------------
const good = { env: 'prod', id: 'acme', generation: 1, release: { number: '1.6', build: '1.6.1', commit: COMMIT, chart: `sha256:${'b'.repeat(64)}`, attempt: 1, config: { commit: COMMIT, values: { message: 'x' } } } };
const PATH = 'prod/releases/local/acme.yaml';
const edit = (from, to) => { const t = renderRelease(good); assert.ok(t.includes(from), from); return t.replace(from, to); };

test('F1 control: a complete release file is read back as it was written', () => {
  assert.deepEqual(parseRelease(PATH, renderRelease(good)), good);
});
for (const [what, from, to, why] of [
  ['a missing field', /  commit: .*\n/.exec(renderRelease(good))[0], '', /release\.commit/],
  ['a tag instead of a digest', good.release.chart, '1.6.1', /release\.chart/],
  ['a + in the version', '"1.6.1"', '"1.6.1+7"', /release\.build/],
  ['a number that is not the one of the build', '"1.6"', '"1.7"', /release\.number/],
  ['an unknown key', 'generation: 1\n', 'generation: 1\nproduct: {}\n', /product/],
  ['a key given twice', 'generation: 1\n', 'generation: 1\ngeneration: 2\n', /twice/],
  ['a snapshot outside dev', '"1.6.1"', '"1.6.0-snapshot.3"', /snapshot/],
]) test(`F1 refuses ${what}`, () => assert.throws(() => parseRelease(PATH, edit(from, to)), why));
test('F1 an id has no two hyphens in a row and at most 30 characters, as tenant-manager has it', () => {
  // `--` begins what the platform adds to an id, so an id with it could take another tenant's names.
  const at = (id) => () => parseRelease(PATH.replace('acme.yaml', `${id}.yaml`), edit(/id: .*/.exec(renderRelease(good))[0], `id: "${id}"`));
  assert.doesNotThrow(at('acme-1-6')); assert.doesNotThrow(at('a'.repeat(30)));
  for (const id of ['acme--r-1-6', 'a'.repeat(31), 'acme-', '1acme']) assert.throws(at(id), /id/);
});
test('F1 refuses a path that differs from env or id', () => {
  for (const p of ['test/releases/local/acme.yaml', 'prod/releases/local/beta.yaml', 'prod/acme.yaml', 'prod/releases/local/acme.yml'])
    assert.throws(() => parseRelease(p, renderRelease(good)), /path/, p);
});
test('F1 refuses two files with the same keys in one target, and any other file', () => {
  const t = renderRelease(good);
  checkTree({ [PATH]: t, 'prod/releases/aks/acme.yaml': t, 'prod/waves.yaml': WAVES }); // control: another target
  assert.throws(() => checkTree({ [PATH]: t, 'prod/releases/local/acme-copy.yaml': t }), /same keys|path/);
  assert.throws(() => checkTree({ [PATH]: t, '.argocd-source.yaml': '' }), /not a release file/);
});
