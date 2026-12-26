// The files of a release repository: format, parser, checks. No dependencies.
//
// The parser reads a small part of YAML and refuses the rest (anchors, tags, multi-line text): enough
// for the files written here, a tenant file, a packaged Chart.yaml and the configuration files.

const PLAIN = /^[A-Za-z0-9_./~^>=<(][^#&*!|%@`"'{}[\]]*$/;

function scalar(raw, where) {
  const text = raw.trim();
  const quoted = /^("(?:[^"\\]|\\.)*")\s*(?:#.*)?$/.exec(text);
  if (quoted) return JSON.parse(quoted[1]);
  const single = /^'([^']*)'\s*(?:#.*)?$/.exec(text);
  if (single) return single[1];
  if (/^[{[]/.test(text)) {
    try { return JSON.parse(text); } catch { throw new Error(`${where}: not JSON: ${text}`); }
  }
  const plain = text.replace(/\s+#.*$/, '');
  if (/^(0|-?[1-9][0-9]*)$/.test(plain)) return Number(plain);
  if (plain === 'true' || plain === 'false') return plain === 'true';
  if (!PLAIN.test(plain) || /:\s/.test(plain)) throw new Error(`${where}: not supported here: ${text}`);
  return plain;
}

export function parseYaml(text) {
  const lines = text.split('\n').map((raw, i) => ({ raw, n: i + 1 })).filter(({ raw }) => raw.trim() && !raw.trim().startsWith('#') && raw !== '---');
  let at = 0;
  const indentOf = (raw) => /^ */.exec(raw)[0].length;
  function block(indent) {
    if (at < lines.length && lines[at].raw.slice(indent).startsWith('- ')) {
      const list = [];
      while (at < lines.length && indentOf(lines[at].raw) === indent && lines[at].raw.slice(indent).startsWith('- ')) {
        list.push(scalar(lines[at].raw.slice(indent + 2), `line ${lines[at].n}`));
        at += 1;
      }
      return list;
    }
    const map = {};
    while (at < lines.length && indentOf(lines[at].raw) === indent) {
      const { raw, n } = lines[at];
      const m = /^ *(?:"([^"\\]+)"|([A-Za-z0-9_./-]+)):(?:\s+(.*))?$/.exec(raw);
      if (!m) throw new Error(`line ${n}: not supported here: ${raw.trim()}`);
      const key = m[1] ?? m[2];
      if (key === '__proto__') throw new Error(`line ${n}: key not allowed`);
      if (Object.hasOwn(map, key)) throw new Error(`line ${n}: ${key} is given twice`);
      at += 1;
      if (m[3] && !m[3].startsWith('#')) { map[key] = scalar(m[3], `line ${n}`); continue; }
      const next = at < lines.length ? indentOf(lines[at].raw) : -1;
      map[key] = next > indent || (next === indent && lines[at].raw.slice(indent).startsWith('- ')) ? block(next) : null;
    }
    return map;
  }
  const value = lines.length ? block(indentOf(lines[0].raw)) : {};
  if (at < lines.length) throw new Error(`line ${lines[at].n}: unexpected indentation`);
  return value;
}

export const RELEASE_BUILD = /^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$/;
export const SNAPSHOT_BUILD = /^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)-snapshot\.(0|[1-9]\d*)$/;
export const DIGEST = /^sha256:[0-9a-f]{64}$/;
const COMMIT = /^[0-9a-f]{40}$/;
// As in tenant-manager: at most 30 characters and never `--`, which begins what the platform adds to an id.
const ID = /^(?=.{2,30}$)[a-z][a-z0-9]*(?:-[a-z0-9]+)*$/;
export const RELEASE_PATH = /^([a-z]+)\/releases\/([a-z0-9-]+)\/([a-z][a-z0-9-]*[a-z0-9])\.yaml$/;
export const WAVES_PATH = /^([a-z]+)\/waves\.yaml$/;
export const numberOf = (build) => build.split('.').slice(0, 2).join('.');

