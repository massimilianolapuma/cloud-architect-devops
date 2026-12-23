// What the writer checks on a packaged product chart: what it says it is, and what it renders.
import { execFileSync } from 'node:child_process';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { parseYaml } from './format.mjs';
import { chartFile } from './oci.mjs';

// No namespace, quota, network policy, database object or volume claim: they belong to the platform,
// and pruning would delete a claim with its data. A StatefulSet is out because it can make claims.
export const KINDS = new Set(['ConfigMap', 'CronJob', 'Deployment', 'HorizontalPodAutoscaler', 'Job', 'PodDisruptionBudget', 'Service', 'ServiceAccount']);
const OFF_WHEN_SUSPENDED = new Set(['CronJob', 'HorizontalPodAutoscaler', 'Job']);

// Renders as Argo CD does: tenant file, release file, then the chart's own values, then the parameters.
export function renderChart(chart, { tenantText, releaseText, expected }) {
  const dir = mkdtempSync(join(tmpdir(), 'gp-render-'));
  try {
    const tgz = Buffer.isBuffer(chart) ? chart : readFileSync(chart);
    const file = (name, text) => { writeFileSync(join(dir, name), text); return join(dir, name); };
    const args = ['template', 'product', file('product.tgz', tgz), '-f', file('tenant.yaml', tenantText), '-f', file('release.yaml', releaseText), '-f', file('values.yaml', chartFile(tgz, 'product/values.yaml'))];
    for (const [k, v] of Object.entries(expected)) args.push('--set-string', `${k}=${v}`);
    return execFileSync('helm', args, { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] });
  } catch (e) {
    throw new Error(`the chart refuses the files: ${(e.stderr || e.message).trim()}`);
  } finally { rmSync(dir, { recursive: true, force: true }); }
}

// The rendered objects as { kind, text }. A document that is not plain block YAML with one kind is refused.
export function objects(rendered) {
  return rendered.split(/^---.*$/m).map((d) => d.split('\n').filter((l) => l.trim() && !l.trim().startsWith('#')).join('\n')).filter(Boolean).map((text) => {
    const kinds = [...text.matchAll(/^kind: *([A-Za-z]+) *$/gm)];
    if (kinds.length !== 1 || /^["'{[?]/m.test(text)) throw new Error(`the chart renders a document that cannot be read:\n${text.slice(0, 200)}`);
    return { kind: kinds[0][1], text };
  });
}

function checkObjects(rendered, { suspended, allowHooks }) {
  for (const { kind, text } of objects(rendered)) {
    if (!KINDS.has(kind)) throw new Error(`the chart renders a ${kind}, which a product chart may not hold`);
    if (/^ {2}namespace:/m.test(text) || /^metadata: *\S/m.test(text)) throw new Error(`the chart names a namespace for a ${kind}, or hides its metadata: objects go to the tenant's namespace`);
    if (!allowHooks && /argocd\.argoproj\.io\/hook|helm\.sh\/hook/.test(text)) throw new Error(`the chart renders a ${kind} as a hook: a migration is a plain Job in a wave`);
    if (suspended && (OFF_WHEN_SUSPENDED.has(kind) || (kind === 'Deployment' && !/^ {2}replicas: 0$/m.test(text)))) throw new Error(`the chart leaves a ${kind} on when the tenant is suspended`);
  }
}

// Version, commit and image digests against the pipeline's record of the build.
export function checkIdentity(tgz, record) {
  const meta = parseYaml(chartFile(tgz, 'product/Chart.yaml'));
  const values = parseYaml(chartFile(tgz, 'product/values.yaml'));
  if (meta.name !== 'product' || meta.version !== record.build || meta.appVersion !== record.build) throw new Error(`the chart's version is ${meta.version} (application ${meta.appVersion}), the record says ${record.build}`);
  if (meta.annotations?.['shop.example/commit'] !== record.commit) throw new Error(`the chart's commit is ${meta.annotations?.['shop.example/commit']}, the record says ${record.commit}`);
  if (values.product.image.digest !== record.images?.app) throw new Error(`the chart's image digest is ${values.product.image.digest}, the record says ${record.images?.app}`);
}

// Renders the files about to be written, once as they are and once as if the tenant were suspended.
export function checkRender(tgz, { tenantText, releaseText, expected, allowHooks = false }) {
  checkObjects(renderChart(tgz, { tenantText, releaseText, expected }), { suspended: !/^lifecycle: *"?active"?/m.test(tenantText), allowHooks });
  const off = tenantText.replace(/^lifecycle:.*$/m, 'lifecycle: "suspended"');
  checkObjects(renderChart(tgz, { tenantText: off, releaseText, expected }), { suspended: true, allowHooks });
}
