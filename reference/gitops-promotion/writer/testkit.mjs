// Throwaway keys, repositories and charts for the tests of the release writer. All names invented.
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { packageProduct } from '../charts/build.mjs';
import { parseRelease, parseYaml } from './format.mjs';
import { packChart, writeLayout } from './oci.mjs';
import { promote } from './release-writer.mjs';

export const IMAGE = `sha256:${'a'.repeat(64)}`;
export const root = mkdtempSync(join(tmpdir(), 'gp-'));
const gnupg = join(root, 'gpg');
mkdirSync(gnupg, { mode: 0o700 });
process.env.GNUPGHOME = gnupg;

export function cleanup() {
  try { execFileSync('gpgconf', ['--homedir', gnupg, '--kill', 'all'], { stdio: 'ignore' }); } catch { /* no agent */ }
  rmSync(root, { recursive: true, force: true });
}

function key(name) {
  const gpg = (...a) => execFileSync('gpg', ['--batch', '--quiet', ...a], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'] });
  gpg('--pinentry-mode', 'loopback', '--passphrase', '', '--quick-generate-key', `${name} <${name}@example.invalid>`, 'ed25519', 'sign', 'never');
  return gpg('--with-colons', '--list-keys', name).split('\n').find((l) => l.startsWith('fpr:')).split(':')[9];
}
export const keys = Object.fromEntries(
  ['writer', 'writer-prod', 'emergency', 'tenant-manager', 'stranger'].map((n) => [n, key(n)]),
);

export function git(dir, ...args) {
  return execFileSync('git', ['-c', 'gpg.format=openpgp', '-c', 'user.name=t', '-c', 'user.email=t@example.invalid', '-c', 'commit.gpgsign=false', ...args], {
    cwd: dir, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'],
    env: { ...process.env, GIT_CONFIG_GLOBAL: '/dev/null', GIT_CONFIG_NOSYSTEM: '1' },
  }).trim();
}
export function put(dir, files) {
  for (const [path, text] of Object.entries(files)) {
    if (text === null) { rmSync(join(dir, path)); continue; }
    mkdirSync(dirname(join(dir, path)), { recursive: true });
    writeFileSync(join(dir, path), text);
  }
}
// Commits whatever is in the clone and pushes it. signer null: unsigned.
export function commit(dir, signer, message, files = {}) {
  git(dir, 'fetch', '-q', 'origin');
  try { git(dir, 'reset', '-q', '--hard', 'origin/main'); } catch { /* still empty */ }
  put(dir, files);
  git(dir, 'add', '-A');
  git(dir, 'commit', '-q', '--allow-empty', ...(signer ? [`-S${signer}`] : []), '-m', message);
  git(dir, 'push', '-q', 'origin', 'HEAD:main');
  return git(dir, 'rev-parse', 'HEAD');
}

// --- charts, once for the whole test process ---------------------------------------------------
export const layout = join(root, 'charts');
export const COMMIT = 'c'.repeat(40);
export const builds = {};
export function build(version, { as = version, commit: c = COMMIT, ...more } = {}) {
  const tgz = packageProduct({ version, commit: c, imageDigest: IMAGE, out: join(root, 'tgz', as), ...more });
  const chart = packChart(tgz);
  writeLayout(layout, chart);
  builds[as] = { tgz, chart: chart.digest, version, commit: c };
  return builds[as];
}

// The release before, by number: 1.5 for every build of 1.6, null for the first.
const before = (version) => { const [major, minor] = version.split('.').map(Number); return minor ? `${major}.${minor - 1}` : null; };

let n = 0;
export const WAVES = (env) => `env: "${env}"\nsteps:\n`;
export const tenantFile = (t) =>
  Object.entries({ generation: 1, tier: 'standard', class: 'customer', cluster: 'std-1', lifecycle: 'active', ring: 'standard', ...t })
    .map(([k, v]) => `${k}: ${JSON.stringify(v)}\n`).join('');

export const TENANTS = [
  { id: 'snap', env: 'dev', ring: 'snapshot' }, { id: 'devone', env: 'dev' },
  { id: 'qa', env: 'test' }, { id: 'pre', env: 'preprod' },
  { id: 'hq', env: 'prod', ring: 'internal' }, { id: 'acme', env: 'prod', ring: 'early' },
  { id: 'beta', env: 'prod' }, { id: 'gamma', env: 'prod', cluster: 'std-2' },
  { id: 'prime', env: 'prod', tier: 'premium', ring: 'premium', cluster: 'prem-1' },
];

export function world() {
  const dir = join(root, `w${(n += 1)}`);
  mkdirSync(dir);
  const repo = (name) => {
    execFileSync('git', ['init', '-q', '--bare', '-b', 'main', join(dir, `${name}.git`)]);
    const clone = join(dir, name);
    execFileSync('git', ['clone', '-q', join(dir, `${name}.git`), clone], { stdio: 'ignore' });
    return clone;
  };
  const w = { dir, nonprod: repo('releases'), prod: repo('releases-prod'), tenants: repo('tenants'), environments: repo('environments'), product: repo('product'), evidence: join(dir, 'evidence') };
  mkdirSync(w.evidence);
  commit(w.nonprod, keys.writer, 'start', Object.fromEntries(['dev', 'test', 'preprod'].map((e) => [`${e}/waves.yaml`, WAVES(e)])));
  commit(w.prod, keys['writer-prod'], 'start', { 'prod/waves.yaml': WAVES('prod') });
  commit(w.tenants, keys['tenant-manager'], 'tenants', Object.fromEntries(TENANTS.map((t) => [`tenants/${t.id}.yaml`, tenantFile(t)])));
  const config = { 'clusters.yaml': 'clusters:\n  std-1: "standard-1"\n  std-2: "standard-2"\n' };
  for (const e of ['dev', 'test', 'preprod', 'prod']) config[`${e}/values.yaml`] = `message: "hello from ${e}"\n`;
  w.config = commit(w.environments, null, 'config', config);

  w.repoOf = (env) => (env === 'prod' ? w.prod : w.nonprod);
  w.keyOf = (env) => (env === 'prod' ? keys['writer-prod'] : keys.writer);
  w.opts = (env, more = {}) => ({
    env, releases: w.repoOf(env), key: w.keyOf(env), emergencyKey: keys.emergency,
    tenants: { local: { dir: w.tenants, key: keys['tenant-manager'] } },
    environments: w.environments, product: w.product, evidence: w.evidence, charts: layout,
    actor: 'sara', now: new Date('2026-12-23T10:00:00Z'), log: () => {}, ...more,
  });
  // What the pipeline knows of a build: who cut it, who wrote it, where it has passed.
  w.record = (as, more = {}) => {
    const b = builds[as];
    const passed = Object.fromEntries(['dev', 'test', 'preprod'].map((e) => [e, { chart: b.chart, url: `https://ci.example.invalid/${as}/${e}` }]));
    writeFileSync(join(w.evidence, `${b.version}.json`), JSON.stringify({
      build: b.version, previous: before(b.version), commit: b.commit, chart: b.chart, images: { app: IMAGE }, checks: 'passed', cutBy: 'rita', authors: ['ugo', 'ada'], passed, ...more,
    }));
  };
  // The answer of tenant-manager as if all went well: every tenant ready, its product applied at the chart of its file, its
  // logins seen. `more`: by id, what is otherwise.
  w.state = (env, more = {}) => {
    git(w.tenants, 'fetch', '-q', 'origin'); w.head(env);
    const list = git(w.tenants, 'ls-tree', '--name-only', 'origin/main', 'tenants/').split('\n').filter(Boolean).map((path) => parseYaml(git(w.tenants, 'show', `origin/main:${path}`))).filter((t) => t.env === env);
    return { local: list.map((t) => {
      const text = w.read(env, `${env}/releases/local/${t.id}.yaml`); const f = text && parseRelease(`${env}/releases/local/${t.id}.yaml`, text);
      const chart = f?.generation === t.generation ? f.release.chart : `sha256:${'0'.repeat(64)}`;
      const { product, ...rest } = more[t.id] ?? {};
      return { id: t.id, env, generation: t.generation, state: t.lifecycle === 'active' ? 'ready' : t.lifecycle, logins: t.logins ?? null, loginsWait: Boolean(t.loginsLeave), product: { chart, placeholder: f?.generation !== t.generation, applied: t.lifecycle === 'active', ...product }, ...rest };
    }) };
  };
  w.approval = (env, buildVersion, step, more = {}) => ({
    action: 'promote', env, build: buildVersion, step, startedBy: 'sara', approvedBy: 'piero', url: 'https://ci.example.invalid/approval/1', ...more,
  });
  w.read = (env, path) => {
    git(w.repoOf(env), 'fetch', '-q');
    try { return git(w.repoOf(env), 'show', `origin/main:${path}`) + '\n'; } catch { return null; }
  };
  w.head = (env) => { git(w.repoOf(env), 'fetch', '-q'); return git(w.repoOf(env), 'rev-parse', 'origin/main'); };
  w.changed = (env, from) => { const to = w.head(env); return git(w.repoOf(env), 'diff', '--name-only', from, to).split('\n').filter(Boolean).sort(); };
  w.signer = (env) => { w.head(env); return git(w.repoOf(env), 'log', '-1', '--format=%GP', 'origin/main'); };
  return w;
}
export const text = (path) => readFileSync(path, 'utf8');

// --- shared steps of the tests ----------------------------------------------------------------
export const STEPS = ['internal', 'early', 'standard-1', 'standard-2'];
export const step = (w, env, version, s, more = {}) =>
  promote(w.opts(env, { state: w.state(env), build: version, step: s, approval: w.approval(env, version, s), ...more }));
// Refused, and nothing was written: the head of the repository did not move.
export async function writesNothing(w, env, run, pattern) {
  const from = w.head(env);
  await assert.rejects(run(), pattern);
  assert.equal(w.head(env), from, 'a refusal must not write');
}
