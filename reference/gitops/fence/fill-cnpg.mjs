// The second half of fill-cnpg.sh: gives the Clusters of the tenant chart to the operator's defaulting, and
// writes down what it added.   node fill-cnpg.mjs <program> <ConfigMap of the queries> <version> [--check]
import { execFileSync } from 'node:child_process';
import { readFileSync, writeFileSync } from 'node:fs';
import { at, states, tenant } from './lib.mjs';

const [program, queries, version, mode] = process.argv.slice(2);
const clusters = Object.values(states()).flatMap((text) => tenant(text)).filter((o) => o.kind === 'Cluster');
const filled = JSON.parse(execFileSync(program, [queries], { input: JSON.stringify(clusters), encoding: 'utf8' }));

const map = (v) => v !== null && typeof v === 'object' && !Array.isArray(v);
const sorted = (v) => (Array.isArray(v) ? v.map(sorted) : map(v) ? Object.fromEntries(Object.keys(v).sort().map((k) => [k, sorted(v[k])])) : v);
// What is in `b` and not in `a`. The defaulting may add; if it changes a value, somebody has to look.
function added(a, b, path) {
  const out = {};
  for (const [k, v] of Object.entries(b)) {
    if (!(k in a)) out[k] = v;
    else if (map(v) && map(a[k])) { const more = added(a[k], v, `${path}.${k}`); if (Object.keys(more).length) out[k] = more; } else if (JSON.stringify(sorted(v)) !== JSON.stringify(sorted(a[k]))) throw new Error(`the operator changes ${path}.${k}: ${JSON.stringify(a[k])} to ${JSON.stringify(v)}`);
  }
  return out;
}
const found = { spec: new Set(), initdb: new Set(), recovery: new Set() };
clusters.forEach((c, i) => {
  const { bootstrap = {}, ...spec } = added(c.spec, filled[i].spec, 'spec');
  found.spec.add(JSON.stringify(sorted(spec)));
  for (const how of ['initdb', 'recovery']) if (c.spec.bootstrap[how]) found[how].add(JSON.stringify(sorted(bootstrap[how] ?? {})));
});
for (const [k, all] of Object.entries(found)) if (all.size !== 1) throw new Error(`${k}: the operator adds different fields to different Clusters of the chart: ${[...all].join(' | ')}`);
const only = (k) => JSON.parse([...found[k]][0]);
const FILE = at('./cnpg-filled.json');
const next = `${JSON.stringify({ comment: 'What the mutating webhook of CloudNativePG adds to a Cluster of the tenant chart when it is made. Written by fill-cnpg.sh.', version, spec: only('spec'), initdb: only('initdb'), recovery: only('recovery') }, null, 2)}\n`;
if (mode === '--check') {
  if (readFileSync(FILE, 'utf8') !== next) { console.error('cnpg-filled.json is not what this version of the operator adds: bash reference/gitops/fence/fill-cnpg.sh'); process.exit(1); }
  console.log(`cnpg-filled.json is what CloudNativePG ${version} adds`);
} else { writeFileSync(FILE, next); console.log(`cnpg-filled.json written for ${version}`); }
