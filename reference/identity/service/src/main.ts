// Entry point: configuration from the environment, keys from the issuer's JWKS address
// (JWKS_URL) or from a local file (JWKS_FILE).
import { readFileSync } from 'node:fs';
import { createLocalJWKSet, createRemoteJWKSet, type JWTVerifyGetKey } from 'jose';
import { createApp, type AppOptions } from './app.ts';

function env(name: string): string {
  const value = process.env[name];
  if (!value) throw new Error(`${name} is not set`);
  return value;
}

const mode = env('MODE') as AppOptions['mode'];
if (!['service', 'validator', 'echo'].includes(mode)) throw new Error(`unknown MODE ${mode}`);

let keys: JWTVerifyGetKey = async () => { throw new Error('mode echo has no keys'); };
let ready: AppOptions['ready'] = async () => true;
if (mode !== 'echo') {
  if (process.env.JWKS_FILE) {
    keys = createLocalJWKSet(JSON.parse(readFileSync(process.env.JWKS_FILE, 'utf8')));
  } else {
    const remote = createRemoteJWKSet(new URL(env('JWKS_URL')), { timeoutDuration: 3000 });
    keys = remote;
    // Ready once the keys were loaded, and from then on: with the issuer down the instance
    // keeps validating from the library's cache (D2, point 8).
    let loaded = false;
    ready = async () => {
      if (!loaded) { await remote.reload(); loaded = true; }
      return loaded;
    };
  }
}

const server = createApp({
  mode, keys, ready,
  issuer: mode === 'echo' ? '' : env('ISSUER'),
  audience: mode === 'echo' ? '' : env('AUDIENCE'),
  tenantId: mode === 'service' ? env('TENANT_ID') : '',
  baseDomain: mode === 'validator' ? env('BASE_DOMAIN') : '',
  log: (entry) => console.log(JSON.stringify({ time: new Date().toISOString(), ...entry })),
});
server.listen(8080, () => console.log(JSON.stringify({ listening: 8080, mode, node: process.version })));
for (const signal of ['SIGTERM', 'SIGINT'] as const) process.on(signal, () => { server.close(); server.closeAllConnections(); });
