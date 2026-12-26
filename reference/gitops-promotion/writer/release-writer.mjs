#!/usr/bin/env node
// The release writer: the only program that writes the release files (ADR 0012).
//
//   promote   opens a step of a build in an environment; needs a person's approval, or --emergency
//   follow    without a person: writes only what a step already allows, and the first file of a tenant
//             that arrived from another hub, with the digest that it had there
//   snapshot  puts a build of main in dev, for the tenant kept for snapshots
//   approve   records the later approval, or refusal, of an emergency promotion
//   seal      after an untrusted commit: restores the last trusted content, with the emergency key
//   adopt     after the emergency key was used: the writer takes over again
//
// Every command starts from the remote head, checks everything, writes one signed commit and pushes
// it; if somebody else pushed first, or a tenants repository moved on meanwhile, it starts again. Not
// checked here: the slot, the waits, the gate on the hub's state, holds, the train. The output of `promote` says so.
import { readFileSync, readdirSync, existsSync } from 'node:fs';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { parseArgs } from 'node:util';
import { DIGEST, RELEASE_BUILD, SNAPSHOT_BUILD, RELEASE_PATH, checkTree, numberOf, parseRelease, parseWaves, parseYaml, renderRelease, renderWaves } from './format.mjs';
import { checkIdentity, checkRender, checkTemplates } from './chart.mjs';
import { readChart } from './oci.mjs';
import { Repo } from './repo.mjs';

const RULES = JSON.parse(readFileSync(new URL('./rules.json', import.meta.url), 'utf8'));
const stop = (message) => { throw new Error(message); };
const same = (a, b) => String(a).trim().toLowerCase() === String(b).trim().toLowerCase();
const compare = (a, b) => {
  const [x, y] = [a, b].map((v) => v.split(/[.-]/).map(Number));
  for (let i = 0; i < 3; i += 1) if (x[i] !== y[i]) return x[i] - y[i];
  return 0;
};

// --- inputs ------------------------------------------------------------------------------------

function context(o) {
  const rules = o.rules ?? RULES;
  if (!rules.environments[o.env]) stop(`${o.env}: no such environment`);
  const releases = new Repo(o.releases).fetch();
  return { o, rules, releases, log: o.log ?? console.log, steps: rules.environments[o.env].steps };
}

// The writer goes on only from its own commits. After the emergency key only `adopt` is accepted.
function requireOwnHead({ o, releases }) {
  const t = releases.trust(o.key, o.emergencyKey);
  if (!t.trusted) stop(`ALERT: ${t.head.sha} or a commit under it is not signed by the writer or the emergency key: nothing is written, see seal`);
  if (t.head.signer !== o.key) stop(`the head ${t.head.sha} is signed with the emergency key: only adopt is accepted`);
}

// The live tenants of the environment, from the signed tenants repository of each hub, and the head that was read.
function liveTenants({ o }) {
  const live = []; const heads = {};
  for (const [target, { dir, key }] of Object.entries(o.tenants)) {
    const repo = new Repo(dir).fetch();
    if (!repo.trust(key).trusted) stop(`the tenants repository of ${target} has a commit not signed by tenant-manager: nothing is written`);
    heads[target] = repo.head;
    for (const path of repo.list('tenants')) {
      const text = repo.read(path);
      const t = parseYaml(text);
      if (path !== `tenants/${t.id}.yaml`) stop(`${path}: the path differs from the id ${t.id}`);
      if (t.env === o.env) live.push({ ...t, target, text });
    }
  }
  return { live, heads };
}
// The second look, right before the push: the tenants repositories are where they were when this run decided, or the
// round starts again. From this look on the writer has 20 s to publish, then it gives up: tenant-manager, which has
// shut a tenant with productWaits, waits longer than that before it believes that no release is on its way.
const PUBLISH_WITHIN_MS = 20_000;
const secondLook = ({ o, log }, heads) => () => {
  if (o.beforePush?.() === false) return false;
  const until = Date.now() + (o.publishWithinMs ?? PUBLISH_WITHIN_MS);
  for (const [target, { dir }] of Object.entries(o.tenants)) {
    const left = until - Date.now();
    if (left <= 0) stop('no time left to publish: the writer gives up');
    if (new Repo(dir).remoteHead(left) === heads[target]) continue;
    log(`  the tenants repository of ${target} has moved on since it was read`);
    return false;
  }
  return { until };
};
// Why nothing is written for a tenant: it moves to another hub (departing, departed, prepared, arriving, refused), its
// tier changes, also when it is suspended in the middle of that, or its product waits until the platform's part is seen
// applied. It keeps the build that it has. A word that is not known here counts too.
const moving = (t) => t.move || (Object.hasOwn(t, 'productWaits') ? 'waiting' : null);
const HELD = 'nothing is written during a move or a tier change, or while the product waits';
const fileOf = (t) => `${t.env}/releases/${t.target}/${t.id}.yaml`;

