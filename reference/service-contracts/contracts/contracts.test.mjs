// K1 to K4 of design.md: what the check of the contract files refuses. Each refusal stands beside a control that passes.
import { after, test } from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync, spawnSync } from 'node:child_process';
import { existsSync, readFileSync, realpathSync, mkdirSync, mkdtempSync, renameSync, rmSync, symlinkSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { check, neighbours } from './checker.mjs';
import { MANIFEST, tree } from './releases.mjs';

const PLACED = 'components/orders/contract/sends/order-placed.v1.json';
const READS = 'components/billing/contract/accepts/orders.order-placed.v1.json';
const API = 'components/orders/contract/openapi.yaml';
const edit = (t, path, f) => { const o = JSON.parse(t.get(path)); f(o); return new Map(t).set(path, JSON.stringify(o)); };
const swap = (t, path, from, to) => { assert.ok(t.get(path).includes(from), `${from} is in ${path}`); return new Map(t).set(path, t.get(path).replace(from, to)); };
// The findings for one build, with changed trees of any builds.
const findings = (build, changed = {}, manifest = MANIFEST) => {
  const { previous, sent } = neighbours(manifest, build); const at = (b) => ({ build: b, tree: changed[b] ?? tree(b) });
  return check({ current: at(build), previous: previous.map(at), sent: sent.map(at) });
};
const refused = (list, re) => { assert.ok(list.length, 'something is refused'); assert.ok(list.some((f) => re.test(f)), `${re} is not in:\n${list.join('\n')}`); };

test('control: every release of the sample passes, the one that drops the v1 reader included', () => {
  for (const build of Object.keys(MANIFEST)) assert.deepEqual(findings(build), [], build);
});

test('K1 refused: a field that billing reads is removed, renamed or retyped in v1', () => {
  const t = tree('1.1.0');
  refused(findings('1.1.0', { '1.1.0': edit(t, PLACED, (s) => { delete s.properties.address; s.required = s.required.filter((r) => r !== 'address'); }) }), /order-placed\.v1.*address.*required/);
  refused(findings('1.1.0', { '1.1.0': edit(t, PLACED, (s) => { s.properties.addr = s.properties.address; delete s.properties.address; s.required = s.required.map((r) => (r === 'address' ? 'addr' : r)); }) }), /address/);
  refused(findings('1.1.0', { '1.1.0': edit(t, PLACED, (s) => { s.properties.total = { type: 'string' }; }) }), /total.*string.*integer/);
});

test('K1 refused also when nobody requires the field: a major version keeps its shape', () => {
  const loose = (t) => edit(t, READS, (s) => { s.required = ['order', 'status', 'total']; delete s.properties.address; });
  const alone = (t) => { const c = new Map(loose(t)); for (const k of c.keys()) if (k.includes('accepts/orders.order-') && k !== READS) c.set(k, loose(new Map([[READS, c.get(k)]])).get(READS)); return c; };
  const [r0, r1] = [alone(tree('1.0.0')), alone(tree('1.1.0'))];
  assert.deepEqual(findings('1.1.0', { '1.0.0': r0, '1.1.0': r1 }), []);
  const cut = (f) => findings('1.1.0', { '1.0.0': r0, '1.1.0': edit(r1, PLACED, f) });
  refused(cut((s) => { delete s.properties.address; s.required = s.required.filter((r) => r !== 'address'); }), /address.*removed.*new major version/);
  refused(cut((s) => { s.required = s.required.filter((r) => r !== 'address'); }), /address.*no longer required.*new major version/);
  refused(cut((s) => { s.properties.gift = { type: 'boolean' }; s.required.push('gift'); }), /gift.*new required.*new major version/);
  refused(cut((s) => { s.properties.status.enum.pop(); }), /cancelled.*removed.*new major version/);
  assert.deepEqual(cut((s) => { s.properties.gift = { type: 'boolean' }; }), [], 'control: a new optional field passes');
});

test('K2 refused: v2, or a new value, one release early', () => {
  const early = new Map([...tree('1.1.0')].filter(([k]) => !k.includes('/sends/order-')).concat([...tree('1.2.0')].filter(([k]) => k.includes('/sends/order-'))));
  refused(findings('1.1.0', { '1.1.0': early }), /order-placed\.v2.*1\.0\.0.*neither accepts nor ignores/);
  const value = (t, side) => { let c = t; for (const k of t.keys()) if (k.includes(side) && k.includes('order-')) c = edit(c, k, (s) => { s.properties.status.enum.push('returned'); }); return c; };
  refused(findings('1.4.0', { '1.4.0': value(value(tree('1.4.0'), '/sends/'), '/accepts/') }), /1\.3\.0.*returned/);
  const reader = value(tree('1.3.0'), '/accepts/');
  assert.deepEqual(findings('1.3.0', { '1.3.0': reader }), [], 'control: the reader learns it first');
  assert.deepEqual(findings('1.4.0', { '1.3.0': reader, '1.4.0': value(value(tree('1.4.0'), '/sends/'), '/accepts/') }), [], 'control: then it is sent');
});

test('K3 refused: the v1 reader removed at R3, although the release before sends v2', () => {
  const t = new Map([...tree('1.3.0')].filter(([k]) => !/accepts\/orders\.order-.*\.v1\.json$/.test(k)));
  refused(findings('1.3.0', { '1.3.0': t }), /order-placed\.v1.*1\.1\.0.*neither accepts nor ignores/);
  assert.deepEqual(findings('1.8.0'), [], 'control: removed at R8');
});

test('K3 a withdrawn release counts among the six, and the release after it goes back past it', () => {
  const m = { ...MANIFEST, '1.4.0': { ...MANIFEST['1.4.0'], previous: '1.2' } };
  assert.deepEqual(neighbours(m, '1.4.0'), { previous: ['1.2.0'], sent: ['1.0.0', '1.1.0', '1.2.0', '1.3.0'] });
  const withNew = (t) => new Map(t).set('components/orders/contract/sends/order-split.v1.json', JSON.stringify({ type: 'object', required: ['order'], properties: { order: { type: 'string' } } }));
  const ignores = 'components/billing/contract/ignores.yaml';
  const r3 = withNew(tree('1.3.0')).set(ignores, '- orders.order-split.v1\n');
  refused(findings('1.4.0', { '1.3.0': r3 }, m), /order-split\.v1.*1\.3\.0/);
  assert.deepEqual(findings('1.4.0', { '1.3.0': r3, '1.4.0': new Map(tree('1.4.0')).set(ignores, '- orders.order-split.v1\n') }, m), []);
});

test('K3 a manifest that does not reach back to the six is refused, and so are an unknown build and an unknown release', () => {
  const { '1.0.0': _, '1.1.0': __, ...late } = MANIFEST;
  assert.throws(() => neighbours(late, '1.4.0'), /six releases/);
  assert.throws(() => neighbours(MANIFEST, '2.0.0'), /not in the manifest/);
  assert.throws(() => neighbours({ ...MANIFEST, '1.4.0': { ...MANIFEST['1.4.0'], previous: '1.9' } }, '1.4.0'), /1\.9/);
  assert.throws(() => neighbours({ ...MANIFEST, '1.4.0;x': MANIFEST['1.4.0'] }, '1.4.0'), /name/);
});

test('K3 refused: a closed reader, an unknown keyword, a schema without a type', () => {
  const t = tree('1.1.0'); const one = (f) => findings('1.1.0', { '1.1.0': edit(t, READS, f) });
  refused(one((s) => { s.additionalProperties = false; }), /additionalProperties/);
  refused(one((s) => { s.properties.total.additionalProperties = false; }), /additionalProperties/);
  refused(one((s) => { s.properties.address.pattern = '^x'; }), /unknown keyword "pattern"/);
  refused(one((s) => { delete s.properties.address.type; }), /address.*type/);
  assert.deepEqual(one((s) => { s.additionalProperties = true; }), [], 'control');
});

test('K3 refused: a type neither accepted nor ignored, by this release or by the one before', () => {
  const add = (t) => new Map(t).set('components/orders/contract/sends/order-split.v1.json', JSON.stringify({ type: 'object', required: ['order'], properties: { order: { type: 'string' } } }));
  const ignore = (t) => new Map(t).set('components/billing/contract/ignores.yaml', '- orders.order-split.v1\n');
  refused(findings('1.3.0', { '1.3.0': add(tree('1.3.0')) }), /order-split\.v1.*neither accepts nor ignores/);
  refused(findings('1.3.0', { '1.3.0': ignore(add(tree('1.3.0'))) }), /1\.2\.0.*neither accepts nor ignores/);
  assert.deepEqual(findings('1.3.0', { '1.2.0': ignore(tree('1.2.0')), '1.3.0': ignore(add(tree('1.3.0'))) }), [], 'control');
  const gone = new Map([...tree('1.3.0')].filter(([k]) => !k.startsWith('components/billing/contract/accepts') && !k.endsWith('billing/contract/ignores.yaml')));
  refused(findings('1.3.0', { '1.3.0': gone }), /billing.*no longer/);
});

test('K3 refused: two files that feed one copy and require different fields', () => {
  refused(findings('1.1.0', { '1.1.0': edit(tree('1.1.0'), 'components/billing/contract/accepts/orders.order-status-changed.v1.json', (s) => { s.required = ['order', 'status']; }) }), /billing\.order_copy.*address/);
});

test('refused: a name that is not one of a contract, before it is used as a path', () => {
  for (const n of ['Order.v1.json', 'order-placed.json', 'order-placed.v1.json.bak', 'a.b.v1.json', 'x/../../y.v1.json', 'order-placed.v0.json', 'order-placed.v1.json\n'])
    refused(findings('1.1.0', { '1.1.0': new Map(tree('1.1.0')).set(`components/orders/contract/sends/${n}`, '{"type":"object"}') }), /name/);
  refused(findings('1.1.0', { '1.1.0': new Map(tree('1.1.0')).set('components/billing/contract/ignores.yaml', '- "orders.x.v1; drop"\n') }), /name/);
});

test('K4 refused without oasdiff: a call that the release before lacks, and a file with callbacks', () => {
  const calls = 'components/billing/contract/calls.yaml';
  const cancel = "- { service: orders, method: delete, path: '/v1/orders/{order}' }\n";
  const offer = (t) => swap(t, API, '    patch:\n', "    delete: { operationId: dropOrder, responses: { '204': { description: gone } } }\n    patch:\n");
  refused(findings('1.3.0', { '1.3.0': new Map(offer(tree('1.3.0'))).set(calls, cancel) }), /DELETE \/v1\/orders\/\{order\}.*1\.2\.0/);
  assert.deepEqual(findings('1.3.0', { '1.2.0': offer(tree('1.2.0')), '1.3.0': new Map(offer(tree('1.3.0'))).set(calls, cancel) }), [], 'control');
  refused(findings('1.3.0', { '1.3.0': swap(tree('1.3.0'), API, '      operationId: placeOrder\n', "      operationId: placeOrder\n      callbacks: { done: { '{$request.body#/url}': { post: { responses: { '200': { description: ok } } } } } }\n") }), /callbacks/);
});

test('K4 refused without oasdiff: a method that is not one, a part from elsewhere, aliases that multiply', () => {
  const calls = 'components/billing/contract/calls.yaml'; const call = (method, path) => findings('1.3.0', { '1.3.0': new Map(tree('1.3.0')).set(calls, `- { service: orders, method: ${method}, path: '${path}' }\n`) });
  assert.deepEqual(call('patch', '/v1/orders/{order}'), [], 'control'); refused(call('constructor', '/v1/orders/{order}'), /CONSTRUCTOR/); refused(call('parameters', '/v1/orders/{order}'), /PARAMETERS/); refused(call('name', 'constructor'), /NAME/);
  const api = (extra) => findings('1.3.0', { '1.3.0': new Map(tree('1.3.0')).set(API, `${tree('1.3.0').get(API)}${extra}`) });
  assert.deepEqual(api("    Local: { $ref: '#/components/schemas/Order' }\n"), [], 'control: inside the file');
  for (const ref of ['https://example.com/order.json', './order.yaml#/Order', '/etc/hosts', '#Order']) refused(api(`    Else: { $ref: '${ref}' }\n`), /\$ref/);
  const bomb = `x-a0: &a0 { x: 1 }\n${Array.from({ length: 40 }, (_, i) => `x-a${i + 1}: &a${i + 1} [*a${i}, *a${i}]\n`).join('')}`;
  const r = spawnSync('node', ['--input-type=module', '-e', `import { parse } from ${JSON.stringify(new URL('checker.mjs', import.meta.url).href)}; parse(new Map([[${JSON.stringify(API)}, process.env.BOMB]]))`], { env: { ...process.env, BOMB: bomb }, timeout: 5000 });
  assert.equal(r.status, 0, 'read in five seconds');
});

// The command, on a Git repository with release tags.
const dir = mkdtempSync(join(tmpdir(), 'cad-contracts-')); after(() => rmSync(dir, { recursive: true, force: true }));
const CLI = fileURLToPath(new URL('check.mjs', import.meta.url));
const git = (...a) => execFileSync('git', ['-C', dir, '-c', 'user.name=t', '-c', 'user.email=t@example.com', '-c', 'commit.gpgsign=false', '-c', 'tag.gpgsign=false', '-c', 'core.hooksPath=/dev/null', ...a], { encoding: 'utf8' });
const lay = (build) => { rmSync(join(dir, 'components'), { recursive: true, force: true }); for (const [p, text] of tree(build)) { mkdirSync(dirname(join(dir, p)), { recursive: true }); writeFileSync(join(dir, p), text); } };
const cli = (...a) => { const r = spawnSync('node', [CLI, '--repo', dir, '--manifest', join(dir, 'releases.json'), ...a], { encoding: 'utf8' }); return { code: r.status, out: r.stdout + r.stderr }; };
test('K3 the command reads the release tags; a missing tag is a failure, not a skip', () => {
  git('init', '-q'); writeFileSync(join(dir, 'releases.json'), JSON.stringify(MANIFEST));
  for (const b of ['1.0.0', '1.1.0', '1.2.0']) { lay(b); git('add', '-A'); git('commit', '-q', '--allow-empty', '-m', b); git('tag', `v${b}`); }
  lay('1.3.0');
  const good = cli('--build', '1.3.0', '--without-calls'); assert.equal(good.code, 0, good.out); assert.match(good.out, /oasdiff.*NOT CHECKED/);
  rmSync(join(dir, READS)); const bad = cli('--build', '1.3.0', '--without-calls'); assert.equal(bad.code, 1, bad.out); assert.match(bad.out, /order-placed\.v1/);
  lay('1.3.0'); git('tag', '-d', 'v1.0.0');
  const gone = cli('--build', '1.3.0', '--without-calls'); assert.equal(gone.code, 1, gone.out); assert.match(gone.out, /v1\.0\.0.*missing/);
  assert.equal(cli('--build', '1.3.0; ls').code, 2);
});
test('K3 the command refuses a contract behind a symbolic link, which it would not read', () => {
  git('tag', 'v1.0.0', 'v1.1.0'); const sends = join(dir, 'components/orders/contract/sends'); const run = () => cli('--build', '1.3.0', '--without-calls');
  lay('1.3.0'); assert.equal(run().code, 0, 'control'); writeFileSync(join(dir, 'secret.json'), '{"type":"object"}'); symlinkSync(join(dir, 'secret.json'), join(sends, 'order-secret.v1.json'));
  const file = run(); assert.equal(file.code, 1, file.out); assert.match(file.out, /order-secret.*symbolic link/);
  lay('1.3.0'); renameSync(join(dir, 'components/billing'), join(dir, 'elsewhere')); symlinkSync(join(dir, 'elsewhere'), join(dir, 'components/billing'));
  const folder = run(); assert.equal(folder.code, 1, folder.out); assert.match(folder.out, /billing.*symbolic link/); rmSync(join(dir, 'elsewhere'), { recursive: true }); git('tag', '-d', 'v1.0.0'); lay('1.3.0');
});
// A command in the place of oasdiff, which only keeps what it is given.
const spy = () => {
  const log = mkdtempSync(join(dir, 'spy-')); const file = join(log, 'oasdiff'); writeFileSync(file, `#!/bin/sh\n[ "$1" = --version ] && { echo spy; exit 0; }\ncat "$2" "$3" >> "${log}/given"; echo "in $(pwd -P), config $OASDIFF_CONFIG." > "${log}/where"\n`, { mode: 0o700 });
  const run = (oasdiff = file) => { const r = spawnSync('node', [CLI, '--repo', dir, '--manifest', join(dir, 'releases.json'), '--build', '1.3.0'], { cwd: dir, encoding: 'utf8', env: { ...process.env, OASDIFF: oasdiff, OASDIFF_CONFIG: 'mine.yaml' } }); return { code: r.status, out: r.stdout + r.stderr, where: existsSync(join(log, 'where')) ? readFileSync(join(log, 'where'), 'utf8') : null, given: existsSync(join(log, 'given')) ? readFileSync(join(log, 'given'), 'utf8') : null }; };
  return run;
};
const OUT = "    Else: { $ref: 'https://example.com/order.json' }\n"; const append = (text) => writeFileSync(join(dir, API), `${tree('1.3.0').get(API)}${text}`);
test('K4 oasdiff gets no file of a build that the check has refused, neither this one nor a tag', () => {
  git('tag', '-f', 'v1.0.0', 'v1.1.0'); lay('1.3.0'); const good = spy()(); assert.equal(good.code, 0, good.out); assert.match(good.given, /placeOrder/, 'control: it gets the files');
  append(OUT); const mine = spy()(); assert.equal(mine.code, 1); assert.match(mine.out, /\$ref/); assert.equal(mine.given, null, 'this build');
  const none = spy()('/nowhere/oasdiff'); assert.equal(none.code, 1); assert.match(none.out, /\$ref/); assert.match(none.out, /oasdiff not found/, 'both are said');
  const was = git('rev-parse', 'v1.2.0').trim(); lay('1.2.0'); append(OUT); git('add', '-A', 'components'); git('commit', '-q', '-m', 'x'); git('tag', '-f', 'v1.2.0'); lay('1.3.0');
  const before = spy()(); assert.equal(before.code, 1); assert.match(before.out, /1\.2\.0.*\$ref/); assert.equal(before.given, null, 'the tag'); git('tag', '-f', 'v1.2.0', was);
});
test('K4 oasdiff runs outside the repository: a .oasdiff file of the pull request could tell it what to ignore', () => {
  lay('1.3.0'); const r = spy()(); assert.equal(r.code, 0, r.out); assert.match(r.where, /config \.\n$/); assert.ok(!r.where.includes(`in ${realpathSync(dir)},`), r.where);
});
test('K4 oasdiff gets what the check has read, not the text that another YAML reader could read otherwise', () => {
  lay('1.3.0'); append('# only a comment of the text\n'); const r = spy()(); assert.equal(r.code, 0, r.out); assert.ok(!r.given.includes('# only a comment')); assert.match(r.given, /placeOrder/);
  append('    Twice: &x { type: string }\n    Again: *x\n'); const alias = spy()(); assert.equal(alias.code, 1); assert.match(alias.out, /alias/); assert.equal(alias.given, null); lay('1.3.0');
});
test('K4 the command fails when oasdiff is not there and nobody said to go without', () => {
  git('tag', '-f', 'v1.0.0', 'v1.1.0');
  const r = spawnSync('node', [CLI, '--repo', dir, '--manifest', join(dir, 'releases.json'), '--build', '1.3.0'], { encoding: 'utf8', env: { ...process.env, OASDIFF: '/nowhere/oasdiff' } });
  assert.equal(r.status, 1, r.stdout); assert.match(r.stdout + r.stderr, /oasdiff.*not found/);
});
