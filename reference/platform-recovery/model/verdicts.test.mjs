// The rule in the service (Recovery/Judgement.cs) and the model give the same verdicts. The .NET test compares
// the service with a stored number and hash; this one compares those with the model. node --test
import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { verdicts } from './verdicts.mjs';
test('the hash stored in JudgementTests.cs is the one of this model', () => {
  const code = readFileSync(new URL('../../control-plane/tenant-manager/tests/TenantManager.Tests/Recovery/JudgementTests.cs', import.meta.url), 'utf8');
  const [n, hash] = verdicts();
  assert.ok(code.includes(`Assert.Equal(${n}, n);`)); assert.ok(code.includes(`"${hash}"`));
});
