// Test-only: a locally generated key pair, tokens minted with it, and a server started on a
// free port. No network but the loopback; no Keycloak.
import type { AddressInfo } from 'node:net';
import { createLocalJWKSet, exportJWK, generateKeyPair, SignJWT, type JWTPayload, type JWTVerifyGetKey } from 'jose';
import { createApp, type AppOptions } from '../src/app.ts';

export const ISSUER = 'https://issuer.test';
export const AUDIENCE = 'cad-api';
const now = () => Math.floor(Date.now() / 1000);

export const trusted = await generateKeyPair('RS256');
export const untrusted = await generateKeyPair('RS256');
export const jwks = { keys: [{ ...(await exportJWK(trusted.publicKey)), kid: 'k1', alg: 'RS256', use: 'sig' }] };

export interface Mint {
  claims?: JWTPayload;
  drop?: string[];
  key?: CryptoKey;
  kid?: string;
}

/** A token that is valid for tenant acme; `claims` overrides, `drop` removes. */
export async function mint({ claims = {}, drop = [], key = trusted.privateKey, kid = 'k1' }: Mint = {}): Promise<string> {
  const payload: JWTPayload = {
    iss: ISSUER, aud: AUDIENCE, sub: 'alice', tenant: 'acme', iat: now(), exp: now() + 3600, ...claims,
  };
  for (const name of drop) delete payload[name];
  return new SignJWT(payload).setProtectedHeader({ alg: 'RS256', kid }).sign(key);
}

/** The same header and payload, one character of the signature changed. */
export function breakSignature(token: string): string {
  const at = token.lastIndexOf('.') + 1;
  return token.slice(0, at) + (token[at] === 'A' ? 'B' : 'A') + token.slice(at + 1);
}

export interface Running {
  get(path: string, headers?: Record<string, string>): Promise<Response>;
  log: Record<string, unknown>[];
  close(): Promise<void>;
}

export async function start(options: Partial<AppOptions> & Pick<AppOptions, 'mode'>): Promise<Running> {
  const log: Record<string, unknown>[] = [];
  const keys: JWTVerifyGetKey = createLocalJWKSet(jwks);
  const server = createApp({
    issuer: ISSUER, audience: AUDIENCE, keys, tenantId: 'acme', baseDomain: 'cad.local',
    ready: async () => true, log: (entry) => log.push(entry), ...options,
  });
  await new Promise<void>((resolve) => server.listen(0, '127.0.0.1', resolve));
  const { port } = server.address() as AddressInfo;
  return {
    log,
    get: (path, headers = {}) => fetch(`http://127.0.0.1:${port}${path}`, { headers }),
    close: () => new Promise((resolve) => { server.close(() => resolve()); server.closeAllConnections(); }),
  };
}

export const bearer = (token: string) => ({ authorization: `Bearer ${token}` });
export { now };
