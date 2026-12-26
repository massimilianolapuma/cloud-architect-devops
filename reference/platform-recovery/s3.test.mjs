// The signature of the store's client, against the example that AWS publishes, and the reading of its answers.
import test from 'node:test';
import assert from 'node:assert/strict';
import { sign, elements, grant } from './s3.mjs';

test('Signature Version 4: the published example of a GET with a range', () => {
  const h = sign({
    method: 'GET', url: new URL('https://examplebucket.s3.amazonaws.com/test.txt'), headers: { range: 'bytes=0-9' }, body: Buffer.alloc(0),
    ak: 'AKIAIOSFODNN7EXAMPLE', sk: 'wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY', at: new Date('2013-05-24T00:00:00Z'),
  });
  assert.match(h.authorization, /Signature=f0e8bdb87c964420e857bd35b5d6ed310bd44f0170aba48dd91039c6036bdb41$/);
});
test('Signature Version 4: the published example of a listing, with a query', () => {
  const h = sign({
    method: 'GET', url: new URL('https://examplebucket.s3.amazonaws.com/?max-keys=2&prefix=J'), headers: {}, body: Buffer.alloc(0),
    ak: 'AKIAIOSFODNN7EXAMPLE', sk: 'wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY', at: new Date('2013-05-24T00:00:00Z'),
  });
  assert.match(h.authorization, /Signature=34b48302e7b5fa45bde8084f4b7868a86f0a534bc59db6670ed5711ef69dc6f7$/);
});
test('elements reads one kind of element, with its text unescaped', () => {
  const xml = '<L><Version><Key>a&amp;b</Key><IsLatest>true</IsLatest></Version><DeleteMarker><Key>c</Key></DeleteMarker></L>';
  assert.deepEqual(elements(xml, 'Version'), [{ Key: 'a&b', IsLatest: 'true' }]);
});
test('a credential for one folder names that folder, and lists nothing else', () => {
  const p = JSON.parse(grant([{ bucket: 'backup', prefix: 'registry/', rights: ['s3:GetObject'], list: 'prefix' }]));
  assert.deepEqual(p.Statement.find((s) => s.Action.includes('s3:GetObject')).Resource, ['arn:aws:s3:::backup/registry/*']);
  assert.deepEqual(p.Statement.find((s) => s.Action.includes('s3:ListBucket')).Condition, { StringLike: { 's3:prefix': ['registry/*'] } });
  assert.ok(!JSON.stringify(p).includes('Delete'));
});