export function assertLive(live, f, target) {
  const t = live.find((x) => x.id === f.id && x.env === f.env && x.generation === f.generation && (target === undefined || x.target === target));
  if (!t) stop(`${f.env}/${f.id} generation ${f.generation}: not the env, id and generation of a live tenant file`);
  if (t.lifecycle === 'purge') stop(`${f.id}: the tenant is at purge`);
  return t;
}

// Configuration is copied from the environments repository at one commit: <env>/values.yaml, then
// <env>/tenants/<id>.yaml. That repository is written by people and is not verified.
function configuration({ o }, at) {
  const repo = new Repo(o.environments).fetch();
  const commit = at ?? repo.head;
  const file = (path) => { const text = repo.read(path, commit); return text === null ? {} : parseYaml(text); };
  const clusters = file('clusters.yaml').clusters ?? {};
  return { commit, clusters, values: (id) => ({ ...file(`${o.env}/values.yaml`), ...file(`${o.env}/tenants/${id}.yaml`) }) };
}

// The step that a tenant belongs to; null: no step, `follow` moves it (premium) or `snapshot` does.
function stepOf({ steps }, t, clusters) {
  if (t.ring === 'snapshot' || t.ring === 'premium') return null;
  if (steps.length === 1) return steps[0];
  const step = t.ring === 'standard' ? clusters[t.cluster] : t.ring;
  if (!steps.includes(step)) stop(`${t.id}: ring ${t.ring} on cluster ${t.cluster} has no step in ${t.env}`);
  return step;
}

// The pipeline's record of a build, and the chart it names, checked against each other.
async function buildOf({ o }, version) {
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

function releaseText({ rules }, live, t, { record, tgz }, config, attempt) {
  if (moving(t)) stop(`${t.id} is ${moving(t)}: ${HELD}`);
  const f = {
    env: t.env, id: t.id, generation: t.generation,
    release: { number: numberOf(record.build), build: record.build, commit: record.commit, chart: record.chart, attempt, config: { commit: config.commit, values: config.values(t.id) } },
  };
  return checkedText(rules, live, t, tgz, renderRelease(f));
}
function checkedText(rules, live, t, tgz, text) {
  const f = parseRelease(fileOf(t), text);
  assertLive(live, f, t.target);
  checkRender(tgz, {
    tenantText: t.text, releaseText: text, allowHooks: rules.allowHooks,
    expected: { expectedId: t.id, expectedEnv: t.env, expectedGeneration: String(t.generation), expectedChart: f.release.chart },
  });
  return text;
}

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
  if (o.step !== steps[0]) stop(`step ${o.step} is out of order: ${o.build} starts at ${steps[0]}`);
  return { first: undefined };
}

async function again(o, attempt) {
  for (let i = 0; i < 5; i += 1) { const done = await attempt(); if (done) return done; (o.log ?? console.log)('somebody else pushed first, here or to a tenants repository: starting again'); }
  return stop('five rounds came too late: giving up');
}
const readWaves = ({ o, releases }) => parseWaves(o.env, releases.read(`${o.env}/waves.yaml`) ?? stop(`${o.env}/waves.yaml is missing`));

// The trusted versions of a tenant's release file, for its present generation, newest first.
function* history({ o, releases }, t) {
  for (const c of releases.log('HEAD', '--', fileOf(t))) {
    if (![o.key, o.emergencyKey].includes(c.signer)) continue;
    const text = releases.read(fileOf(t), c.sha);
    if (text === null) continue;
    let f;
    try { f = parseRelease(fileOf(t), text); } catch { continue; } // signed, but not a file of this writer
    if (f.generation === t.generation) yield { text, f };
  }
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
  const wave = atStep.filter((t) => !moving(t));
  if (o.again && atStep.length && !wave.length) stop(`${o.again} is ${moving(atStep[0])}: ${HELD}`);
  for (const t of atStep.filter(moving)) log(`  ${t.id}: ${moving(t)}, passed over: ${HELD}`);
  if (o.again && !wave.length) stop(`${o.again}: no such tenant at step ${o.step}`);
  const changes = {};
  for (const t of wave) {
    const old = releases.read(fileOf(t));
    const now = old && parseRelease(fileOf(t), old).release;
    if (now && RELEASE_BUILD.test(now.build) && compare(now.build, o.build) > 0 && !o.emergency) stop(`${t.id} runs ${now.build}: going back to ${o.build} is an emergency`);
    if (o.again && now?.build !== o.build) stop(`${t.id} does not run ${o.build}`);
    checkArrival(ctx, t, built.record.chart);
    changes[fileOf(t)] = releaseText(ctx, live, t, built, config, nextAttempt(ctx, t, o.build));
  }
  waves.steps.push({ step: o.step, build: o.build, commit: built.record.commit, chart: built.record.chart, config: config.commit, at: new Date(o.now ?? Date.now()).toISOString(), again: o.again ?? null, approval });
  for (const p of Object.keys(changes)) log(`  ${p}: ${o.build} ${built.record.chart}`);
  changes[`${o.env}/waves.yaml`] = renderWaves(waves);
  log('  not checked by this writer: slot, wait, gate on the state of the hub, holds');
  const message = `release(${o.env}): ${o.build} to ${o.step}${o.again ? `, ${o.again} again` : ''}\n\nStep: ${o.step}\nStarted-by: ${o.actor}\nApproval: ${approval.state}\n${approval.approvedBy ? `Approved-by: ${approval.approvedBy}\nEvidence: ${approval.url}\n` : ''}${o.emergency ? `Reason: ${o.reason}\n` : ''}`;
  return releases.commit(changes, message, o.offline ? o.emergencyKey : o.key, secondLook(ctx, heads)) && { files: Object.keys(changes), commit: releases.git('rev-parse', 'HEAD').trim() };
});

