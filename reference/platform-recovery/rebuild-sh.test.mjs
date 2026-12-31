// rebuild.sh as a person calls it, with a store in this process: S3 over HTTPS as far as the incident file needs it.
// podman, kubectl, helm and minikube are programs of the test, first in its PATH; nothing here reaches a machine.
import test, { after, before } from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync, spawn, spawnSync } from 'node:child_process';
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:https';
import { tmpdir } from 'node:os';
import { join } from 'node:path';

const here = import.meta.dirname, dir = mkdtempSync(join(tmpdir(), 'rb-')), state = join(dir, 'cad-pr'), objects = new Map();
let server, down = false;
before(async () => {
  mkdirSync(join(state, 'store'), { recursive: true }); mkdirSync(join(dir, 'bin'));
  execFileSync('openssl', ['req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-days', '2', '-keyout', join(dir, 'k'), '-out', join(state, 'store/ca.crt'), '-subj', '/CN=localhost', '-addext', 'subjectAltName=IP:127.0.0.1'], { stdio: 'ignore' });
  server = createServer({ key: readFileSync(join(dir, 'k')), cert: readFileSync(join(state, 'store/ca.crt')) }, (q, a) => {
    const url = new URL(q.url, 'https://x'), key = decodeURIComponent(url.pathname).replace(/^\/(evidence|archive)\/?/, ''), parts = [];
    q.on('data', (p) => parts.push(p)); q.on('end', () => {
      if (down) { a.writeHead(503); return a.end('<Error><Code>SlowDown</Code></Error>'); }
      if (q.method === 'PUT') { const taken = q.headers['if-none-match'] === '*' && objects.has(key); if (!taken) objects.set(key, Buffer.concat(parts).toString()); a.writeHead(taken ? 412 : 200); return a.end(taken ? '<Error><Code>PreconditionFailed</Code></Error>' : ''); }
      if (key) { a.writeHead(objects.has(key) ? 200 : 404); return a.end(objects.get(key) ?? ''); }
      a.end(`<R><IsTruncated>false</IsTruncated>${[...objects.keys()].filter((k) => k.startsWith(url.searchParams.get('prefix'))).sort().map((k) => `<Contents><Key>${k}</Key></Contents>`).join('')}</R>`);
    });
  });
  await new Promise((r) => server.listen(0, '127.0.0.1', r));
  writeFileSync(join(state, 'store/port'), String(server.address().port)); for (const u of ['incidents', 'opener']) writeFileSync(join(state, `store/${u}.json`), '{"ak":"a","sk":"s"}');
  for (const [name, text] of Object.entries({
    podman: 'case "$*" in "machine list"*) echo "cad true" ;; "machine inspect"*) echo true ;; esac; exit 0',
    // One StatefulSet, in a file, and servers that are healthy; helm waits while the test has something to do.
    kubectl: String.raw`echo "$*" >> "$TMPDIR/kubectl"; sts="$TMPDIR/sts"; write() { jq "$1 | .metadata.resourceVersion |= (tonumber + 1 | tostring)" "$sts" > "$sts.$$"; mv "$sts.$$" "$sts"; }
case "$*" in *current-context*) echo none ;; *"get clusters"*) [ -e "$TMPDIR/healthy" ] && printf "Cluster in healthy state/1" ;; *kube-system*) printf uid ;; *"annotate namespace"*) ;; *"get secret openbao-tls"*) ;; *"apply --server-side"*bootstrap*) cat > /dev/null ;;
  *"get statefulset"*) cat "$sts" ;; *"get pod openbao-0"*) [ "$(jq .spec.replicas "$sts")" = 0 ] || echo pod/openbao-0 ;;
  *annotate*) write ".metadata.annotations[\"cad.recovery/try\"] = \"$(sed -E 's/.*try=([0-9a-z]*).*/\1/' <<<"$*")\"" ;; *scale*) write ".spec.replicas = 0" ;; *) exit 1 ;; esac`,
    helm: 'touch "$TMPDIR/held"; for i in $(seq 1 200); do [ -e "$TMPDIR/hold" ] || break; sleep 0.1; done; exit 1', minikube: 'exit 1',
  })) { writeFileSync(join(dir, 'bin', name), `#!/bin/bash\n${text}\n`); chmodSync(join(dir, 'bin', name), 0o755); }
});
after(() => server.close());
// The function `strangers` of rebuild.sh with the rule of rebuild.mjs and a server that is a list: { databases, roles, rights: { role: [databases] }, owns: { role: [databases] } }.
// As PostgreSQL does it: no connection to a database that is gone, no role dropped that has a right anywhere, and the rights in a database go with it.
function strangers(pg, say, rows = []) {
  const at = mkdtempSync(join(dir, 'pg-')); writeFileSync(join(at, 'pg.json'), JSON.stringify(pg));
  writeFileSync(join(at, 'sql.mjs'), String.raw`import { readFileSync, writeFileSync, appendFileSync } from 'node:fs';
const [f, db] = process.argv.slice(2), pg = JSON.parse(readFileSync(f)), q = readFileSync(0, 'utf8'), name = /"([^"]+)"|rolname = '([^']+)'/.exec(q)?.slice(1).find(Boolean);
const no = (m) => { console.error('psql: ' + m); process.exit(2); };
if (db !== 'postgres' && !pg.databases.includes(db)) no('FATAL: database "' + db + '" does not exist');
if (q.includes('json_agg(x)')) console.log(JSON.stringify([...pg.databases.map((name) => ({ kind: 'database', name })), ...pg.roles.map((name) => ({ kind: 'role', name }))]));
else if (q.includes('pg_shdepend')) console.log((pg.owns?.[name] ?? []).filter((d) => d === db).length);
else { appendFileSync(f + '.did', db + ': ' + q.trim() + '\n');
  const without = (list, x) => (list ?? []).filter((y) => y !== x);
  if (q.startsWith('DROP OWNED')) { pg.rights[name] = without(pg.rights[name], db); if (pg.owns?.[name]) pg.owns[name] = without(pg.owns[name], db); }
  if (q.startsWith('DROP DATABASE')) { pg.databases = without(pg.databases, name); for (const l of [pg.rights, pg.owns ?? {}]) for (const r of Object.keys(l)) l[r] = without(l[r], name); }
  if (q.startsWith('DROP ROLE')) { if (pg.rights[name]?.length || pg.owns?.[name]?.length) no('ERROR: role "' + name + '" cannot be dropped because some objects depend on it'); pg.roles = without(pg.roles, name); }
  writeFileSync(f, JSON.stringify(pg)); }`);
  const file = { incident: 'I', extras: Object.entries(say).map(([name, say]) => ({ name, say })) };
  const r = spawnSync('bash', ['-c', `set -euo pipefail
fail() { echo "FAIL $*" >&2; exit 1; }; note() { :; }; still() { :; }
sql() { node "$AT/sql.mjs" "$AT/pg.json" "$3"; }
registry_rows() { printf '%s' "$ROWS"; }
rules() { shift; node --input-type=module -e 'const { extras } = await import(process.env.RULES); console.log(JSON.stringify(extras(...process.argv.slice(1).map((x) => JSON.parse(x)))))' "$@"; }
eval "$(awk '/^strangers\\(\\) \\{/ { p = 1 } p { print } p && /^\\}/ { exit }' "$REBUILD")"
strangers; echo "$STRANGERS"`], { encoding: 'utf8', env: { ...process.env, AT: at, FILE: JSON.stringify(file), ROWS: JSON.stringify(rows), RULES: join(here, 'rebuild.mjs'), REBUILD: join(here, 'rebuild.sh') } });
  return { code: r.status, out: r.stdout.trim(), err: r.stderr, pg: JSON.parse(readFileSync(join(at, 'pg.json'), 'utf8')), did: existsSync(join(at, 'pg.json.did')) ? readFileSync(join(at, 'pg.json.did'), 'utf8') : '' };
}
const all = (...names) => Object.fromEntries(names.map((n) => [n, 'remove']));
test('two purged tenants that had logins are removed, databases, owners and logins', () => {
  const names = ['tenant_gone', 'tenant_gone__r_1_7', 'tenant_gone__r_1_8', 'tenant_lost', 'tenant_lost__r_1_8'];
  const r = strangers({ databases: ['tenant_gone', 'tenant_lost'], roles: names, rights: { tenant_gone__r_1_7: ['tenant_gone'], tenant_gone__r_1_8: ['tenant_gone'], tenant_lost__r_1_8: ['tenant_lost'] } }, all(...names));
  assert.equal(r.code, 0, r.err); assert.deepEqual([r.pg.databases, r.pg.roles], [[], []]); assert.equal(r.out, '5 databases removed by order, 0 kept');
});
const living = [{ id: 'acme', state: 'ready', tier: 'standard', logins: ['1.8'], loginsLeave: null }], pg = (more) => ({ databases: ['tenant_acme'], roles: ['tenant_acme', 'tenant_acme__r_1_8', 'tenant_acme__r_1_6'], rights: { tenant_acme__r_1_8: ['tenant_acme'], tenant_acme__r_1_6: ['tenant_acme'] }, ...more });
test('a login that stands beside a living database loses its rights there and goes', () => {
  const r = strangers(pg(), all('tenant_acme__r_1_6'), living);
  assert.equal(r.code, 0, r.err); assert.deepEqual([r.pg.databases, r.pg.roles], [['tenant_acme'], ['tenant_acme', 'tenant_acme__r_1_8']]); assert.match(r.did, /^tenant_acme: DROP OWNED BY "tenant_acme__r_1_6"/m);
});
test('a login that owns something in a living database is not removed: DROP OWNED would delete that', () => {
  const r = strangers(pg({ owns: { tenant_acme__r_1_6: ['tenant_acme'] } }), all('tenant_acme__r_1_6'), living);
  assert.notEqual(r.code, 0); assert.match(r.err, /FAIL .*tenant_acme__r_1_6 owns something in tenant_acme/); assert.equal(r.did, ''); assert.ok(r.pg.roles.includes('tenant_acme__r_1_6'));
});
const run = (by, ...args) => new Promise((done) => {
  const p = spawn('bash', [join(here, 'rebuild.sh'), ...args], { env: { ...process.env, PATH: `${join(dir, 'bin')}:${process.env.PATH}`, TMPDIR: dir, REBUILD_BY: by, CAD_KEYS_DIR: join(dir, 'keys') } });
  let out = ''; p.stdout.on('data', (d) => { out += d; }); p.stderr.on('data', (d) => { out += d; }); p.on('close', (code) => done({ code, out }));
});
const file = (incident) => JSON.parse(objects.get([...objects.keys()].filter((k) => k.startsWith(`incidents/${incident}/`)).sort().at(-1)));
const lost = new Date(Date.now() - 60e3).toISOString();
const ok = (r) => { assert.equal(r.code, 0, r.out); return r.out; };
const no = (r, why) => { assert.equal(r.code, 3, r.out); assert.match(r.out, why); return r.out; };

