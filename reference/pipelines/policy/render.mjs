// Fills image-policy.yaml for one product and one kind of namespace, and prints it.
//   node render.mjs --name shop-prod --env prod --registry <host> --project shop \
//     --key release=release.pub [--key snapshot=snapshot.pub] [--repository example/shop]
// Two keys are given in DEV, and during a rotation. An image has to have both the signature and the
// provenance from one of them. With --repository the provenance also has to name that repository. Its price:
// the content of a provenance is not in Kyverno's memory, so with the registry down every image is refused,
// also one verified a moment before (RESULTS.md, X1). With one key for each product it is not needed, and
// the verification before a release (ci/verify.mjs) reads the repository in any case.
import { readFileSync } from 'node:fs';
import { parseArgs } from 'node:util';

const text = { type: 'string' };
const { values: o } = parseArgs({ options: { name: text, env: text, registry: text, project: text, repository: text, key: { ...text, multiple: true } } });
const keys = o.key.map((k) => k.split('='));
const indent = (n, s) => s.trim().split('\n').map((l) => ' '.repeat(n) + l).join('\n');
const attestors = keys.map(([name, file]) => `    - name: ${name}
      cosign:
        key:
          data: |
${indent(12, readFileSync(file, 'utf8'))}
        # No transparency log is used: the signatures are not published (ADR 0013).
        ctlog: {insecureIgnoreTlog: true, insecureIgnoreSCT: true}`).join('\n');
const any = (f) => keys.map(([name]) => f(`attestors.${name}`)).join(' || ');
// Kyverno 1.20.0 takes any statement signed by the key for a signature, a provenance too (RESULTS.md, P1).
// A signature of Cosign 3 is a statement of a type of its own, so that type is asked for as well.
const signed = (a) => `verifyImageSignatures(i, [${a}]) > 0 && verifyAttestationSignatures(i, attestations.signature, [${a}]) > 0`;
const signature = any((a) => `(${signed(a)})`);
const provenance = any((a) => `(${signed(a)} && verifyAttestationSignatures(i, attestations.provenance, [${a}]) > 0)`);

const fill = {
  NAME: o.name, ENV: o.env, REGISTRY: o.registry, REGISTRY_RE: o.registry.replaceAll('.', '\\\\.'), PROJECT: o.project,
  ATTESTORS: attestors, SIGNATURE: signature, PROVENANCE: o.repository ? `(${provenance}) && extractPayload(i, attestations.provenance).predicate.buildDefinition.externalParameters.repository == '${o.repository}'` : provenance,
};
process.stdout.write(readFileSync(new URL('./image-policy.yaml', import.meta.url), 'utf8')
  .replace(/^#   __[\s\S]*?(?=^# The first policy)/m, '').replace(/__([A-Z_]+?)__/g, (_, k) => fill[k]));
