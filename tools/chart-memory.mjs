// Sums the memory requests of rendered Kubernetes manifests (helm template output) and
// lists every container that lacks a CPU or memory request or limit.
//   helm template ... | node tools/chart-memory.mjs [label]
// Exit 1 when something is missing. Used by `task charts:check` (plan Task 10, PC18).
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import matter from 'gray-matter';

const parseYaml = matter.engines.yaml.parse;

const BINARY = { Ki: 2 ** 10, Mi: 2 ** 20, Gi: 2 ** 30, Ti: 2 ** 40 };
const DECIMAL = { k: 1e3, M: 1e6, G: 1e9, T: 1e12 };

export function parseMemory(q) {
  if (typeof q === 'number' && Number.isFinite(q)) return q;
  const m = /^(\d+(?:\.\d+)?)(Ki|Mi|Gi|Ti|k|M|G|T)?$/.exec(String(q ?? '').trim());
  if (!m) throw new Error(`not a memory quantity: ${JSON.stringify(q)}`);
  const unit = m[2] ? (BINARY[m[2]] ?? DECIMAL[m[2]]) : 1;
  return Math.round(Number(m[1]) * unit);
}

export function splitDocs(text) {
  return text
    .split(/^---\s*$/m)
    .map((chunk) => parseYaml(chunk))
    .filter((doc) => doc && typeof doc === 'object' && doc.kind);
}

const FIELDS = ['requests.cpu', 'requests.memory', 'limits.cpu', 'limits.memory'];

function missingOf(name, resources) {
  return FIELDS.filter((f) => {
    const [kind, res] = f.split('.');
    return resources?.[kind]?.[res] === undefined;
  }).map((f) => `${name}: ${f}`);
}

function memOf(container) {
  const r = container.resources?.requests?.memory;
  return r === undefined ? 0 : parseMemory(r);
}

// Kubernetes counts a pod as max(largest regular init container, containers + sidecars).
function podMemory(podSpec) {
  const containers = podSpec?.containers ?? [];
  const inits = podSpec?.initContainers ?? [];
  const sidecars = inits.filter((i) => i.restartPolicy === 'Always');
  const regular = inits.filter((i) => i.restartPolicy !== 'Always');
  const running = [...containers, ...sidecars].reduce((a, x) => a + memOf(x), 0);
  const largestInit = regular.reduce((a, x) => Math.max(a, memOf(x)), 0);
  return Math.max(running, largestInit);
}

function podTemplateOf(doc) {
  switch (doc.kind) {
    case 'Pod':
      return { spec: doc.spec, replicas: 1 };
    case 'Deployment':
    case 'StatefulSet':
    case 'ReplicaSet':
      return { spec: doc.spec?.template?.spec, replicas: doc.spec?.replicas ?? 1 };
    case 'DaemonSet':
      return { spec: doc.spec?.template?.spec, replicas: 1 };
    case 'Job':
      return { spec: doc.spec?.template?.spec, replicas: doc.spec?.parallelism ?? 1 };
    case 'CronJob':
      return { spec: doc.spec?.jobTemplate?.spec?.template?.spec, replicas: 1 };
    default:
      return null;
  }
}

export function workloadsOf(doc) {
  const name = `${doc.kind}/${doc.metadata?.name ?? '?'}`;
  if (doc.kind === 'Cluster' && String(doc.apiVersion ?? '').startsWith('postgresql.cnpg.io/')) {
    const instances = doc.spec?.instances ?? 1;
    const res = doc.spec?.resources;
    const per = res?.requests?.memory === undefined ? 0 : parseMemory(res.requests.memory);
    return [{ name, replicas: instances, memoryRequest: per * instances, missing: missingOf('postgres', res) }];
  }
  const pod = podTemplateOf(doc);
  if (!pod) return [];
  const all = [...(pod.spec?.initContainers ?? []), ...(pod.spec?.containers ?? [])];
  const missing = all.flatMap((ct) => missingOf(ct.name, ct.resources));
  return [{ name, replicas: pod.replicas, memoryRequest: podMemory(pod.spec) * pod.replicas, missing }];
}

export function summarize(text) {
  const workloads = splitDocs(text).flatMap(workloadsOf);
  return {
    workloads,
    total: workloads.reduce((a, w) => a + w.memoryRequest, 0),
    missing: workloads.flatMap((w) => w.missing.map((m) => `${w.name} ${m}`)),
  };
}

const mib = (b) => `${(b / 2 ** 20).toFixed(0)} MiB`;

function main() {
  const label = process.argv[2] ?? 'manifests';
  const text = readFileSync(0, 'utf8');
  const s = summarize(text);
  for (const w of s.workloads) console.log(`  ${w.name} x${w.replicas}: ${mib(w.memoryRequest)}`);
  console.log(`memory requests (${label}): ${mib(s.total)} (${s.total} bytes)`);
  if (s.missing.length) {
    for (const m of s.missing) console.error(`missing ${m}`);
    console.error(`${s.missing.length} missing request(s) or limit(s) in ${label}`);
    process.exit(1);
  }
}

if (process.argv[1] === fileURLToPath(import.meta.url)) main();
