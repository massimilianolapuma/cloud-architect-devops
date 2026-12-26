// What the real drivers do with the rule of tls.test.mjs: each program connects to a server of this process
// that speaks just enough of its protocol to see whether the password would have been handed over.
// Needs the built programs, so check.sh runs it after build.sh; no container and no engine.
//   node tls-wire.mjs postgres|sqlserver|mongodb ...
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { mkdtempSync, readFileSync, rmSync } from 'node:fs';
import { createServer } from 'node:net';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { Duplex } from 'node:stream';
import { TLSSocket } from 'node:tls';
import { fileURLToPath } from 'node:url';
import { stopAll } from './harness.mjs';
import { stacks } from './stacks.mjs';

const dir = mkdtempSync(join(tmpdir(), 'dbrel-wire-')); process.on('exit', () => rmSync(dir, { recursive: true, force: true }));
execFileSync('bash', [fileURLToPath(new URL('certs.sh', import.meta.url)), dir]);
const pem = (n) => readFileSync(join(dir, n)); const CA = join(dir, 'ca.crt'); const OTHER = join(dir, 'other.crt');

const message = (type, body) => { const b = Buffer.alloc(5 + body.length); b.write(type); b.writeInt32BE(4 + body.length, 1); body.copy(b, 5); return b; };
// Each server sets seen.tls once a handshake is over, and seen.secret once the client has gone on to log in.
const servers = {
  postgres(socket, cert, seen) {
    const talk = (s) => {
      let hello = true;
      s.on('error', () => {}); s.on('data', (d) => {
        if (hello && d.readInt32BE(4) === 80877103) { s.write('N'); return; } // asks for TLS where there is none
        if (hello) { hello = false; const ask = Buffer.alloc(4); ask.writeInt32BE(3); s.write(message('R', ask)); return; } // the password in clear, please
        if (d[0] === 0x70) { seen.secret = true; s.end(message('E', Buffer.from('SFATAL\0VFATAL\0C28P01\0Mseen enough\0\0'))); }
      });
    };
    if (!cert) { talk(socket); return; }
    socket.once('data', (d) => {
      if (d.length !== 8 || d.readInt32BE(4) !== 80877103) { socket.unshift(d); talk(socket); return; }
      socket.write('S'); const s = new TLSSocket(socket, { isServer: true, ...cert }); s.on('secure', () => { seen.tls = true; }); talk(s);
    });
  },
  mongodb(socket, cert, seen) {
    if (!cert) { socket.once('data', (d) => { seen.secret = d[0] !== 0x16; socket.destroy(); }); return; }
    socket.once('data', (d) => {
      if (d[0] !== 0x16) { seen.secret = true; socket.destroy(); return; }
      const inner = new Duplex({ read() {}, write(chunk, _, done) { socket.write(chunk, done); } }); inner.on('error', () => {}); inner.push(d); // the first bytes are read already
      socket.on('data', (x) => inner.push(x)); socket.on('close', () => inner.destroy());
      const s = new TLSSocket(inner, { isServer: true, ...cert }); s.on('error', () => {}); s.on('secure', () => { seen.tls = true; }); s.once('data', () => { seen.secret = true; socket.destroy(); });
    });
  },
  sqlserver(socket, cert, seen) { // [MS-TDS]: the handshake travels inside packets of type 0x12, what follows does not
    const packet = (type, body) => { const h = Buffer.alloc(8); h[0] = type; h[1] = 1; h.writeUInt16BE(8 + body.length, 2); h[6] = 1; return Buffer.concat([h, body]); };
    let wrapped = false; let buffer = Buffer.alloc(0); let tls;
    const inner = new Duplex({ read() {}, write(chunk, _, done) { socket.write(wrapped ? packet(0x12, chunk) : chunk, done); } });
    const login = (d) => { if (d[0] === 0x10) { seen.secret = true; socket.destroy(); } };
    socket.on('close', () => inner.destroy()); inner.on('error', () => {});
    socket.on('data', (d) => {
      if (tls && !wrapped) { inner.push(d); return; }
      buffer = Buffer.concat([buffer, d]);
      while (buffer.length >= 8 && buffer.length >= buffer.readUInt16BE(2)) {
        const n = buffer.readUInt16BE(2); const [type, body] = [buffer[0], Buffer.from(buffer.subarray(8, n))]; buffer = buffer.subarray(n);
        if (type !== 0x12) { login(Buffer.from([type])); continue; }
        if (tls) { inner.push(body); continue; }
        // Version and encryption: 1 on, 2 not supported.
        socket.write(packet(0x04, Buffer.from([0, 0, 11, 0, 6, 1, 0, 17, 0, 1, 0xff, 16, 0, 0, 0, 0, 0, cert ? 1 : 2])));
        if (!cert) continue;
        wrapped = true; tls = new TLSSocket(inner, { isServer: true, maxVersion: 'TLSv1.2', ...cert }); tls.on('error', () => {});
        // The last flight of the server still goes out wrapped.
        tls.on('secure', () => { seen.tls = true; setImmediate(() => { wrapped = false; if (buffer.length) { inner.push(buffer); buffer = Buffer.alloc(0); } }); }); tls.on('data', login);
      }
    });
  },
};

