// Packages the product chart for one build: version, commit and image digest are written into it, so
// that the chart's digest names the whole build. Stands in for the product's pipeline.
//   node build.mjs <version> <commit> <image digest> <out folder> [--as-hook] [--own-login]
// --own-login: the workload signs in as its release (Secret db-<release>) and not as the owner of the database (ADR 0014).
import { execFileSync } from 'node:child_process';
import { cpSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';

const SOURCE = fileURLToPath(new URL('./product', import.meta.url));

export function packageProduct({ version, commit, imageDigest, out, asHook = false, ownLogin = false, extra = {} }) {
  const tmp = mkdtempSync(join(tmpdir(), 'gp-chart-'));
  try {
    const dir = join(tmp, 'product');
    cpSync(SOURCE, dir, { recursive: true });
    for (const f of ['Chart.yaml', 'values.yaml', 'templates/build.yaml']) {
      const text = readFileSync(join(dir, f), 'utf8').replaceAll('__VERSION__', version).replaceAll('__COMMIT__', commit).replaceAll('__IMAGE_DIGEST__', imageDigest);
      if (f !== 'values.yaml') { writeFileSync(join(dir, f), text); continue; }
      writeFileSync(join(dir, f), text.replace('migrationAsHook: false', `migrationAsHook: ${asHook}`).replace('ownLogin: false', `ownLogin: ${ownLogin}`));
    }
    for (const [name, text] of Object.entries(extra)) writeFileSync(join(dir, 'templates', name), text);
    mkdirSync(out, { recursive: true });
    execFileSync('helm', ['package', dir, '-d', out], { stdio: ['ignore', 'ignore', 'pipe'] });
    return join(out, `product-${version}.tgz`);
  } finally { rmSync(tmp, { recursive: true, force: true }); }
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  const [version, commit, imageDigest, out, ...flags] = process.argv.slice(2);
  console.log(packageProduct({ version, commit, imageDigest, out, asHook: flags.includes('--as-hook'), ownLogin: flags.includes('--own-login') }));
}
