// L6 to L9 of `task db-releases:check`, alone and with no driver. L6, L7 and L9 are rules that the three languages share.
// L6: when a client may skip the check of the server's certificate; what the drivers do with it is in tls-wire.mjs.
// L7: the name of a release's login, which no other tenant can have.
// L9: who gets rights at the end of a run: nobody while the login of the run's own release is missing.
// L8: the .NET migrator takes a right on every object on which it gives one. It reads the SQL and does not run it:
// that the login can then be dropped is a case of E2 in cases.mjs, on the engines.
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

const python = (code, q) => JSON.parse(execFileSync('python3', ['-B', '-c', `import json, sys; sys.path.insert(0, sys.argv[1])\n${code}`, at('../python')], { input: JSON.stringify(q), encoding: 'utf8' }));
let built; // the .NET program, once for all the tests
const dotnet = (rule, q) => {
  built ??= execFileSync('dotnet', ['build', at('rules-dotnet/Rule.csproj'), '-v', 'quiet', '--nologo', '--artifacts-path', join(dir, 'build'), '-o', join(dir, 'out')], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] });
  return JSON.parse(execFileSync('dotnet', [join(dir, 'out/Rule.dll'), rule], { input: JSON.stringify(q), encoding: 'utf8' }));
};
const languages = {
  python: {
    ask: (q) => python('import tls; print(json.dumps([tls.options(h, ca) for h, ca in json.load(sys.stdin)]))', q),
    system: { sslmode: 'verify-full', sslrootcert: 'system' }, own: { sslmode: 'verify-full', sslrootcert: CA }, open: { sslmode: 'prefer' },
  },
  typescript: {
    ask: async (q) => { const { options } = await import('../typescript/tls.ts'); return q.map(([h, ca]) => options(h, ca)); },
    system: { tls: true, tlsAllowInvalidCertificates: false, tlsAllowInvalidHostnames: false }, own: { tls: true, tlsAllowInvalidCertificates: false, tlsAllowInvalidHostnames: false, tlsCAFile: CA }, open: { tls: false },
  },
  dotnet: {
    ask: (q) => dotnet('tls', q),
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

// The owners of tenants whose names begin alike. An id has no two hyphens in a row, so an owner has no "__".
const OWNERS = ['tenant_acme', 'tenant_acme_corp', 'tenant_acme_1_6', 'tenant_acme_r_1_6', `tenant_${'a'.repeat(30)}`];
const RELEASES = ['1.6', '0.1', '10.0', '9999.9999']; const NOT_RELEASES = ['', '1', '1.6.1', '1.6\n', ' 1.6', '01.6', '1.06', '1_6', '1.6-db', '12345.1', 'a.b', '\u0661.\u0666', '1.6__r_1.7', '-1.6'];
const naming = {
  python: { login: (q) => python('import names\ndef f(o, r):\n    try: return names.login(o, r)\n    except ValueError: return None\nprint(json.dumps([f(o, r) for o, r in json.load(sys.stdin)]))', q), release: (q) => python('import names; print(json.dumps([names.release_of(o, n) for o, n in json.load(sys.stdin)]))', q) },
  typescript: { login: async (q) => { const n = await import('../typescript/names.ts'); return q.map(([o, r]) => { try { return n.login(o, r); } catch { return null; } }); }, release: async (q) => { const n = await import('../typescript/names.ts'); return q.map(([o, l]) => n.releaseOf(o, l)); } },
  dotnet: { login: (q) => dotnet('login', q), release: (q) => dotnet('release', q) },
};
for (const [language, { login, release }] of Object.entries(naming)) {
  test(`L7 ${language}: the login of a release is read back by its own tenant and by no other, and only a release number makes a name`, async () => {
    const pairs = OWNERS.flatMap((o) => RELEASES.map((r) => [o, r])); const names = await login(pairs);
    assert.deepEqual(names, pairs.map(([o, r]) => `${o}__r_${r.replace('.', '_')}`)); assert.ok(names.every((n) => n.length <= 63), 'the limit of PostgreSQL');
    assert.equal(new Set([...names, ...OWNERS]).size, names.length + OWNERS.length);
    assert.deepEqual(await login(NOT_RELEASES.map((r) => ['tenant_acme', r])), NOT_RELEASES.map(() => null));
    assert.deepEqual(await login([['tenant_acme__r_1_6', '1.7'], ['tenant_', '1.6'], ['', '1.6'], ['tenant_acme\n', '1.6']]), [null, null, null, null], 'an owner that no tenant has');
    const seen = OWNERS.flatMap((o) => [...names, ...OWNERS].map((n) => [o, n])); const own = new Map(names.map((n, i) => [n, pairs[i]]));
    assert.deepEqual(await release(seen), seen.map(([o, n]) => (own.get(n)?.[0] === o ? own.get(n)[1] : null)));
    const odd = ['tenant_acme_1_6', 'tenant_acme__r_1_6\n', 'tenant_acme__r_1_6_7', 'tenant_acme__r_1', 'tenant_acme__r_01_6', 'xtenant_acme__r_1_6', 'tenant_acme__r_1_6__r_1_7', 'TENANT_ACME__R_1_6']; assert.deepEqual(await release(odd.map((n) => ['tenant_acme', n])), odd.map(() => null));
  });
}

// "SCHEMA app, release" is two objects; a right on a column goes with those on its table.
const objects = (statements, verb, to) => new Set(statements.flatMap((s) => {
  const m = new RegExp(`^${verb} (?:.+ )?ON (SCHEMA )?(.+) ${to} \\S+$`).exec(s); assert.ok(m, `not a ${verb}: ${s}`);
  return m[2].replace(/["[\]]/g, '').split(', ').map((o) => `${m[1] ?? ''}${o}`);
}));
for (const [engine, contract] of [['postgres', 'postgres.sql'], ['sqlserver', 'sqlserver.sql']]) {
  test(`L8 dotnet, ${engine}: a login that is shut out keeps no right on an object on which it was given one`, () => {
    const tables = [...readFileSync(at(`../contract/${contract}`), 'utf8').matchAll(/^CREATE TABLE (?:IF NOT EXISTS )?release\.(\w+)/gm)].map((m) => m[1]);
    const [{ give, take }] = dotnet('rights', [[engine, 'tenant_acme__r_1_5', ...new Set([...tables, 'applied'])]]); // on .NET EF Core makes the list itself
    const [given, taken] = [objects(give, 'GRANT', 'TO'), objects(take, 'REVOKE ALL', 'FROM')]; assert.ok(given.has('app.item') && given.has('release.started'));
    assert.deepEqual([...given].filter((o) => !taken.has(o)), []);
  });
}

test('L8 dotnet, postgres: on a new database, before the first table, the schema app is not named: it is not there', () => {
  const [{ take }] = dotnet('rights-before', [['postgres', 'tenant_acme__r_1_5', 'state', 'started']]); assert.ok(take.some((s) => / ON SCHEMA release FROM /.test(s)));
  assert.deepEqual(take.filter((s) => /\bapp\b/.test(s)), []);
});

const receiving = {
  python: (q) => python('import names; print(json.dumps([names.receivers(*x) for x in json.load(sys.stdin)]))', q),
  typescript: async (q) => { const n = await import('../typescript/names.ts'); return q.map((x) => n.receivers(...x)); },
  dotnet: (q) => dotnet('receivers', q.map(([owner, own, releases, there]) => [owner, own, releases.map((r) => r ?? '').join(','), there.join(',')])),
};
for (const [language, ask] of Object.entries(receiving)) {
  test(`L9 ${language}: without the login of the own release nobody gets rights; another release without a login is passed over`, async () => {
    const login = (r, owner = 'tenant_acme') => `${owner}__r_${r.replace('.', '_')}`; const run = (own, releases, there) => ['tenant_acme', own, releases, there];
    const [l5, l6] = [login('1.5'), login('1.6')];
    assert.deepEqual(await ask([
      run('1.6', ['1.6', '1.5'], [l5]), run('1.6', ['1.6', null], []), run('1.5', ['1.6', '1.5'], [l6]), // its own is missing: a move forward, a new tenant, a way back
      run('1.6', ['1.6', '1.5'], [l5, login('1.6', 'tenant_acme_corp'), 'tenant_acme_1_6']), // the names of others are not its own
      run('1.6', ['1.6', '1.5'], [l6, l5]), run('1.6', ['1.6', null], [l6]), run('1.6', ['1.6', '1.5'], [l6]), // the one before is missing: no error
      run('1.6', ['1.6'], [l5, l6]), // 1.5 is shut out
    ]), [null, null, null, null, { give: [l6, l5], lacking: [] }, { give: [l6], lacking: [] }, { give: [l6], lacking: ['1.5'] }, { give: [l6], lacking: [] }]);
  });
}
