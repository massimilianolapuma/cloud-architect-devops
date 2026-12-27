// The stand-in of a cluster, and the certificates, without a container.
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { mkdtempSync, readFileSync, rmSync } from 'node:fs';
import http from 'node:http';
import https from 'node:https';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { standIn } from './stand-in.mjs';

const listen = async (server) => { await new Promise((r) => { server.listen(0, '127.0.0.1', r); }); return server.address().port; };

test('the API server over TLS: one Secret, the Pods, the review of a token, and nobody without one', async (t) => {
  const dir = mkdtempSync(join(tmpdir(), 'cad-pm-test-'));
  const script = fileURLToPath(new URL('certificates.sh', import.meta.url));
  execFileSync('bash', ['-c', 'umask 077; . "$1"; certificates "$2" a', 'bash', script, dir]);
  const s = standIn({ bao: 'https://127.0.0.1:1', ca: 'none' });
  const server = https.createServer({ cert: readFileSync(join(dir, 'a-api.crt')), key: readFileSync(join(dir, 'a-api.key')) }, s.api);
  const port = await listen(server);
  t.after(() => { server.close(); server.closeAllConnections(); rmSync(dir, { recursive: true }); });
  Object.assign(s.state.secrets, { 'data/tenant-acme-db': { username: 'u', password: 'p' } });
  Object.assign(s.state.pods, { 'tenant-acme': ['Running'] });
  const token = s.issue({ ns: 'provisioning', name: 'tenant-acme' });
  const ask = (path, { bearer = token, name = 'kubernetes.default.svc', ca = 'a-api-ca.crt', body } = {}) => new Promise((resolve, reject) => {
    const r = https.request({ host: '127.0.0.1', port, path, servername: name, ca: readFileSync(join(dir, ca)), method: body ? 'POST' : 'GET', headers: { authorization: `Bearer ${bearer}` }, agent: false }, async (got) => {
      let text = ''; for await (const c of got) text += c;
      resolve([got.statusCode, JSON.parse(text)]);
    });
    r.on('error', reject); r.end(body && JSON.stringify(body));
  });
  assert.equal(Buffer.from((await ask('/api/v1/namespaces/data/secrets/tenant-acme-db'))[1].data.password, 'base64').toString(), 'p');
  assert.equal((await ask('/api/v1/namespaces/data/secrets/other'))[0], 404);
  assert.deepEqual((await ask('/api/v1/namespaces/tenant-acme/pods'))[1].items, [{ status: { phase: 'Running' } }]);
  assert.equal((await ask('/api/v1/namespaces/tenant-acme/pods', { bearer: 'x' }))[0], 401);
  const review = async (asked) => (await ask('/apis/authentication.k8s.io/v1/tokenreviews', { body: { spec: { token: asked } } }))[1].status;
  assert.equal((await review(token)).user.username, 'system:serviceaccount:provisioning:tenant-acme');
  assert.deepEqual((await review(token)).audiences, ['https://kubernetes.default.svc.cluster.local']); // OpenBao compares them
  assert.equal((await review('x')).authenticated, false);
  await assert.rejects(ask('/', { name: 'wrong-rw.data' }), { code: 'ERR_TLS_CERT_ALTNAME_INVALID' });
  await assert.rejects(ask('/', { ca: 'a-db-ca.crt' }));
});

test('the way to OpenBao: a request is held before or after OpenBao has done it, and one of a dead Job is not delivered', async (t) => {
  const done = [];
  const dir = mkdtempSync(join(tmpdir(), 'cad-pm-test-'));
  execFileSync('bash', ['-c', 'umask 077; . "$1"; certificate "$2" way bao localhost; certificate "$2" other bao localhost; certificate "$2" named bao', 'bash', fileURLToPath(new URL('certificates.sh', import.meta.url)), dir]);
  const pem = (f) => readFileSync(join(dir, f), 'utf8');
  const bao = https.createServer({ cert: pem('way.crt'), key: pem('way.key') }, async (req, res) => { let text = ''; for await (const c of req) text += c; done.push(text); res.end('{}'); });
  const s = standIn({ bao: `https://localhost:${await listen(bao)}`, ca: pem('way-ca.crt') });
  const servers = [bao, http.createServer(s.proxy), http.createServer(s.control)];
  const [way, ctl] = [await listen(servers[1]), await listen(servers[2])];
  t.after(() => { servers.forEach((x) => { x.close(); x.closeAllConnections(); }); rmSync(dir, { recursive: true }); });
  const say = async (o) => (await fetch(`http://127.0.0.1:${ctl}/`, { method: 'POST', body: JSON.stringify(o) })).json();
  const write = (body, signal) => fetch(`http://127.0.0.1:${way}/v1/a/b`, { method: 'POST', body, signal });
  const held = async () => { while ((await say({ do: 'held' })).held !== 1) await new Promise((r) => { setTimeout(r, 10); }); };

  await say({ do: 'hold', method: 'POST', path: '/v1/a/', when: 'after', skip: 1 });
  await write('1');
  const second = write('2'); await held();
  assert.deepEqual(done, ['1', '2']);
  await say({ do: 'release' }); assert.equal((await second).status, 200);

  await say({ do: 'hold', method: 'POST', path: '/v1/a/', when: 'before' });
  const dead = new AbortController(); const third = write('3', dead.signal).catch(() => 'dead'); await held();
  dead.abort(); assert.equal(await third, 'dead');
  await new Promise((r) => { setTimeout(r, 100); });
  await say({ do: 'release' }); await write('4');
  assert.deepEqual(done, ['1', '2', '4']);
  // With another CA, or a server of another name, nothing reaches it.
  const named = https.createServer({ cert: pem('named.crt'), key: pem('named.key') }, (req, res) => { done.push('named'); res.end('{}'); }); servers.push(named);
  for (const [port, ca] of [[bao.address().port, 'other-ca.crt'], [await listen(named), 'named-ca.crt']]) {
    const wrong = http.createServer(standIn({ bao: `https://localhost:${port}`, ca: pem(ca) }).proxy); servers.push(wrong);
    assert.equal((await fetch(`http://127.0.0.1:${await listen(wrong)}/v1/a/b`, { method: 'POST', body: '5' })).status, 502, ca);
  }
  assert.deepEqual(done, ['1', '2', '4']);
  assert.throws(() => standIn({ bao: 'http://bao:8200', ca: pem('way-ca.crt') }), /https/); assert.throws(() => standIn({ bao: 'https://bao:8200' }), /CA/);
});
