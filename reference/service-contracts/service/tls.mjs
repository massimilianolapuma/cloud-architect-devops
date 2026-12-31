// How a service protects its connections, to PostgreSQL and to NATS: the rule of reference/database-releases/typescript/tls.ts.
// Encrypted, with the certificate and the host's name verified. Only a server on this machine may go without: the host is
// one of three exact names, never a prefix. A CA file is used on loopback too. There is no switch to turn this off.
import { readFileSync } from 'node:fs';

const LOOPBACK = new Set(['127.0.0.1', '::1', 'localhost']);
export function tls(host, caFile, read = (f) => readFileSync(f, 'utf8')) {
  if (LOOPBACK.has(host) && !caFile) return null;
  return { rejectUnauthorized: true, ...(caFile ? { ca: read(caFile) } : {}) };
}
