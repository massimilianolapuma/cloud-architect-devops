import { test } from 'node:test';
import assert from 'node:assert/strict';
import { parseMoment, decideAct, open, start, done, sign, names, checkQuestion, eraseSql, purgedSince, tenantFile, setField, whyNotNow, whyNotApplied } from './incident.mjs';
import { readFileSync, readdirSync } from 'node:fs';

const NOW = new Date('2026-12-24T23:00:00Z');
const refused = (fn, why) => assert.throws(fn, (e) => e.refused === true && why.test(e.message));
const opened = (o = {}) => open({ incident: 'inc42', tenant: 'acme', by: 'anna', question: 'select true', now: NOW, earlier: [], ...o });
// Runs steps 1 to n, each with what the script would record.
const upTo = (n, extra = {}) => {
  let f = opened();
  const set = { 2: { momentUtc: '2026-12-24T13:30:00.000Z', act: 'copy' }, ...extra };
  for (let s = 1; s <= n; s++) {
    if (s === 6) f = sign(f, { signatures: ['tenant:tara', 'release:remo'] });
    f = done(start(f, { step: s, by: 'anna', now: NOW }), { step: s, now: NOW, result: `step ${s}`, set: set[s] ?? {} });
  }
  return f;
};

test('a moment needs its offset, or it would be read as UTC', () => {
  refused(() => parseMoment('2026-12-24T14:30:00', NOW), /offset/);
  refused(() => parseMoment('14:30', NOW), /offset/);
  assert.equal(parseMoment('2026-12-24T14:30:00+01:00', NOW).utc, '2026-12-24T13:30:00.000Z');
  assert.equal(parseMoment('2026-12-24T14:30:00.250+01:00', NOW).utc, '2026-12-24T13:30:00.250Z');
});

test('a moment is said in three ways', () => {
  const m = parseMoment('2026-12-24T14:30:00+01:00', NOW);
  assert.equal(m.given, '2026-12-24T14:30:00+01:00');
  assert.equal(m.ago, '9 hours and 30 minutes ago');
  assert.equal(parseMoment('2026-12-22T23:00:00Z', NOW).ago, '2 days and 0 hours ago');
});

test('a moment that does not exist, is not over or is out of the window is refused', () => {
  refused(() => parseMoment('2026-02-30T14:30:00Z', NOW), /does not exist/);
  refused(() => parseMoment('2026-12-24T25:30:00Z', NOW), /does not exist/);
  refused(() => parseMoment('2026-12-25T14:30:00Z', NOW), /not over/);
  refused(() => parseMoment('2026-11-20T14:30:00Z', NOW), /30 days/);
  refused(() => parseMoment('2026-12-24T14:30:00+01:00\n', NOW), /offset/);
});

const t = (o) => ({ id: 'acme', tier: 'premium', generation: 1, ...o });
test('switch only for a tenant that had the same server of its own then and now', () => {
  assert.equal(decideAct(t(), t()), 'switch');
  assert.equal(decideAct(t({ databaseServer: 'tenant-acme' }), t()), 'switch');
  assert.equal(decideAct(t({ tier: 'standard' }), t({ tier: 'standard' })), 'copy');
  assert.equal(decideAct(t({ tier: 'standard' }), t()), 'copy');
  assert.equal(decideAct(t(), t({ tier: 'standard' })), 'copy');
  assert.equal(decideAct(t(), t({ databaseServer: 'tenant-acme--inc41' })), 'copy');
});
test('an earlier generation, and a tenant that did not exist, are refused', () => {
  refused(() => decideAct(t({ generation: 1 }), t({ generation: 2 })), /generation/);
  refused(() => decideAct(null, t()), /did not exist/);
});

