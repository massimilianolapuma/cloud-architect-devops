// What the two drivers do with the rule of service/tls.mjs: small servers of this process that see whether a password would
// have been handed over, then the real PostgreSQL and NATS.
import assert from 'node:assert/strict';
import { createServer } from 'node:net';
import { readFileSync } from 'node:fs';
import { TLSSocket } from 'node:tls';
import { broker } from '../service/broker.mjs';
import { pool } from '../service/store.mjs';

const { env } = process; const at = (n) => `${env.SC_CERTS}/${n}`; const CA = at('ca.crt'); const OTHER = at('other.crt'); const NAME = 'localhost.'; // this machine, by a name that is not one of the three
const message = (type, body) => { const b = Buffer.alloc(5 + body.length); b.write(type); b.writeInt32BE(4 + body.length, 1); body.copy(b, 5); return b; };
const servers = {
  postgres(socket, cert, seen) {
    const talk = (s) => { let hello = true; s.on('error', () => {}); s.on('data', (d) => {
      if (hello && d.readInt32BE(4) === 80877103) { s.write('N'); return; } // asks for TLS where there is none
      if (hello) { hello = false; const ask = Buffer.alloc(4); ask.writeInt32BE(3); s.write(message('R', ask)); return; } // the password in clear, please
      if (d[0] === 0x70) { seen.secret = true; s.end(); } }); };
    if (!cert) { talk(socket); return; }
    socket.once('data', (d) => { if (d.length !== 8 || d.readInt32BE(4) !== 80877103) { socket.unshift(d); talk(socket); return; } socket.write('S'); talk(new TLSSocket(socket, { isServer: true, ...cert })); });
  },
  nats(socket, cert, seen) {
    const info = { server_id: 'X', version: '2.15.4', proto: 1, headers: true, max_payload: 1048576, auth_required: true, ...(cert ? { tls_available: true } : {}) };
    const talk = (s) => { s.on('error', () => {}); s.on('data', (d) => { if (d.includes('CONNECT') && d.includes('hunter2')) { seen.secret = true; s.destroy(); } }); };
    socket.write(`INFO ${JSON.stringify(info)}\r\n`); if (!cert) { talk(socket); return; }
    socket.once('data', (d) => { if (d[0] !== 0x16) { socket.unshift(d); talk(socket); return; } socket.pause(); socket.unshift(d); talk(new TLSSocket(socket, { isServer: true, ...cert })); });
  },
};
const dial = { postgres: async (host, port) => { const p = pool({ host, port, database: 'x', user: 'someone', password: 'hunter2', max: 1 }); try { await p.query('select 1'); } finally { await p.end(); } },
  nats: async (host, port) => { const nc = await broker({ host, port, user: 'someone', pass: 'hunter2', wait: false }); await nc.close(); } };
async function withCa(ca, f) { const old = [env.SC_DB_CA, env.SC_NATS_CA]; env.SC_DB_CA = ca; env.SC_NATS_CA = ca; try { return await f(); } finally { [env.SC_DB_CA, env.SC_NATS_CA] = old; } }
async function meet(kind, name, host, ca) {
  const cert = name && { key: readFileSync(at(`${name}.key`)), cert: readFileSync(at(`${name}.crt`)) }; const seen = { secret: false }; const open = new Set();
  const server = createServer((s) => { open.add(s); s.on('error', () => {}); servers[kind](s, cert, seen); }); await new Promise((r) => { server.listen(0, '127.0.0.1', r); });
  await withCa(ca, () => dial[kind](host, server.address().port).catch(() => {})); for (const s of open) s.destroy(); server.close(); return seen.secret;
}
// The server's certificate, the host, the CA file, whether the client may log in.
const CASES = [
  ['loopback without TLS and without a CA file, as a test container', null, '127.0.0.1', '', true],
  ['loopback with a CA file, a server without TLS', null, '127.0.0.1', CA, false],
  ['another name, a server without TLS', null, NAME, '', false],
  ['another name, a certificate from an unknown CA', 'server', NAME, '', false],
  ['the CA of the server', 'server', '127.0.0.1', CA, true],
  ['another CA', 'server', '127.0.0.1', OTHER, false],
  ['the right CA, a certificate for another name', 'elsewhere', '127.0.0.1', CA, false],
  ['the right CA, a certificate for another name, by name', 'elsewhere', 'localhost', CA, false],
];
export async function connection() {
  let n = 0;
  for (const kind of ['postgres', 'nats']) for (const [name, cert, host, ca, may] of CASES) { assert.equal(await meet(kind, cert, host, ca), may, `${kind}: ${name}`); n++; }
  const pg = async () => { const p = pool({ database: 'postgres', user: 'postgres', password: env.SC_ADMIN, max: 1 }); try { return (await p.query('select ssl from pg_stat_ssl where pid = pg_backend_pid()')).rows[0].ssl; } finally { await p.end(); } };
  const nats = async () => { const nc = await broker({ user: 'acme--platform', pass: env.SC_PLATFORM, wait: false }); const ok = nc.info.tls_required === true; await nc.close(); return ok; };
  for (const f of [pg, nats]) { assert.equal(await f(), true, 'the real server, its CA: encrypted'); await assert.rejects(withCa(OTHER, f), /self.signed|verify|certificate/i, 'the real server, another CA'); n += 2; }
  return n;
}
