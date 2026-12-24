// How a client of MongoDB protects its connection. The same rule as python/tls.py and dotnet/Tls.cs.
// Encrypted, with the certificate and the host's name verified. Only a server on this machine may go without
// TLS, as a throwaway test container does: the host is one of three exact names, never a prefix.
// DR_DB_CA is a file with the CA to trust, and with it loopback is verified too. There is no other switch.
const LOOPBACK = new Set(['127.0.0.1', '::1', 'localhost']);

/** The options of the driver for a host and a CA file ('' without one: the CAs that Node trusts). */
export function options(host: string, ca: string) {
  if (LOOPBACK.has(host) && !ca) return { tls: false };
  return { tls: true, tlsAllowInvalidCertificates: false, tlsAllowInvalidHostnames: false, ...(ca ? { tlsCAFile: ca } : {}) };
}
