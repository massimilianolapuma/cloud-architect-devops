// Copies the chart and the images of out/release.json to TARGET_REGISTRY, by digest, with everything that
// refers to them. `oras cp --recursive` follows signatures and attestations also where the registry has no
// referrers API and keeps them under the tag sha256-<digest>; `cosign copy` 3.1.7 lost them there (RESULTS.md).
import { OUT, chartRef, env, imageRef, main, readJson, run } from './lib.mjs';

await main(import.meta.url, () => {
  const release = readJson(`${OUT}/release.json`);
  const refs = [chartRef(release.chart), ...Object.entries(release.images).map(([s, d]) => imageRef(s, d))];
  for (const ref of refs) {
    run('oras', ['cp', '--recursive', '--no-tty', ref, ref.replace(`${env('REGISTRY')}/`, `${env('TARGET_REGISTRY')}/`)]);
    console.log(`copied ${ref}`);
  }
  console.log(run('node', ['ci/verify.mjs', release.chart], { env: { READ_FROM: env('TARGET_REGISTRY') } }).out);
});