test('ids are checked whole, before they reach a path or a name', () => {
  for (const tenant of ['a--b', 'Acme', 'acme\n', 'acme; x', '../x', '']) refused(() => opened({ tenant }), /tenant/);
  for (const incident of ['42', 'inc42\n', 'inc-42', 'inc1234567']) refused(() => opened({ incident }), /incident/);
  refused(() => opened({ by: 'anna$(x)' }), /name/);
});
test('names: two underscores or two hyphens after the id, and within the limits of the longest', () => {
  assert.deepEqual(names('inc42', 'rec-acme'), { db: 'tenant_rec_acme', restored: 'tenant_rec_acme__restored_inc42',
    damaged: 'tenant_rec_acme__damaged_inc42', copy: 'copy-inc42', server: 'tenant-rec-acme--inc42' });
  const n = names('inc123456', 'a'.repeat(30));
  assert.ok(n.damaged.length <= 63 && n.restored.length <= 63 && n.server.length <= 50);
});

test('a step waits for the one before', () => {
  refused(() => start(opened(), { step: 2, by: 'anna', now: NOW }), /step 1/);
  refused(() => start(upTo(3), { step: 5, by: 'anna', now: NOW }), /step 4/);
  assert.equal(start(upTo(3), { step: 4, by: 'bruno', now: NOW }).running.by, 'bruno');
});
test('the last step can run again, an earlier one cannot', () => {
  assert.ok(start(upTo(8), { step: 8, by: 'anna', now: NOW }));
  refused(() => start(upTo(8), { step: 7, by: 'anna', now: NOW }), /step 8 is done/);
});
test('a step that died is taken over from the file', () => {
  const f = start(upTo(7), { step: 8, by: 'anna', now: NOW });
  const g = start(f, { step: 8, by: 'bruno', now: NOW });
  assert.equal(g.running.by, 'bruno');
  assert.match(g.log.at(-1), /bruno.*step 8.*anna/);
  refused(() => start(f, { step: 9, by: 'bruno', now: NOW }), /step 8/);
});
test('done is only for the step that is running', () => {
  refused(() => done(upTo(3), { step: 4, now: NOW, result: 'x', set: {} }), /not running/);
});
test('before the signatures another moment can be chosen, and what followed is forgotten', () => {
  const f = done(start(upTo(5), { step: 2, by: 'anna', now: NOW }), { step: 2, now: NOW, result: 'again', set: { momentUtc: '2026-12-24T12:00:00.000Z' } });
  assert.deepEqual(Object.keys(f.steps), ['1', '2']);
  refused(() => start(upTo(6), { step: 2, by: 'anna', now: NOW }), /signed/);
});
test('another moment can be chosen after a step before the signatures has failed, and only step 2 can', () => {
  for (const failed of [3, 4, 5, 6]) {
    const f = start(upTo(failed - 1), { step: failed, by: 'anna', now: NOW });
    if (failed < 6) refused(() => start(f, { step: 6, by: 'anna', now: NOW }), new RegExp(`step ${failed}`));
    const g = start(f, { step: 2, by: 'bruno', now: NOW });
    assert.equal(g.running.step, 2);
    assert.match(g.log.at(-1), new RegExp(`bruno.*step 2.*in place of step ${failed} of anna`));
    // Until the new moment is chosen, nothing goes on with the old one.
    refused(() => start(g, { step: failed, by: 'anna', now: NOW }), /step 2/);
    assert.deepEqual(Object.keys(done(g, { step: 2, now: NOW, result: 'again', set: {} }).steps), ['1', '2']);
  }
  refused(() => start(start(upTo(6), { step: 7, by: 'anna', now: NOW }), { step: 2, by: 'anna', now: NOW }), /step 7/);
});
test('two signatures: two roles, two people', () => {
  refused(() => sign(upTo(5), { signatures: ['tenant:tara'] }), /two signatures/);
  refused(() => sign(upTo(5), { signatures: ['tenant:tara', 'release:tara'] }), /two people/);
  refused(() => sign(upTo(5), { signatures: ['tenant:tara', 'tenant:tom'] }), /two signatures/);
  refused(() => sign(upTo(5), { signatures: ['tenant:tara', 'release:remo', 'release:x'] }), /two signatures/);
  refused(() => done(start(upTo(5), { step: 6, by: 'anna', now: NOW }), { step: 6, now: NOW, result: 'x', set: {} }), /signature/);
  assert.deepEqual(upTo(6).approvals.map((a) => a.by), ['tara', 'remo']);
});
test('refused by an approver: only the clean-up is left', () => {
  let f = sign(upTo(5), { refusedBy: 'tara' });
  f = done(start(f, { step: 6, by: 'anna', now: NOW }), { step: 6, now: NOW, result: 'refused', set: {} });
  refused(() => start(f, { step: 7, by: 'anna', now: NOW }), /refused/);
  assert.ok(start(f, { step: 14, by: 'anna', now: NOW }));
});
test('a closed incident does nothing more', () => {
  const f = upTo(14);
  assert.ok(f.closed);
  refused(() => start(f, { step: 14, by: 'anna', now: NOW }), /closed/);
});

