// Throwaway keys, repositories and charts for the tests of the release writer. All names invented.
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { cpSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { packageProduct } from '../charts/build.mjs';
import { parseRelease, parseYaml } from './format.mjs';
import { packChart, writeLayout } from './oci.mjs';
import { promote } from './release-writer.mjs';

export const IMAGE = `sha256:${'a'.repeat(64)}`;
export const root = mkdtempSync(join(tmpdir(), 'gp-'));
const gnupg = join(root, 'gpg');
mkdirSync(gnupg, { mode: 0o700 });
process.env.GNUPGHOME = gnupg;
// The program itself. What macOS has at /usr/bin/git looks for it at every start, and the tests start it thousands of times.
process.env.PATH = `${execFileSync('git', ['--exec-path'], { encoding: 'utf8' }).trim()}:${process.env.PATH}`;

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
  // A fetch is four programs: only if the remote has moved since this clone last heard of it.
  const ref = (path) => { try { return readFileSync(path, 'utf8'); } catch { return null; } };
  const there = ref(`${dir}.git/refs/heads/main`); if (!there || ref(join(dir, '.git/refs/remotes/origin/main')) !== there) git(dir, 'fetch', '-q', 'origin');
  try { git(dir, 'reset', '-q', '--hard', 'origin/main'); } catch { /* still empty */ }
  put(dir, files);
  git(dir, 'add', '-A');
  git(dir, 'commit', '-q', '--allow-empty', ...(signer ? [`-S${signer}`] : []), '-m', message);
  git(dir, 'push', '-q', 'origin', 'HEAD:main');
  return git(dir, 'rev-parse', 'HEAD');
}

// The files of a bare repository's main, in one process: the text, or null where there is none.
function filesAt(dir, paths) {
  if (!paths.length) return [];
  const out = execFileSync('git', ['cat-file', '--batch'], { cwd: dir, input: paths.map((p) => `main:${p}\n`).join(''), stdio: ['pipe', 'pipe', 'pipe'], maxBuffer: 1 << 28 }); let from = 0;
  return paths.map((p) => {
    const end = out.indexOf(10, from); const head = out.toString('utf8', from, end); from = end + 1;
    if (head === `main:${p} missing`) return null;
    const size = Number(/^[0-9a-f]{40} blob (\d+)$/.exec(head)[1]); const text = out.toString('utf8', from, from + size); from += size + 1; return text;
  });
}

// --- charts, once for the whole test process ---------------------------------------------------
export const layout = join(root, 'charts');
export const COMMIT = 'c'.repeat(40);
export const builds = {};
/** The schema of the product chart with every field that a tenant file has: `loginsRequest` too, while the chart does not have it yet. */
export function productSchema() {
  const schema = JSON.parse(readFileSync(fileURLToPath(new URL('../charts/product/values.schema.json', import.meta.url)), 'utf8'));
  schema.properties.loginsRequest ??= { type: 'string', pattern: '^[0-9a-f]{8}$' };
  return schema;
}
export const withSchema = (schema) => ({ '../values.schema.json': JSON.stringify(schema) });
export function build(version, { as = version, commit: c = COMMIT, extra = {}, ...more } = {}) {
  const tgz = packageProduct({ version, commit: c, imageDigest: IMAGE, out: join(root, 'tgz', as), extra: { ...withSchema(productSchema()), ...extra }, ...more });
  const chart = packChart(tgz);
  writeLayout(layout, chart);
  builds[as] = { tgz, chart: chart.digest, version, commit: c };
  return builds[as];
}

// The release before, by number: 1.5 for every build of 1.6, null for the first.
const before = (version) => { const [major, minor] = version.split('.').map(Number); return minor ? `${major}.${minor - 1}` : null; };

let n = 0;
export const WAVES = (env) => `env: "${env}"\nsteps:\n`;
// As tenant-manager writes it: after a list comes `loginsRequest`, another one for each other list. null: a file without it.
const requested = ({ loginsRequest, ...t }) => {
  if (loginsRequest === null || (!t.logins && !t.loginsLeave)) return t;
  const request = loginsRequest ?? createHash('sha256').update(JSON.stringify([t.logins, t.loginsLeave])).digest('hex').slice(0, 8); const last = t.loginsLeave ? 'loginsLeave' : 'logins';
  return Object.fromEntries(Object.entries(t).flatMap(([k, v]) => (k === last ? [[k, v], ['loginsRequest', request]] : [[k, v]])));
};
export const tenantFile = (t) =>
  Object.entries({ generation: 1, tier: 'standard', class: 'customer', cluster: 'std-1', lifecycle: 'active', ring: 'standard', ...requested(t) })
    .map(([k, v]) => `${k}: ${JSON.stringify(v)}\n`).join('');