async function meet(stack, engine, name, host, ca) {
  const cert = name && { key: pem(`${name}.key`), cert: pem(`${name}.crt`) }; const seen = { tls: false, secret: false }; const open = new Set();
  const server = createServer((s) => { open.add(s); s.on('error', () => {}); servers[engine](s, cert, seen); });
  await new Promise((r) => { server.listen(0, '127.0.0.1', r); });
  const run = stack.start('tool-alone', { DR_BUILD: '1.5.1', DR_USER: 'someone', DR_PASSWORD: 'secret', DR_HOST: host, DR_PORT: String(server.address().port), DR_DB_CA: ca });
  const timer = setTimeout(() => run.p.kill('SIGKILL'), 40000); const { code, out } = await run.done; clearTimeout(timer);
  for (const s of open) s.destroy(); server.close();
  return { ...seen, code, out };
}

// certificate of the server, host, CA file, whether the client may log in
const LOOKALIKE = 'localhost.'; // the same machine, by a name that is not one of the three
const cases = [
  ['loopback needs no CA file', 'server', '127.0.0.1', '', true],
  ['loopback without TLS, as in a test container', null, '127.0.0.1', '', true, ['sqlserver']],
  ['another name, no CA file: a certificate from an unknown CA is refused', 'server', LOOKALIKE, '', false],
  ['another name, a server without TLS is refused', null, LOOKALIKE, '', false],
  ['the CA of the server: accepted', 'server', '127.0.0.1', CA, true, ['sqlserver']],
  ['another CA: refused', 'server', '127.0.0.1', OTHER, false, ['sqlserver']],
  ['the right CA, a certificate for another name: refused', 'elsewhere', '127.0.0.1', CA, false, ['sqlserver']],
  // SqlClient has no option for it, so the program stops. The case on Linux, where .NET reads SSL_CERT_FILE, is E0.
  ['a CA file for SqlClient is refused, not ignored', 'server', '127.0.0.1', CA, false, ['postgres', 'mongodb']],
];
let failed = 0; let passed = 0;
for (const engine of process.argv.slice(2)) {
  for (const stack of stacks(engine)) {
    for (const [name, cert, host, ca, allowed, not = []] of cases) {
      if (not.includes(engine)) continue;
      const r = await meet(stack, engine, cert, host, ca); const said = r.out.split('\n')[0].slice(0, 200);
      try {
        assert.equal(r.secret, allowed, r.secret ? 'the client went on to log in' : 'the client did not log in'); if (allowed && ca) assert.ok(r.tls, 'without TLS');
        if (!allowed) { assert.notEqual(r.code, 0); if (cert) assert.match(r.out, /certificate|SSL handshake|pre-login handshake|SqlClient takes no CA file/, 'refused for another reason'); }
        passed += 1; console.log(`PASS ${stack.name} TLS ${name}${allowed ? '' : `\n     exit ${r.code}: ${said}`}`);
      } catch (e) { failed += 1; console.log(`FAIL ${stack.name} TLS ${name}: ${e.message.split('\n')[0]}\n     exit ${r.code}: ${said}`); }
    }
  }
}
console.log(`TLS: ${passed} passed, ${failed} failed`); stopAll(); process.exit(failed || !passed ? 1 : 0);
