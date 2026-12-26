// What the release writer decides, as functions of what it knows: its own signed files, and how the run
// of each ended (the deployment event and the exit code). It does not know the database.
// It extends the writer of reference/gitops-promotion; reading, signing and pushing stay there.
import { parseRelease, renderRelease } from '../../gitops-promotion/writer/format.mjs';

const num = (b) => b.split('.').map(Number);
export const compare = (a, b) => { const [x, y] = [num(a), num(b)]; return x[0] - y[0] || x[1] - y[1] || (x[2] ?? 0) - (y[2] ?? 0); };
const uniq = (l) => [...new Set(l.filter(Boolean))];
const newestOf = (builds, release, ok = () => true) => Object.keys(builds).filter((b) => builds[b].release === release && ok(b)).sort(compare).at(-1);
const closed = (t) => (t.lifecycle !== 'active' ? `the tenant is ${t.lifecycle}` : t.moving ? 'a change of tier is open' : t.productWaits ? 'the product waits until the platform has opened the tenant' : null);
const last = (t) => t.runs.at(-1);

function fileFor(t, build, builds) {
  const m = builds[build]; const logins = uniq([m.release, m.previous, ...(last(t)?.file.logins ?? [])]);
  if (logins.length > 4) throw new Error(`${t.id}: a fifth login (${logins.join(', ')}): a person first takes out those that the database no longer names`);
  return { build, attempt: 1 + Math.max(0, ...t.runs.filter((r) => r.file.build === build).map((r) => r.file.attempt)), previous: m.previous, logins };
}

/** One way back: to the release before the one in the file. */
export function wayBack(t, build, { builds }) {
  if (last(t).back && last(t).result === null) throw new Error(`${t.id}: the way back before has not run yet`);
  const now = builds[last(t).file.build];
  if (builds[build].release !== now.previous) throw new Error(`${t.id}: ${build} is not of ${now.previous}, the release before ${now.release}`);
  return { file: fileFor(t, build, builds), back: true };
}

/** The next file of a tenant on its way to `target`: one release at a time. {file, back?} | {skip} | {wait}. */
export function advance(t, target, { builds, withdrawn = [] }) {
  const no = closed(t); if (no) return { skip: no };
  const now = last(t); if (!now) return { file: fileFor(t, target, builds) };
  if (now.result !== 0 || !now.healthy) return { wait: `${now.file.build} has not ended well, or is not healthy` };
  const here = builds[now.file.build];
  if (withdrawn.includes(here.release)) {
    const fits = (b) => builds[b].migrations.every((m) => here.migrations.includes(m));
    const back = newestOf(builds, here.previous, fits); if (!back) throw new Error(`${t.id}: no build of ${here.previous} fits this tenant's list`);
    return wayBack(t, back, { builds });
  }
  if (now.file.build === target) return { skip: 'already there' };
  // From the target down through `previous` to the release after the one that runs.
  let step = target;
  while (builds[step].release !== here.release && builds[step].previous !== here.release) {
    if (!builds[step].previous) throw new Error(`${t.id}: no way from ${here.release} to ${target}`);
    step = newestOf(builds, builds[step].previous);
  }
  return { file: fileFor(t, step, builds) };
}

/** After a refusal (exit 11): the last file whose run ended with 0, with its next attempt. */
export function putBack(t) {
  if (last(t)?.result !== 11) return null;
  const good = t.runs.filter((r) => r.result === 0).at(-1); if (!good) throw new Error(`${t.id}: refused, and no file ever ended with 0: a person has to act`);
  const attempt = 1 + Math.max(...t.runs.filter((r) => r.file.build === good.file.build).map((r) => r.file.attempt));
  return { file: { ...good.file, attempt, logins: uniq([...good.file.logins, ...last(t).file.logins]) }, back: true };
}

/** A later commit: only the two logins of a move forward that ended with 0 and is healthy. Same attempt: no new run. */
export function cleanUp(t) {
  const no = closed(t); if (no) return { skip: no };
  const now = last(t); const forward = !now?.back;
  if (!now || !forward || now.result !== 0 || !now.healthy) return { wait: 'no healthy move forward' };
  const release = now.file.build.split('.').slice(0, 2).join('.'); const keep = uniq([release, now.file.previous]);
  return now.file.logins.every((l) => keep.includes(l)) ? { skip: 'nothing to take out' } : { file: { ...now.file, logins: keep } };
}

export const groups = (tenants, size = 10) => Array.from({ length: Math.ceil(tenants.length / size) }, (_, i) => tenants.slice(i * size, (i + 1) * size));

/** After a group's runs: may the next commit follow? */
export function afterGroup(runs) {
  if (runs.some((r) => r.result === null)) return { go: false, wait: true };
  const failed = runs.filter((r) => ![0, 11].includes(r.result)); const refused = runs.filter((r) => r.result === 11);
  if (failed.length) return { go: false, why: `${failed.length} failed` };
  if (refused.some((r) => r.synthetic)) return { go: false, why: 'the synthetic tenant was refused' };
  if (refused.length > 1) return { go: false, why: `${refused.length} refused in one group: the release is the likely cause` };
  return { go: true, ...(refused.length ? { refused: refused.length } : {}) };
}

// The file of ADR 0012 with two fields more, each of which may be missing.
// The numbers become the names of logins, as the id does, so both are checked whole: a login is <id>--r-<release>,
// which no id can be, because an id has no two hyphens in a row.
const ID = /^(?!.*--)[a-z][a-z0-9-]{1,28}[a-z0-9]$/; const NUMBER = /^(0|[1-9][0-9]{0,3})\.(0|[1-9][0-9]{0,3})$/;
const EXTRA = /^ {2}(previous|logins): (.*)\n/gm;
export function renderFile(f) {
  const { previous, logins, ...release } = f.release; checkId(f.id); checkExtra({ previous, logins });
  const more = [previous === undefined ? '' : `  previous: ${JSON.stringify(previous)}\n`, logins === undefined ? '' : `  logins: ${JSON.stringify(logins)}\n`].join('');
  return renderRelease({ ...f, release }).replace(/^ {2}config:$/m, `${more}  config:`);
}
export function parseFile(path, text) {
  const extra = {}; const rest = text.replace(EXTRA, (_, k, v) => { extra[k] = JSON.parse(v); return ''; });
  checkExtra(extra); const f = parseRelease(path, rest); checkId(f.id); Object.assign(f.release, extra); return f;
}
function checkId(id) { if (typeof id !== 'string' || !ID.test(id)) throw new Error(`id: ${JSON.stringify(id)} is not the id of a tenant`); }
function checkExtra({ previous, logins }) {
  const release = (r) => typeof r === 'string' && NUMBER.test(r);
  if (previous !== undefined && previous !== null && !release(previous)) throw new Error('release.previous: not a release');
  if (logins !== undefined && (!Array.isArray(logins) || logins.length < 1 || logins.length > 4 || !logins.every(release) || new Set(logins).size !== logins.length)) throw new Error('release.logins: one to four releases');
}
