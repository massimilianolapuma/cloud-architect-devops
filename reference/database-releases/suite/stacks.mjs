// The four pairs of language, tool and engine, and what differs between them in a test.
import { execFileSync, spawn } from 'node:child_process';
import { once } from 'node:events';
import { readdirSync, unlinkSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { Stack } from './harness.mjs';

const ROOT = fileURLToPath(new URL('..', import.meta.url));
const STATE = process.env.DR_STATE; const env = (db, admin, more = {}) => ({ DR_ROOT: ROOT, DR_DB: db, DR_ADMIN: admin, DR_COPIES: '', DR_LOCK_PAUSE: '2', ...more });
const PODMAN = ['--connection', 'cad', 'exec', '-i'];
const sql = (q) => ({ op: 'sql', sql: q });
const tamper = (schema, name) => ({
  'the pair': sql("UPDATE release.state SET newest = '1.5'"), 'the log': sql("INSERT INTO release.log (release, build, attempt, direction, result) VALUES ('1.7', '1.7.0', 1, 'forward', 0)"),
  'the list': sql('DELETE FROM release.applied'), 'the backfill': sql("UPDATE release.backfill SET status = 'complete'"), 'who is shut out': sql('DELETE FROM release.shut'),
  'the copies': sql("INSERT INTO release.copies (object, build, attempt, place, sha256, expires) VALUES ('code', '1.9.1', 1, 'x', 'x', '2027-01-01')"),
  'the values kept aside': sql(name === 'sqlserver' ? 'UPDATE release.kept_code SET settled = 1' : 'UPDATE release.kept_code SET settled = true'), 'the start of another release': sql("INSERT INTO release.started (login, build) VALUES ('someone', '1.7.0')"),
  'its start row again': sql('DELETE FROM release.started'), 'a table': sql(`DROP TABLE ${schema}.item`), 'a column': sql(`ALTER TABLE ${schema}.item ADD x int`),
});
const reads = ['state', 'applied', 'backfill', 'copies'].map((t) => sql(`SELECT count(*) FROM release.${t}`));
const clear = (dir) => readdirSync(dir).forEach((f) => unlinkSync(join(dir, f)));
async function script(name, args, more) {
  const p = spawn('bash', [join(ROOT, 'gate', name), ...args], { env: { ...process.env, ...more } }); let out = '';
  for (const s of [p.stdout, p.stderr]) s.on('data', (d) => { out += d; });
  const [code] = await once(p, 'close'); return { code, out: out.trim() };
}

function postgres(name, argv, more) {
  const db = `tenant_${name.toLowerCase().replace(/-/g, "_")}`; const box = 'cad-dbrel-postgres';
  return new Stack(name, argv, env(db, 'postgres', { DR_ENGINE: 'postgres' }), {
    denied: /42501/, keepsHolder: /2BP01/, serves: true, untrusted: /certificate|SSL/, invalidIndex: true, duplicate: /23505/, tamper: { ...tamper('app'), 'a right for itself': sql(`GRANT ${db} TO ${db}__r_1_6`) }, reads, kills: [['1.6.1', 'number'], ['1.6.2', 'fix']],
    copy(build, attempt, dir, x) { this.env.DR_COPIES = dir; return script('pg-copy.sh', [build, attempt, dir], { DR_DB: db, PGUSER: `backup_${db}`, PGPASSWORD: process.env.DR_PASSWORD, PGHOST: '127.0.0.1', PG_RUN: `podman ${PODMAN.join(' ')} -e PGUSER -e PGPASSWORD -e PGHOST ${box}`, ...x }); },
    loseCopies: async (dir) => clear(dir),
    async readCopy(dir) {
      const f = readdirSync(dir).at(-1);
      const text = execFileSync('bash', ['-c', `podman ${PODMAN.join(' ')} ${box} pg_restore --data-only -f - < "$1"`, 'x', join(dir, f)], { encoding: 'utf8' });
      const [, cols, body] = /COPY app\.item \(([^)]*)\) FROM stdin;\n([\s\S]*?)\\\./.exec(text); const at = cols.split(', ').indexOf('code');
      return body.trim().split('\n').map((l) => [l.split('\t')[0], l.split('\t')[at]]).sort();
    },
    ...more,
  });
}
// The published .NET program on Linux, in the network and with the names of the server's container.
const linuxDotnet = (box, certs, more) => ['podman', '--connection', 'cad', 'run', '--rm', '-i', '--name', 'cad-dbrel-client', '--replace', '--network', `container:${box}`, '-v', `${STATE}/dotnet:/app:ro`, '-v', `${certs}:/certs:ro`, '-v', `${ROOT}:/dr:ro`, '-e', 'DR_PASSWORD',
  ...Object.entries({ ...more, DR_ROOT: '/dr', DR_PORT: '1433' }).flatMap(([k, v]) => ['-e', `${k}=${v}`]), process.env.DOTNET_IMAGE, 'dotnet', '/app/Dbrel.dll'];
