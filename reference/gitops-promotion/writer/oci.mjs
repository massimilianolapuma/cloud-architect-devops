// A Helm chart as an OCI artifact: pack it, store it in a folder or a registry, read it back by digest.
// A folder stands for the registry in the tests that run without a network.
import { createHash } from 'node:crypto';
import { execFileSync } from 'node:child_process';
import { existsSync, mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { parseYaml } from './format.mjs';

const MANIFEST = 'application/vnd.oci.image.manifest.v1+json';
const CONFIG = 'application/vnd.cncf.helm.config.v1+json';
const LAYER = 'application/vnd.cncf.helm.chart.content.v1.tar+gzip';
const digestOf = (bytes) => `sha256:${createHash('sha256').update(bytes).digest('hex')}`;

// One member of an archive, read once in a run: the digest names the content.
const members = new Map();
export function chartFile(tgz, path) {
  const key = `${digestOf(tgz)} ${path}`;
  if (!members.has(key)) members.set(key, execFileSync('tar', ['-xzOf', '-', path], { input: tgz, encoding: 'utf8', stdio: ['pipe', 'pipe', 'ignore'] }));
  return members.get(key);
}

export function packChart(path) {
  const layer = readFileSync(path);
  const name = /([^/]+)-\d[^/]*\.tgz$/.exec(path)[1];
  const config = Buffer.from(JSON.stringify(parseYaml(chartFile(layer, `${name}/Chart.yaml`))));
  const part = (mediaType, bytes) => ({ mediaType, digest: digestOf(bytes), size: bytes.length });
  const manifest = Buffer.from(JSON.stringify({ schemaVersion: 2, mediaType: MANIFEST, config: part(CONFIG, config), layers: [part(LAYER, layer)] }));
  return { digest: digestOf(manifest), manifest, blobs: [config, layer], version: JSON.parse(config).version };
}

const blobPath = (dir, digest) => join(dir, digest.replace(':', '-'));
export function writeLayout(dir, chart) {
  mkdirSync(dir, { recursive: true });
  for (const bytes of [chart.manifest, ...chart.blobs]) writeFileSync(blobPath(dir, digestOf(bytes)), bytes);
}

// base: http://host:port/<repository>
const api = (base, rest) => { const u = new URL(base); return `${u.origin}/v2${u.pathname}/${rest}`; };
async function ok(response, what) {
  if (!response.ok) throw new Error(`${what}: HTTP ${response.status} ${(await response.text()).slice(0, 200)}`);
  return response;
}
export async function pushChart(base, chart) {
  for (const bytes of chart.blobs) {
    const start = await ok(await fetch(api(base, 'blobs/uploads/'), { method: 'POST' }), 'upload');
    // The registry may answer with the name of its Service: keep the address used here.
    const to = new URL(start.headers.get('location'), base);
    const here = new URL(`${to.pathname}${to.search}`, base);
    here.searchParams.set('digest', digestOf(bytes));
    await ok(await fetch(here, { method: 'PUT', body: bytes, headers: { 'content-type': 'application/octet-stream' } }), 'blob');
  }
  await ok(await fetch(api(base, `manifests/${chart.version}`), { method: 'PUT', body: chart.manifest, headers: { 'content-type': MANIFEST } }), 'manifest');
  return chart.digest;
}

// The chart archive behind a digest; every part is checked against its own digest.
export async function readChart(source, digest) {
  const get = async (kind, d) => {
    let bytes;
    if (/^https?:/.test(source)) {
      bytes = Buffer.from(await (await ok(await fetch(api(source, `${kind}/${d}`), { headers: { accept: MANIFEST } }), `chart ${digest}`)).arrayBuffer());
    } else {
      if (!existsSync(blobPath(source, d))) throw new Error(`chart ${digest}: not in ${source}`);
      bytes = readFileSync(blobPath(source, d));
    }
    if (digestOf(bytes) !== d) throw new Error(`chart ${digest}: ${d} does not match its content`);
    return bytes;
  };
  const manifest = JSON.parse(await get('manifests', digest));
  const layers = (manifest.layers ?? []).filter((l) => l.mediaType === LAYER);
  if (layers.length !== 1) throw new Error(`chart ${digest}: not a Helm chart`);
  return get('blobs', layers[0].digest);
}
