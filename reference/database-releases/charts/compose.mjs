// Builds the product chart of this piece: that of reference/gitops-promotion with the files of `product/` laid over it, so
// that what a product with migrations of its own needs can be read alone. The tenant chart is the platform's
// (reference/charts/tenant). Every build works with the login of its release (`ownLogin`), as the platform makes it.
import { cpSync, readFileSync, readdirSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';

const at = (p) => fileURLToPath(new URL(p, import.meta.url));
const BUILDS = JSON.parse(readFileSync(at('../builds.json'), 'utf8'));
// Changes one place of a file, and fails when that place is not there exactly once.
function change(path, from, to) {
  const text = readFileSync(path, 'utf8'); if (text.split(from).length !== 2) throw new Error(`${path}: "${from}" is not there exactly once`);
  writeFileSync(path, text.replace(from, () => to));
}
function layer(from, own, out) { cpSync(at(from), out, { recursive: true }); for (const f of readdirSync(at(own))) cpSync(join(at(own), f), join(out, 'templates', f)); return out; }

export function composeProduct(out, { version, commit, imageDigest, localImage = '', schedule, batchPause = 0 }) {
  layer('../../gitops-promotion/charts/product', './product', out); const b = BUILDS[version];
  for (const f of ['Chart.yaml', 'values.yaml', 'templates/build.yaml']) writeFileSync(join(out, f), readFileSync(join(out, f), 'utf8').replaceAll('__VERSION__', version).replaceAll('__COMMIT__', commit).replaceAll('__IMAGE_DIGEST__', imageDigest));
  // The object that names the build goes into the workload's wave: a refused build must not leave it behind.
  change(join(out, 'templates/build.yaml'), 'sync-wave: "10"', 'sync-wave: "11"');
  const values = join(out, 'values.yaml'); change(values, 'ownLogin: false', 'ownLogin: true');
  change(values, 'migrationDeadlineSeconds: 600', `migrationDeadlineSeconds: ${b.removes ? 1800 : 600}\n  removes: ${Boolean(b.removes)}\n  backfill: ${Boolean(b.backfill)}\n  backfillSchedule: ${JSON.stringify(schedule ?? '*/5 * * * *')}\n  backfillBatchPause: ${batchPause}\n  localImage: ${JSON.stringify(localImage)}`);
  const path = join(out, 'values.schema.json'); const s = JSON.parse(readFileSync(path, 'utf8'));
  Object.assign(s.properties.id, { maxLength: 30, not: { pattern: '--' } }); // as reference/charts/tenant has it
  Object.assign(s.properties.product.properties, { removes: { type: 'boolean' }, backfill: { type: 'boolean' }, backfillSchedule: { type: 'string' }, backfillBatchPause: { type: 'number' }, localImage: { type: 'string' } });
  writeFileSync(path, `${JSON.stringify(s, null, 2)}\n`); return out;
}
