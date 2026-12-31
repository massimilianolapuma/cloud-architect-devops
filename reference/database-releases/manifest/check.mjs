// The class check (SR-D3) and the rules of a build's manifest. It may only raise a class: it fails when
// the text of a migration contradicts its declaration. A net, not the proof: a pattern does not see a
// command that a migration builds at run time, so such a command is refused where it can be recognised.
import { existsSync, readFileSync, readdirSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { join } from 'node:path';

const HERE = fileURLToPath(new URL('..', import.meta.url));
const ORDER = ['additive', 'transforming', 'destructive'];
const num = (r) => r.split('.').map(Number);
const older = (a, b) => { const [x, y] = [num(a), num(b)]; return x[0] - y[0] || x[1] - y[1]; };

// Comments and strings out: words in them are not statements.
const bareSql = (t) => t.replace(/--[^\n]*/g, ' ').replace(/\/\*[\s\S]*?\*\//g, ' ').replace(/'(?:[^']|'')*'/g, "''").replace(/[[\]"]/g, '').replace(/\s+/g, ' ');
const bareJs = (t) => t.replace(/\/\*[\s\S]*?\*\//g, ' ').replace(/(^|\s)\/\/[^\n]*/g, ' ');

const typeOf = (earlier, column) => {
  for (const t of [...earlier].reverse()) { const m = new RegExp(`\\b${column}\\s+(?!type\\b|drop\\b|set\\b)(\\w+(?:\\s*\\([^)]*\\))?)`, 'i').exec(bareSql(t)); if (m) return m[1].replace(/\s/g, '').toLowerCase(); }
  return null;
};

// EF Core on SQL Server looks up the name of a default constraint before it changes a column. Only this text.
const EF_DEFAULT = /DECLARE (@var\d*) nvarchar\(max\);\s*SELECT \1 = QUOTENAME\(OBJECT_NAME\(\[c\]\.\[default_object_id\]\)\)\s*FROM \[sys\]\.\[columns\] \[c\]\s*WHERE \[c\]\.\[object_id\] = OBJECT_ID\(N'[^']*'\) AND \[c\]\.\[name\] = N'[^']*';\s*IF \1 IS NOT NULL EXEC\(N'ALTER TABLE [[\]\w.]+ DROP CONSTRAINT ' \+ \1 \+ ';'\);/g;
const plainType = (x) => x.replace(/\s/g, '').toLowerCase();

function readSql(engine, text, earlier) {
  const t = bareSql(text.replace(EF_DEFAULT, '')); const found = []; const bad = [];
  const add = (cls, what) => found.push({ cls, what });
  if (/\bEXECUTE\s*\(?\s*(''|format|@)|\bEXEC\s*\(|sp_executesql/i.test(t) || /\bDO\s+\$\w*\$[\s\S]*\bEXECUTE\b/i.test(t)) bad.push('builds its commands at run time: the check cannot read them');
  if (/\bRENAME\b|\bsp_rename\b/i.test(t)) bad.push('a rename is not allowed in one step');
  for (const m of t.matchAll(/ALTER COLUMN (\w+) (?:SET DATA )?TYPE (\w+(?:\s*\([^)]*\))?)( USING)?/gi)) if (m[3] || typeOf(earlier, m[1]) !== plainType(m[2])) bad.push('another type is not allowed in one step');
  if (engine === 'sqlserver') for (const m of t.matchAll(/ALTER COLUMN (\w+) (\w+(?:\s*\([^)]*\))?)( NOT NULL)?/gi)) {
    const was = typeOf(earlier, m[1]); const is = plainType(m[2]);
    if (was !== is) bad.push(`another type is not allowed in one step: ${m[1]} was ${was ?? 'not found'}, is ${is}`);
    if (m[3]) add('transforming', 'a column becomes mandatory');
  }
  if (/\bDROP (TABLE|SCHEMA|VIEW|COLUMN|CONSTRAINT|TRIGGER)\b/i.test(t) || /\bTRUNCATE\b/i.test(t)) add('destructive', 'a removal');
  if (/\bDELETE (FROM )?\w/i.test(t)) add('destructive', 'a deletion of rows: move them to a kept_ table');
  const unique = /\bCREATE UNIQUE (NONCLUSTERED )?INDEX\b/i.test(t);
  for (const m of t.matchAll(/\bDROP INDEX (CONCURRENTLY )?(IF EXISTS )?(?:\w+\.)?(\w+)/gi)) {
    const again = new RegExp(`CREATE (UNIQUE )?(NONCLUSTERED )?INDEX (CONCURRENTLY )?${m[3]}\\b`, 'i').test(t);
    if (!again && !unique) add('destructive', `the index ${m[3]} goes and nothing takes its place`);
  }
  const made = [...t.matchAll(/\bCREATE TABLE (?:IF NOT EXISTS )?([\w.]+)/gi)].map((m) => m[1].toLowerCase());
  if ([...t.matchAll(/\bCREATE UNIQUE (?:NONCLUSTERED )?INDEX (?:CONCURRENTLY )?(?:IF NOT EXISTS )?\w+ ON ([\w.]+)/gi)].some((m) => !made.includes(m[1].toLowerCase()))) add('transforming', 'a unique rule that rows may break');
  if (/\bSET NOT NULL\b|\bADD (CONSTRAINT|CHECK|UNIQUE)\b/i.test(t)) add('transforming', 'a stricter rule');
  if (/\bUPDATE \w[\w.]* SET\b/i.test(t)) { add('transforming', 'rows are changed'); bad.push('long work inside the deployment: a change of rows belongs to a backfill'); }
  for (const m of t.matchAll(/\bCREATE (UNIQUE )?INDEX CONCURRENTLY (IF NOT EXISTS )?(\w+)/gi)) {
    if (!new RegExp(`DROP INDEX CONCURRENTLY IF EXISTS (\\w+\\.)?${m[3]}\\b[\\s\\S]*CREATE (UNIQUE )?INDEX CONCURRENTLY ${m[3]}\\b`, 'i').test(t)) bad.push(`${m[3]}: a step outside a transaction does not check its result: an invalid index would stay`);
  }
  return { found, bad };
}

// Each driver call with its arguments, brackets matched.
export function calls(text) {
  const out = []; const names = /\.(command|createCollection|createIndex|createIndexes|dropIndex|dropIndexes|drop|find|findOne|countDocuments|aggregate|distinct|insertOne|insertMany|updateOne|updateMany|replaceOne|findOneAndUpdate|deleteOne|deleteMany|bulkWrite|rename|renameCollection|listCollections|indexes|listIndexes)\(/g;
  for (const m of text.matchAll(names)) {
    let i = m.index + m[0].length, depth = 1; const from = i;
    for (; i < text.length && depth; i += 1) { if ('([{'.includes(text[i])) depth += 1; else if (')]}'.includes(text[i])) depth -= 1; }
    out.push({ name: m[1], args: text.slice(from, i - 1), on: /collection\('(\w+)'\)$/.exec(text.slice(0, m.index))?.[1] });
  }
  return out;
}
function readMongo(text) {
  const t = bareJs(text); const found = []; const bad = []; const all = calls(t);
  const add = (cls, what) => found.push({ cls, what });
  const made = all.filter((c) => c.name === 'createCollection').map((c) => /^\s*'(\w+)'/.exec(c.args)?.[1]);
  const unique = all.some((c) => c.name === 'createIndex' && /unique:\s*true/.test(c.args));
  if (/\beval\(|new Function\(/.test(t)) bad.push('builds its commands at run time: the check cannot read them');
  for (const c of all) {
    if (!/maxTimeMS/.test(c.args)) bad.push(`${c.name}: no maxTimeMS`);
    if (/\$rename\b/.test(c.args) || /^rename/.test(c.name)) bad.push('a rename is not allowed in one step');
    if (/\$(toLong|toInt|toString|toDouble|toDecimal|convert)\b/.test(c.args)) bad.push('another type is not allowed in one step');
    if (/\$inc\b/.test(c.args)) bad.push('a value is added to, not set: a second run would not check its result');
    if (/\$unset\b/.test(c.args) || ['drop', 'deleteOne', 'deleteMany'].includes(c.name)) add('destructive', c.name.startsWith('delete') ? 'a deletion of rows: move them to a kept_ collection' : 'a removal');
    else if (['updateOne', 'updateMany', 'replaceOne', 'bulkWrite', 'findOneAndUpdate'].includes(c.name)) { add('transforming', 'documents are changed'); if (c.name !== 'updateOne') bad.push('long work inside the deployment: a change of documents belongs to a backfill'); }
    if (c.name.startsWith('dropIndex') && !unique) add('destructive', 'an index goes and nothing takes its place');
    if (c.name === 'createIndex' && /unique:\s*true/.test(c.args) && !made.includes(c.on)) add('transforming', 'a unique rule that documents may break');
    if (/collMod/.test(c.args) && /validator:\s*\{\s*[$\w]/.test(c.args)) add('transforming', 'a validator');
  }
  return { found, bad };
}

export function checkMigration({ engine, id, declared, text, earlier = [] }) {
  const { found, bad } = engine === 'mongodb' ? readMongo(text) : readSql(engine, text, earlier);
  const errors = bad.map((b) => `${engine} ${id}: ${b}`);
  for (const f of found) if (ORDER.indexOf(f.cls) > ORDER.indexOf(declared.class)) errors.push(`${engine} ${id}: declared ${declared.class}, but it is ${f.cls}: ${f.what}`);
  if (declared.long) errors.push(`${engine} ${id}: long work inside the deployment`);
  return errors;
}

export function checkManifest({ builds, migrations }) {
  const errors = []; const say = (build, m) => errors.push(`${build}: ${m}`);
  for (const [build, b] of Object.entries(builds)) {
    if (!build.startsWith(`${b.release}.`)) say(build, `is not a build of release ${b.release}`);
    if (b.previous && older(b.previous, b.release) >= 0) say(build, `previous ${b.previous} is not older than ${b.release}`);
    for (const id of b.migrations) {
      const m = migrations[id]; if (!m) { say(build, `migration ${id} is not declared`); continue; }
      if (m.release !== b.release || m.class !== 'destructive') continue;
      const own = m.removes_own && m.created_in === b.release && !m.holds_data;
      if (m.patch && !own) say(build, `${id}: a patch build may remove only an index or a rule that its own release created`);
      if (m.patch && m.replaced) say(build, `${id}: the rule replaced ${m.replaced}: relax it, do not remove it`);
      if (m.patch) continue;
      if (!m.last_used) say(build, `${id}: a removal names no last_used`);
      else if (!b.previous || older(m.last_used, b.previous) >= 0) say(build, `${id}: last_used ${m.last_used} is not older than the previous release ${b.previous}`);
    }
    for (const [other, o] of Object.entries(builds)) if (older(o.release, b.release) < 0) for (const n of o.needs_backfill ?? []) if (!b.needs_backfill?.includes(n)) say(build, `needs_backfill ${n} of ${other} is not kept`);
  }
  return errors;
}

export function checkProgram(name, text) {
  const errors = [];
  if (/\.cs$/.test(name) && /\.Migrate(Async)?\(\s*(?!\)|ct\)|cancellationToken\))/.test(text)) errors.push(`${name}: Migrate with a target runs the Down of a later migration: call it without one`);
  if (/\.py$/.test(name) && /upgrade\([^)\n]*["']head["']/.test(text)) errors.push(`${name}: upgrade heads, never head`);
  return errors;
}

/** The text that the class check reads has to be what runs: one list, whole, and no other operation. */
export function checkAlembic(name, text) {
  const errors = []; const lists = text.match(/^STEPS = """SQL$/gm) ?? [];
  if (lists.length !== 1 || !/for step in STEPS\.removeprefix\("SQL\\n"\)\.split\(";\\n"\):\n\s+op\.execute\(step\)\n/.test(text)) errors.push(`${name}: upgrade has to run the whole list STEPS, as it is`);
  for (const m of text.matchAll(/\bop\.(\w+)(\([^)\n]*\))?/g)) if (!(m[1] === 'execute' && m[2] === '(step)') && m[1] !== 'get_context') errors.push(`${name}: op.${m[1]} is not in the list STEPS`);
  return errors;
}

export function load() {
  const read = (p) => readFileSync(join(HERE, p), 'utf8');
  const builds = JSON.parse(read('builds.json')); const migrations = JSON.parse(read('migrations.json')); const texts = {};
  // What each tool runs: for EF Core the SQL that it generates (`task ref:database-releases` checks that
  // these files are current), for Alembic the statements in its files, for migrate-mongo the files.
  for (const id of Object.keys(migrations)) {
    const { file } = migrations[id];
    for (const [engine, path] of [['postgres', `dotnet/sql/postgres/${file}.sql`], ['sqlserver', `dotnet/sql/sqlserver/${file}.sql`], ['mongodb', `typescript/migrations/${file}.ts`]]) texts[`${engine}|${engine}|${id}`] = existsSync(join(HERE, path)) ? read(path) : null;
    const py = existsSync(join(HERE, `python/versions/${file}.py`)) ? read(`python/versions/${file}.py`) : null;
    texts[`alembic|postgres|${id}`] = py && [...py.matchAll(/"""SQL\n([\s\S]*?)"""/g)].map((m) => m[1]).join(';\n');
  }
  const programs = ['dotnet', 'python', 'typescript'].flatMap((d) => readdirSync(join(HERE, d)).filter((f) => /\.(cs|py|ts)$/.test(f)).map((f) => [`${d}/${f}`, read(`${d}/${f}`)]));
  const alembic = Object.values(migrations).map(({ file }) => [`${file}.py`, existsSync(join(HERE, `python/versions/${file}.py`)) ? read(`python/versions/${file}.py`) : '']);
  return { builds, migrations, texts, programs, alembic };
}
export function checkAll({ builds, migrations, texts, programs, alembic }) {
  const errors = checkManifest({ builds, migrations }); const before = {};
  for (const [key, text] of Object.entries(texts)) {
    const [tool, engine, id] = key.split('|');
    if (!text) { errors.push(`${tool} ${id}: no text to check`); continue; }
    errors.push(...checkMigration({ engine, id: `${tool}/${id}`, declared: migrations[id], text, earlier: before[tool] ?? [] }));
    (before[tool] ??= []).push(text);
  }
  for (const [name, text] of programs) errors.push(...checkProgram(name, text));
  for (const [name, text] of alembic) errors.push(...checkAlembic(name, text));
  return errors;
}