export const follow = (o) => again(o, async () => {
  const ctx = context(o); const { releases, steps, rules, log } = ctx;
  requireOwnHead(ctx);
  const waves = readWaves(ctx);
  const { live, heads } = liveTenants(ctx);
  const { clusters, commit: headConfig } = configuration(ctx);
  // What `follow` may bring by itself: no step of a build that was refused, or whose approval is overdue;
  // to a premium tenant, which waits for a complete release, also nothing that still waits for one.
  const now = new Date(o.now ?? Date.now());
  const builds = (test) => new Set(waves.steps.filter((s) => test(s.approval)).map((s) => s.build));
  const barred = builds((a) => a.state === 'refused' || (a.state === 'pending' && now > new Date(a.deadline)));
  const undecided = builds((a) => a.state === 'pending');
  const good = waves.steps.filter((s) => !barred.has(s.build) && s.again === null);
  const completed = good.filter((s) => s.step === steps.at(-1) && !undecided.has(s.build));
  const changes = {}; const allowed = new Set();
  const write = async (t, entry) => {
    changes[fileOf(t)] = releaseText(ctx, live, t, await buildOf(ctx, entry.build), configuration(ctx, entry.config), nextAttempt(ctx, t, entry.build));
    allowed.add(entry.step);
  };

  for (const t of live.filter((x) => x.lifecycle !== 'purge' && !moving(x))) {
    const text = releases.read(fileOf(t));
    const file = text === null ? null : parseRelease(fileOf(t), text);
    const present = file?.generation === t.generation;
    const step = stepOf(ctx, t, clusters);
    if (present) {
      if (t.ring !== 'premium' || !(o.openWindows ?? []).includes(t.id)) continue;
      // One release at a time: the newest complete build of the nearest release ahead.
      const ahead = completed.filter((s) => compare(s.build, file.release.build) > 0).sort((a, b) => compare(a.build, b.build));
      const target = ahead.filter((s) => numberOf(s.build) === numberOf(ahead[0].build)).at(-1);
      if (target) await write(t, target);
      continue;
    }
    const entry = t.ring === 'premium' ? completed.at(-1) : good.filter((s) => s.step === step).at(-1);
    const old = history(ctx, t).next().value;
    if (t.arrivalChart && !old) {
      const build = buildWith(ctx, t.arrivalChart, t.id);
      if (barred.has(build)) stop(`${t.id}: it arrived with ${build}, which was refused here or whose approval is overdue`);
      await write(t, { build, step: 'arrival', config: waves.steps.filter((s) => s.build === build).at(-1)?.config ?? headConfig });
      continue;
    }
    // A lost file comes back as it was. Only a newer build may take its place: never an earlier one.
    if (old && (!entry || step === null || compare(entry.build, old.f.release.build) <= 0)) {
      const { tgz } = await buildOf(ctx, old.f.release.build);
      changes[fileOf(t)] = checkedText(rules, live, t, tgz, old.text);
      allowed.add(entry?.step ?? 'an earlier commit');
    } else if (entry) await write(t, entry);
  }

  // A release file without its tenant goes only after the signed commit that ended the tenant.
  for (const path of releases.list(o.env).filter((p) => RELEASE_PATH.test(p))) {
    const [, , target, id] = RELEASE_PATH.exec(path);
    const hub = o.tenants[target];
    if (!hub || live.some((t) => t.target === target && t.id === id)) continue;
    const [end] = new Repo(hub.dir).log('HEAD', '--', `tenants/${id}.yaml`);
    if (end?.subject === `tenant(${id}): offboard`) { changes[path] = null; allowed.add('offboard'); } else log(`  ${path}: its tenant file is missing without an offboard: left as it is`);
  }

  if (!Object.keys(changes).length) { log('  nothing to do'); return { files: [] }; }
  for (const [p, t] of Object.entries(changes)) log(`  ${p}: ${t === null ? 'removed' : parseRelease(p, t).release.build}`);
  return releases.commit(changes, `release(${o.env}): follow\n\nAllowed-by-step: ${[...allowed].join(', ')}\n`, o.key, secondLook(ctx, heads)) && { files: Object.keys(changes) };
});