function shape(value, fields, where) {
  if (value === null || typeof value !== 'object' || Array.isArray(value)) throw new Error(`${where || 'the file'}: a map is expected`);
  const name = (k) => (where ? `${where}.${k}` : k);
  for (const [k, ok] of Object.entries(fields)) {
    if (!Object.hasOwn(value, k)) throw new Error(`${name(k)}: missing`);
    if (!ok(value[k])) throw new Error(`${name(k)}: not valid: ${JSON.stringify(value[k])}`);
  }
  for (const k of Object.keys(value)) if (!Object.hasOwn(fields, k)) throw new Error(`${name(k)}: unknown key`);
}
const re = (r) => (v) => typeof v === 'string' && r.test(v);
const count = (v) => Number.isSafeInteger(v) && v >= 1;
const map = (v) => v !== null && typeof v === 'object' && !Array.isArray(v);

// Parses and checks one release file against its own path.
export function parseRelease(path, text) {
  const where = RELEASE_PATH.exec(path);
  if (!where) throw new Error(`${path}: not a release file path (<env>/releases/<target>/<id>.yaml)`);
  let f;
  try {
    f = parseYaml(text);
    shape(f, { env: re(/^[a-z]+$/), id: re(ID), generation: count, release: map }, '');
    shape(f.release, { number: re(/^\d+\.\d+$/), build: (v) => typeof v === 'string' && (RELEASE_BUILD.test(v) || SNAPSHOT_BUILD.test(v)), commit: re(COMMIT), chart: re(DIGEST), attempt: count, config: map }, 'release');
    shape(f.release.config, { commit: re(COMMIT), values: map }, 'release.config');
    if (f.release.number !== numberOf(f.release.build)) throw new Error(`release.number: ${f.release.number} is not the release of build ${f.release.build}`);
    if (SNAPSHOT_BUILD.test(f.release.build) && f.env !== 'dev') throw new Error(`release.build: a snapshot is for dev only, not ${f.env}`);
  } catch (e) { throw new Error(`${path}: ${e.message}`); }
  if (f.env !== where[1] || f.id !== where[3]) throw new Error(`${path}: the path differs from env ${f.env} and id ${f.id}`);
  return f;
}

export function renderRelease(f) {
  const q = JSON.stringify; const r = f.release;
  return `# Written only by the release writer (reference/gitops-promotion/writer).
env: ${q(f.env)}
id: ${q(f.id)}
generation: ${f.generation}
release:
  number: ${q(r.number)}
  build: ${q(r.build)}
  commit: ${q(r.commit)}
  chart: ${q(r.chart)}
  attempt: ${r.attempt}
  config:
    commit: ${q(r.config.commit)}
    values: ${q(r.config.values)}
`;
}

// <env>/waves.yaml: the steps taken in the environment, oldest first, one line of JSON each.
export function parseWaves(env, text) {
  const w = parseYaml(text);
  if (w.steps === null) w.steps = [];
  shape(w, { env: (v) => v === env, steps: Array.isArray }, `${env}/waves.yaml`);
  w.steps.forEach((s, i) => shape(s, {
    step: re(/^[a-z0-9-]+$/), build: re(RELEASE_BUILD), commit: re(COMMIT), chart: re(DIGEST), config: re(COMMIT), at: re(/^\d{4}-/),
    again: (v) => v === null || re(ID)(v), approval: (v) => map(v) && ['none', 'given', 'pending', 'approved', 'refused'].includes(v.state),
  }, `${env}/waves.yaml: step ${i + 1}`));
  return w;
}
export const renderWaves = (w) =>
  `# The steps taken in ${w.env}, oldest first. Written only by the release writer.\nenv: ${JSON.stringify(w.env)}\nsteps:\n${w.steps.map((s) => `  - ${JSON.stringify(s)}\n`).join('')}`;

// Every file of a release repository: { path: text }.
export function checkTree(files) {
  const seen = new Map();
  for (const [path, text] of Object.entries(files)) {
    const waves = WAVES_PATH.exec(path);
    if (waves) { parseWaves(waves[1], text); continue; }
    const m = RELEASE_PATH.exec(path);
    if (!m) throw new Error(`${path}: not a release file and not waves.yaml`);
    const raw = parseYaml(text);
    const key = [m[2], raw.env, raw.id, raw.generation].join('/');
    if (seen.has(key)) throw new Error(`${path}: same keys as ${seen.get(key)}`);
    seen.set(key, path);
    parseRelease(path, text);
  }
}
