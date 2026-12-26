// The record store without its web server: init.sh makes the repository, and Git applies the hook.
// Each refusal stands beside the right push, so that this is not a store that refuses everything.
import { after, beforeEach, test } from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { chmodSync, mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = fileURLToPath(new URL('.', import.meta.url));
const root = mkdtempSync(join(tmpdir(), 'record-store-'));
after(() => rmSync(root, { recursive: true, force: true }));
const env = { ...process.env, GIT_CONFIG_GLOBAL: '/dev/null', GIT_CONFIG_NOSYSTEM: '1' };
const run = (cmd, args, cwd = root) => execFileSync(cmd, args, { cwd, env, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] });
const init = (repo, hub = 'site-a') => run('sh', [join(here, 'init.sh'), repo, hub]);

let n = 0, repo, dir;
const git = (...a) => run('git', ['-c', 'user.name=t', '-c', 'user.email=t@example.invalid', ...a], dir);
const put = (path, text = 'x\n') => { mkdirSync(join(dir, dirname(path)), { recursive: true }); writeFileSync(join(dir, path), text); git('add', '--', path); };
const commit = () => git('commit', '-qm', 'x');
const push = (ref = 'HEAD:refs/heads/main', ...more) => git('push', '-q', ...more, 'origin', ref);
const refused = (what, why) => assert.throws(what, (e) => { assert.match(String(e.stderr), why); return true; });
beforeEach(() => {
  n += 1; repo = join(root, `store${n}.git`); dir = join(root, `clone${n}`);
  init(repo); run('git', ['clone', '-q', repo, dir]);
  put('acme/2/arrival'); commit(); push();
});

for (const path of ['acme/2/departure', 'acme/2/taken', 'acme/2/refused', 'acme/2/copied-1', 'acme/2/copied-rehearsal-12', 'acme/3/arrival', 'acme-move/2/arrival', 'ids/2/arrival', '_ids/1'])
  test(`takes ${path}`, () => { put(path); commit(); push(); assert.equal(run('git', ['-C', repo, 'show', `main:${path}`]), 'x\n'); });

test('refuses every other name', () => {
  for (const path of ['acme/2/other', 'acme/2/copied', 'acme/2/copied-0', 'acme/2/copied-rehearsal', 'acme/2/copied-rehearsal-0', 'acme/2/copied-1x', 'acme/0/arrival', 'acme/02/arrival', 'acme/arrival', 'acme/2/arrival2', 'acme/3/refused/x', 'Globex/2/arrival', 'acme--move/2/arrival',
    'a/2/arrival', '_ids/0', '_ids/x', '_other', 'readme.md', '.gitattributes', 'acme/2/ta ken', 'acme/2/t\u00e0ken']) {
    put(path); commit(); refused(() => push(), /refused/); git('reset', '-q', '--hard', 'origin/main');
  }
});

test('a second write of a name is refused', () => { put('acme/2/arrival', 'other\n'); commit(); refused(() => push(), /only added/); });
test('so is one from a writer that did not see the first', () => {
  const other = join(root, `other${n}`); run('git', ['clone', '-q', repo, other]);
  put('acme/2/taken', 'one\n'); commit(); push();
  dir = other; put('acme/2/taken', 'two\n'); commit(); assert.throws(() => push());
});
test('a deletion is refused', () => { git('rm', '-q', 'acme/2/arrival'); commit(); refused(() => push(), /only added/); });
test('a rename is refused', () => { mkdirSync(join(dir, 'acme/3')); git('mv', 'acme/2/arrival', 'acme/3/arrival'); commit(); refused(() => push(), /only added/); });
test('the name of the store does not change', () => { put('_store', 'hub: site-b\n'); commit(); refused(() => push(), /only added/); });
test('a record that is added and changed in one push is refused', () => { put('acme/2/taken'); commit(); put('acme/2/taken', 'y\n'); commit(); refused(() => push(), /only added/); });
test('a program or a link is not a record', () => {
  put('acme/2/taken'); chmodSync(join(dir, 'acme/2/taken'), 0o755); git('add', 'acme/2/taken'); commit(); refused(() => push(), /only added/);
});
test('a forced push is refused, by the hook and without its settings too', () => {
  for (const settings of ['true', 'false']) {
    run('git', ['-C', repo, 'config', 'receive.denyNonFastForwards', settings]);
    git('checkout', '-q', '-B', 'again', 'HEAD~1'); put('globex/2/arrival'); commit();
    refused(() => push('+HEAD:refs/heads/main'), /non-fast-forward|forced push/); git('checkout', '-q', 'main');
  }
});
test('the branch is not deleted', () => {
  refused(() => push(':refs/heads/main'), /refused|deletion|denied|deny/i);
  run('git', ['-C', repo, 'config', 'receive.denyDeletes', 'false']); run('git', ['-C', repo, 'config', 'receive.denyDeleteCurrent', 'ignore']);
  refused(() => push(':refs/heads/main'), /never deleted/);
});
test('no other branch and no tag', () => { put('acme/2/taken'); commit(); for (const ref of ['refs/heads/other', 'refs/tags/main']) refused(() => push(`HEAD:${ref}`), /branch main only/); });
test('a merge is refused', () => {
  git('checkout', '-q', '-b', 'side'); put('globex/2/arrival'); commit(); git('checkout', '-q', 'main'); put('acme/2/taken'); commit(); git('merge', '-q', '-m', 'm', 'side');
  refused(() => push(), /merge/);
});
test('taken and refused for one move are never both there, in either order', () => {
  put('acme/2/taken'); commit(); push(); put('acme/2/refused'); commit(); refused(() => push(), /taken and refused/);
  git('reset', '-q', '--hard', 'origin/main'); put('acme/3/refused'); commit(); push(); // another move of the same tenant
  put('acme/3/taken'); commit(); refused(() => push(), /taken and refused/);
});
test('init.sh again keeps the records and puts the hook back', () => {
  rmSync(join(repo, 'hooks/pre-receive')); init(repo);
  git('rm', '-q', 'acme/2/arrival'); commit(); refused(() => push(), /only added/);
  assert.equal(run('git', ['-C', repo, 'show', 'main:acme/2/arrival']), 'x\n');
});
test('init.sh does not take the store of another hub, nor a name that is none', () => {
  assert.throws(() => init(repo, 'site-b'), /not the store of site-b/);
  assert.throws(() => init(join(root, 'new.git'), 'site a'), /not the name of a hub/);
});