test('the question is one expression', () => {
  assert.equal(checkQuestion('(select count(*) from orders) > 10'), '(select count(*) from orders) > 10');
  for (const q of ['true; drop table x', '', 'true -- x', 'true /* x', 'a\\gexec']) refused(() => checkQuestion(q), /question/);
});

const list = { since: '2026-12-01T00:00:00.000Z', lines: [
  { at: '2026-12-24T10:00:00.000Z', table: 'persons', column: 'id', value: '1' },
  { at: '2026-12-24T14:00:00.000Z', table: 'persons', column: 'id', value: "9'; drop table x --" },
  { at: '2026-12-24T15:00:00.000Z', table: 'orders', column: 'person', value: '9001' }] };
test('erasures made since the moment, the value as data', () => {
  const r = eraseSql(list, '2026-12-24T13:30:00.000Z');
  assert.deepEqual(r.tables, ['persons', 'orders']);
  assert.ok(r.sql.includes(`"id"::text = '9''; drop table x --'`));
  assert.ok(!r.sql.includes(`= '1'`));
  assert.ok(r.sql.startsWith('SET standard_conforming_strings = on;'));
});
test('after the erasures the rows are looked for again, with PostgreSQL\'s own functions only', () => {
  const r = eraseSql(list, '2026-12-24T13:30:00.000Z');
  assert.ok(r.check.startsWith('SET search_path = pg_catalog;'));
  assert.ok(!r.check.includes('DELETE'));
  assert.equal(r.check.match(/SELECT count\(\*\) FROM public\./g).length, r.sql.match(/DELETE FROM public\./g).length);
  assert.ok(r.check.includes(`"id"::text = '9''; drop table x --'`));
  assert.ok(eraseSql({ since: list.since, lines: [] }, '2026-12-24T13:30:00.000Z').check.endsWith('SELECT 0;\n'));
});
test('a list that begins after the moment proves nothing', () => {
  refused(() => eraseSql({ ...list, since: '2026-12-24T14:00:00.000Z' }, '2026-12-24T13:30:00.000Z'), /older than the erasure list/);
  refused(() => eraseSql({ since: list.since, lines: [{ ...list.lines[1], table: 'x"; --' }] }, '2026-12-24T13:30:00.000Z'), /table/);
  refused(() => eraseSql({ since: list.since, lines: [{ ...list.lines[1], at: 'yesterday' }] }, '2026-12-24T13:30:00.000Z'), /date/);
});
test('a table that the moment does not know has nothing to erase', () => {
  const r = eraseSql(list, '2026-12-24T13:30:00.000Z', ['persons']);
  assert.deepEqual(r.tables, ['persons']);
  assert.ok(!r.sql.includes('"orders"'));
});
test('tenants purged since the moment', () => {
  const p = { since: '2026-12-01T00:00:00.000Z', lines: [{ at: '2026-12-24T10:00:00.000Z', id: 'old' }, { at: '2026-12-24T14:00:00.000Z', id: 'rec-gone' }] };
  assert.deepEqual(purgedSince(p, '2026-12-24T13:30:00.000Z'), ['rec-gone']);
  refused(() => purgedSince({ ...p, lines: [{ at: p.since, id: 'a b' }] }, '2026-11-30T00:00:00.000Z'), /older/);
  refused(() => purgedSince({ ...p, lines: [{ at: p.since, id: 'a b' }] }, p.since), /tenant/);
});