export const snapshot = (o) => again(o, async () => {
  if (o.env !== 'dev') stop('snapshot writes only under dev/');
  if (!SNAPSHOT_BUILD.test(o.build)) stop(`${o.build}: not a snapshot version`);
  const ctx = context(o); const { releases, log } = ctx;
  requireOwnHead(ctx);
  const built = await buildOf(ctx, o.build);
  if (built.record.checks !== 'passed') stop(`build ${o.build}: its checks have not passed`);
  const product = new Repo(o.product).fetch();
  try { product.git('merge-base', '--is-ancestor', built.record.commit, 'HEAD'); } catch { stop(`build ${o.build}: commit ${built.record.commit} is not on main`); }
  const { live, heads } = liveTenants(ctx); const config = configuration(ctx);
  const changes = {};
  for (const t of live.filter((x) => x.ring === 'snapshot' && x.lifecycle !== 'purge' && !moving(x))) {
    checkArrival(ctx, t, built.record.chart);
    changes[fileOf(t)] = releaseText(ctx, live, t, built, config, nextAttempt(ctx, t, o.build));
  }
  if (!Object.keys(changes).length) stop('dev has no tenant kept for snapshots');
  log(`  ${Object.keys(changes).join(', ')}: ${o.build}`);
  return releases.commit(changes, `release(dev): snapshot ${o.build}\n`, o.key, secondLook(ctx, heads)) && { files: Object.keys(changes) };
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
  releases.git('read-tree', '--reset', '-u', t.last.sha);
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
  const changed = releases.git('diff', '--name-only', '--no-renames', own.sha, 'HEAD').split('\n').filter(Boolean);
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

const USAGE = `release-writer.mjs promote|follow|snapshot|approve|seal|adopt --env E --releases DIR --key FPR --emergency-key FPR
  --tenants TARGET=DIR --tenants-key TARGET=FPR   (one pair per hub)   --environments DIR --evidence DIR --charts DIR|URL
  --actor NAME [--second NAME] [--approval FILE] [--build V] [--step S] [--again ID] [--emergency --reason TEXT [--offline]]
  [--decision approved|refused] [--open-windows ID,ID] [--product DIR] [--rules FILE]
Repositories are clones; their remote is read and written. The keys are those of GNUPGHOME.`;

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  const commands = { promote, follow, snapshot, approve, seal, adopt };
  try {
    const s = { type: 'string' }; const b = { type: 'boolean' }; const many = { type: 'string', multiple: true };
    const { values: v, positionals: [name, ...rest] } = parseArgs({
      allowPositionals: true,
      options: { env: s, releases: s, key: s, 'emergency-key': s, tenants: many, 'tenants-key': many, environments: s, evidence: s, charts: s, actor: s, second: s, approval: s, build: s, step: s, again: s, emergency: b, offline: b, reason: s, decision: s, 'open-windows': s, product: s, rules: s },
    });
    if (!commands[name] || rest.length) stop(USAGE);
    for (const k of ['env', 'releases', 'key', 'emergency-key', 'actor']) if (!v[k]) stop(`--${k} is missing\n${USAGE}`);
    const pairs = (list) => Object.fromEntries((list ?? []).map((x) => [x.slice(0, x.indexOf('=')), x.slice(x.indexOf('=') + 1)]));
    const keys = pairs(v['tenants-key']);
    const tenants = Object.fromEntries(Object.entries(pairs(v.tenants)).map(([t, dir]) => [t, { dir, key: keys[t] ?? stop(`no --tenants-key for ${t}`) }]));
    const json = (path) => (path ? JSON.parse(readFileSync(path, 'utf8')) : undefined);
    await commands[name]({ ...v, emergencyKey: v['emergency-key'], openWindows: v['open-windows']?.split(','), tenants, approval: json(v.approval), rules: json(v.rules) });
    console.log(`${name}: done`);
  } catch (e) {
    console.error(`${process.argv[2] ?? 'release-writer'}: refused: ${e.message}`);
    process.exit(1);
  }
}
