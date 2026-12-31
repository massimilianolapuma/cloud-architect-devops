// Test only: makes a key pair for the run, writes its public half as a key set and mints the
// four tokens of PF9 with the private half, which never leaves this process.
//   node mint.mjs <directory> <tenant>
import { generateKeyPairSync, sign } from 'node:crypto';
import { writeFileSync } from 'node:fs';
import { join } from 'node:path';

const [dir, tenant] = process.argv.slice(2);
const { publicKey, privateKey } = generateKeyPairSync('rsa', { modulusLength: 2048 });
const kid = 'local-1';
const write = (name, text) => writeFileSync(join(dir, name), text, { mode: 0o600 });
const part = (value) => Buffer.from(JSON.stringify(value)).toString('base64url');
const now = Math.floor(Date.now() / 1000);
const ok = { iss: 'https://issuer.test', aud: 'cad-api', sub: 'local', tenant, iat: now, exp: now + 3600 };

function mint(claims) {
  const input = `${part({ alg: 'RS256', typ: 'JWT', kid })}.${part(claims)}`;
  return `${input}.${sign('sha256', Buffer.from(input), privateKey).toString('base64url')}`;
}

write('jwks.json', JSON.stringify({ keys: [{ ...publicKey.export({ format: 'jwk' }), kid, alg: 'RS256', use: 'sig' }] }));
write('L_ok', mint(ok));
write('L_expired', mint({ ...ok, exp: now - 3600 }));
write('L_aud', mint({ ...ok, aud: 'other-api' }));
write('L_iss', mint({ ...ok, iss: 'https://other.test' }));
