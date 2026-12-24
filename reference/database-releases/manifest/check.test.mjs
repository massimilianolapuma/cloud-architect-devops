// L1, L2, L3 of `task db-releases:check`: every refusal beside a control that passes.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { checkAlembic, checkAll, checkManifest, checkMigration, checkProgram, load } from './check.mjs';

const EARLIER = { postgres: ['CREATE TABLE app.item (id bigint PRIMARY KEY, code varchar(8) NOT NULL, label text)'], sqlserver: ['CREATE TABLE dbo.item (id bigint PRIMARY KEY, code varchar(8) NOT NULL, label varchar(50))'], mongodb: ["await db.createCollection('item', { maxTimeMS: 5000 })"] };
const run = (engine, cls, text, more = {}) => checkMigration({ engine, id: 'x', declared: { class: cls, ...more }, text, earlier: EARLIER[engine] });
const refused = (engine, cls, text, why, more) => assert.match(run(engine, cls, text, more).join('\n'), why, `${engine}: ${text}`);
const passes = (engine, cls, text, more) => assert.deepEqual(run(engine, cls, text, more), [], `${engine}: ${text}`);

const M = { maxTimeMS: 5000 }; const ms = JSON.stringify(M);
const REMOVE = { postgres: 'ALTER TABLE app.item DROP COLUMN code', sqlserver: 'ALTER TABLE [dbo].[item] DROP COLUMN [code]', mongodb: `await db.collection('item').updateMany({}, { $unset: { code: '' } }, ${ms})` };
const RENAME = { postgres: 'ALTER TABLE app.item RENAME COLUMN code TO number', sqlserver: "EXEC sp_rename N'dbo.item.code', N'number', 'COLUMN'", mongodb: `await db.collection('item').updateMany({}, { $rename: { code: 'number' } }, ${ms})` };
const DELETE = { postgres: 'DELETE FROM app.item WHERE id > 5', sqlserver: 'DELETE FROM dbo.item WHERE id > 5', mongodb: `await db.collection('item').deleteMany({}, ${ms})` };
const RELAX = {
  postgres: 'ALTER TABLE app.item ALTER COLUMN code DROP NOT NULL',
  sqlserver: 'ALTER TABLE dbo.item ALTER COLUMN code varchar(8) NULL',
  mongodb: `await db.command({ collMod: 'item', validator: {}, validationLevel: 'off', maxTimeMS: 5000 })`,
};
const TYPE = { postgres: 'ALTER TABLE app.item ALTER COLUMN code TYPE bigint', sqlserver: 'ALTER TABLE dbo.item ALTER COLUMN code bigint NULL', mongodb: `await db.collection('item').updateMany({}, [{ $set: { code: { $toLong: '$code' } } }], ${ms})` };
for (const e of ['postgres', 'sqlserver', 'mongodb']) {
  test(`L1 ${e}: a removal, a rename, another type or a deletion of rows declared additive is refused`, () => {
    refused(e, 'additive', REMOVE[e], /destructive/); refused(e, 'additive', DELETE[e], /destructive|kept_/);
    refused(e, 'additive', RENAME[e], /not allowed in one step/); refused(e, 'additive', TYPE[e], /not allowed in one step/);
  });
  test(`L1 ${e} control: relaxing a rule passes; a removal declared destructive passes`, () => {
    passes(e, 'additive', RELAX[e]); passes(e, 'destructive', REMOVE[e], { last_used: '1.7' });
  });
}
test('L1 a declaration is not lowered by words in a comment or in a string', () => {
  passes('postgres', 'additive', "-- DROP COLUMN code comes later\nCOMMENT ON TABLE app.item IS 'DROP TABLE'");
  refused('postgres', 'additive', "ALTER TABLE app.item /* x */ DROP\n COLUMN code", /destructive/);
  refused('postgres', 'transforming', "DO $$ BEGIN EXECUTE 'DROP TABLE app.item'; END $$", /builds its commands/);
});
test('L1 two forms that EF Core writes: the same type again, and its own look-up of a default', () => {
  passes('postgres', 'additive', 'ALTER TABLE app.item ALTER COLUMN code TYPE varchar(8);ALTER TABLE app.item ALTER COLUMN code DROP NOT NULL');
  refused('postgres', 'additive', 'ALTER TABLE app.item ALTER COLUMN code TYPE varchar(9)', /another type/);
  const lookup = (tail) => `DECLARE @var1 nvarchar(max);\nSELECT @var1 = QUOTENAME(OBJECT_NAME([c].[default_object_id]))\nFROM [sys].[columns] [c]\nWHERE [c].[object_id] = OBJECT_ID(N'[app].[item]') AND [c].[name] = N'code';\nIF @var1 IS NOT NULL EXEC(N'ALTER TABLE [app].[item] DROP ${tail} ' + @var1 + ';');\n`;
  passes('sqlserver', 'additive', `${lookup('CONSTRAINT')}ALTER TABLE [dbo].[item] ALTER COLUMN [code] varchar(8) NULL`);
  refused('sqlserver', 'additive', lookup('COLUMN'), /builds its commands/);
});
test('L1 a unique rule on a table that the same migration creates is an addition', () => {
  passes('postgres', 'additive', 'CREATE TABLE app.t (a int); CREATE UNIQUE INDEX ux_t ON app.t (a)');
  refused('postgres', 'additive', 'CREATE TABLE app.t (a int); CREATE UNIQUE INDEX ux_i ON app.item (code)', /transforming/);
  const index = (c) => `await db.createCollection('t', ${ms}); await db.collection('${c}').createIndex({ a: 1 }, { unique: true, maxTimeMS: 5000 })`;
  passes('mongodb', 'additive', index('t')); refused('mongodb', 'additive', index('item'), /transforming/);
});
test('L1 a unique index may go only when another unique rule takes its place', () => {
  refused('postgres', 'transforming', 'DROP INDEX app.ux_code', /destructive/);
  passes('postgres', 'transforming', 'DROP INDEX app.ux_code; CREATE UNIQUE INDEX ux_number ON app.item (number)');
  refused('postgres', 'additive', 'CREATE UNIQUE INDEX ux_number ON app.item (number)', /transforming/);
});