const FILE = 'id: "globex"\nenv: "prod"\ngeneration: 1\ntier: "premium"\nclass: "customer"\ncluster: "in-cluster"\nring: "premium"\nlifecycle: "active"\n';
test('the tenant file: read, and one field changed', () => {
  assert.equal(tenantFile(FILE).generation, 1);
  assert.equal(tenantFile(FILE).tier, 'premium');
  assert.ok(setField(FILE, 'lifecycle', 'suspended').includes('lifecycle: "suspended"\n'));
  const s = setField(FILE, 'databaseServer', 'tenant-globex--inc43');
  assert.equal(s, `${FILE}databaseServer: "tenant-globex--inc43"\n`);
  assert.equal(setField(s, 'databaseServer', ''), FILE);
  refused(() => setField(FILE, 'tier', 'standard'), /field/);
  refused(() => setField(FILE, 'databaseServer', 'x"\ny: z'), /value/);
});

const EXAMPLES = new URL('../gitops/tenants/examples/', import.meta.url);
const LISTED = new URL('../gitops/tenants/examples-logins/', import.meta.url);
const listed = Object.fromEntries(readdirSync(LISTED).map((f) => [f.replace('.yaml', ''), readFileSync(new URL(f, LISTED), 'utf8')]));
const files = Object.fromEntries(readdirSync(EXAMPLES).map((f) => [f.replace('.yaml', ''), readFileSync(new URL(f, EXAMPLES), 'utf8')]));
test('the tenant file of a move: every example of the format is read, maps as maps', () => {
  for (const [name, text] of Object.entries(files)) assert.equal(tenantFile(text).id, 'acme', name);
  const f = tenantFile(files.accepted);
  assert.match(f.copied.result, /^[0-9a-f]{64}$/); assert.equal(f.copied.stop, 123456789); assert.equal(tenantFile(files.accepting).accepting, true);
});
test('a tenant that has arrived is restored as any other, and every other byte of its file stays', () => {
  for (const name of ['accepted', 'accepted-suspended', 'called-off', 'rehearsal-source']) {
    const text = files[name];
    assert.equal(decideAct(tenantFile(text), tenantFile(text)), 'copy', name);
    for (const value of ['suspended', 'active']) assert.equal(setField(text, 'lifecycle', value), text.split('\n').map((l) => (l.startsWith('lifecycle: ') ? `lifecycle: "${value}"` : l)).join('\n'), name);
    assert.equal(setField(setField(text, 'databaseServer', 'tenant-acme--inc43'), 'databaseServer', ''), text);
  }
  assert.ok(files.accepted.includes('copied: {"'));
});
test('no restore while the tenant moves, changes its tier or is being accepted, with the reason', () => {
  const now = Object.keys(files).filter((n) => whyNotNow(tenantFile(files[n])));
  assert.deepEqual(Object.keys(files).filter((n) => !now.includes(n)).sort(), ['accepted', 'accepted-suspended', 'called-off', 'called-off-suspended', 'rehearsal-source']);
  const then = tenantFile(files['called-off']);
  for (const [name, why] of [['departing', /departing.*called off/], ['departed', /departed to another hub/], ['arriving', /arriving/], ['prepared', /prepared/], ['accepting', /accepting.*provisioning Job/], ['accepting-suspended', /first resume/], ['opening', /not open yet.*productWaits/]]) {
    refused(() => decideAct({ ...then, generation: tenantFile(files[name]).generation }, tenantFile(files[name])), why);
    // Also between two steps of a restore that has begun.
    refused(() => setField(files[name], 'lifecycle', 'suspended'), why);
  }
  refused(() => setField(FILE.replace('lifecycle', 'move: "standard-to-premium"\nlifecycle'), 'lifecycle', 'suspended'), /changes its tier/);
  const at = tenantFile(files.accepted);
  refused(() => decideAct({ ...at, move: 'arriving' }, at), /had not arrived/); assert.equal(decideAct({ ...at, accepting: true }, at), 'copy');
});
test('a tenant whose releases have logins (ADR 0014) is restored as any other, and both lists stay in its file', () => {
  assert.deepEqual([tenantFile(listed['logins-leave']).logins, tenantFile(listed['logins-leave']).loginsLeave], [['1.8', '1.7', '1.6'], ['1.5']]);
  for (const [name, text] of Object.entries(listed)) {
    const file = tenantFile(text); assert.equal(file.id, 'acme', name);
    if (file.move || file.lifecycle === 'purge') continue;
    assert.equal(decideAct(file, file), 'copy', name);
    for (const value of ['suspended', 'active']) assert.equal(setField(text, 'lifecycle', value), text.replace(/^lifecycle: .*$/m, `lifecycle: "${value}"`), name);
  }
  // At that moment it may have had another list, or none: that is the operator's to ask for, and no reason to refuse.
  assert.equal(decideAct(tenantFile(FILE), { ...tenantFile(FILE), logins: ['1.8'] }), 'switch');
});
test('another spelling of a line is refused, and not lost', () => {
  for (const line of ['copied: {"stop":1}', 'copied: {"stop": 1, "stop": 2}', 'copied: {"stop": 1.0}', 'copied: {"a": {"b": 1}}', 'copied: {"a": [1]}', 'copied: {"a": null}', 'copied: {', 'copied: {"a": "x\\"y"}', 'logins: []', 'logins: ["1.8","1.7"]', 'logins: [1.8]', 'logins: ["1.8"', 'logins: [null]', 'logins: ["a\\"b"]', 'accepting: false', 'accepting: yes', 'accepting: "true" # x', 'stop: 01', 'stop: -1', 'stop: 1e3', 'x: |', 'id: "again"', ' stop: 1', 'stop:1'])
    for (const read of [tenantFile, (t) => setField(t, 'lifecycle', 'suspended')]) refused(() => read(`${FILE}${line}\n`), /not a line/);
  refused(() => setField(FILE.trimEnd(), 'lifecycle', 'suspended'), /line feed/); refused(() => setField(FILE.replace(/^lifecycle.*\n/m, ''), 'lifecycle', 'suspended'), /no lifecycle/); refused(() => setField(FILE, 'lifecycle', ''), /value/);
});

