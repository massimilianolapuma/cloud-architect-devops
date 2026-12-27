// Packages the builds of the proof on the platform, stores their charts and writes the pipeline's record of each, which the
// release writer reads. 1.3.1 and 1.3.2 stand for a product from before ADR 0014, which works as the owner of the database: they
// are the plain sample of reference/gitops-promotion. All the others are this piece's, with the image of one stack.
//   node builds.mjs <folder> <charts URL> <digest of the plain sample's image> <this piece's image> [build...]
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { packageProduct } from '../../gitops-promotion/charts/build.mjs';
import { packChart, pushChart } from '../../gitops-promotion/writer/oci.mjs';
import { composeProduct } from '../charts/compose.mjs';

const BUILDS = JSON.parse(readFileSync(new URL('../builds.json', import.meta.url), 'utf8'));
const OWNER = ['1.3.1', '1.3.2'];
export const ALL = [...OWNER, '1.4.1', '1.5.1', '1.6.1', '1.6.2', '1.7.0', '1.7.1', '1.8.1'];
// 1.3.1 is from before the fields of the logins: its schema refuses a tenant file that has them.
function before() {
  const s = JSON.parse(readFileSync(new URL('../../gitops-promotion/charts/product/values.schema.json', import.meta.url), 'utf8'));
  delete s.properties.logins; delete s.properties.loginsLeave; delete s.properties.loginsRequest; return { '../values.schema.json': JSON.stringify(s) };
}
/** store: (chart) => its digest. The commits are invented: there is no repository of the product here. */
export async function makeBuilds({ out, evidence, store, imageDigest, localImage, versions = ALL }) {
  mkdirSync(evidence, { recursive: true }); const digests = {};
  for (const version of versions) {
    const commit = createHash('sha1').update(version).digest('hex'); let tgz;
    if (OWNER.includes(version)) tgz = packageProduct({ version, commit, imageDigest, out: join(out, 'tgz'), extra: version === '1.3.1' ? before() : {} });
    else {
      const dir = composeProduct(join(out, version, 'product'), { version, commit, imageDigest, localImage, schedule: '* * * * *', batchPause: 0.8 });
      execFileSync('helm', ['package', dir, '-d', join(out, 'tgz')], { stdio: ['ignore', 'ignore', 'pipe'] }); tgz = join(out, 'tgz', `product-${version}.tgz`);
    }
    const chart = await store(packChart(tgz)); digests[version] = chart;
    writeFileSync(join(evidence, `${version}.json`), JSON.stringify({ build: version, previous: BUILDS[version]?.previous ?? null, commit, chart, images: { app: imageDigest }, checks: 'passed', cutBy: 'rita', authors: ['ugo'], passed: { dev: { chart }, test: { chart } } }));
  }
  return digests;
}
if (process.argv[1] === fileURLToPath(import.meta.url)) {
  const [out, url, imageDigest, localImage, ...versions] = process.argv.slice(2);
  const digests = await makeBuilds({ out, evidence: join(out, 'evidence'), store: (chart) => pushChart(url, chart), imageDigest, localImage, ...(versions.length ? { versions } : {}) });
  for (const [v, d] of Object.entries(digests)) console.log(`  ${v}: ${d}`);
}
