// The evidence bundle of a build: index.json names every file with its hash and is signed.
//   evidence.mjs store          collects out/, writes and signs the index, stores the bundle
//   evidence.mjs check <dir>    compares a bundle with its index
import { createHash } from 'node:crypto';
import { cpSync, existsSync, lstatSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, relative } from 'node:path';
import { OUT, env, main, readJson, refuse, run } from './lib.mjs';
import { signBlob } from './sign.mjs';

const INDEX = 'index.json';
const SIGNATURE = 'index.sigstore.json';
const hash = (file) => createHash('sha256').update(readFileSync(file)).digest('hex');
const list = (dir) => readdirSync(dir, { recursive: true }).map((f) => relative('.', f)).filter((f) => !lstatSync(join(dir, f)).isDirectory() && f !== INDEX && f !== SIGNATURE).sort();

export function writeIndex(dir, about) {
  if (existsSync(join(dir, INDEX))) refuse(`${INDEX} exists: a record is not replaced`);
  const files = list(dir).map((path) => ({ path, sha256: hash(join(dir, path)) }));
  writeFileSync(join(dir, INDEX), `${JSON.stringify({ format: 1, ...about, files }, null, 2)}\n`);
  return hash(join(dir, INDEX));
}

export function checkBundle(dir) {
  if (!existsSync(join(dir, INDEX))) return [`${INDEX} is missing`];
  const named = new Map(readJson(join(dir, INDEX)).files.map((f) => [f.path, f.sha256]));
  const errors = [];
  for (const path of list(dir)) {
    if (!named.has(path)) errors.push(`${path} is not in the index`);
    else if (!lstatSync(join(dir, path)).isFile() || hash(join(dir, path)) !== named.get(path)) errors.push(`${path} has changed`);
    named.delete(path);
  }
  return [...errors, ...[...named.keys()].map((p) => `${p} is missing`)];
}

// Creates objects, never replaces one. The cloud commands were not run (README).
function store(dir, name) {
  const [, kind, to] = /^(file|az|gs):\/\/(.+)$/.exec(env('EVIDENCE_STORE')) ?? refuse('EVIDENCE_STORE is not file://, az:// or gs://');
  if (kind === 'file') {
    if (existsSync(join(to, name))) refuse(`${name} is already in the store`);
    mkdirSync(to, { recursive: true });
    run('cp', ['-R', dir, join(to, name)]);
  } else if (kind === 'gs') {
    run('gcloud', ['storage', 'cp', '--recursive', '--no-clobber', dir, `gs://${to}/${name}`]);
  } else {
    const [account, container] = to.split('/');
    run('az', ['storage', 'blob', 'upload-batch', '--auth-mode', 'login', '--overwrite', 'false', '--account-name', account, '--destination', container, '--destination-path', name, '--source', dir]);
  }
  return `${kind}://${to}/${name}`;
}

await main(import.meta.url, ([command, dir]) => {
  if (command === 'check') {
    const errors = checkBundle(dir);
    if (errors.length) refuse(`the bundle:\n  ${errors.join('\n  ')}`);
    console.log('bundle: every file is as the index says');
    return;
  }
  const { version, commit } = readJson(`${OUT}/release.json`);
  const bundle = join(mkdtempSync(join(tmpdir(), 'evidence-')), 'bundle');
  cpSync(OUT, bundle, { recursive: true });
  const digest = writeIndex(bundle, { version, commit });
  signBlob(join(bundle, INDEX), join(bundle, SIGNATURE));
  console.log(`evidence: ${store(bundle, version)}/${INDEX} sha256:${digest}`);
});
