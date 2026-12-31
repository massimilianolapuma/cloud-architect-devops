// M6 and M7, on real Git repositories in a throwaway folder.
import { after, test } from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { existsSync, mkdirSync, mkdtempSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';

const tmp = mkdtempSync(join(tmpdir(), 'multirepo-git-'));
after(() => rmSync(tmp, { recursive: true, force: true }));

const env = { ...process.env, GIT_CONFIG_GLOBAL: '/dev/null', GIT_CONFIG_NOSYSTEM: '1' };
for (const who of ['AUTHOR', 'COMMITTER']) {
  env[`GIT_${who}_NAME`] = 't';
  env[`GIT_${who}_EMAIL`] = 't@example.invalid';
}
for (const name of ['GIT_DIR', 'GIT_WORK_TREE', 'GIT_INDEX_FILE']) delete env[name];

function repo(name) {
  const dir = join(tmp, name);
  mkdirSync(dir);
  const git = (...args) => execFileSync('git', args, { cwd: dir, env, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }).trim();
  git('init', '-q', '-b', 'main');
  return {
    dir,
    git,
    commit(title, files) {
      for (const [file, text] of Object.entries(files)) {
        mkdirSync(dirname(join(dir, file)), { recursive: true });
        writeFileSync(join(dir, file), text);
      }
      git('add', '-A');
      git('commit', '-q', '-m', title);
      return git('rev-parse', 'HEAD');
    },
    log: (ref, format, ...paths) => git('log', '--reverse', `--format=${format}`, ref, '--', ...paths).split('\n'),
  };
}

test('M6: git subtree split takes a component out with its commits, under new ids', () => {
  const r = repo('product');
  r.commit('orders: first', { 'components/orders/a': '1' });
  r.commit('notify: first', { 'components/notify/a': '1' });
  r.commit('both: change', { 'components/orders/a': '2', 'components/notify/a': '2' });
  r.commit('orders: second', { 'components/orders/a': '3' });
  r.commit('notify: second', { 'components/notify/b': '1' });
  const before = r.log('main', '%H');

  r.git('subtree', 'split', '--prefix=components/notify', '-b', 'notify-only');

  assert.deepEqual(r.log('notify-only', '%s'), ['notify: first', 'both: change', 'notify: second']);
  assert.equal(r.git('rev-parse', 'notify-only^{tree}'), r.git('rev-parse', 'main:components/notify'));
  const ids = r.log('notify-only', '%H');
  assert.deepEqual(ids.filter((id) => before.includes(id)), [], 'a commit id was kept');
  assert.deepEqual(r.log('main', '%H'), before, 'control: the original repository is unchanged');
});

test('M7: a plain clone leaves the folder of a submodule empty', () => {
  const library = repo('library');
  library.commit('library', { 'lib.txt': 'code' });
  const parent = repo('parent');
  parent.git('-c', 'protocol.file.allow=always', 'submodule', 'add', '-q', library.dir, 'libs/shared');
  parent.commit('add the submodule', { 'own.txt': 'x' });

  const clone = join(tmp, 'clone');
  parent.git('clone', '-q', parent.dir, clone);
  assert.ok(existsSync(join(clone, 'own.txt')), 'control: the parent was cloned');
  assert.deepEqual(readdirSync(join(clone, 'libs/shared')), []);

  // Control: the same clone is filled only by a second, explicit command.
  parent.git('-C', clone, '-c', 'protocol.file.allow=always', 'submodule', 'update', '-q', '--init');
  assert.ok(existsSync(join(clone, 'libs/shared/lib.txt')));
});
