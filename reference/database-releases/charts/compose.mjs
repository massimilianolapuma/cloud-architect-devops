// Builds the two charts of this piece from those of reference/gitops-promotion and the files beside this
// one, so that the changes asked of them (annex of the design: T1 to T4, T7, P1) can be read alone.
//   node compose.mjs tenant <folder> | product <folder> <version> <commit> <image digest>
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

export function composeTenant(out) {
  layer('../../gitops-promotion/charts/tenant', './tenant', out);
  change(join(out, 'templates/database.yaml'), '  connectionLimit: 20\n', '  connectionLimit: 20\n  {{- include "t.inRoles" . }}\n');
  return out;
}
export function composeProduct(out, { version, commit, imageDigest, localImage = '', schedule, batchPause = 0, ownLogin = false }) {
  layer('../../gitops-promotion/charts/product', './product', out); const b = BUILDS[version];
  for (const f of ['Chart.yaml', 'values.yaml', 'templates/build.yaml']) writeFileSync(join(out, f), readFileSync(join(out, f), 'utf8').replaceAll('__VERSION__', version).replaceAll('__COMMIT__', commit).replaceAll('__IMAGE_DIGEST__', imageDigest));
  // The object that names the build goes into the workload's wave: a refused build must not leave it behind.
  change(join(out, 'templates/build.yaml'), 'sync-wave: "10"', 'sync-wave: "11"');
  const values = join(out, 'values.yaml'); if (ownLogin) change(values, 'ownLogin: false', 'ownLogin: true');
  change(values, 'migrationDeadlineSeconds: 600', `migrationDeadlineSeconds: ${b.removes ? 1800 : 600}\n  removes: ${Boolean(b.removes)}\n  backfill: ${Boolean(b.backfill)}\n  backfillSchedule: ${JSON.stringify(schedule ?? '*/5 * * * *')}\n  backfillBatchPause: ${batchPause}\n  localImage: ${JSON.stringify(localImage)}`);
  const path = join(out, 'values.schema.json'); const s = JSON.parse(readFileSync(path, 'utf8')); const login = { type: 'string', pattern: '^(0|[1-9][0-9]{0,3})\\.(0|[1-9][0-9]{0,3})$' };
  Object.assign(s.properties.id, { maxLength: 30, not: { pattern: '--' } }); // as reference/charts/tenant has it
  Object.assign(s.properties.release.properties, { number: login, previous: { anyOf: [login, { type: 'null' }] }, logins: { type: 'array', minItems: 1, maxItems: 4, uniqueItems: true, items: login } });
  Object.assign(s.properties.product.properties, { removes: { type: 'boolean' }, backfill: { type: 'boolean' }, backfillSchedule: { type: 'string' }, backfillBatchPause: { type: 'number' }, localImage: { type: 'string' } });
  writeFileSync(path, `${JSON.stringify(s, null, 2)}\n`); return out;
}
if (process.argv[1] === fileURLToPath(import.meta.url)) {
  const [what, out, version, commit, imageDigest] = process.argv.slice(2);
  console.log(what === 'tenant' ? composeTenant(out) : composeProduct(out, { version, commit, imageDigest }));
}