test('an incident is opened, once', async () => {
  assert.match(ok(await run('Ada', 'INC-1', '1', lost, '15')), /^OK step 1: INC-1 opened by Ada/m); no(await run('Bea', 'INC-1', '1', lost, '15'), /open already/);
  no(await run('Ada', 'INC-2', '1', lost, '15', ''), /the intrusion: '' is not a date/); assert.match(ok(await run('Ada', 'INC-2', '1', lost, '15', lost)), /intrusion since/);
});
test('what people say, with quotes and spaces, arrives as they said it', async () => {
  ok(await run('Ada O\'Hara', 'INC-1', 'moment', lost)); ok(await run('Cleo', 'INC-1', 'accept', '30')); ok(await run('Cleo', 'INC-1', 'data', 'latest', 'it is "clean", we $LOOKED'));
  ok(await run('Cleo', 'INC-1', 'extra', 'tenant_x', 'stay', 'asked legal')); ok(await run('Cleo', 'INC-1', 'order', 'acme', '2', 'settings', 'file'));
  const f = file('INC-1'); assert.deepEqual([f.momentBy, f.gapAccepted, f.data.reason, f.extras[0].say, f.orders[0].from], ["Ada O'Hara", 30, 'it is "clean", we $LOOKED', 'stay', 'file']);
  no(await run('', 'INC-1', 'accept', '30'), /say the name/); no(await run('Cleo', 'INC-1', 'order', 'acme', '2', 'open', 'file'), /from where/);
});
test('ten people at the same moment: ten orders', async () => {
  const n = file('INC-1').orders.length; for (const r of await Promise.all(Array.from({ length: 10 }, (_, i) => run(`P${i}`, 'INC-1', 'order', 'acme', String(i + 1), 'suspend')))) ok(r);
  assert.equal(file('INC-1').orders.length, n + 10);
});
test('a step that is refused is on record as failed, and leaves nothing of the envelopes open', async () => {
  mkdirSync(join(state, 'opened/stick'), { recursive: true });
  no(await run('Ada', 'INC-1', '2'), /there is no archive in the store/);
  const s = file('INC-1').steps.at(-1); assert.equal(s.step, 2); assert.ok(s.failed); assert.ok(!existsSync(join(state, 'opened')));
  no(await run('Ada', 'INC-1', '4'), /step 2 has not ended/);
});
const setMark = (mark, replicas = 1) => writeFileSync(join(dir, 'sts'), JSON.stringify({ metadata: { resourceVersion: '1', annotations: { 'cad.recovery/try': mark } }, spec: { replicas } }));
const openbao = () => { const s = JSON.parse(readFileSync(join(dir, 'sts'), 'utf8')); return { mark: s.metadata.annotations['cad.recovery/try'], replicas: s.spec.replicas }; };
const put = (f) => objects.set([...objects.keys()].filter((k) => k.startsWith('incidents/INC-1/')).sort().at(-1), JSON.stringify(f));
const last9 = () => file('INC-1').steps.at(-1);
/** Bea's step 9 takes OpenBao and gets as far as helm; `then` happens; then helm fails and the step breaks off. */
async function step9(then) {
  put({ ...file('INC-1'), archive: { name: 'a', sha256: 'b' }, steps: [1, 2, 4, 6, 7, 8].map((step) => ({ step, by: 'Ada', at: lost, ended: lost })) });
  mkdirSync(join(state, 'opened/stick/openbao'), { recursive: true }); writeFileSync(join(state, 'opened/which'), 'a b\n');
  for (const [f, t] of [['name', 'openbao-1'], ['seal', 'static'], ['key-id', '1']]) writeFileSync(join(state, 'opened/stick/openbao', f), t);
  setMark('before'); writeFileSync(join(dir, 'healthy'), ''); writeFileSync(join(dir, 'hold'), ''); rmSync(join(dir, 'held'), { force: true });
  const step = run('Bea', 'INC-1', '9'); for (let i = 0; !existsSync(join(dir, 'held')); i++) { assert.ok(i < 200, 'the step did not reach helm'); await new Promise((r) => setTimeout(r, 50)); }
  assert.equal(openbao().mark, last9().id, 'the mark names the try'); await then(last9().id); rmSync(join(dir, 'hold')); const r = await step; assert.notEqual(r.code, 0, r.out); return r;
}
test('a step 9 that breaks off stops OpenBao, and is on record as failed', async () => {
  const r = await step9(async () => {}); assert.equal(openbao().replicas, 0, r.out); assert.ok(last9().failed);
});
test('a store that does not answer changes nothing of that: OpenBao is stopped', async () => {
  const r = await step9(async () => { down = true; }); down = false;
  assert.equal(openbao().replicas, 0, r.out); assert.match(r.out, /rebuild\.sh INC-1 dead 9/); assert.ok(!last9().failed); ok(await run('Cleo', 'INC-1', 'dead', '9', 'the store was away'));
});
test('called dead, and nobody has gone on: it still stops what it opened, and closes its envelopes', async () => {
  const r = await step9(async () => ok(await run('Cleo', 'INC-1', 'dead', '9', 'no answer')));
  assert.equal(openbao().replicas, 0, r.out); assert.match(r.out, /called dead by Cleo/); assert.ok(!existsSync(join(state, 'opened')));
});
for (const [what, more] of [['runs', {}], ['has ended', { ended: lost }]]) test(`called dead, and another try ${what}: its OpenBao is left alone`, async () => {
  const r = await step9(async () => { ok(await run('Cleo', 'INC-1', 'dead', '9', 'no answer')); const f = file('INC-1'); f.steps.push({ step: 9, by: 'Cleo', at: lost, id: 'cleo', saw: {}, ...more }); put(f); setMark('cleo'); });
  assert.deepEqual(openbao(), { mark: 'cleo', replicas: 1 }, r.out); assert.match(r.out, /belongs to another try/); assert.ok(!existsSync(join(state, 'opened')));
});
test('a step 9 that is refused before it takes OpenBao leaves the one that runs there alone', async () => {
  put({ ...file('INC-1'), steps: [1, 2, 4, 6, 7, 8].map((step) => ({ step, by: 'Ada', at: lost, ended: lost })) }); setMark('before');
  no(await run('Ada', 'INC-1', '9'), /not open on this computer/); assert.deepEqual(openbao(), { mark: 'before', replicas: 1 });
});
test('while a step runs nobody else begins, until somebody says that it is dead; handing over closes the envelopes', async () => {
  const f = file('INC-1'); f.steps.push({ step: 9, by: 'Bea', at: lost, id: 'x', saw: {} }); objects.set('incidents/INC-1/000950.json', JSON.stringify(f));
  no(await run('Ada', 'INC-1', '9'), /Bea began step 9 .* has not ended/); assert.match(ok(await run('Cleo', 'INC-1', 'dead', '9', 'her computer is gone')), /^OK step 9 is not running any more/m);
  ok(await run('Ada', 'INC-1', 'close')); assert.ok(!existsSync(join(state, 'opened'))); no(await run('Cleo', 'INC-1', '9'), /not open on this computer: step 2 first/); assert.match(ok(await run('Ada', 'INC-1', 'show')), /"incident": "INC-1"/);
});