test('applied means both Applications of a tenant that has two, each at the tip of the tenants repository', () => {
  const app = (project, name, more = {}) => ({ metadata: { name }, spec: { project, sources: [{ helm: { releaseName: name.endsWith('--product') ? 'product' : 'tenant' } }, { ref: 'tenants' }] },
    status: { sync: { status: 'Synced', revisions: ['x', 'tip'] }, health: { status: 'Healthy' }, operationState: { phase: 'Succeeded' } }, ...more });
  const first = app('tenants', 'tenant-acme'), second = app('products', 'tenant-acme--product'), alone = app('tenant-recovery', 'tenant-rec-acme');
  assert.equal(whyNotApplied(first, second, 'tip'), null);
  assert.equal(whyNotApplied(alone, null, 'tip'), null); // of this piece: no product
  assert.match(whyNotApplied(null, null, 'tip'), /no Application/);
  assert.match(whyNotApplied(first, null, 'tip'), /tenant-acme--product.*not there/);
  const whole = structuredClone(first); whole.spec.sources.push({ helm: { releaseName: 'product' } }); // a hub that is not changed over
  assert.equal(whyNotApplied(whole, null, 'tip'), null);
  const never = structuredClone(second); delete never.status.operationState; // the placeholder never has a sync
  assert.equal(whyNotApplied(first, never, 'tip'), null);
  for (const [which, change, why] of [['sync', (s) => { s.sync.status = 'OutOfSync'; }, /OutOfSync/], ['health', (s) => { s.health.status = 'Progressing'; }, /Progressing/], ['an earlier file', (s) => { s.sync.revisions[1] = 'before'; }, /tip/],
    ['a running sync', (s) => { s.operationState.phase = 'Running'; }, /Running/], ['an error beside Synced', (s) => { s.conditions = [{ type: 'ComparisonError', message: 'unsigned' }]; }, /ComparisonError.*unsigned/]]) {
    for (const one of [first, second]) { const bad = structuredClone(one); change(bad.status); assert.match(whyNotApplied(one === first ? bad : first, one === second ? bad : second, 'tip'), why, `${which} of ${one.metadata.name}`); }
  }
});
