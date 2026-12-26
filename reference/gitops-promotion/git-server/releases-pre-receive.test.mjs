// The server-side rule of the release repositories (assertion G11 shows it on the cluster).
import { after, test } from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { copyFileSync, chmodSync, mkdirSync, mkdtempSync, rmSync, symlinkSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = mkdtempSync(join(tmpdir(), 'gp-hook-'));
after(() => rmSync(root, { recursive: true, force: true }));
const env = { ...process.env, GIT_CONFIG_GLOBAL: '/dev/null', GIT_CONFIG_NOSYSTEM: '1' };
const git = (dir, ...a) => execFileSync('git', ['-c', 'user.name=t', '-c', 'user.email=t@example.invalid', ...a], { cwd: dir, env, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] });
let n = 0;
function push(change, { ref = 'main', envs = 'prod' } = {}) {
  const dir = join(root, String(n += 1)); mkdirSync(dir);
  git(dir, 'init', '-q', '--bare', '-b', 'main', 'r.git');
  git(join(dir, 'r.git'), 'config', 'cad.environments', envs);
  const hook = join(dir, 'r.git/hooks/pre-receive');
  mkdirSync(dirname(hook), { recursive: true });
  copyFileSync(fileURLToPath(new URL('./releases-pre-receive', import.meta.url)), hook); chmodSync(hook, 0o755);
  const c = join(dir, 'c'); git(dir, 'init', '-q', '-b', 'main', c);
  const put = (p, t) => { mkdirSync(dirname(join(c, p)), { recursive: true }); writeFileSync(join(c, p), t); };
  put('prod/waves.yaml', 'x'); put('prod/releases/local/acme.yaml', 'x'); change?.(put, c);
  git(c, 'add', '-A'); git(c, 'commit', '-qm', 'x');
  return git(c, 'push', join(dir, 'r.git'), `HEAD:${ref.startsWith('refs/') ? ref : `refs/heads/${ref}`}`);
}
test('control: release files and waves.yaml are accepted', () => { push(); });
for (const path of ['prod/releases/local/acme--r-1-6.yaml', '.argocd-source.yaml', '.argocd-source-tenant-acme.yaml', 'prod/.argocd-source.yaml', 'prod/releases/local/.argocd-source.yaml', 'prod/releases/local/Chart.yaml', 'prod/releases/acme.yaml', 'test/waves.yaml', 'README.md', '.gitattributes'])
  test(`refuses ${path}`, () => assert.throws(() => push((put) => put(path, 'x')), /refused/));
test('refuses a symbolic link and an executable file with a good name', () => {
  assert.throws(() => push((_, c) => symlinkSync('acme.yaml', join(c, 'prod/releases/local/beta.yaml'))), /refused/);
  assert.throws(() => push((_, c) => chmodSync(join(c, 'prod/waves.yaml'), 0o755)), /refused/);
});
test('refuses another branch and a tag', () => {
  assert.throws(() => push(undefined, { ref: 'other' }), /refused/);
  assert.throws(() => push(undefined, { ref: 'refs/tags/main' }), /refused/);
});
