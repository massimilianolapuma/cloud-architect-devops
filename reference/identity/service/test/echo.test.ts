import assert from 'node:assert/strict';
import { after, test } from 'node:test';
import { bearer, start } from './support.ts';

const app = await start({ mode: 'echo' });
const cold = await start({ mode: 'validator', ready: async () => false });
after(() => Promise.all([app.close(), cold.close()]));

test('echo checks no token, answers with the headers received and does not repeat the token', async () => {
  assert.equal((await app.get('/')).status, 200);
  const res = await app.get('/', { ...bearer('secret-token'), 'x-probe': 'yes' });
  assert.equal(res.status, 200);
  const text = await res.text();
  assert.equal(JSON.parse(text).headers['x-probe'], 'yes');
  assert.ok(!text.includes('secret-token'));
});

test('readiness follows the keys: 200 when loaded, 503 before', async () => {
  assert.equal((await app.get('/readyz')).status, 200);
  assert.equal((await cold.get('/readyz')).status, 503);
  assert.equal((await cold.get('/livez')).status, 200);
});
