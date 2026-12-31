// A key that Argo CD has in its folder and never read (reference/gitops/bootstrap/keyring.sh). Part of `task infra:check`.
// A false kubectl plays the repo-server: two files hold what is in the folder and in the keyring.
import { after, test } from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { chmodSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';

const ROOT = fileURLToPath(new URL('../..', import.meta.url));
const tmp = mkdtempSync(join(tmpdir(), 'keyring-'));
after(() => rmSync(tmp, { recursive: true, force: true }));
const A = 'A'.repeat(24) + '1111222233334444', B = 'B'.repeat(24) + '5555666677778888';
const at = (name) => join(tmp, name);
writeFileSync(at('kubectl'), `#!/bin/sh
case "$*" in
  *exec*) [ ! -e "${at('down')}" ] || exit 1; case "$*" in *list-keys*) cat "${at('ring')}" ;; *) cat "${at('source')}" ;; esac ;;
  *"rollout restart"*) echo restart >> "${at('calls')}"; cp "${at('after')}" "${at('ring')}" ;;
esac
`);
chmodSync(at('kubectl'), 0o755);
function has({ source, ring, afterRestart = ring, down = false }, ...keys) {
  for (const [f, v] of Object.entries({ source: source.map((k) => k.slice(-16)), ring, after: afterRestart, calls: [] })) writeFileSync(at(f), v.map((l) => `${l}\n`).join(''));
  rmSync(at('down'), { force: true }); if (down) writeFileSync(at('down'), '');
  const r = spawnSync('bash', ['-c', `set -euo pipefail; kc() { kubectl "$@"; }; . reference/gitops/bootstrap/keyring.sh; argocd_has_keys 3 ${keys.join(' ')}`],
    { cwd: ROOT, encoding: 'utf8', env: { ...process.env, PATH: `${tmp}:${process.env.PATH}`, KEYRING_GRACE: '1', KEYRING_PAUSE: '0.2' } });
  return { status: r.status, restarts: readFileSync(at('calls'), 'utf8').split('\n').filter(Boolean).length };
}

test('keys in the keyring: no restart', () => {
  assert.deepEqual(has({ source: [A, B], ring: [A, B] }, A, B), { status: 0, restarts: 0 });
});
test('a key in the folder that was never read: one restart, and it is there', () => {
  assert.deepEqual(has({ source: [A, B], ring: [A], afterRestart: [A, B] }, A, B), { status: 0, restarts: 1 });
});
test('a restart that does not help is not repeated, and the wait fails', () => {
  assert.deepEqual(has({ source: [A, B], ring: [A] }, A, B), { status: 1, restarts: 1 });
});
test('a key that never came to the folder: no restart, and the wait fails', () => {
  assert.deepEqual(has({ source: [A], ring: [A] }, A, B), { status: 1, restarts: 0 });
});
test('a repo-server that does not answer has no key', () => {
  assert.deepEqual(has({ source: [A], ring: [A], down: true }, A), { status: 1, restarts: 0 });
});
