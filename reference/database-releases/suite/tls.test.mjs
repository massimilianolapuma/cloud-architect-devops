// L6 of `task db-releases:check`: when a client may skip the check of the server's certificate. The rule
// alone, in the three languages, with no driver: what the drivers do with it is in tls-wire.mjs.
import { after, test } from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync, spawnSync } from 'node:child_process';
import { chmodSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';

const at = (p) => fileURLToPath(new URL(p, import.meta.url));
const dir = mkdtempSync(join(tmpdir(), 'dbrel-tls-')); after(() => rmSync(dir, { recursive: true, force: true }));
const LOOPBACK = ['127.0.0.1', '::1', 'localhost'];
const OTHERS = ['db.example.com', 'shared-rw.data.svc.cluster.local', '10.0.0.7',
  // Look-alikes: a prefix, a substring, another spelling, a list of hosts, an address inside another.
  '127.0.0.1.example.com', 'localhost.example.com', 'example.com.localhost', '127.0.0.1-db', '127.0.0.11', '127.0.0.2', '127.1', '0.0.0.0', 'localhost.', 'LOCALHOST', ' 127.0.0.1', '127.0.0.1 ',
  '127.0.0.1,db.example.com', 'db.example.com,127.0.0.1', '127.0.0.1@db.example.com', '127.0.0.1:5432', '::1.example.com', '[::1]', '::11', '::ffff:127.0.0.1', '', '\n127.0.0.1', '127.0.0.1\n'];
const CA = '/ca/ca.crt';

const PY = 'import json, sys; sys.path.insert(0, sys.argv[1]); import tls; print(json.dumps([tls.options(h, ca) for h, ca in json.load(sys.stdin)]))';
const languages = {
  python: {
    ask: (q) => JSON.parse(execFileSync('python3', ['-B', '-c', PY, at('../python')], { input: JSON.stringify(q), encoding: 'utf8' })),
    system: { sslmode: 'verify-full', sslrootcert: 'system' }, own: { sslmode: 'verify-full', sslrootcert: CA }, open: { sslmode: 'prefer' },
  },
  typescript: {
    ask: async (q) => { const { options } = await import('../typescript/tls.ts'); return q.map(([h, ca]) => options(h, ca)); },
    system: { tls: true, tlsAllowInvalidCertificates: false, tlsAllowInvalidHostnames: false }, own: { tls: true, tlsAllowInvalidCertificates: false, tlsAllowInvalidHostnames: false, tlsCAFile: CA }, open: { tls: false },
  },
  dotnet: {
    ask: (q) => {
      execFileSync('dotnet', ['build', at('tls-dotnet/Rule.csproj'), '-v', 'quiet', '--nologo', '--artifacts-path', join(dir, 'build'), '-o', join(dir, 'out')], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] });
      return JSON.parse(execFileSync('dotnet', [join(dir, 'out/Rule.dll')], { input: JSON.stringify(q), encoding: 'utf8' }));
    },
    system: { verify: true, ca: null }, own: { verify: true, ca: CA }, open: { verify: false, ca: null },
  },
};
const questions = [...LOOPBACK, ...OTHERS].flatMap((h) => [[h, ''], [h, CA]]);
for (const [language, { ask, system, own, open }] of Object.entries(languages)) {
  test(`L6 ${language}: every host but the three loopback names is verified, with or without a CA file; a CA file is used on loopback too`, async () => {
    const answers = await ask(questions);
    for (const [i, [host, ca]] of questions.entries()) assert.deepEqual(answers[i], ca ? own : LOOPBACK.includes(host) ? open : system, `${JSON.stringify(host)}, CA file ${JSON.stringify(ca)}`);
  });
}

test('L6 the copy on PostgreSQL gives the same rule to psql and to pg_dump', () => {
  const log = join(dir, 'log'); const stub = join(dir, 'stub');
  writeFileSync(stub, `#!/bin/sh\nprintf '%s\\n' "$*" >> "${log}"\ncase "$1" in psql) echo 1 ;; *) exit 1 ;; esac\n`); chmodSync(stub, 0o755);
  const asked = (host, ca) => {
    writeFileSync(log, ''); const { PGHOST: _, DR_DB_CA: __, ...clean } = process.env;
    spawnSync('bash', [at('../gate/pg-copy.sh'), '1.9.1', '1', dir], { env: { ...clean, DR_DB: 'tenant_x', PG_RUN: stub, ...(host === undefined ? {} : { PGHOST: host }), DR_DB_CA: ca } });
    const lines = readFileSync(log, 'utf8').trim().split('\n'); assert.ok(lines.some((l) => l.startsWith('pg_dump ')) && lines.some((l) => l.startsWith('psql ')), 'both tools were called'); return lines;
  };
  for (const [host, ca, want] of [['127.0.0.1', '', 'sslmode=prefer'], ['127.0.0.1', CA, `sslmode=verify-full sslrootcert=${CA}`], ['db.example.com', '', 'sslmode=verify-full sslrootcert=system'], ['127.0.0.1.example.com', '', 'sslmode=verify-full sslrootcert=system'], ['db.example.com', CA, `sslmode=verify-full sslrootcert=${CA}`], [undefined, '', 'sslmode=verify-full sslrootcert=system']]) {
    for (const l of asked(host, ca)) assert.ok(l.includes(` ${want}`), `${host}, CA file "${ca}": ${l}`);
  }
});