function sqlserver(name, argv) {
  const db = 'tenant_net_efcore'; const box = 'cad-dbrel-sqlserver';
  const x = { ...tamper('app', 'sqlserver'), 'a right for itself': sql(`ALTER ROLE db_owner ADD MEMBER ${db}__r_1_6`) };
  return new Stack(name, argv, env(db, 'sa', { DR_ENGINE: 'sqlserver' }), {
    denied: /^(229|230|916|4060|18456):/, untrusted: /pre-login handshake|certificate|SSL/, linux: (certs, more) => linuxDotnet(box, certs, { ...env(db, 'sa', { DR_ENGINE: 'sqlserver' }), ...more }), tamperDenied: /^(229|230|547|3701|4902|1088|15151|15247):/, duplicate: /^(2601|2627):/, tamper: x, reads, toolBackIsQuiet: true, kills: [['1.6.1', 'number'], ['1.6.2', 'fix']],
    copy(build, attempt, dir, more) { this.env.DR_COPIES = dir; return script('mssql-copy.sh', [build, attempt, dir], { DR_DB: db, SQLCMDPASSWORD: process.env.DR_PASSWORD, BOX: box, ...more }); },
    loseCopies: async (dir) => clear(dir),
    async readCopy() { return script('mssql-copy.sh', ['--read'], { DR_DB: db, SQLCMDPASSWORD: process.env.DR_PASSWORD, BOX: box }).then(({ out }) => out.split('\n').map((l) => l.trim().split('|'))); },
  });
}
function mongodb(name, argv) {
  const db = 'tenant_typescript'; const box = 'cad-dbrel-mongodb'; const raw = (cmd) => ({ op: 'raw', cmd }); const write = (c, u) => raw({ update: c, updates: [{ q: {}, u, upsert: true }] });
  const more = () => ({ DR_DB: db, DR_PASSWORD: process.env.DR_PASSWORD, MG_RUN: `podman ${PODMAN.join(' ')} -e DR_PASSWORD ${box}` });
  return new Stack(name, argv, env(db, 'root', { DR_MODULES: `${STATE}/node`, DR_LEASE_SECONDS: '4' }), {
    denied: /^13:/, untrusted: /certificate|SSL|TLS/i, duplicate: /^11000:/, toolBackIsQuiet: true, kills: [['1.6.1', 'number'], ['1.6.2', 'fix']], unlock: () => new Promise((r) => { setTimeout(r, 4500); }), blocked: '1.6.1',
    // Not here: the start row of another release. MongoDB has no rule that ties a field to the user who writes it.
    tamper: { 'the pair': write('release_state', { $set: { newest: '1.5' } }), 'the log': raw({ insert: 'release_log', documents: [{ release: '1.7', result: 0 }] }), 'the list': raw({ insert: 'changelog', documents: [{ fileName: 'x' }] }), 'the backfill': write('release_backfill', { $set: { status: 'complete' } }), 'who is shut out': raw({ delete: 'release_shut', deletes: [{ q: {}, limit: 0 }] }),
      'the copies': raw({ insert: 'release_copies', documents: [{ object: 'code' }] }), 'the values kept aside': write('release_kept', { $set: { settled: true } }), 'its start row again': raw({ delete: 'release_started', deletes: [{ q: {}, limit: 0 }] }), 'a collection': raw({ drop: 'item' }), 'an index': raw({ dropIndexes: 'item', index: 'ux_item_code' }), 'a right for itself': raw({ grantRolesToUser: `${db}__r_1_6`, roles: ['dbOwner'] }) },
    reads: ['release_state', 'changelog', 'release_backfill', 'release_copies'].map((c) => raw({ find: c })),
    copy(build, attempt, dir, x) { this.env.DR_COPIES = dir; return script('mongo-copy.sh', [build, attempt, dir], { ...more(), ...x }); },
    loseCopies: async (dir) => clear(dir),
    async readCopy(dir) { return JSON.parse((await script('mongo-copy.sh', ['--read', join(dir, readdirSync(dir).at(-1))], more())).out.split('\n').at(-1)); },
  });
}
export function stacks(engine) {
  const python = [`${STATE}/python/bin/python`, join(ROOT, 'python/dbrel.py')]; const dotnet = ['dotnet', `${STATE}/dotnet/Dbrel.dll`];
  if (engine === 'postgres') return [postgres('Python-Alembic', python, { toolBackIsQuiet: false }), postgres('NET-EFCore', dotnet, { toolBackIsQuiet: true })];
  if (engine === 'sqlserver') return [sqlserver('NET-EFCore-SQLServer', dotnet)];
  if (engine === 'mongodb') return [mongodb('TypeScript-migrate-mongo', [process.execPath, '--disable-warning=ExperimentalWarning', join(ROOT, 'typescript/dbrel.ts')])];
  throw new Error(`no stack for ${engine}`);
}
