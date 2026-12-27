// TLS to OpenBao, without a cluster: the certificate that the bootstrap makes, a server here that has it, and the two ways
// in which the scripts ask (curl through `bao_curl`, Node in openbao-copy.mjs). Part of `task release-files:check`.
import { after, test } from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync, spawn } from 'node:child_process';
import { X509Certificate } from 'node:crypto';
import { cpSync, existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, statSync, writeFileSync } from 'node:fs';
import http from 'node:http';
import https from 'node:https';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { client } from '../../platform-recovery/openbao-copy.mjs';

const here = import.meta.dirname; const root = join(here, '../../..');
const tmp = mkdtempSync(join(tmpdir(), 'bao-tls-')); const open = [];
after(() => { for (const s of open) { s.close(); s.closeAllConnections(); } rmSync(tmp, { recursive: true, force: true }); });
const NAME = 'openbao.openbao.svc.cluster.local';
let n = 0;
/** Runs bash after lib.sh and parts.sh. Secrets of the cluster are files in $OUT/secrets/<namespace>+<name>, as JSON. */
function bash(script, dir = join(tmp, String(n++))) {
  mkdirSync(join(dir, 'secrets'), { recursive: true }); mkdirSync(join(dir, 'keys'), { recursive: true });
  const { CAD_PROFILE, ...env } = process.env;
  const kc = `kc() { local ns="" ; if [ "$1" = -n ]; then ns="$2"; shift 2; fi
  case "$*" in "get secret "*) if [ -n "\${CLUSTER_DOWN:-}" ]; then return 1; fi; if [ -e "$OUT/secrets/$ns+$3" ]; then case "$*" in *jsonpath*) jq -j --arg k "$(sed -E 's/.*\\{\\.data\\.(.*)\\}.*/\\1/; s/\\\\//g' <<<"$*")" '.data[$k] // empty' "$OUT/secrets/$ns+$3" ;; *) cat "$OUT/secrets/$ns+$3" ;; esac; else case "$*" in *ignore-not-found*) ;; *) return 1 ;; esac; fi ;;
    *apply*) jq -c '(if .kind == "List" then .items[] else . end)' | while read -r o; do f="$OUT/secrets/$(jq -r '.metadata.namespace + "+" + .metadata.name' <<<"$o")"; [ ! -e "$f" ] || cp "$f" "$f.was"; jq -c '.data = ((.data // {}) + ((.stringData // {}) | map_values(@base64))) | del(.stringData)' <<<"$o" > "$f"; done ;; *) return 1 ;; esac; }`;
  return new Promise((done) => {
    const p = spawn('bash', ['-c', `set -euo pipefail\nkubectl() { return 1; }\n. "${here}/versions.sh"; . "${here}/lib.sh"; . "${here}/parts.sh"\ntrap 'rc=$?; rm -rf "$WORK"; exit $rc' EXIT\n${kc}\n${script}`], { env: { ...env, OUT: dir, KEYS: join(dir, 'keys'), CAD_KEYS_DIR: dir, https_proxy: 'http://127.0.0.1:1', HTTPS_PROXY: 'http://127.0.0.1:1' } });
    let [out, err] = ['', '']; p.stdout.on('data', (d) => { out += d; }); p.stderr.on('data', (d) => { err += d; });
    p.on('close', (status) => done({ status, out: out.trim(), err, dir }));
  });
}
const secret = (dir, ns, name) => { const f = join(dir, 'secrets', `${ns}+${name}`); return existsSync(f) ? Object.fromEntries(Object.entries(JSON.parse(readFileSync(f, 'utf8')).data).map(([k, v]) => [k, Buffer.from(v, 'base64').toString()])) : null; };
const made = await bash('bao_certificate "$KEYS"'); assert.equal(made.status, 0, made.err);
const served = secret(made.dir, 'openbao', 'openbao-tls'); const ca = secret(made.dir, 'openbao', 'openbao-ca-cert');
const other = await bash('bao_certificate "$KEYS"'); assert.equal(other.status, 0, other.err); // another platform

// All that waits comes before the first test: the clean-up runs when the tests that are there have ended.
const asked = [];
const answer = (q, a) => { asked.push(q.headers['x-vault-token']); if (q.url === '/v1/away') { a.writeHead(307, { location: 'https://elsewhere.example/' }); return a.end(); } a.writeHead(200, { 'content-type': 'application/json' }); a.end('{"data":{"ok":true}}'); };
const listen = async (server) => { open.push(server); await new Promise((r) => { server.listen(0, '127.0.0.1', r); }); return server.address().port; };
const tls = (s) => https.createServer({ cert: s['tls.crt'], key: s['tls.key'] }, answer);
const wrongName = await bash('mkdir -p "$OUT/keys"; cp "$MADE"/keys/* "$KEYS/"; bao_issue "$KEYS" 90 openbao.elsewhere.svc.cluster.local'.replaceAll('$MADE', made.dir)); assert.equal(wrongName.status, 0, wrongName.err);
const ports = { right: await listen(tls(served)), 'another CA': await listen(tls(secret(other.dir, 'openbao', 'openbao-tls'))), 'another name': await listen(tls(secret(wrongName.dir, 'openbao', 'openbao-tls'))), 'no TLS': await listen(http.createServer(answer)) };