// --- the sync windows: the platform's Applications and the products' are of two projects ---------------------------
/** Runs bash after lib.sh with functions taken out of a script. kc answers from the lines given; what it patches is kept, in order. */
function cluster(script, { from = {}, answers = '', files = ['acme', 'globex'] } = {}) {
  const d = mkdtempSync(join(tmpdir(), 'rb-w-'));
  const taken = Object.entries(from).flatMap(([f, names]) => names.map((n) => { const m = new RegExp(`^${n}\\(\\) \\{(?:.*\\}(?: #.*)?$|[^]*?^\\})`, 'm').exec(readFileSync(join(here, f), 'utf8')); assert.ok(m, `${f} has no ${n}`); return m[0]; })).join('\n');
  const r = spawnSync('bash', ['-c', `set -euo pipefail\nkubectl() { return 1; }; podman() { return 1; }\n. "${here}/lib.sh"\ntrap 'rc=$?; rm -rf "$WORK"; exit $rc' EXIT\nsleep() { :; }
until_ok() { local i; shift; for i in 1 2 3 4; do echo "$i" > "$TMPDIR/try"; if "$@"; then return 0; fi; done; return 1; }
git() { printf 'tenants/%s.yaml\\n' ${files.join(' ')}; }
kc() { case "$*" in *"patch appproject"*) sed -E 's/.*patch appproject ([a-z]*) .*"syncWindows":(.*)\\}\\}$/\\1 \\2/' <<<"$*" >> "$TMPDIR/did" ;; *"scale deployment/argocd-applicationset-controller"*) echo "controller \${*##*=}" >> "$TMPDIR/did" ;;
${answers}
  *) echo "not answered: $*" >&2; return 1 ;; esac; }
${taken}
${script}`], { encoding: 'utf8', env: { ...process.env, TMPDIR: d, CAD_KEYS_DIR: join(d, 'keys') } });
  const did = existsSync(join(d, 'did')) ? readFileSync(join(d, 'did'), 'utf8').trim().split('\n').map((l) => { const [who, ...rest] = l.split(' '); const w = rest.join(' '); return [who, w.startsWith('[') ? JSON.parse(w).map((x) => `${x.kind} ${x.applications.join(',')} ${x.manualSync}`).join(';') : w]; }) : [];
  return { code: r.status, out: r.stdout, err: r.stderr, did, dir: d };
}
const app = (id, product, sync = 'Synced', more = {}) => ({ metadata: { name: `tenant-${id}${product ? '--product' : ''}`, labels: { [product ? 'tenant.cad/product-of' : 'tenant.cad/id']: id } }, status: { sync: { status: sync }, ...more } });
const list = (...items) => JSON.stringify({ items });
const SETS = (two) => `*"get applicationsets"*) echo '${JSON.stringify({ items: (two ? ['tenants', 'tenants', 'products', 'products'] : ['tenants', 'tenants']).map((project) => ({ spec: { template: { spec: { project } } } })) })}' ;;`;
/** The platform's Applications at each try; the products'. */
const APPS = (tries, products) => `*"get applications"*tenant.cad/id*) case "$(cat "$TMPDIR/try" 2>/dev/null || echo 4)" in ${tries.map((t, i) => `${i + 1}${i === tries.length - 1 ? '*|*' : ''}) echo '${t}' ;;`).join(' ')} esac ;; *"get applications"*tenant.cad/product-of*) echo '${products}' ;;`;
const ALL = 'deny * false';
const FIRST = 'first_sync; echo "ended: $FIRST_SYNC"';

