// The Git server of the bootstrap without its web server: the real entrypoint makes the repositories
// and sets the rule of each, and Git applies it. Who may push where is lighttpd.conf's (B8 and B16 on
// the cluster); the rule of the release repositories has its own tests, next to it.
import { after, before, test } from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { chmodSync, cpSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = fileURLToPath(new URL('.', import.meta.url));
const root = mkdtempSync(join(tmpdir(), 'git-server-'));
after(() => rmSync(root, { recursive: true, force: true }));
const repos = join(root, 'srv');
const env = { ...process.env, GIT_CONFIG_GLOBAL: '/dev/null', GIT_CONFIG_NOSYSTEM: '1' };
const run = (cmd, args, cwd = root, more = {}) => execFileSync(cmd, args, { cwd, env: { ...env, ...more }, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] });

function start() {
  run('sh', [join(here, 'entrypoint.sh')], root, { GIT_ROOT: repos, GIT_HOOKS: join(root, 'hooks'), PATH: `${join(root, 'bin')}:${process.env.PATH}` });
}
before(() => {
  mkdirSync(repos); mkdirSync(join(root, 'bin'));
  writeFileSync(join(root, 'bin/lighttpd'), '#!/bin/sh\nexit 0\n'); chmodSync(join(root, 'bin/lighttpd'), 0o755);
  // The hooks where the Dockerfile puts them, taken from the files that up.sh hands to the build.
  for (const [name, from] of [['tenants', join(here, 'tenants-pre-receive')], ['releases', join(here, '../../../gitops-promotion/git-server/releases-pre-receive')]]) {
    mkdirSync(join(root, 'hooks', name), { recursive: true });
    cpSync(from, join(root, 'hooks', name, 'pre-receive')); chmodSync(join(root, 'hooks', name, 'pre-receive'), 0o755);
  }
  start();
});

let n = 0;
function push(repo, path, ref = 'refs/heads/main') {
  const dir = join(root, `c${(n += 1)}`);
  const git = (...a) => run('git', ['-c', 'user.name=t', '-c', 'user.email=t@example.invalid', ...a], dir);
  mkdirSync(join(dir, dirname(path)), { recursive: true });
  writeFileSync(join(dir, path), 'x: 1\n');
  git('init', '-q', '-b', 'main'); git('add', '-A'); git('commit', '-qm', 'x');
  return git('push', join(repos, `${repo}.git`), `+HEAD:${ref}`);
}

for (const [repo, path] of [['platform', 'charts/tenant/Chart.yaml'], ['tenants', 'tenants/acme.yaml'],
  ['releases', 'test/releases/local/acme.yaml'], ['releases', 'dev/waves.yaml'], ['releases-prod', 'prod/releases/local/acme.yaml']])
  test(`${repo} takes ${path}`, () => { push(repo, path); });

for (const [repo, path] of [
  ['tenants', '.argocd-source.yaml'], ['tenants', 'test/releases/local/acme.yaml'],
  ['releases', '.argocd-source.yaml'], ['releases', 'test/releases/local/.argocd-source.yaml'], ['releases', 'tenants/acme.yaml'],
  ['releases-prod', '.argocd-source.yaml'], ['releases-prod', 'prod/notes.md']])
  test(`${repo} refuses ${path}`, () => assert.throws(() => push(repo, path), /refused/));

test('production is apart: neither release repository takes a file of the other', () => {
  assert.throws(() => push('releases', 'prod/releases/local/acme.yaml'), /refused/);
  assert.throws(() => push('releases-prod', 'test/releases/local/acme.yaml'), /refused/);
});
test('no repository of files takes a tag or another branch', () => {
  for (const [repo, path] of [['tenants', 'tenants/acme.yaml'], ['releases', 'test/waves.yaml'], ['releases-prod', 'prod/waves.yaml']])
    for (const ref of ['refs/tags/main', 'refs/heads/other', 'refs/heads/refs/heads/main']) assert.throws(() => push(repo, path, ref), /refused/, `${repo} ${ref}`);
});
test('a restart keeps the repositories and sets the rule again', () => {
  run('git', ['-C', join(repos, 'releases.git'), 'config', '--unset', 'core.hooksPath']);
  start();
  assert.throws(() => push('releases', 'notes.md'), /refused/);
});
test('every repository of files has one writer of its own in lighttpd.conf', () => {
  const conf = readFileSync(join(here, 'lighttpd.conf'), 'utf8');
  for (const [repo, user] of [['tenants', 'tenant-manager'], ['platform', 'platform'], ['releases', 'release-writer'], ['releases-prod', 'release-writer-prod']]) {
    const block = conf.split('$HTTP["url"] =~ "^/git/').find((b) => b.startsWith(`${repo}\\.git/`));
    assert.ok(block, `no rule for ${repo}`);
    assert.equal(block.split(`"require" => "user=${user}"`).length - 1, 2, `${repo}: both ways to push need ${user}`);
  }
});
