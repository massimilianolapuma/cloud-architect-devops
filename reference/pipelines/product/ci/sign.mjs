// Sign: signature, provenance, SBOM and scan result of the images and the chart, with the key at the
// address SIGNING_KEY and without any Sigstore service: the signing configuration is empty.
import { mkdtempSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { readExceptions } from './exceptions.mjs';
import { OUT, chartRef, env, imageRef, main, readJson, refuse, run, writeJson } from './lib.mjs';
import { resultProblems } from './scan.mjs';

const tmp = mkdtempSync(join(tmpdir(), 'sign-'));
let config;
function noServices() {
  if (!config) { config = join(tmp, 'signing-config.json'); run('cosign', ['signing-config', 'create', '--out', config]); }
  return ['--yes', '--key', env('SIGNING_KEY'), '--signing-config', config];
}
export const signBlob = (file, bundle) => run('cosign', ['sign-blob', ...noServices(), '--bundle', bundle, file]);
export const sign = (ref) => run('cosign', ['sign', ...noServices(), ref]);
export const attest = (ref, type, predicate) => run('cosign', ['attest', ...noServices(), '--type', type, '--predicate', predicate, ref]);

// SLSA Build L1: this job makes and signs it, not the platform.
export function provenance({ repository, tag, commit }) {
  return {
    buildDefinition: {
      buildType: 'https://shop.example/build/v1',
      externalParameters: { repository, tag },
      resolvedDependencies: [{ uri: `git+https://${repository}@refs/tags/${tag}`, digest: { gitCommit: commit } }],
    },
    runDetails: { builder: { id: env('BUILDER_ID') }, metadata: { invocationId: env('RUN_URL') } },
  };
}

await main(import.meta.url, () => {
  const release = readJson(`${OUT}/release.json`);
  const wrong = Object.entries(release.images).flatMap(([service, digest]) => {
    const [sbom, scan, vuln] = ['sbom', 'scan', 'vuln'].map((k) => readJson(`${OUT}/${k}-${service}.json`));
    return resultProblems(service, digest, { sbom, scan, vuln }, readExceptions());
  });
  if (wrong.length) refuse(`nothing is signed:\n  ${wrong.join('\n  ')}`);
  const file = `${OUT}/provenance.json`;
  writeJson(file, provenance(release));
  for (const [service, digest] of Object.entries(release.images)) {
    const ref = imageRef(service, digest);
    sign(ref);
    attest(ref, 'slsaprovenance1', file);
    attest(ref, 'spdxjson', `${OUT}/sbom-${service}.json`);
    attest(ref, 'vuln', `${OUT}/vuln-${service}.json`);
    console.log(`signed ${ref}, with provenance, SBOM and scan`);
  }
  sign(chartRef(release.chart));
  attest(chartRef(release.chart), 'slsaprovenance1', file);
  console.log(`signed ${chartRef(release.chart)}, with provenance`);
});