test('step 7 shuts both projects, and no Application is made before', () => {
  const r = cluster(`FINISHED=no; still() { :; }; part_operators() { :; }; archive_key_ids() { :; }; same() { :; }; secret_field() { :; }
part_argocd() { echo "argocd $*" >> "$TMPDIR/did"; }; part_registry_secret() { :; }; part_project() { echo "projects made" >> "$TMPDIR/did"; }
mkdir -p "$OPENED/archive/keys" "$OPENED/stick"; for n in release-writer-gpg release-writer-prod-gpg release-emergency-gpg; do echo '{"data":{"public-key":""}}' > "$OPENED/stick/$n.json"; : > "$OPENED/archive/keys/$n.asc"; done
AR="$OPENED/archive"; echo 'image/x sha256:1' > "$AR/images.txt"; step_7; echo "$SAID"`, { from: { 'rebuild.sh': ['step_7'] }, answers: `*apply*) cat > /dev/null ;; *"get applications"*) ;; *"get deployment argocd-applicationset"*) echo '{"spec":{"replicas":0},"status":{}}' ;; *"get pods"*) echo '{"items":[{"status":{"containerStatuses":[{"image":"image/x","imageID":"sha256:1"}]}}]}' ;;` });
  assert.equal(r.code, 0, r.err); assert.deepEqual(r.did, [['argocd', '--set applicationSet.replicas=0'], ['projects', 'made'], ['products', ALL], ['tenants', ALL]]); assert.match(r.out, /0 automatic syncs/);
});
test('step 14: the controller, then the project of the tenants, then that of the products', () => {
  const text = readFileSync(join(here, 'rebuild.sh'), 'utf8'); const step = /^step_14\(\) \{[^]*?^\}/m.exec(text)[0];
  const order = ['part_shared_ca', 'part_platform_repository', 'part_tenant_manager', 'argocd-applicationset-controller --replicas=1', 'first_sync', 'SAID='].map((w) => step.indexOf(w));
  assert.ok(order.every((x, i) => x > (order[i - 1] ?? 0)), JSON.stringify(order)); assert.doesNotMatch(step, /window /);
  const r = cluster(FIRST, { answers: SETS(true) + APPS([list(app('acme', false), app('globex', false))], list(app('acme', true), app('globex', true))) });
  assert.equal(r.code, 0, r.err); assert.deepEqual(r.did, [['tenants', 'null'], ['products', 'null']]);
  assert.match(r.out, /ended: 2 tenants and 2 products Synced/);
});
test('the products open one by one behind their tenants', () => {
  const late = app('globex', false, 'OutOfSync');
  const r = cluster(FIRST, { answers: SETS(true) + APPS([list(), list(app('acme', false), late), list(app('acme', false), app('globex', false))], list(app('acme', true), app('globex', true))) });
  assert.equal(r.code, 0, r.err);
  assert.deepEqual(r.did, [['tenants', 'null'], ['products', 'deny tenant-acme--product,tenant-globex--product false'], ['products', 'deny tenant-globex--product false'], ['products', 'null']]);
});
for (const [what, globex] of Object.entries({
  'is not Synced': app('globex', false, 'OutOfSync'), 'has a failed operation': app('globex', false, 'Synced', { operationState: { phase: 'Failed', message: 'why' } }),
  'has an error': app('globex', false, 'Synced', { conditions: [{ type: 'ComparisonError', message: 'why' }] }), 'has no Application': null,
})) test(`a tenant that ${what} keeps a window by name for its product, is reported, and holds up nobody`, () => {
  const apps = [app('acme', false), ...(globex ? [globex] : [])];
  // Its product is shut, so it is not waited for.
  const r = cluster(FIRST, { answers: SETS(true) + APPS([list(...apps)], list(app('acme', true), app('globex', true, 'OutOfSync'))) });
  assert.notEqual(r.code, 0); assert.deepEqual(r.did, [['tenants', 'null'], ['products', 'deny tenant-globex--product false']]);
  assert.match(r.err, /FAIL: the first sync did not end for globex.*every other product is open/s); assert.doesNotMatch(r.err, /did not end for .*acme/);
});
test('a product that is not Synced is named, and so is an Application without a file', () => {
  const both = list(app('acme', false), app('globex', false));
  const r = cluster(FIRST, { answers: SETS(true) + APPS([both], list(app('acme', true))) }); assert.notEqual(r.code, 0); assert.match(r.err, /products? .*globex/); assert.deepEqual(r.did.at(-1), ['products', 'null']);
  const more = cluster(FIRST, { files: ['acme'], answers: SETS(true) + APPS([both], list(app('acme', true))) }); assert.notEqual(more.code, 0); assert.match(more.err, /did not end for globex/);
});
test('one Application for both charts, as before the products had their own: nothing is waited for that cannot come', () => {
  const r = cluster(FIRST, { answers: SETS(false) + APPS([list(app('acme', false), app('globex', false))], list()) });
  assert.equal(r.code, 0, r.err); assert.match(r.out, /ended: 2 tenants Synced/); assert.deepEqual(r.did, [['tenants', 'null'], ['products', 'null']]);
});
test('a cluster that does not answer opens no product', () => {
  const r = cluster(FIRST, { answers: SETS(true) }); assert.notEqual(r.code, 0); assert.deepEqual(r.did, [['tenants', 'null']]); assert.match(r.err, /FAIL: the Applications cannot be read/);
});

