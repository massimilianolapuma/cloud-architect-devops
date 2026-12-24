// Check: SBOM and scan of the images that were pushed, by digest. Runs none of the product's code.
//   scan.mjs sbom | scan
import { readFileSync } from 'node:fs';
import { FILE, readExceptions, statedSeverity } from './exceptions.mjs';
import { OUT, imageRef, main, readJson, refuse, run, writeJson, yaml } from './lib.mjs';

const GATE = new Set(['CRITICAL', 'HIGH']);

// What stops the build: a Critical or High flaw that has a fix. Trivy has already taken out the flaws with
// a valid exception and lists them apart; an exception that understates the severity does not count.
export function blocking(report, exceptions) {
  const stated = new Map((yaml(exceptions)?.vulnerabilities ?? []).map((e) => [e.id, statedSeverity(e)]));
  const found = [];
  for (const r of report.Results ?? []) {
    for (const v of r.Vulnerabilities ?? []) if (GATE.has(v.Severity) && v.FixedVersion) found.push(`${v.VulnerabilityID} ${v.Severity} in ${v.PkgName}, fixed in ${v.FixedVersion}`);
    for (const { Finding: v } of r.ExperimentalModifiedFindings ?? []) {
      if (v?.Severity === 'CRITICAL' && stated.get(v.VulnerabilityID) !== 'CRITICAL') found.push(`${v.VulnerabilityID} is CRITICAL, its exception says ${stated.get(v.VulnerabilityID)}`);
    }
  }
  return found;
}

const trivy = (...args) => run('trivy', ['--quiet', ...args]);

await main(import.meta.url, ([command]) => {
  const { images } = readJson(`${OUT}/handover.json`);
  const stop = [];
  for (const [service, digest] of Object.entries(images)) {
    const ref = imageRef(service, digest);
    if (command === 'sbom') {
      trivy('image', '--format', 'spdx-json', '--output', `${OUT}/sbom-${service}.json`, ref);
      console.log(`SBOM of ${service}: ${readJson(`${OUT}/sbom-${service}.json`).packages.length} packages`);
      continue;
    }
    // Everything goes into the report, also what has no fix; the gate reads it afterwards.
    const file = `${OUT}/scan-${service}.json`;
    trivy('image', '--scanners', 'vuln', '--format', 'json', '--show-suppressed', '--ignorefile', FILE, '--output', file, ref);
    trivy('convert', '--format', 'cosign-vuln', '--output', `${OUT}/vuln-${service}.json`, file);
    const found = blocking(readJson(file), readExceptions());
    console.log(`scan of ${service}: ${found.length} flaws stop the build`);
    stop.push(...found.map((f) => `${service}: ${f}`));
  }
  if (command === 'scan') writeJson(`${OUT}/exceptions.json`, yaml(readFileSync(FILE, 'utf8')) ?? {});
  if (stop.length) refuse(`the scan:\n  ${stop.join('\n  ')}`);
});
