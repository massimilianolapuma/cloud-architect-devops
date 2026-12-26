// Helpers of the offline tests: throwaway GnuPG keys and Git repositories. All names invented.
import { execFileSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

export const PRODUCT = fileURLToPath(new URL('../product', import.meta.url));
// Short, because the socket of gpg-agent has to fit in a path of about 100 characters.
export const root = mkdtempSync(join(tmpdir(), 'pl-'));
export const gnupg = join(root, 'g');
mkdirSync(gnupg, { mode: 0o700 });

export function cleanup() {
  try { execFileSync('gpgconf', ['--homedir', gnupg, '--kill', 'all'], { stdio: 'ignore' }); } catch { /* no agent */ }
  rmSync(root, { recursive: true, force: true });
}

const gpg = (...a) => execFileSync('gpg', ['--homedir', gnupg, '--batch', '--quiet', ...a], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'] });
export function key(name) {
  gpg('--pinentry-mode', 'loopback', '--passphrase', '', '--quick-generate-key', `${name} <${name}@example.invalid>`, 'ed25519', 'sign', 'never');
  const id = gpg('--with-colons', '--list-keys', name).split('\n').find((l) => l.startsWith('fpr:')).split(':')[9];
  const file = join(root, `${name}.asc`);
  writeFileSync(file, gpg('--armor', '--export', id));
  return { id, file };
}

export const gitEnv = { ...process.env, GNUPGHOME: gnupg, GIT_CONFIG_GLOBAL: '/dev/null', GIT_CONFIG_NOSYSTEM: '1', GIT_AUTHOR_NAME: 'ada', GIT_AUTHOR_EMAIL: 'ada@example.invalid', GIT_COMMITTER_NAME: 'ada', GIT_COMMITTER_EMAIL: 'ada@example.invalid' };
export const git = (dir, ...args) => execFileSync('git', args, { cwd: dir, encoding: 'utf8', env: gitEnv, stdio: ['ignore', 'pipe', 'pipe'] }).trim();

let n = 0;
// A remote with `main`, and a clone of it.
export function repo() {
  const remote = join(root, `r${++n}.git`);
  const dir = join(root, `r${n}`);
  git(root, 'init', '-q', '--bare', '-b', 'main', remote);
  git(root, 'clone', '-q', remote, dir);
  const r = {
    dir, remote,
    git: (...a) => git(dir, ...a),
    commit(title, files = { 'log.txt': `${title}\n` }, body = '') {
      for (const [p, text] of Object.entries(files)) { mkdirSync(dirname(join(dir, p)), { recursive: true }); writeFileSync(join(dir, p), text); }
      git(dir, 'add', '-A');
      git(dir, 'commit', '-q', '--allow-empty', '-m', title, ...(body ? ['-m', body] : []));
      return git(dir, 'rev-parse', 'HEAD');
    },
    push: (...refs) => git(dir, 'push', '-q', 'origin', ...refs),
    tag(name, at, k) { git(dir, '-c', `user.signingkey=${k.id}`, 'tag', '-s', '-m', name, name, at); git(dir, 'push', '-q', 'origin', `refs/tags/${name}`); },
    remoteRefs: () => git(dir, 'ls-remote', 'origin'),
  };
  r.commit('chore: start'); git(dir, 'branch', '-M', 'main'); r.push('main');
  return r;
}