test('the server\'s certificate: its names, no other use, 90 days, signed by a CA that signs no CA', () => {
  const [cert, issuer] = [new X509Certificate(served['tls.crt']), new X509Certificate(ca['ca.crt'])];
  assert.equal(cert.subjectAltName, `DNS:${NAME}, DNS:openbao.openbao.svc, DNS:openbao.openbao`);
  assert.equal(cert.ca, false); assert.deepEqual(cert.keyUsage, ['1.3.6.1.5.5.7.3.1']);
  assert.equal(Math.round((new Date(cert.validTo) - new Date(cert.validFrom)) / 864e5), 90);
  assert.ok(issuer.ca && issuer.verify(issuer.publicKey) && cert.verify(issuer.publicKey) && cert.checkIssued(issuer));
  assert.ok(!cert.verify(new X509Certificate(secret(other.dir, 'openbao', 'openbao-ca-cert')['ca.crt']).publicKey), 'control: another CA');
});
test('the key of the CA is in no Secret and no output; it is in the folder of keys, for its owner only', () => {
  const key = readFileSync(join(made.dir, 'keys/openbao-ca.key'), 'utf8').replace(/-----[^-]+-----/g, '').trim().split('\n').at(-1); assert.ok(key.length > 20);
  for (const f of readdirSync(join(made.dir, 'secrets'))) for (const text of Object.values(secret(made.dir, ...f.split('+')))) assert.ok(!text.includes(key), f);
  assert.ok(!made.out.includes('PRIVATE') && !made.err.includes('PRIVATE')); assert.equal(statSync(join(made.dir, 'keys/openbao-ca.key')).mode & 0o077, 0);
  assert.deepEqual(readdirSync(join(made.dir, 'secrets')).sort(), ['control-plane+openbao-ca-cert', 'openbao+openbao-ca-cert', 'openbao+openbao-tls', 'provisioning+openbao-ca-cert']);
  for (const ns of ['control-plane', 'provisioning', 'openbao']) assert.deepEqual(secret(made.dir, ns, 'openbao-ca-cert'), ca, ns);
  assert.deepEqual(Object.keys(ca), ['ca.crt']); assert.deepEqual(Object.keys(served).sort(), ['tls.crt', 'tls.key']);
});
test('a certificate that is good stays; one that ends soon, is of another CA or lacks a name is made anew, by the same CA', async () => {
  const again = async (before) => {
    const dir = join(tmp, String(n++)); cpSync(made.dir, dir, { recursive: true });
    const r = await bash(`${before}\nbao_certificate "$KEYS"`, dir); assert.equal(r.status, 0, r.err);
    assert.deepEqual(secret(dir, 'openbao', 'openbao-ca-cert'), ca); const now = secret(dir, 'openbao', 'openbao-tls');
    assert.ok(new X509Certificate(now['tls.crt']).verify(new X509Certificate(ca['ca.crt']).publicKey)); return now['tls.crt'] === served['tls.crt'];
  };
  const issue = (days, names) => `bao_issue "$KEYS" ${days} "${names}"`;
  assert.equal(await again(':'), true);
  assert.equal(await again('CAD_BAO_CERT_NEW=1'), false, 'asked for');
  assert.equal(await again(issue(29, NAME)), false, 'less than 30 days');
  assert.equal(await again(issue(90, 'openbao.openbao.svc')), false, 'without the name that is asked');
  assert.equal(await again(`cp "${other.dir}/secrets/openbao+openbao-tls" "$OUT/secrets/"`), false, 'another CA');
});
test('a cluster that cannot be read gets no new certificate, and half a CA is not made whole', async () => {
  const down = await bash('CLUSTER_DOWN=1; bao_certificate "$KEYS"'); assert.notEqual(down.status, 0); assert.deepEqual(readdirSync(join(down.dir, 'secrets')), []);
  const half = join(tmp, String(n++)); cpSync(made.dir, half, { recursive: true }); rmSync(join(half, 'keys/openbao-ca.key'));
  const r = await bash('bao_certificate "$KEYS"', half); assert.notEqual(r.status, 0); assert.match(r.err, /openbao-ca\.key/); assert.equal(readFileSync(join(half, 'keys/openbao-ca.crt'), 'utf8'), readFileSync(join(made.dir, 'keys/openbao-ca.crt'), 'utf8'));
});

// --- who asks -------------------------------------------------------------------------------------------------------
const bad = Object.entries(ports).filter(([what]) => what !== 'right');
const bySh = (port, path = 'secret/data/x', before = '') => bash(`pf_start() { PF_PORT=${port}; }\n${before}\nbao_forward pod/openbao-0\nbao_curl -fsS -m 10 -H @<(printf 'X-Vault-Token: %s\\n' the-token) "\${BAO}/v1/${path}"`, made.dir);