// --- t2.sh: the same two projects and both Applications of a tenant ------------------------------------------------------
const T2 = (names, script, answers = '') => cluster(`wait_for() { shift 2; "$@"; }; fresh_clone() { :; }; expect_eq() { [ "$1" = "$2" ] || { echo "FAIL $3: $1" >&2; exit 1; }; }\nservice_down() { :; }; generator() { :; }; DENY_ALL='[{"kind":"deny","applications":["*"],"manualSync":false}]'\n${script}`, { from: { 't2.sh': names }, answers });
test('t2: both projects are shut and opened, and a window by name holds both Applications', () => {
  let r = T2(['sync_window', 'deny_for'], 'sync_window "$DENY_ALL"; sync_window null; sync_window "$(deny_for acme globex)"'); assert.equal(r.code, 0, r.err);
  const named = 'deny tenant-acme,tenant-acme--product,tenant-globex,tenant-globex--product false';
  assert.deepEqual(r.did, [['products', ALL], ['tenants', ALL], ['tenants', 'null'], ['products', 'null'], ['products', named], ['tenants', named]]);
  // The clean-up tries both, and says so if one fails.
  r = T2(['sync_window'], 'sync_window null || echo "not all"', '*nothing*) ;;'); assert.equal(r.did.length, 2);
  r = cluster('kc() { echo "$*" >> "$TMPDIR/did"; case "$*" in *"appproject tenants"*) return 1 ;; esac; }\nsync_window null || echo "not all"', { from: { 't2.sh': ['sync_window'] } }); assert.match(r.out, /not all/); assert.equal(r.did.length, 2);
});
const NAMES = `*"get applications"*tenant.cad/id*"-o name"*) [ -e "$TMPDIR/gone" ] || echo application/tenant-acme ;; *"get applications"*tenant.cad/product-of*"-o name"*) [ -e "$TMPDIR/gone" ] || echo application/tenant-acme--product ;;`;
test('t2: a lost hub loses both Applications of a tenant, without their finalizers; with sync off neither syncs', () => {
  let r = T2(['sync_window', 'both_apps', 'hub_lost'], 'hub_lost', `${NAMES} *"patch application/"*finalizers*) echo "unhooked $4" >> "$TMPDIR/did" ;; *"delete application/tenant-acme--product"*) echo "deleted $4" >> "$TMPDIR/did"; touch "$TMPDIR/gone" ;; *"delete application/"*) echo "deleted $4" >> "$TMPDIR/did" ;;`);
  assert.equal(r.code, 0, r.err);
  assert.deepEqual(r.did.slice(2).map((x) => x.join(' ')), ['unhooked application/tenant-acme', 'deleted application/tenant-acme', 'unhooked application/tenant-acme--product', 'deleted application/tenant-acme--product']);
  r = T2(['sync_window', 'both_apps', 'sync_off'], 'sync_off', `${NAMES} *"patch application/"*'"automated":null'*) echo "off $4" >> "$TMPDIR/did" ;;`);
  assert.equal(r.code, 0, r.err); assert.deepEqual(r.did.slice(2).map((x) => x.join(' ')), ['off application/tenant-acme', 'off application/tenant-acme--product']);
});
test('t2: synced means both Applications of every tenant, or the one that there is before the products have theirs', () => {
  const both = [app('acme', false), app('globex', false)], products = [app('acme', true), app('globex', true)];
  const synced = (two, a, b) => T2(['all_synced'], 'if all_synced; then echo yes; else echo no; fi', SETS(two) + APPS([list(...a)], list(...b))).out.trim();
  assert.equal(synced(true, both, products), 'yes'); assert.equal(synced(false, both, []), 'yes');
  assert.equal(synced(true, both, []), 'no'); assert.equal(synced(true, both, products.slice(1)), 'no'); assert.equal(synced(true, both.slice(1), products), 'no');
  assert.equal(synced(true, both, [products[0], app('globex', true, 'OutOfSync')]), 'no'); assert.equal(synced(true, [both[0], app('globex', false, 'Synced', { operationState: { phase: 'Running' } })], products), 'no');
});
test('failures.sh: the new key of the service goes into both projects', () => {
  const text = readFileSync(join(here, 'failures.sh'), 'utf8'); const [part] = /^for p in tenants products; do$[^]*?^done$/m.exec(text) ?? [assert.fail('no loop over both projects')];
  const r = cluster(`OLD_FPR=000000000000OLDOLDOLDOLDOLD1; NEW_FPR=000000000000NEWNEWNEWNEWNEW2\nkc() { case "$*" in *"get appproject"*) echo '{"spec":{"sourceIntegrity":{"git":{"policies":[{"gpg":{"keys":["'"\${OLD_FPR: -16}"'"]}},{"gpg":{"keys":["W","E"]}}]}}}}' ;; *patch*) echo "$5 $(jq -c '[.spec.sourceIntegrity.git.policies[].gpg.keys]' "\${@: -1}")" >> "$TMPDIR/keys-of" ;; esac; }\n${part}`);
  assert.equal(r.code, 0, r.err); assert.deepEqual(readFileSync(join(r.dir, 'keys-of'), 'utf8').trim().split('\n'), ['tenants', 'products'].map((p) => `${p} [["${'000000000000NEWNEWNEWNEWNEW2'.slice(-16)}"],["W","E"]]`));
});
