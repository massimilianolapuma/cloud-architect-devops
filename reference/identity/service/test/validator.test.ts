import assert from 'node:assert/strict';
import { after, test } from 'node:test';
import { bearer, breakSignature, mint, now, start, untrusted, type Mint } from './support.ts';

const app = await start({ mode: 'validator' });
after(() => app.close());

const verify = (host: string | undefined, headers: Record<string, string>) =>
  app.get('/verify', { ...headers, ...(host === undefined ? {} : { 'x-forwarded-host': host }) });

test('the tenant of the host gets 200 with X-Tenant-Id', async () => {
  const res = await verify('acme.cad.local', bearer(await mint()));
  assert.equal(res.status, 200);
  assert.equal(res.headers.get('x-tenant-id'), 'acme');
  assert.equal(res.headers.get('x-refused-by'), null);
});

test('a host with a port is the same host', async () => {
  const res = await verify('acme.cad.local:8080', bearer(await mint()));
  assert.equal(res.status, 200);
  assert.equal(res.headers.get('x-tenant-id'), 'acme');
});

test('host names compare without case', async () => {
  assert.equal((await verify('ACME.cad.local', bearer(await mint()))).status, 200);
});

const badHosts: [string, string | undefined][] = [
  ['two labels under the base domain', 'x.acme.cad.local'],
  ['the base domain alone', 'cad.local'],
  ['another domain', 'acme.example.com'],
  ['a domain that only ends like the base', 'acme.notcad.local'],
  ['an empty label', '.cad.local'],
  ['no X-Forwarded-Host', undefined],
];
for (const [name, host] of badHosts) {
  test(`a host with ${name} gets 403`, async () => {
    const res = await verify(host, bearer(await mint()));
    assert.equal(res.status, 403);
    assert.equal(res.headers.get('x-refused-by'), 'validator');
    assert.equal(res.headers.get('x-tenant-id'), null);
  });
}

const refused: [string, number, Mint | 'none' | 'broken'][] = [
  ['no token', 401, 'none'],
  ['an expired token', 401, { claims: { exp: now() - 3600 } }],
  ['a token without exp', 401, { drop: ['exp'] }],
  ['a wrong audience', 401, { claims: { aud: 'other-api' } }],
  ['a wrong issuer', 401, { claims: { iss: 'https://other.test' } }],
  ['a broken signature', 401, 'broken'],
  ['an unknown key id', 401, { key: untrusted.privateKey, kid: 'k2' }],
  ['a missing tenant', 403, { drop: ['tenant'] }],
  ['another tenant\'s token', 403, { claims: { tenant: 'globex' } }],
];
for (const [name, status, how] of refused) {
  test(`${name} gets ${status} from the validator`, async () => {
    const headers: Record<string, string> = how === 'none' ? {} : bearer(how === 'broken' ? breakSignature(await mint()) : await mint(how));
    const res = await verify('acme.cad.local', headers);
    assert.equal(res.status, status);
    assert.equal(res.headers.get('x-refused-by'), 'validator');
    assert.equal(res.headers.get('x-tenant-id'), null);
  });
}

test('/verify-token checks the token and not the tenant', async () => {
  const none = await mint({ drop: ['tenant'] });
  assert.equal((await app.get('/verify-token', { ...bearer(none), 'x-forwarded-host': 'probe.cad.local' })).status, 200);
  const res = await app.get('/verify-token', { 'x-forwarded-host': 'probe.cad.local' });
  assert.equal(res.status, 401);
  assert.equal(res.headers.get('x-refused-by'), 'validator');
});

test('any other path is refused, not accepted', async () => {
  const res = await app.get('/', { ...bearer(await mint()), 'x-forwarded-host': 'acme.cad.local' });
  assert.equal(res.status, 404);
});

test('keys that cannot be fetched refuse with 503, never 2xx', async () => {
  const down = await start({ mode: 'validator', keys: async () => { throw new TypeError('fetch failed'); } });
  const res = await down.get('/verify', { ...bearer(await mint()), 'x-forwarded-host': 'acme.cad.local' });
  await down.close();
  assert.equal(res.status, 503);
});

test('the log has the X-Forwarded-Host and the reason, never the token', async () => {
  const token = await mint({ claims: { tenant: 'globex' } });
  app.log.length = 0;
  await verify('acme.cad.local:8080', bearer(token));
  assert.equal(app.log.length, 1);
  assert.equal(app.log[0].forwardedHost, 'acme.cad.local:8080');
  assert.equal(app.log[0].status, 403);
  assert.equal(typeof app.log[0].reason, 'string');
  const text = JSON.stringify(app.log);
  for (const part of token.split('.')) assert.ok(!text.includes(part));
});
