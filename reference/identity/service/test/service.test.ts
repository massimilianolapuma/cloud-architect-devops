import assert from 'node:assert/strict';
import { after, test } from 'node:test';
import { bearer, breakSignature, mint, now, start, untrusted, type Mint } from './support.ts';

const app = await start({ mode: 'service' });
after(() => app.close());

test('the tenant\'s own token gets 200, the claim and the X-Tenant-Id received', async () => {
  const res = await app.get('/', { ...bearer(await mint()), 'x-tenant-id': 'from-the-edge' });
  assert.equal(res.status, 200);
  assert.equal(res.headers.get('x-refused-by'), null);
  const body = await res.json() as Record<string, unknown>;
  assert.equal(body.tenant, 'acme');
  assert.equal(body.xTenantId, 'from-the-edge');
});

test('X-Tenant-Id does not authorise: another tenant\'s token with the right header gets 403', async () => {
  const res = await app.get('/', { ...bearer(await mint({ claims: { tenant: 'globex' } })), 'x-tenant-id': 'acme' });
  assert.equal(res.status, 403);
});

const refused: [string, number, Mint | 'none' | 'broken' | 'garbage' | 'basic'][] = [
  ['no token', 401, 'none'],
  ['a scheme that is not Bearer', 401, 'basic'],
  ['a string that is not a token', 401, 'garbage'],
  ['an expired token', 401, { claims: { exp: now() - 3600 } }],
  ['a token without exp', 401, { drop: ['exp'] }],
  ['a wrong audience', 401, { claims: { aud: 'other-api' } }],
  ['a wrong issuer', 401, { claims: { iss: 'https://other.test' } }],
  ['a broken signature', 401, 'broken'],
  ['another key under the trusted key id', 401, { key: untrusted.privateKey }],
  ['an unknown key id', 401, { key: untrusted.privateKey, kid: 'k2' }],
  ['a missing tenant', 403, { drop: ['tenant'] }],
  ['a tenant that is not a string', 403, { claims: { tenant: ['acme'] } }],
  ['another tenant\'s token', 403, { claims: { tenant: 'globex' } }],
];

for (const [name, status, how] of refused) {
  test(`${name} gets ${status} from the service`, async () => {
    const token = typeof how === 'object' ? await mint(how) : how === 'broken' ? breakSignature(await mint()) : 'not-a-token';
    const headers: Record<string, string> = how === 'none' ? {} : how === 'basic' ? { authorization: `Basic ${await mint()}` } : bearer(token);
    const res = await app.get('/', headers);
    assert.equal(res.status, status);
    assert.equal(res.headers.get('x-refused-by'), 'service');
  });
}

test('keys that cannot be fetched refuse with 503, never 2xx', async () => {
  const down = await start({ mode: 'service', keys: async () => { throw new TypeError('fetch failed'); } });
  const res = await down.get('/', bearer(await mint()));
  await down.close();
  assert.equal(res.status, 503);
  assert.equal(res.headers.get('x-refused-by'), 'service');
});