const base = { builds: { '1.8.1': { release: '1.8', previous: '1.7', shape: 'R3', migrations: ['a'] }, '1.9.1': { release: '1.9', previous: '1.8', shape: 'R4', migrations: ['a', 'rm'], removes: ['code'] }, '1.9.2': { release: '1.9', previous: '1.8', shape: 'R4', migrations: ['a', 'rm', 'p'], removes: ['code'] } } };
const mig = (rm, p) => ({ a: { file: '1_a', release: '1.5', class: 'additive' }, rm: { file: '2_rm', release: '1.9', class: 'destructive', holds_data: true, last_used: '1.7', ...rm }, p: { file: '3_p', release: '1.9', class: 'additive', ...p } });
const manifest = (rm, p) => checkManifest({ ...base, migrations: mig(rm, p) }).join('\n');
test('L2 control: a removal two releases after the last use, and a patch that removes its own index, pass', () => {
  assert.equal(manifest(), '');
  assert.equal(manifest({}, { patch: true, class: 'destructive', removes_own: 'index', created_in: '1.9', last_used: '1.9' }), '');
});
test('L2 refuses a removal whose last use is the previous release, or that names none', () => {
  assert.match(manifest({ last_used: '1.8' }), /last_used 1\.8 is not older than the previous release 1\.8/);
  assert.match(manifest({ last_used: undefined }), /names no last_used/);
});
test('L2 refuses, in a patch build, the removal of anything but the release\'s own index or rule', () => {
  assert.match(manifest({}, { patch: true, class: 'destructive', last_used: '1.7', holds_data: true }), /patch build/);
  assert.match(manifest({}, { patch: true, class: 'destructive', removes_own: 'index', created_in: '1.8', last_used: '1.7' }), /patch build/);
  assert.match(manifest({}, { patch: true, class: 'destructive', removes_own: 'index', created_in: '1.9', replaced: 'ux_old', last_used: '1.9' }), /replaced/);
});
test('L2 a build that needs a backfill is followed by builds that need it too', () => {
  const b = structuredClone(base.builds); b['1.8.1'].needs_backfill = ['number'];
  assert.match(checkManifest({ builds: b, migrations: mig() }).join('\n'), /1\.9\.1.*needs_backfill/);
});

test('L3 refuses Migrate(target) and upgrade head', () => {
  assert.match(checkProgram('x.cs', 'db.Database.Migrate("Seventeen");').join(), /Migrate/);
  assert.match(checkProgram('x.cs', 'await db.Database.MigrateAsync(target, ct);').join(), /Migrate/);
  assert.match(checkProgram('x.py', 'command.upgrade(cfg, "head")').join(), /heads/);
  assert.deepEqual(checkProgram('x.cs', 'db.Database.Migrate();'), []); assert.deepEqual(checkProgram('x.py', 'command.upgrade(cfg, "heads")'), []);
});
test('L3 refuses a MongoDB operation without maxTimeMS', () => {
  refused('mongodb', 'additive', "await db.collection('item').createIndex({ label: 1 }, { name: 'ix' })", /maxTimeMS/);
  refused('mongodb', 'additive', "await db.command({ collMod: 'item' })", /maxTimeMS/);
  passes('mongodb', 'additive', `await db.collection('item').createIndex({ label: 1 }, { name: 'ix', ...${ms} })`);
});
test('L3 refuses a step outside a transaction that does not check its result', () => {
  refused('postgres', 'additive', 'CREATE INDEX CONCURRENTLY ix ON app.item (label)', /check/);
  refused('postgres', 'additive', 'CREATE INDEX CONCURRENTLY IF NOT EXISTS ix ON app.item (label)', /check/);
  passes('postgres', 'additive', 'DROP INDEX CONCURRENTLY IF EXISTS app.ix; CREATE INDEX CONCURRENTLY ix ON app.item (label)');
  refused('mongodb', 'transforming', `await db.collection('item').updateOne({ _id: 1 }, { $inc: { n: 10 } }, ${ms})`, /check|added/);
});
test('L3 refuses long work inside the deployment', () => {
  refused('postgres', 'transforming', 'UPDATE app.item SET number = 1', /long work/);
  refused('sqlserver', 'transforming', 'UPDATE dbo.item SET number = 1', /long work/);
  refused('mongodb', 'transforming', `await db.collection('item').updateMany({}, { $set: { n: 1 } }, ${ms})`, /long work/);
  refused('postgres', 'additive', 'ALTER TABLE app.item ADD COLUMN b text', /long work/, { long: true });
});
test('L3 refuses an Alembic file that runs something else than its whole list of statements', () => {
  const good = 'STEPS = """SQL\nCREATE TABLE app.t (a int)"""\n\n\ndef upgrade():\n    for step in STEPS.removeprefix("SQL\\n").split(";\\n"):\n        op.execute(step)\n';
  assert.deepEqual(checkAlembic('x.py', good), []);
  assert.match(checkAlembic('x.py', good.replace('split(";\\n")', 'split(";\\n")[1:]')).join(), /whole list/);
  assert.match(checkAlembic('x.py', `${good}        op.drop_column("item", "code")\n`).join(), /op\.drop_column/);
});
test('the builds and migrations of this piece pass', () => assert.deepEqual(checkAll(load()), []));
