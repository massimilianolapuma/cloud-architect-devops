// P11: a copy of the GitHub wrapper that act can run. act has no OIDC, so the sign-in steps go; the tools
// image is the local one, with its binaries mounted (act passes its own --container-options only to jobs
// without `container`). Everything else is the wrapper as it is. Prints what was changed.
//   node act-workflow.mjs <wrapper> <copy> <tools image> <mounts>
import { readFileSync, writeFileSync } from 'node:fs';

const [from, to, image, mounts] = process.argv.slice(2);
let text = readFileSync(from, 'utf8');
const count = (re, by) => { let n = 0; text = text.replace(re, () => { n++; return by; }); return n; };
const logins = count(/^ {6}- uses: azure\/login@.*\n {8}with:\n(?: {10}.*\n)+/gm, '');
const images = count(/container: ghcr\.io\/example\/shop-ci-tools@sha256:[0-9a-f]{64}$/gm, `container: {image: "${image}", options: "${mounts}"}`);
const auth = count(/REGISTRY_AUTH: acr/g, 'REGISTRY_AUTH: none');
const registry = count(/REGISTRY: shop\.azurecr\.io/g, 'REGISTRY: registry.pl-registry:5000');
// The artifact server of act 0.2.99 refuses what the current versions send (v6 and v7 of the upload).
const older = count(/actions\/upload-artifact@[0-9a-f]{40} # v7\.0\.2/g, 'actions/upload-artifact@330a01c490aca151604b8cf639adc76d48f6c5d4 # v5.0.0')
  + count(/actions\/download-artifact@[0-9a-f]{40} # v8\.0\.2/g, 'actions/download-artifact@37930b1c2abaa49bbe596cd826c3c89aef350131 # v7.0.0');
if (older !== 4 || logins !== 3 || images !== 3 || auth !== 1 || registry !== 1) throw new Error(`the wrapper is not the one expected: ${[logins, images, auth, registry]}`);
writeFileSync(to, text);
console.log(`changed for act: ${logins} sign-in steps removed, ${images} job images, ${older} artifact steps to an older version, the registry and its sign-in`);
