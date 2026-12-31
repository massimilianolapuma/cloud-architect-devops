// Sign packages the chart: version, commit and image digests are written into a copy, then it is pushed.
// The templates are copied, not run.
import { cpSync, mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { DIGEST, OUT, env, imageRef, main, readJson, refuse, run, writeJson } from './lib.mjs';

await main(import.meta.url, () => {
  const h = readJson(`${OUT}/handover.json`);
  const dir = mkdtempSync(join(tmpdir(), 'chart-'));
  try {
    const chart = join(dir, 'product');
    cpSync('chart', chart, { recursive: true });
    const set = (file, expression, values) => run('yq', ['-i', expression, join(chart, file)], { env: values });
    set('Chart.yaml', '.version = strenv(V) | .appVersion = strenv(V) | .annotations."shop.example/commit" = strenv(C)', { V: h.version, C: h.commit });
    for (const [service, digest] of Object.entries(h.images)) set('values.yaml', '.product.images[strenv(S)] = strenv(I)', { S: service, I: imageRef(service, digest) });
    run('helm', ['package', chart, '--destination', dir]);
    const p = run('helm', ['push', join(dir, `product-${h.version}.tgz`), `oci://${env('REGISTRY')}/${env('PROJECT')}/charts`]);
    const digest = /^Digest: (\S+)$/m.exec(`${p.out}\n${p.err}`)?.[1];
    if (!DIGEST.test(digest ?? '')) refuse('no digest from the push of the chart');
    writeJson(`${OUT}/release.json`, { ...h, chart: digest });
    console.log(`pushed the chart ${h.version} ${digest}`);
  } finally { rmSync(dir, { recursive: true, force: true }); }
});