export const TENANTS = [
  { id: 'snap', env: 'dev', ring: 'snapshot' }, { id: 'devone', env: 'dev' },
  { id: 'qa', env: 'test' }, { id: 'pre', env: 'preprod' },
  { id: 'hq', env: 'prod', ring: 'internal' }, { id: 'acme', env: 'prod', ring: 'early' },
  { id: 'beta', env: 'prod' }, { id: 'gamma', env: 'prod', cluster: 'std-2' },
  { id: 'prime', env: 'prod', tier: 'premium', ring: 'premium', cluster: 'prem-1' },
];

// Five repositories with a clone of each, made once in a process and copied for each world: nothing is shared but the text.
// Each clone names its remote by a relative path, so a copy has its own.
const NAMES = ['releases', 'releases-prod', 'tenants', 'environments', 'product'];
let first;
function prepared() {
  if (first) return first;
  const dir = join(root, 'w0'); mkdirSync(dir);
  for (const name of NAMES) {
    const bare = join(dir, `${name}.git`); const clone = join(dir, name); mkdirSync(clone);
    // No upkeep in the background, neither after a fetch nor after a push.
    git(dir, 'init', '-q', '--bare', '-b', 'main', '--template=', bare); mkdirSync(join(bare, 'hooks'));
    git(clone, 'init', '-q', '-b', 'main', '--template='); git(clone, 'remote', 'add', 'origin', `../${name}.git`);
    for (const at of [bare, clone]) for (const [k, v] of [['gc.auto', '0'], ['maintenance.auto', 'false'], ['receive.autogc', 'false']]) git(at, 'config', k, v);
  }
  const at = (name) => join(dir, name);
  commit(at('releases'), keys.writer, 'start', Object.fromEntries(['dev', 'test', 'preprod'].map((e) => [`${e}/waves.yaml`, WAVES(e)])));
  commit(at('releases-prod'), keys['writer-prod'], 'start', { 'prod/waves.yaml': WAVES('prod') });
  commit(at('tenants'), keys['tenant-manager'], 'tenants', Object.fromEntries(TENANTS.map((t) => [`tenants/${t.id}.yaml`, tenantFile(t)])));
  const config = { 'clusters.yaml': 'clusters:\n  std-1: "standard-1"\n  std-2: "standard-2"\n' };
  for (const e of ['dev', 'test', 'preprod', 'prod']) config[`${e}/values.yaml`] = `message: "hello from ${e}"\n`;
  first = { dir, config: commit(at('environments'), null, 'config', config) };
  return first;
}
export const world = () => { const { dir, config } = prepared(); return copied(dir, config); };
/** A world of its own that begins where another one is: for a beginning that several tests share. */
export const copyOf = (w) => copied(w.dir, w.config);
function copied(from, config) {
  const dir = join(root, `w${(n += 1)}`); cpSync(from, dir, { recursive: true });
  const w = { dir, config, nonprod: join(dir, 'releases'), prod: join(dir, 'releases-prod'), tenants: join(dir, 'tenants'), environments: join(dir, 'environments'), product: join(dir, 'product'), evidence: join(dir, 'evidence') };
  mkdirSync(w.evidence, { recursive: true });
  w.repoOf = (env) => (env === 'prod' ? w.prod : w.nonprod);
  const bare = (env) => `${w.repoOf(env)}.git`; // what was pushed, asked where it was pushed to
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
    const tenants = `${w.tenants}.git`; const list = filesAt(tenants, git(tenants, 'ls-tree', '--name-only', 'main', 'tenants/').split('\n').filter(Boolean)).map(parseYaml).filter((t) => t.env === env);
    const paths = list.map((t) => `${env}/releases/local/${t.id}.yaml`); const files = filesAt(bare(env), paths);
    return { local: list.map((t, i) => {
      const f = files[i] && parseRelease(paths[i], files[i]);
      const chart = f?.generation === t.generation ? f.release.chart : `sha256:${'0'.repeat(64)}`;
      const { product, ...rest } = more[t.id] ?? {};
      return { id: t.id, env, generation: t.generation, state: t.lifecycle === 'active' ? 'ready' : t.lifecycle, logins: t.logins ?? null, loginsWait: Boolean(t.loginsLeave), product: { chart, placeholder: f?.generation !== t.generation, applied: t.lifecycle === 'active', ...product }, ...rest };
    }) };
  };
  w.approval = (env, buildVersion, step, more = {}) => ({
    action: 'promote', env, build: buildVersion, step, startedBy: 'sara', approvedBy: 'piero', url: 'https://ci.example.invalid/approval/1', ...more,
  });
  w.read = (env, path) => filesAt(bare(env), [path])[0];
  w.head = (env) => git(bare(env), 'rev-parse', 'main');
  w.changed = (env, from) => git(bare(env), 'diff', '--name-only', from, 'main').split('\n').filter(Boolean).sort();
  w.signer = (env) => git(bare(env), 'log', '-1', '--format=%GP', 'main');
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
