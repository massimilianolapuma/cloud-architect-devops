// rebuild.sh as a person calls it, with a store in this process: S3 over HTTPS as far as the incident file needs it.
// podman, kubectl, helm and minikube are programs of the test, first in its PATH; nothing here reaches a machine.
import test, { after, before } from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync, spawn } from 'node:child_process';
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
case "$*" in *current-context*) echo none ;; *"get clusters"*) [ -e "$TMPDIR/healthy" ] && printf "Cluster in healthy state/1" ;; *kube-system*) printf uid ;; *"annotate namespace"*) ;;
  *"get statefulset"*) cat "$sts" ;; *"get pod openbao-0"*) [ "$(jq .spec.replicas "$sts")" = 0 ] || echo pod/openbao-0 ;;
  *annotate*) write ".metadata.annotations[\"cad.recovery/try\"] = \"$(sed -E 's/.*try=([0-9a-z]*).*/\1/' <<<"$*")\"" ;; *scale*) write ".spec.replicas = 0" ;; *) exit 1 ;; esac`,
    helm: 'touch "$TMPDIR/held"; for i in $(seq 1 200); do [ -e "$TMPDIR/hold" ] || break; sleep 0.1; done; exit 1', minikube: 'exit 1',
  })) { writeFileSync(join(dir, 'bin', name), `#!/bin/bash\n${text}\n`); chmodSync(join(dir, 'bin', name), 0o755); }
});
after(() => server.close());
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
