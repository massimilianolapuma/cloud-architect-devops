// Stands in for the cluster of one side in K2 to K4, in a container with nothing but Node:
//   :8443  the API server, over TLS: one Secret, the Pods of a namespace, and the review of a service account's token
//   :8200  the way to OpenBao, over TLS on both sides: passes everything on, and can hold one request before or after OpenBao has done it, so
//          that a Job is killed exactly there
//   ctl    `node stand-in.mjs ctl` takes one command as JSON on standard input, so that nothing secret is an argument
// It does not check rights in the cluster (RBAC): what an account may read there is not shown by K2 to K4.
import { createHash, generateKeyPairSync, randomUUID, sign } from 'node:crypto';
import { readFileSync } from 'node:fs';
import http from 'node:http';
import https from 'node:https';
import { fileURLToPath } from 'node:url';

const CTL = 9000;
const AUDIENCE = 'https://kubernetes.default.svc.cluster.local';
const body = async (req) => { const parts = []; for await (const c of req) parts.push(c); return Buffer.concat(parts); };
const b64 = (o) => Buffer.from(JSON.stringify(o)).toString('base64url');

export function standIn({ bao, ca }) {
  if (!bao.startsWith('https://')) throw new Error(`${bao} is not https`);
  if (!ca) throw new Error('nothing is asked without the CA of OpenBao');
  const state = { secrets: {}, pods: {}, tokens: {} }; // tokens: sha256 of the token -> { ns, name, uid }
  const { privateKey } = generateKeyPairSync('rsa', { modulusLength: 2048 });
  const holds = [];
  const id = (token) => createHash('sha256').update(token ?? '').digest('hex');

  /** A token in the form of Kubernetes. OpenBao reads its claims itself, and asks for a review of it. */
  function issue({ ns, name, seconds = 3600 }) {
    const uid = randomUUID(); const now = Math.floor(Date.now() / 1000);
    const text = `${b64({ alg: 'RS256', kid: 'stand-in' })}.${b64({ iss: 'https://kubernetes.default.svc.cluster.local', aud: [AUDIENCE], sub: `system:serviceaccount:${ns}:${name}`, iat: now, nbf: now - 5, exp: now + seconds, 'kubernetes.io': { namespace: ns, serviceaccount: { name, uid } } })}`;
    const token = `${text}.${sign('sha256', Buffer.from(text), privateKey).toString('base64url')}`;
    state.tokens[id(token)] = { ns, name, uid };
    return token;
  }

  async function api(req, res) {
    const answer = (status, o) => { res.writeHead(status, { 'content-type': 'application/json' }); res.end(JSON.stringify(o)); };
    const sent = (await body(req)).toString();
    const who = state.tokens[id(/^Bearer (.+)$/.exec(req.headers.authorization ?? '')?.[1])];
    if (!who) return answer(401, { kind: 'Status', code: 401 });
    let m;
    if (req.method === 'POST' && req.url === '/apis/authentication.k8s.io/v1/tokenreviews') {
      const asked = state.tokens[id(JSON.parse(sent).spec?.token)];
      return answer(201, { kind: 'TokenReview', apiVersion: 'authentication.k8s.io/v1', status: asked
        ? { authenticated: true, audiences: (JSON.parse(sent).spec.audiences ?? [AUDIENCE]).filter((x) => x === AUDIENCE), user: { username: `system:serviceaccount:${asked.ns}:${asked.name}`, uid: asked.uid, groups: ['system:serviceaccounts', `system:serviceaccounts:${asked.ns}`, 'system:authenticated'] } }
        : { authenticated: false, error: 'the account is not there' } });
    }
    if (req.method === 'GET' && (m = /^\/api\/v1\/namespaces\/([^/]+)\/secrets\/([^/]+)$/.exec(req.url))) {
      const data = state.secrets[`${m[1]}/${m[2]}`];
      return data ? answer(200, { kind: 'Secret', data: Object.fromEntries(Object.entries(data).map(([k, v]) => [k, Buffer.from(v).toString('base64')])) }) : answer(404, { kind: 'Status', code: 404 });
    }
    if (req.method === 'GET' && (m = /^\/api\/v1\/namespaces\/([^/]+)\/pods$/.exec(req.url))) return answer(200, { kind: 'PodList', items: (state.pods[m[1]] ?? []).map((phase) => ({ status: { phase } })) });
    return answer(404, { kind: 'Status', code: 404 });
  }

  const wait = (req, when) => {
    const h = holds.find((x) => !x.held && x.when === when && x.method === req.method && new RegExp(x.path).test(req.url));
    if (!h) return Promise.resolve();
    if (h.skip > 0) { h.skip -= 1; return Promise.resolve(); }
    h.held = true;
    return new Promise((go) => { h.go = go; });
  };
  async function proxy(req, res) {
    const sent = await body(req);
    await wait(req, 'before');
    if (res.destroyed) return; // the Job is dead: a real network would not deliver its request later either
    const on = https.request(new URL(req.url, bao), { ca, method: req.method, headers: { ...req.headers, host: new URL(bao).host } }, async (got) => {
      const answer = await body(got);
      await wait(req, 'after');
      res.writeHead(got.statusCode, got.headers); res.end(answer);
    });
    on.on('error', () => { res.writeHead(502); res.end(); });
    on.end(sent);
  }

  /** The commands of the proof. `ask` is a request to OpenBao from here, with a token of the caller. */
  const commands = {
    set: ({ secrets, pods }) => { Object.assign(state.secrets, secrets); Object.assign(state.pods, pods); },
    issue: (o) => ({ token: issue(o) }),
    revoke: ({ token }) => { delete state.tokens[id(token)]; },
    hold: ({ method, path, when, skip = 0 }) => { holds.push({ method, path, when, skip, held: false }); },
    held: () => ({ held: holds.filter((h) => h.held).length, waiting: holds.filter((h) => !h.held).length }),
    release: ({ path }) => { for (const h of holds.filter((x) => !path || x.path === path)) { holds.splice(holds.indexOf(h), 1); h.go?.(); } },
    ask: ({ method, path, token, json }) => new Promise((resolve, reject) => {
      const r = https.request(new URL(`/v1/${path}`, bao), { ca, method, headers: { ...(token ? { 'x-vault-token': token } : {}), 'content-type': 'application/json' } }, async (got) => {
        const text = (await body(got)).toString();
        let said = null; try { said = JSON.parse(text); } catch { /* no body */ }
        resolve({ status: got.statusCode, json: said });
      });
      r.on('error', reject); r.end(json === undefined ? undefined : JSON.stringify(json));
    }),
  };
  async function control(req, res) {
    try { const o = JSON.parse((await body(req)).toString()); res.end(JSON.stringify((await commands[o.do](o)) ?? {})); } catch (e) { res.writeHead(500); res.end(JSON.stringify({ error: e.message })); }
  }
  return { api, proxy, control, issue, state };
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  if (process.argv[2] === 'ctl') {
    const r = await fetch(`http://127.0.0.1:${CTL}/`, { method: 'POST', body: readFileSync(0) });
    process.stdout.write(await r.text());
    process.exitCode = r.ok ? 0 : 1;
  } else {
    const read = (name) => readFileSync(`/run/secrets/${name}`);
    const s = standIn({ bao: process.env.BAO, ca: read('bao-ca') });
    https.createServer({ cert: read('crt'), key: read('key') }, s.api).listen(8443);
    https.createServer({ cert: read('bao-crt'), key: read('bao-key') }, s.proxy).listen(8200);
    http.createServer(s.control).listen(CTL, '127.0.0.1');
    process.on('SIGTERM', () => process.exit(0));
  }
}
