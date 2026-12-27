#!/usr/bin/env node
// The release writer: the only program that writes the release files (ADR 0012).
//
//   promote   opens a step of a build in an environment; needs a person's approval, or --emergency
//   follow    without a person: writes only what a step already allows, and the first file of a tenant
//             that arrived from another hub, with the digest that it had there
//   snapshot  puts a build of main in dev, for the tenant kept for snapshots
//   approve   records the later approval, or refusal, of an emergency promotion
//   return    a refused tenant gets the build before back, without an emergency; with --build a tenant that was restored
//             gets the build of the moment that it was restored to
//   seal      after an untrusted commit: restores the last trusted content, with the emergency key
//   adopt     after the emergency key was used: the writer takes over again
//
// Every command starts from the remote head, checks everything, writes one signed commit and pushes
// it; if somebody else pushed first, or a tenants repository moved on meanwhile, it starts again. Not
// checked here: the slot, the waits, holds, the train. Of the hub it knows what --state shows: the answer of
// tenant-manager's GET /tenants. The output of `promote` says so.
import { readFileSync, readdirSync, existsSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { parseArgs } from 'node:util';
import { DIGEST, RELEASE_BUILD, SNAPSHOT_BUILD, RELEASE_PATH, checkTree, numberOf, parseRelease, parseWaves, parseYaml, renderRelease, renderWaves } from './format.mjs';
import { checkIdentity, checkRender, checkTemplates, usesOwner } from './chart.mjs';
import { readChart } from './oci.mjs';
import { Repo } from './repo.mjs';

const RULES = JSON.parse(readFileSync(new URL('./rules.json', import.meta.url), 'utf8'));
const stop = (message) => { throw new Error(message); };
const same = (a, b) => String(a).trim().toLowerCase() === String(b).trim().toLowerCase();
export const compare = (a, b) => {
  const [x, y] = [a, b].map((v) => v.split(/[.-]/).map(Number));
  for (let i = 0; i < 3; i += 1) if (x[i] !== y[i]) return x[i] - y[i];
  return 0;
};

// --- inputs ------------------------------------------------------------------------------------

export function context(o) {
  const rules = o.rules ?? RULES;
  if (!rules.environments[o.env]) stop(`${o.env}: no such environment`);
  const releases = new Repo(o.releases).fetch();
  return { o, rules, releases, log: o.log ?? console.log, steps: rules.environments[o.env].steps, group: rules.group ?? 10, state: hubState(o) };
}
// --state: for each hub the answer of GET /tenants, as a file. A saved one is enough: what it shows is asked together with
// the tenant file at the head. (t) => what the hub says of a tenant, or null; null without --state.
function hubState({ state, tenants }) {
  if (!state) return null;
  const by = Object.fromEntries(Object.entries(state).map(([target, from]) => {
    if (!tenants[target]) stop(`--state for ${target}, which is no hub here`);
    const list = typeof from === 'string' ? JSON.parse(readFileSync(from, 'utf8')) : from;
    return [target, Array.isArray(list) ? list : stop(`the state of ${target} is not a list of tenants`)];
  }));
  return (t) => (by[t.target] ?? []).find((x) => x.id === t.id && x.env === t.env && x.generation === t.generation) ?? null;
}

// The writer goes on only from its own commits. After the emergency key only `adopt` is accepted.
function requireOwnHead({ o, releases }) {
  const t = releases.trust(o.key, o.emergencyKey);
  if (!t.trusted) stop(`ALERT: ${t.head.sha} or a commit under it is not signed by the writer or the emergency key: nothing is written, see seal`);
  if (t.head.signer !== o.key) stop(`the head ${t.head.sha} is signed with the emergency key: only adopt is accepted`);
}

// The live tenants of the environment, from the signed tenants repository of each hub, and the head that was read.
export function liveTenants({ o, releases }) {
  const live = []; const heads = {}; const repos = {};
  for (const [target, { dir, key }] of Object.entries(o.tenants)) {
    const repo = new Repo(dir).fetch();
    if (!repo.trust(key).trusted) stop(`the tenants repository of ${target} has a commit not signed by tenant-manager: nothing is written`);
    heads[target] = repo.head; repos[target] = repo;
    const paths = repo.list('tenants'); repo.readAll(paths.map((path) => ({ path })));
    for (const path of paths) {
      const text = repo.read(path);
      const t = parseYaml(text);
      if (path !== `tenants/${t.id}.yaml`) stop(`${path}: the path differs from the id ${t.id}`);
      if (t.env === o.env) live.push({ ...t, target, text });
    }
  }
  releases.readAll(live.map((t) => ({ path: fileOf(t) }))); // asked for one by one from here on
  return { live, heads, repos };
}
// The second look, right before the push: the files of the tenants that are written are what they were when this run
// decided, or the round starts again. A commit about another tenant is no reason: a wave of logins is a row of them. From this look on the writer has 20 s to publish, then it gives up: tenant-manager, which has
// shut a tenant with productWaits, waits longer than that before it believes that no release is on its way.
const PUBLISH_WITHIN_MS = 20_000;
const secondLook = ({ o, log }, heads, written, gone = []) => () => {
  if (o.beforePush?.() === false) return false;
  const until = Date.now() + (o.publishWithinMs ?? PUBLISH_WITHIN_MS);
  const left = () => { const ms = until - Date.now(); return ms > 0 ? ms : stop('no time left to publish: the writer gives up'); };
  for (const [target, { dir, key }] of Object.entries(o.tenants)) {
    const repo = new Repo(dir);
    if (repo.remoteHead(left()) === heads[target]) continue;
    if (!repo.fetch(left()).trust(key).trusted) stop(`the tenants repository of ${target} has a commit not signed by tenant-manager: nothing is written`);
    const mine = [...written.filter((t) => t.target === target).map((t) => [t.id, t.text]), ...gone.filter((t) => t.target === target).map((t) => [t.id, null])];
    const changed = mine.find(([id, text]) => repo.read(`tenants/${id}.yaml`) !== text);
    if (!changed) continue;
    log(`  the tenant file of ${changed[0]} has changed since it was read`);
    return false;
  }
  return { until };
};
// Why nothing is written for a tenant: it moves to another hub (departing, departed, prepared, arriving, refused), its
// tier changes, also when it is suspended in the middle of that, or its product waits until the platform's part is seen
// applied. It keeps the build that it has. A word that is not known here counts too.
export const moving = (t) => t.move || (Object.hasOwn(t, 'productWaits') ? 'waiting' : null);
const HELD = 'nothing is written during a move or a tier change, or while the product waits';
export const fileOf = (t) => `${t.env}/releases/${t.target}/${t.id}.yaml`;

export function assertLive(live, f, target) {
  const t = live.find((x) => x.id === f.id && x.env === f.env && x.generation === f.generation && (target === undefined || x.target === target));
  if (!t) stop(`${f.env}/${f.id} generation ${f.generation}: not the env, id and generation of a live tenant file`);
  if (t.lifecycle === 'purge') stop(`${f.id}: the tenant is at purge`);
  return t;
}

// Configuration is copied from the environments repository at one commit: <env>/values.yaml, then
// <env>/tenants/<id>.yaml. That repository is written by people and is not verified.
export function configuration(ctx, at) {
  const { o } = ctx; const repo = (ctx.environments ??= new Repo(o.environments).fetch()); // once for a round
  const commit = at ?? repo.head; repo.readAll(['clusters.yaml', `${o.env}/values.yaml`].map((path) => ({ path, at: commit })));
  const file = (path) => { const text = repo.read(path, commit); return text === null ? {} : parseYaml(text); };
  const clusters = file('clusters.yaml').clusters ?? {};
  return { commit, clusters, values: (id) => ({ ...file(`${o.env}/values.yaml`), ...file(`${o.env}/tenants/${id}.yaml`) }) };
}

// The step that a tenant belongs to; null: no step, `follow` moves it (premium) or `snapshot` does.
export function stepOf({ steps }, t, clusters) {
  if (t.ring === 'snapshot' || t.ring === 'premium') return null;
  if (steps.length === 1) return steps[0];
  const step = t.ring === 'standard' ? clusters[t.cluster] : t.ring;
  if (!steps.includes(step)) stop(`${t.id}: ring ${t.ring} on cluster ${t.cluster} has no step in ${t.env}`);
  return step;
}

// The pipeline's record of a build, and the chart it names, checked against each other.
export async function buildOf({ o }, version) {
  const path = join(o.evidence, `${version}.json`);
  if (!existsSync(path)) stop(`build ${version}: no record of it in the evidence`);
  const record = JSON.parse(readFileSync(path, 'utf8'));
  if (record.build !== version) stop(`build ${version}: the record is of build ${record.build}`);
  const tgz = await readChart(o.charts, record.chart);
  checkIdentity(tgz, record);
  checkTemplates(tgz);
  return { record, tgz };
}

// The build with this chart, by the pipeline's records.
function buildWith({ o }, chart, id) {
  if (!DIGEST.test(chart)) stop(`${id}: arrivalChart ${chart} is not a digest`);
  const found = readdirSync(o.evidence).filter((f) => f.endsWith('.json')).map((f) => JSON.parse(readFileSync(join(o.evidence, f), 'utf8'))).find((r) => r.chart === chart);
  return found?.build ?? stop(`${id}: it arrived with ${chart}, and there is no record of that chart in the evidence`);
}
// A tenant accepted from another hub ran one build there, and its data were compared under it: its first
// file here, in this generation, has that chart.
function checkArrival(ctx, t, chart) {
  if (!t.arrivalChart) return;
  if (chart !== t.arrivalChart && ![...history(ctx, t)].some(({ f }) => f.release.chart === t.arrivalChart)) stop(`${t.id}: it arrived with ${t.arrivalChart}, its first file cannot have ${chart}: run follow first`);
}

export function releaseText({ rules }, live, t, { record, tgz }, config, attempt) {
  if (moving(t)) stop(`${t.id} is ${moving(t)}: ${HELD}`);
  const f = {
    env: t.env, id: t.id, generation: t.generation,
    release: { number: numberOf(record.build), build: record.build, commit: record.commit, chart: record.chart, attempt, config: { commit: config.commit, values: config.values(t.id) } },
  };
  return checkedText(rules, live, t, tgz, renderRelease(f));
}
const filesOf = (t, text, chart) => ({ tenantText: t.text, releaseText: text, expected: { expectedId: t.id, expectedEnv: t.env, expectedGeneration: String(t.generation), expectedChart: chart } });
function checkedText(rules, live, t, tgz, text) {
  const f = parseRelease(fileOf(t), text);
  assertLive(live, f, t.target);
  checkRender(tgz, { ...filesOf(t, text, f.release.chart), allowHooks: rules.allowHooks });
  // Every command passes here, and no key and no emergency opens it. The owner's Secret holds its present password: such a
  // build would come up with every right, and the database says that no release works as the owner any more.
  if (ownerHasLeft(t) && worksAsOwner(t, tgz, text)) throw Object.assign(new Error(`${t.id}: ${f.release.build} works as the owner of the database, which has left this tenant (logins ${t.logins.join(', ')}): it is never written again`), { shutOut: true });
  return text;
}

// --- the logins of the releases (ADR 0014) -------------------------------------------------------

const ownerHasLeft = (t) => Boolean(t.logins) && !t.logins.includes('owner');
export const worksAsOwner = (t, tgz, text) => usesOwner(tgz, filesOf(t, text, parseRelease(fileOf(t), text).release.chart));
// Why a release may not start yet: its login has to be there. The hub has seen it, and the tenant file still names it: a
// saved state can be older than a request that took it out.
function whyNoLogin(t, s, number) {
  if (!t.logins?.includes(number)) return `its tenant file does not name the login of ${number}`;
  if (s.loginsWait !== false || !s.logins?.includes(number)) return `the login of ${number} is not seen made yet`;
  return null;
}
export const shows = (s, chart) => s?.product?.applied === true && s.product.chart === chart;
const hubSays = (ctx, t) => ctx.state?.(t) ?? null;
/** Why a build is not written for a tenant that has `file` now (null: none); null if it may be. Not asked of a way back. */
function whyNot(ctx, t, file, { record, tgz }, text) {
  const next = numberOf(record.build); const now = file?.release; const s = hubSays(ctx, t);
  if (now?.number === next) return null; // a patch: its login is there
  if (now) {
    if (record.previous === undefined) return `the record of ${record.build} does not say which release is before it`;
    if (record.previous !== now.number) return `it has ${now.number}, and before ${record.build} comes ${record.previous ?? 'none'}: one release at a time`;
  }
  const asOwner = worksAsOwner(t, tgz, text);
  // Neither a file nor a history, and the product is there: somebody knows more than this repository.
  if (!now && s?.product && s.product.placeholder !== true) return 'it never had a release file, and the hub shows a product';
  if (!now && everHad(ctx, t) === null) return 'the history of its release file cannot be read: a person has to look';
  if (!now && asOwner) return null;
  if (!ctx.state) return 'the state of the hub is not given (--state)';
  if (!s) return 'the state of the hub does not have it';
  if (s.state !== 'ready') return `it is ${s.state}`;
  const why = asOwner ? null : whyNoLogin(t, s, next); if (why) return why;
  if (!now && s.product?.placeholder !== true) return 'the hub does not show it without a product';
  if (now && !ctx.o.emergency && !shows(s, now.chart)) return `${now.build} is not seen applied`;
  return null;
}
/** What an error says about one tenant alone: the owner has left it, or the chart refuses its file. null: it is about the build. */
const aboutTheTenant = (e, build) => (e.shutOut ? e.message : e.refused ? `the chart of ${build} refuses its file (${e.message.split('\n').at(-1).trim()})` : null);
/**
 * Why a tenant cannot go back to a build of the release before; null if it can. With a login of its own the list says it: a
 * new tenant's first list has its first release alone. A build that works as the owner: whether this generation ever had that
 * release. A tenant that arrived had it at the other hub.
 */
function whyNoWayBack(ctx, t, { record, tgz }, text) {
  const number = numberOf(record.build);
  if (!worksAsOwner(t, tgz, text)) return t.logins?.includes(number) ? null : `its tenant file does not name the login of ${number}`;
  return t.arrivalChart || [...history(ctx, t)].some(({ f }) => f.release.number === number) ? null : `it never had ${number}`;
}
const presentFile = ({ releases }, t) => { const text = releases.read(fileOf(t)); const f = text === null ? null : parseRelease(fileOf(t), text); return f?.generation === t.generation ? f : null; };

// --- approvals ---------------------------------------------------------------------------------

function checkApproval(o, expected, { record, askedBy = [] } = {}) {
  const a = o.approval ?? stop('no approval record: the forge must hand over who approved this run');
  for (const [k, v] of Object.entries({ ...expected, startedBy: o.actor })) if (a[k] !== v) stop(`the approval record is of another run: ${k} is ${a[k]}, not ${v}`);
  if (!a.approvedBy?.trim() || !a.url) stop('the approval record names no approver or no address');
  if (same(a.approvedBy, a.startedBy)) stop(`${a.approvedBy} started this run and cannot approve it`);
  if (askedBy.some((x) => same(x, a.approvedBy))) stop(`${a.approvedBy} asked for the emergency and cannot approve it`);
  if (record && (!record.cutBy || !Array.isArray(record.authors))) stop(`the record of ${record.build} does not say who cut it and who wrote it`);
  if (record && same(record.cutBy, a.approvedBy)) stop(`${a.approvedBy} cut the release and cannot approve it`);
  if (record?.authors.some((x) => same(x, a.approvedBy))) stop(`${a.approvedBy} wrote a commit in the build and cannot approve it`);
  return a;
}
function twoPeople(o) {
  if (!o.actor || !o.second || same(o.actor, o.second)) stop('the emergency key opens only with two people: --actor and --second');
  if (!o.reason) stop('a reason is needed');
}
// The end of the next working day, in UTC. Public holidays are not known here.
function deadline(now) {
  const d = new Date(now);
  do d.setUTCDate(d.getUTCDate() + 1); while ([0, 6].includes(d.getUTCDay()));
  d.setUTCHours(23, 59, 59, 999);
  return d.toISOString();
}

// --- the steps ---------------------------------------------------------------------------------

function rollout(waves, steps) {
  const last = waves.steps.filter((s) => s.again === null).at(-1);
  if (!last) return { open: false };
  const i = steps.indexOf(last.step);
  return { open: i < steps.length - 1, build: last.build, next: steps[i + 1], first: waves.steps.filter((s) => s.again === null && s.build === last.build && s.step === steps[0]).at(-1), last };
}
function checkOrder(ctx, waves) {
  const { o, steps } = ctx;
  const r = rollout(waves, steps);
  if (o.again) {
    if (!r.last || r.last.build !== o.build || !waves.steps.some((s) => s.build === o.build && s.step === o.step)) stop(`${o.build} at step ${o.step} is not in place: nothing to run again`);
    return r;
  }
  if (r.open && r.build === o.build) {
    if (o.step !== r.next) stop(`step ${o.step} is out of order: the next step of ${o.build} is ${r.next}`);
    return r;
  }
  if (r.open && !o.emergency) stop(`${r.build} is in rollout, its next step is ${r.next}: ${o.build} has to wait`);
  // The last one is the newest that was not taken back. An older one after it would take it back, for everybody.
  if (r.last && compare(o.build, r.last.build) < 0 && !o.emergency) stop(`${o.build} is older than ${r.last.build}, which is in place: going back to ${o.build} is an emergency`);
  if (o.step !== steps[0]) stop(`step ${o.step} is out of order: ${o.build} starts at ${steps[0]}`);
  return { first: undefined };
}

async function again(o, attempt) {
  for (let i = 0; i < 5; i += 1) { const done = await attempt(); if (done) return done; (o.log ?? console.log)('somebody else pushed first, here or to a tenants repository: starting again'); }
  return stop('five rounds came too late: giving up');
}
const readWaves = ({ o, releases }) => parseWaves(o.env, releases.read(`${o.env}/waves.yaml`) ?? stop(`${o.env}/waves.yaml is missing`));

// The trusted versions of a tenant's release file, for its present generation, newest first.
export function* history({ o, releases }, t) {
  const all = releases.log('HEAD', '--', fileOf(t)); releases.readAll(all.map(({ sha }) => ({ path: fileOf(t), at: sha })));
  for (const c of all) {
    if (![o.key, o.emergencyKey].includes(c.signer)) continue;
    const text = releases.read(fileOf(t), c.sha);
    if (text === null) continue;
    let f;
    try { f = parseRelease(fileOf(t), text); } catch { continue; } // signed, but not a file of this writer
    if (f.generation === t.generation) yield { text, f, subject: c.subject };
  }
}
// The same back to the newest restore, which is the last one that comes: what the tenant had before is of another life. It
// had the later builds, and has to get them again.
export function* life(ctx, t) {
  for (const x of history(ctx, t)) { yield x; if (x.subject === `release(${ctx.o.env}): restore ${t.id}`) return; }
}
// What a tenant has: its file, or the last one if that is lost. A file that is not there does not say that there never was one.
const lastFile = (ctx, t) => presentFile(ctx, t) ?? history(ctx, t).next().value?.f ?? null;
/** Whether this generation ever had a release file, whoever signed it: true, false, or null if a version cannot be read. */
export function everHad({ releases }, t) {
  let clear = true;
  for (const c of releases.log('HEAD', '--', fileOf(t))) {
    const text = releases.read(fileOf(t), c.sha); if (text === null) continue; // the commit that took it away
    try { if (parseRelease(fileOf(t), text).generation === t.generation) return true; } catch { clear = false; }
  }
  return clear ? false : null;
}
const had = (ctx, t, build) => [...life(ctx, t)].some(({ f }) => f.release.build === build);
// Whether the last change of release was a way back.
function cameBack(ctx, t) {
  const [now, ...earlier] = [...life(ctx, t)].map(({ f }) => f.release); const before = earlier.find((r) => r.number !== now.number);
  return Boolean(before) && compare(before.build, now.build) > 0;
}
// Build and attempt name one deployment of a tenant, its migration Job and its event: a build that the
// tenant had before gets the next attempt.
const nextAttempt = (ctx, t, build) => 1 + Math.max(0, ...[...history(ctx, t)].filter(({ f }) => f.release.build === build).map(({ f }) => f.release.attempt));

export const promote = (o) => again(o, async () => {
  const ctx = context(o); const { rules, releases, steps, log } = ctx;
  if (!RELEASE_BUILD.test(o.build)) stop(`${o.build}: promote takes a release build, not a snapshot or anything else`);
  if (!steps.includes(o.step)) stop(`${o.step}: no step of ${o.env} (${steps.join(', ')})`);
  if (o.offline && !o.emergency) stop('the emergency key signs an emergency only');
  if (o.offline) twoPeople(o);
  if (o.emergency && !o.reason) stop('an emergency needs a reason');
  const trust = releases.trust(o.key, o.emergencyKey);
  if (!(o.offline && trust.trusted)) requireOwnHead(ctx);

  const waves = readWaves(ctx);
  const overdue = waves.steps.find((s) => s.approval.state === 'pending' && new Date(o.now ?? Date.now()) > new Date(s.approval.deadline));
  if (overdue && !o.emergency) stop(`the approval of the emergency ${overdue.build} at ${overdue.step} is overdue since ${overdue.approval.deadline}`);
  if (waves.steps.some((s) => s.build === o.build && s.approval.state === 'refused')) stop(`${o.build} was refused after its emergency: a new build, or the way back`);
  const order = checkOrder(ctx, waves);

  const built = await buildOf(ctx, o.build);
  const order_ = Object.keys(rules.environments);
  const before = order_[order_.indexOf(o.env) - 1];
  if (before && built.record.passed?.[before]?.chart !== built.record.chart) stop(`build ${o.build}: no evidence that this digest passed ${before}`);

  let approval = { state: 'none', startedBy: o.actor };
  if (o.emergency) approval = { state: 'pending', startedBy: o.actor, ...(o.second ? { second: o.second } : {}), reason: o.reason, deadline: deadline(o.now ?? Date.now()) };
  else if (rules.environments[o.env].approval) {
    const a = checkApproval(o, { action: 'promote', env: o.env, build: o.build, step: o.step }, built);
    approval = { state: 'given', startedBy: o.actor, approvedBy: a.approvedBy, url: a.url };
  }

  // A change of configuration during a rollout is not designed: every step uses that of the first.
  const config = configuration(ctx, order.first?.config);
  const { live, heads } = liveTenants(ctx);
  const atStep = live.filter((t) => t.lifecycle !== 'purge' && stepOf(ctx, t, config.clusters) === o.step && (!o.again || t.id === o.again));
  const wave = atStep.filter((t) => !moving(t) && t.lifecycle === 'active');
  if (o.again && atStep.length && !wave.length) stop(moving(atStep[0]) ? `${o.again} is ${moving(atStep[0])}: ${HELD}` : `${o.again} is ${atStep[0].lifecycle}: nothing is written for a tenant that is closed, see return`);
  for (const t of atStep.filter(moving)) log(`  ${t.id}: ${moving(t)}, passed over: ${HELD}`);
  for (const t of atStep.filter((x) => !moving(x) && x.lifecycle !== 'active')) log(`  ${t.id}: ${t.lifecycle}, passed over: follow brings it forward once it is open`);
  if (o.again && !wave.length) stop(`${o.again}: no such tenant at step ${o.step}`);
  const ready = []; const held = []; const stays = [];
  for (const t of wave) {
    const file = lastFile(ctx, t); const now = file?.release;
    const back = now && RELEASE_BUILD.test(now.build) && compare(now.build, o.build) > 0;
    if (back && !o.emergency) stop(`${t.id} runs ${now.build}: going back to ${o.build} is an emergency`);
    if (back && now.number !== numberOf(o.build)) {
      const { previous } = (await buildOf(ctx, now.build)).record;
      if (previous !== numberOf(o.build)) stop(`${t.id} has ${now.build}, and before it comes ${previous ?? 'none that its record names'}: an emergency goes back one release at most`);
    }
    // In an emergency a tenant that cannot run the build stays where it is, and holds up nobody else.
    let text; let cannot = null;
    try { text = releaseText(ctx, live, t, built, config, nextAttempt(ctx, t, o.build)); } catch (e) { cannot = o.emergency ? aboutTheTenant(e, o.build) : null; if (!cannot) throw e; }
    if (back && now.number !== numberOf(o.build)) {
      cannot ??= whyNoWayBack(ctx, t, built, text);
      // The release before this one was left by a way back: nobody goes on back before that one has run.
      if (!cannot && cameBack(ctx, t) && !shows((ctx.state ?? stop(`${t.id}: whether the way back to ${now.build} has run, only the state of the hub says (--state)`))(t), now.chart)) stop(`${t.id}: the way back to ${now.build} is not seen applied: a second one waits for it`);
    }
    if (cannot && o.again) stop(`${t.id}: ${cannot}`);
    if (cannot) { stays.push(t.id); held.push(`${t.id}: ${cannot}`); log(`  ${t.id}: STAYS ${now ? `ON ${now.build}` : 'WITHOUT A RELEASE'}, a person has to act: ${cannot}`); continue; }
    if (o.again && now?.build !== o.build && !had(ctx, t, o.build)) stop(`${t.id} does not run ${o.build}, and never had it`);
    checkArrival(ctx, t, built.record.chart);
    const why = back ? null : whyNot(ctx, t, file, built, text);
    if (why && o.again) stop(`${t.id}: ${why}`);
    if (why) { held.push(`${t.id}: ${why}`); log(`  ${t.id}: passed over: ${why}`); } else ready.push({ t, text, back });
  }
  // A step that nobody took is no step: the next one would go on from it.
  if (held.length && !ready.length) stop(`nobody at step ${o.step} can take ${o.build}: ${held.join('; ')}`);
  // Ten forward at most: `follow` brings the rest, when these are seen to run. A way back waits for nobody.
  const forward = ready.filter((x) => !x.back); const written = [...ready.filter((x) => x.back), ...forward.slice(0, ctx.group)];
  if (forward.length > ctx.group) log(`  ${forward.length - ctx.group} more at this step: follow brings them, ${ctx.group} at a time`);
  const changes = Object.fromEntries(written.map(({ t, text }) => [fileOf(t), text]));
  waves.steps.push({ step: o.step, build: o.build, commit: built.record.commit, chart: built.record.chart, config: config.commit, at: new Date(o.now ?? Date.now()).toISOString(), again: o.again ?? null, approval });
  for (const p of Object.keys(changes)) log(`  ${p}: ${o.build} ${built.record.chart}`);
  changes[`${o.env}/waves.yaml`] = renderWaves(waves);
  log('  not checked by this writer: slot, wait, holds');
  const message = `release(${o.env}): ${o.build} to ${o.step}${o.again ? `, ${o.again} again` : ''}\n\nStep: ${o.step}\nStarted-by: ${o.actor}\nApproval: ${approval.state}\n${approval.approvedBy ? `Approved-by: ${approval.approvedBy}\nEvidence: ${approval.url}\n` : ''}${o.emergency ? `Reason: ${o.reason}\n` : ''}${stays.length ? `Stays-behind: ${stays.join(', ')}\n` : ''}`;
  return releases.commit(changes, message, o.offline ? o.emergencyKey : o.key, secondLook(ctx, heads, written.map(({ t }) => t))) && { files: Object.keys(changes), commit: releases.head, stays };
});

export const follow = (o) => again(o, async () => {
  const ctx = context(o); const { releases, steps, rules, log } = ctx;
  requireOwnHead(ctx);
  const waves = readWaves(ctx);
  const { live, heads, repos } = liveTenants(ctx);
  const { clusters, commit: headConfig } = configuration(ctx);
  // What `follow` may bring by itself: no step of a build that was refused, or whose approval is overdue;
  // to a premium tenant, which waits for a complete release, also nothing that still waits for one.
  const now = new Date(o.now ?? Date.now());
  const builds = (test) => new Set(waves.steps.filter((s) => test(s.approval)).map((s) => s.build));
  const barred = builds((a) => a.state === 'refused' || (a.state === 'pending' && now > new Date(a.deadline)));
  const undecided = builds((a) => a.state === 'pending');
  const promoted = waves.steps.filter((s) => s.again === null);
  // A build with an older one after it, at any step, was taken back by an emergency: it begins at the first step, while the
  // later ones still show the build that it takes back. Nobody gets that one from here, unless it is promoted again.
  const takenBack = (s, i) => promoted.slice(i + 1).find((later) => compare(later.build, s.build) < 0);
  const good = promoted.filter((s, i) => !barred.has(s.build) && !takenBack(s, i));
  const completed = good.filter((s) => s.step === steps.at(-1) && !undecided.has(s.build));
  const changes = {}; const allowed = new Set(); const written = []; const gone = []; let moved = 0;
  // Each build that nobody gets from here is named, while an open tenant is behind it.
  const inWindow = (t) => t.ring === 'premium' && (o.openWindows ?? []).includes(t.id);
  const sayWithheld = (tenants) => {
    const behind = (build, who) => tenants.some((t) => { const b = lastFile(ctx, t)?.release.build; return who(t) && (!b || (RELEASE_BUILD.test(b) && compare(b, build) < 0)); });
    for (const build of new Set(promoted.map((s) => s.build))) {
      const mine = promoted.filter((s) => s.build === build); const by = takenBack(mine.at(-1), promoted.lastIndexOf(mine.at(-1)));
      const why = by ? `${by.build} came after it, at step ${by.step}: that took it back` : !barred.has(build) ? null : mine.some((s) => s.approval.state === 'refused') ? 'it was refused after its emergency' : 'the approval of its emergency is overdue';
      if (why && behind(build, (t) => t.ring !== 'premium' || inWindow(t))) log(`  ${build} is withheld: ${why}`);
      if (!why && undecided.has(build) && behind(build, inWindow)) log(`  ${build} is withheld from premium tenants: its emergency waits for an approval`);
    }
  };
  const pass = (t, why) => log(`  ${t.id}: passed over: ${why}`);
  // One release forward, a first file, or none with the reason: at most a group in a run. A lost file comes back at once.
  const write = async (t, file, entry) => {
    if (moved >= ctx.group) return pass(t, `${ctx.group} in this run already`);
    try {
      const built = await buildOf(ctx, entry.build);
      const text = releaseText(ctx, live, t, built, configuration(ctx, entry.config), nextAttempt(ctx, t, entry.build));
      const why = entry.asToday ? null : whyNot(ctx, t, file, built, text); if (why) return pass(t, why);
      changes[fileOf(t)] = text; allowed.add(entry.step); written.push(t); moved += 1; return undefined;
    } catch (e) { if (!e.shutOut) throw e; return pass(t, e.message); }
  };
  const followed = live.filter((x) => x.lifecycle !== 'purge' && !moving(x));
  sayWithheld(followed.filter((t) => t.lifecycle === 'active' && t.ring !== 'snapshot'));
  // How a step stands, asked once: who has its newest build and does not show it, and who had to give it back.
  const standing = {};
  const whyStands = (step) => (standing[step] ??= [(() => {
    const entry = good.filter((s) => s.step === step).at(-1); if (!entry) return null;
    const members = followed.filter((t) => t.ring !== 'premium' && stepOf(ctx, t, clusters) === step).map((t) => ({ t, now: lastFile(ctx, t)?.release })).filter((x) => x.now);
    const have = members.filter((x) => x.now.build === entry.build); const gaveBack = members.filter((x) => compare(x.now.build, entry.build) < 0 && had(ctx, x.t, entry.build));
    if (gaveBack.length * 10 > have.length + gaveBack.length) return `step ${step} stands: ${gaveBack.map((x) => x.t.id).join(', ')} had to give ${entry.build} back`;
    const waits = have.filter((x) => x.t.lifecycle === 'active' && !shows(hubSays(ctx, x.t), x.now.chart));
    return waits.length ? `step ${step} waits: ${waits.map((x) => x.t.id).join(', ')} is not seen on ${entry.build}` : null;
  })()])[0];
  // One release at a time: the newest build of the nearest release ahead, and never one that the tenant had to give back.
  const nearest = (t, file, steps_) => {
    const ahead = steps_.filter((s) => compare(s.build, file.release.build) > 0 && !had(ctx, t, s.build)).sort((a, b) => compare(a.build, b.build));
    return ahead.filter((s) => numberOf(s.build) === numberOf(ahead[0].build)).at(-1);
  };

  for (const t of followed) {
    const file = presentFile(ctx, t); const active = t.lifecycle === 'active';
    const step = stepOf(ctx, t, clusters);
    if (file) {
      if (!active) continue;
      if (t.ring === 'premium') {
        if (!inWindow(t)) continue;
        const target = nearest(t, file, completed);
        if (target) await write(t, file, { ...target, asToday: !ctx.state });
        continue;
      }
      // Without the state of the hub nobody is brought forward: that is a promotion's.
      if (!ctx.state || step === null || !RELEASE_BUILD.test(file.release.build)) continue;
      const target = nearest(t, file, good.filter((s) => s.step === step)); if (!target) continue;
      const stands = whyStands(step);
      if (stands) pass(t, stands); else await write(t, file, target);
      continue;
    }
    const entry = t.ring === 'premium' ? completed.at(-1) : good.filter((s) => s.step === step).at(-1);
    const old = history(ctx, t).next().value;
    if (old) {
      // A lost file comes back as it was. Only a newer build may take its place, by the same rules as for any tenant.
      if (active && entry && step !== null && compare(entry.build, old.f.release.build) > 0 && !had(ctx, t, entry.build)) await write(t, old.f, entry);
      if (changes[fileOf(t)]) continue;
      const { tgz } = await buildOf(ctx, old.f.release.build);
      try { changes[fileOf(t)] = checkedText(rules, live, t, tgz, old.text); } catch (e) { if (!e.shutOut) throw e; pass(t, e.message); continue; }
      allowed.add(entry?.step ?? 'an earlier commit'); written.push(t);
      continue;
    }
    if (!active) continue;
    if (t.arrivalChart) {
      const build = buildWith(ctx, t.arrivalChart, t.id);
      if (barred.has(build)) stop(`${t.id}: it arrived with ${build}, which was refused here or whose approval is overdue`);
      await write(t, null, { build, step: 'arrival', config: waves.steps.filter((s) => s.build === build).at(-1)?.config ?? headConfig });
    } else if (entry) await write(t, null, entry);
  }

  // A release file without its tenant goes only after the signed commit that ended the tenant.
  for (const path of releases.list(o.env).filter((p) => RELEASE_PATH.test(p))) {
    const [, , target, id] = RELEASE_PATH.exec(path);
    const hub = o.tenants[target];
    if (!hub || live.some((t) => t.target === target && t.id === id)) continue;
    const [end] = repos[target].log('HEAD', '--', `tenants/${id}.yaml`);
    if (end?.subject === `tenant(${id}): offboard`) { changes[path] = null; gone.push({ target, id }); allowed.add('offboard'); } else log(`  ${path}: its tenant file is missing without an offboard: left as it is`);
  }

  if (!Object.keys(changes).length) { log('  nothing to do'); return { files: [] }; }
  for (const [p, t] of Object.entries(changes)) log(`  ${p}: ${t === null ? 'removed' : parseRelease(p, t).release.build}`);
  return releases.commit(changes, `release(${o.env}): follow\n\nAllowed-by-step: ${[...allowed].join(', ')}\n`, o.key, secondLook(ctx, heads, written, gone)) && { files: Object.keys(changes) };
});

export const snapshot = (o) => again(o, async () => {
  if (o.env !== 'dev') stop('snapshot writes only under dev/');
  if (!SNAPSHOT_BUILD.test(o.build)) stop(`${o.build}: not a snapshot version`);
  const ctx = context(o); const { releases, log } = ctx;
  requireOwnHead(ctx);
  const built = await buildOf(ctx, o.build);
  if (built.record.checks !== 'passed') stop(`build ${o.build}: its checks have not passed`);
  const product = new Repo(o.product).fetch();
  try { product.git('merge-base', '--is-ancestor', built.record.commit, product.head); } catch { stop(`build ${o.build}: commit ${built.record.commit} is not on main`); }
  const { live, heads } = liveTenants(ctx); const config = configuration(ctx);
  const changes = {}; const written = [];
  for (const t of live.filter((x) => x.ring === 'snapshot' && x.lifecycle === 'active' && !moving(x))) {
    checkArrival(ctx, t, built.record.chart);
    const text = releaseText(ctx, live, t, built, config, nextAttempt(ctx, t, o.build));
    const why = whyNot(ctx, t, lastFile(ctx, t), built, text);
    if (why) { log(`  ${t.id}: passed over: ${why}`); continue; }
    changes[fileOf(t)] = text; written.push(t);
  }
  if (!Object.keys(changes).length) stop('dev has no tenant kept for snapshots that can take it');
  log(`  ${Object.keys(changes).join(', ')}: ${o.build}`);
  return releases.commit(changes, `release(dev): snapshot ${o.build}\n`, o.key, secondLook(ctx, heads, written)) && { files: Object.keys(changes) };
});

/**
 * A refused tenant gets the build before back, with the next attempt: no emergency, because it never left that build. The
 * state of the hub has to say so. With --build, for a tenant that was restored and is still suspended: the build that ran at
 * that moment, whatever came since; a person approves it.
 */
export const giveBack = (o) => again(o, async () => {
  const ctx = context(o); const { releases, rules, log } = ctx;
  requireOwnHead(ctx);
  const { live, heads } = liveTenants(ctx);
  const t = live.find((x) => x.id === o.tenant) ?? stop(`${o.tenant}: no such tenant in ${o.env}`);
  if (moving(t)) stop(`${t.id} is ${moving(t)}: ${HELD}`);
  const file = presentFile(ctx, t) ?? stop(`${t.id} has no release file: there is nothing to go back from`);
  let to; let approval = '';
  if (o.build) {
    if (t.lifecycle !== 'suspended') stop(`${t.id} is ${t.lifecycle}: return --build is for a tenant that was restored and is still suspended`);
    to = [...history(ctx, t)].find(({ f }) => f.release.build === o.build)?.f ?? stop(`${t.id} never had ${o.build}`);
    const a = checkApproval(o, { action: 'return', env: o.env, build: o.build, tenant: t.id }, await buildOf(ctx, o.build));
    approval = `Approved-by: ${a.approvedBy}\nEvidence: ${a.url}\n`;
  } else {
    if (t.lifecycle !== 'active') stop(`${t.id} is ${t.lifecycle}: only an open tenant is returned; one that was restored needs --build`);
    const s = (ctx.state ?? stop('the state of the hub is not given (--state)'))(t) ?? stop(`${t.id}: the state of the hub does not have it`);
    to = [...life(ctx, t)].find(({ f }) => f.release.build !== file.release.build)?.f ?? stop(`${t.id} had no build before ${file.release.build}`);
    if (compare(file.release.build, to.release.build) <= 0) stop(`${t.id} has ${file.release.build}, which is no step forward from ${to.release.build}`);
    if (s.product?.chart !== to.release.chart) stop(`${t.id}: the hub does not show that it still runs ${to.release.build}: a way back from ${file.release.build} is an emergency`);
    // The hub cannot show the build before as applied while the file has another: such a state was read before that file was.
    if (s.product.applied === true) stop(`${t.id}: the state of the hub shows ${to.release.build} applied, so it is from before ${file.release.build}: ask for it again`);
    if (s.product.applied !== false) stop(`${t.id}: the state of the hub does not say whether ${to.release.build} is applied`);
  }
  const { record, tgz } = await buildOf(ctx, to.release.build);
  if (record.chart !== to.release.chart) stop(`${t.id}: the record of ${to.release.build} names another chart than its file did`);
  const text = checkedText(rules, live, t, tgz, renderRelease({ ...to, release: { ...to.release, attempt: nextAttempt(ctx, t, to.release.build) } }));
  if (o.build && !worksAsOwner(t, tgz, text) && !t.logins?.includes(to.release.number)) stop(`${t.id}: its tenant file does not name the login of ${to.release.number}: an operator asks for it first`);
  log(`  ${fileOf(t)}: ${file.release.build} back to ${to.release.build}`);
  const message = `release(${o.env}): ${o.build ? 'restore' : 'return'} ${t.id}\n\nBuild: ${to.release.build}\nBefore: ${file.release.build}\nStarted-by: ${o.actor}\n${approval}`;
  return releases.commit({ [fileOf(t)]: text }, message, o.key, secondLook(ctx, heads, [t])) && { files: [fileOf(t)] };
});

export const approve = (o) => again(o, async () => {
  const ctx = context(o); const { releases } = ctx;
  requireOwnHead(ctx);
  if (!['approved', 'refused'].includes(o.decision)) stop('--decision is approved or refused');
  const waves = readWaves(ctx);
  const pending = waves.steps.filter((s) => s.build === o.build && s.approval.state === 'pending');
  if (!pending.length) stop(`${o.build}: no emergency waits for an approval in ${o.env}`);
  const { record } = await buildOf(ctx, o.build);
  const askedBy = pending.flatMap((s) => [s.approval.startedBy, s.approval.second].filter(Boolean));
  const a = checkApproval(o, { action: 'approve', env: o.env, build: o.build }, { record, askedBy });
  for (const s of pending) s.approval = { ...s.approval, state: o.decision, approvedBy: a.approvedBy, url: a.url, decidedAt: new Date(o.now ?? Date.now()).toISOString() };
  return releases.commit({ [`${o.env}/waves.yaml`]: renderWaves(waves) }, `release(${o.env}): emergency ${o.build} ${o.decision}\n\nApproved-by: ${a.approvedBy}\nEvidence: ${a.url}\n`, o.key, o.beforePush) && { files: [`${o.env}/waves.yaml`] };
});

export const seal = (o) => again(o, async () => {
  const { releases, log } = context(o);
  const t = releases.trust(o.key, o.emergencyKey);
  if (t.trusted) stop('every commit is trusted: nothing to seal');
  twoPeople(o);
  if (!t.last) stop('no trusted commit to go back to');
  releases.settle(); releases.git('read-tree', '--reset', '-u', t.last.sha);
  log(`  content of ${t.last.sha}, over ${t.head.sha}`);
  const message = `release(${o.env}): seal\n\nArgocd-gpg-seal: content of ${t.last.sha} restored over ${t.head.sha}: ${o.reason.replace(/\s+/g, ' ')}\nSealed-by: ${o.actor}\nSecond-person: ${o.second}\n`;
  return releases.signAndPush(message, o.emergencyKey, o.beforePush) && { files: [], restored: t.last.sha };
});

export const adopt = (o) => again(o, async () => {
  const ctx = context(o); const { releases, log, rules } = ctx;
  const t = releases.trust(o.key, o.emergencyKey);
  if (!t.trusted || t.head.signer !== o.emergencyKey) stop('adopt takes over from a head signed with the emergency key, on trusted commits');
  const a = checkApproval(o, { action: 'adopt', env: o.env, head: t.head.sha });
  const own = releases.log().find((c) => c.signer === o.key) ?? stop('no earlier commit of the writer');
  const changed = releases.git('diff', '--name-only', '--no-renames', own.sha, releases.head).split('\n').filter(Boolean);
  if (changed.length) {
    // An emergency release: its files are checked as if the writer were about to write them.
    checkTree(Object.fromEntries(releases.list('.').map((p) => [p, releases.read(p)])));
    const waves = readWaves(ctx); const { live } = liveTenants(ctx);
    for (const path of changed.filter((p) => RELEASE_PATH.test(p))) {
      const text = releases.read(path) ?? stop(`${path}: removed with the emergency key`);
      const f = parseRelease(path, text);
      const { record, tgz } = await buildOf(ctx, f.release.build);
      if (f.release.chart !== record.chart || f.release.commit !== record.commit) stop(`${path}: chart or commit differ from the record of ${f.release.build}`);
      if (!waves.steps.some((s) => s.build === f.release.build && s.approval.state === 'pending')) stop(`${path}: ${f.release.build} is not recorded as an emergency`);
      const t = assertLive(live, f, RELEASE_PATH.exec(path)[2]);
      checkArrival(ctx, t, f.release.chart);
      checkedText(rules, live, t, tgz, text);
    }
  }
  log(`  ${t.head.sha} adopted, ${changed.length} files differ from the writer's last commit`);
  return releases.signAndPush(`release(${o.env}): adopt\n\nAdopts: ${t.head.sha}\nStarted-by: ${o.actor}\nApproved-by: ${a.approvedBy}\nEvidence: ${a.url}\n`, o.key, o.beforePush) && { files: [] };
});

// --- command line ------------------------------------------------------------------------------

const USAGE = `release-writer.mjs promote|follow|snapshot|return|approve|seal|adopt --env E --releases DIR --key FPR --emergency-key FPR
  --tenants TARGET=DIR --tenants-key TARGET=FPR   (one pair per hub)   --environments DIR --evidence DIR --charts DIR|URL
  --actor NAME [--second NAME] [--approval FILE] [--build V] [--step S] [--again ID] [--emergency --reason TEXT [--offline]]
  [--state TARGET=FILE] (the answer of GET /tenants)   return: --tenant ID [--build V]
  [--decision approved|refused] [--open-windows ID,ID] [--product DIR] [--rules FILE]
Repositories are clones; their remote is read and written. The keys are those of GNUPGHOME.`;

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  const commands = { promote, follow, snapshot, return: giveBack, approve, seal, adopt };
  try {
    const s = { type: 'string' }; const b = { type: 'boolean' }; const many = { type: 'string', multiple: true };
    const { values: v, positionals: [name, ...rest] } = parseArgs({
      allowPositionals: true,
      options: { env: s, releases: s, key: s, 'emergency-key': s, tenants: many, 'tenants-key': many, environments: s, evidence: s, charts: s, actor: s, second: s, approval: s, build: s, step: s, again: s, emergency: b, offline: b, reason: s, decision: s, 'open-windows': s, product: s, rules: s, state: many, tenant: s },
    });
    if (!commands[name] || rest.length) stop(USAGE);
    for (const k of ['env', 'releases', 'key', 'emergency-key', 'actor']) if (!v[k]) stop(`--${k} is missing\n${USAGE}`);
    const pairs = (list) => Object.fromEntries((list ?? []).map((x) => [x.slice(0, x.indexOf('=')), x.slice(x.indexOf('=') + 1)]));
    const keys = pairs(v['tenants-key']);
    const tenants = Object.fromEntries(Object.entries(pairs(v.tenants)).map(([t, dir]) => [t, { dir, key: keys[t] ?? stop(`no --tenants-key for ${t}`) }]));
    const json = (path) => (path ? JSON.parse(readFileSync(path, 'utf8')) : undefined);
    if (name === 'return' && !v.tenant) stop('--tenant is missing');
    await commands[name]({ ...v, state: v.state && pairs(v.state), emergencyKey: v['emergency-key'], openWindows: v['open-windows']?.split(','), tenants, approval: json(v.approval), rules: json(v.rules) });
    console.log(`${name}: done`);
  } catch (e) {
    console.error(`${process.argv[2] ?? 'release-writer'}: refused: ${e.message}`);
    process.exit(1);
  }
}