test('curl, as every script calls it: the right CA and name pass; another CA, another name and no TLS get no token', async () => {
  asked.length = 0; const r = await bySh(ports.right); assert.equal(r.status, 0, r.err); assert.equal(r.out, '{"data":{"ok":true}}'); assert.deepEqual(asked, ['the-token']);
  for (const [what, port] of bad) { asked.length = 0; const no = await bySh(port); assert.notEqual(no.status, 0, what); assert.deepEqual(asked, [], what); }
});
test('curl: an address without TLS, or no CA, or one with a key beside it, is refused before anything is sent', async () => {
  asked.length = 0;
  for (const [what, script] of [['http', `BAO=http://${NAME}:${ports['no TLS']}`]]) { const r = await bash(`pf_start() { PF_PORT=1; }\nbao_forward pod/openbao-0\n${script}\nbao_curl -fsS -m 10 "$BAO/v1/x"`, made.dir); assert.notEqual(r.status, 0, what); }
  const none = await bash('pf_start() { PF_PORT=1; }\nbao_forward pod/openbao-0; echo WENT ON'); assert.notEqual(none.status, 0); assert.match(none.err, /CA of OpenBao/); assert.doesNotMatch(none.out, /WENT ON/);
  const dir = join(tmp, String(n++)); cpSync(made.dir, dir, { recursive: true });
  const key = await bash('kc -n x apply < <(jq -n --arg c "$(cat "$KEYS/openbao-ca.crt" "$KEYS/openbao-ca.key")" \'{kind: "Secret", metadata: {name: "openbao-ca-cert", namespace: "openbao"}, stringData: {"ca.crt": $c}}\')\npf_start() { PF_PORT=1; }\nbao_forward pod/openbao-0; echo WENT ON', dir);
  assert.notEqual(key.status, 0); assert.match(key.err, /private key/); assert.doesNotMatch(key.out, /WENT ON/); assert.deepEqual(asked, []);
});
// With --cacert the curl of macOS also takes a CA of the system: on 2026-12-27 a public site passed that our CA had not signed.
test('curl on a Mac believes our CA only, not those of the system', async () => {
  const r = await bash('curl() { echo "[${OPENSSL_X509_TEA_DISABLE:-}]"; }\nbao_curl x'); assert.equal(r.out, '[1]');
});
test('Node, for the archive and the checks of a copy: the same', async () => {
  const file = join(tmp, 'ca.crt'); writeFileSync(file, ca['ca.crt']); const at = (port) => `https://${NAME}:${port}`;
  asked.length = 0; assert.deepEqual(await client(at(ports.right), file, 'the-token')('GET', 'x'), { status: 200, body: { data: { ok: true } } }); assert.deepEqual(asked, ['the-token']);
  assert.equal((await client(at(ports.right), file, 'the-token')('GET', 'away')).status, 307, 'not followed');
  for (const [what, port] of bad) { asked.length = 0; await assert.rejects(client(at(port), file, 'the-token')('GET', 'x'), what); assert.deepEqual(asked, [], what); }
  assert.throws(() => client(`http://${NAME}:${ports['no TLS']}`, file, 't'), /https:/); assert.throws(() => client(at(1), undefined, 't'), /CA/); assert.throws(() => client(at(1), join(tmp, 'none'), 't'));
});

// --- what is in the repository ----------------------------------------------------------------------------------------
test('no script and no manifest of the pieces reaches OpenBao without TLS, or leaves the check out', () => {
  const files = execFileSync('git', ['ls-files', '--cached', '--others', '--exclude-standard', 'reference', 'Taskfile.yml'], { cwd: root, encoding: 'utf8' }).split('\n').filter((f) => f && existsSync(join(root, f)) && !/\.(md|svg|drawio|cs)$|\.test\.mjs$|fence\.check\.mjs$|charts\/tenant\/tests\.sh$|reference\/gitops\/split\/one-application\//.test(f));
  const found = [];
  for (const f of files) readFileSync(join(root, f), 'utf8').replaceAll('\\\n', ' ').split('\n').forEach((line, i) => {
    if (line.includes('# tls-only: this has to fail')) return; // B25 of the bootstrap asks once without TLS, and wants the refusal
    if (/http:\/\/[^\s"']*(openbao|bao\b|:8200)|BAO(_ADDR)?=["']?http:|BAO_SKIP_VERIFY|VAULT_SKIP_VERIFY|tls-skip-verify|tls_disable\s*=\s*(1|true|"true")/i.test(line)) found.push(`${f}:${i + 1}`);
    // Whatever the variable is called: a curl to an API below /v1 that is not Kubernetes', or to a name that says OpenBao.
    if (/(^|[^_\w])curl\s[^\n]*(\$\{?\w*bao\w*\}?\/|\$\{at\}\/|PF_PORT\}\/v1)/i.test(line)) found.push(`${f}:${i + 1}: curl without the CA`);
    if (/PF_PORT\}?\/v1/.test(line)) found.push(`${f}:${i + 1}: an address of its own`);
    // The way to OpenBao is bao_forward, which brings the CA and the name with it.
    if (/pf_start\s+openbao\s/.test(line) && f !== 'reference/gitops/bootstrap/lib.sh') found.push(`${f}:${i + 1}: a port-forward of its own`);
  });
  assert.ok(files.length > 300); assert.deepEqual(found, []);
});
