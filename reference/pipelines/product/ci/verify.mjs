// The verification of a release from the chart's digest alone, with the public key: the chart and every
// image it names are signed, have our provenance for one tag of our repository, and every image has a scan
// that nothing stops. Sign runs it at its end; the release writer is to run it before it commits.
//   verify.mjs [<chart digest>]     default: the chart of out/release.json
// READ_FROM reads from the copy in another registry. The chart keeps the names of the first one, which the
// nodes of a site map to their own registry.
import { mkdtempSync, readdirSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { DIGEST, OUT, chartRef, env, main, lines, readJson, refuse, run, yaml } from './lib.mjs';
import { blocking } from './scan.mjs';

const here = (ref) => ref.replace(`${env('REGISTRY')}/`, `${process.env.READ_FROM || env('REGISTRY')}/`);
const TRUST = () => ['--key', env('PUBLIC_KEY_FILE'), '--insecure-ignore-tlog=true'];

export const verifySignature = (ref) => run('cosign', ['verify', ...TRUST(), here(ref)]);
export function predicates(ref, type) {
  const { out } = run('cosign', ['verify-attestation', ...TRUST(), '--type', type, here(ref)]);
  return lines(out).map((l) => JSON.parse(Buffer.from(JSON.parse(l).payload, 'base64').toString()).predicate);
}

function tagOf(ref) {
  verifySignature(ref);
  const ours = predicates(ref, 'slsaprovenance1').map((p) => p.buildDefinition.externalParameters).filter((p) => p.repository === env('REPOSITORY'));
  if (!ours.length) refuse(`${ref}: the provenance names another repository`);
  return ours.map((p) => p.tag);
}

await main(import.meta.url, ([digest = readJson(`${OUT}/release.json`).chart]) => {
  if (!DIGEST.test(digest)) refuse(`${digest} is not a digest`);
  const ref = chartRef(digest);
  const tags = tagOf(ref);
  const dir = mkdtempSync(join(tmpdir(), 'verify-'));
  try {
    run('helm', ['pull', `oci://${here(ref)}`, '--destination', dir]);
    const tgz = join(dir, readdirSync(dir)[0]);
    const version = yaml(run('helm', ['show', 'chart', tgz]).out).version;
    if (!tags.includes(`v${version}`)) refuse(`the chart is ${version}, its provenance is of ${tags}`);
    const { product } = yaml(run('helm', ['show', 'values', tgz]).out);
    for (const [service, image] of Object.entries(product.images)) {
      if (!image.startsWith(`${env('REGISTRY')}/${env('PROJECT')}/${service}@sha256:`)) refuse(`${service}: ${image} is not an image of the product by digest`);
      if (!tagOf(image).includes(`v${version}`)) refuse(`${service}: its provenance is of another tag than the chart`);
      const scans = predicates(image, 'vuln');
      const found = scans.length ? blocking(scans.at(-1).scanner.result, '') : ['no scan'];
      if (found.length) refuse(`${service}: ${found.join('; ')}`);
      console.log(`verified ${here(image)}`);
    }
    console.log(`verified ${here(ref)}, version ${version}`);
  } finally { rmSync(dir, { recursive: true, force: true }); }
});
