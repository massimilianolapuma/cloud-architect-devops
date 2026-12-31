#!/usr/bin/env node
// Asks tenant-manager for the login of the next release, tenant by tenant (ADR 0014). It has no signing key and writes
// nothing: the service, which decides, writes the list into the signed tenant file. The release writer then promotes when
// the hub shows that login as made.
//
//   logins                 the login of --build for every tenant, or for one --step or one --tenant. When a release is cut
//   logins --owner-leaves  the owner's own way in goes, once for a tenant, with the token of an operator. There is no way back
//
// Which logins a tenant keeps is read from its release file and its history, never from the database.
import { readFileSync, readdirSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { parseArgs } from 'node:util';
import { RELEASE_BUILD, numberOf, parseRelease } from './format.mjs';
import { renderChart } from './chart.mjs';
import { buildOf, compare, configuration, context, everHad, fileOf, life, liveTenants, moving, releaseText, shows, stepOf, worksAsOwner } from './release-writer.mjs';

const stop = (message) => { throw new Error(message); };
const newestFirst = (list) => [...list].sort((a, b) => (a === 'owner' ? 1 : b === 'owner' ? -1 : compare(`${b}.0`, `${a}.0`)));

/**
 * The list to ask for. Of the present one stay: the release that runs, the one before it, after a way back the one that it
 * came from, which the database still has in its pair, and `owner`. No list is the same as ["owner"].
 */
export function wanted({ next, list = ['owner'], running, previous, cameFrom }) {
  if (!running) return [next];
  if (!list.includes(running) && !list.includes('owner')) stop(`${running} runs and is not in its list, ${list.join(', ')}: a person has to look`);
  const want = newestFirst(new Set([next, ...list.filter((x) => ['owner', running, previous, cameFrom].includes(x))]));
  return want.length > 4 ? stop(`five logins (${want.join(', ')}): a person first takes one out`) : want;
}

// The release that a tenant left by a way back, if the last change of release was one.
function leftBehind(ctx, t) {
  const [now, ...earlier] = [...life(ctx, t)].map(({ f }) => f.release); const before = earlier.find((r) => r.number !== now.number);
  return before && compare(before.build, now.build) > 0 ? before.number : null;
}

// The chart that a tenant runs has to read a file with all three fields, `loginsRequest` too, open and closed: its schema is closed, and a file that
// it refuses closes nothing.
function reads(t, tgz, text, list) {
  const { release } = parseRelease(fileOf(t), text); const bare = t.text.replace(/^(lifecycle|logins|loginsLeave|loginsRequest):.*\n/gm, '');
  const expected = { expectedId: t.id, expectedEnv: t.env, expectedGeneration: String(t.generation), expectedChart: release.chart };
  for (const lifecycle of ['active', 'suspended']) try {
    renderChart(tgz, { tenantText: `${bare}lifecycle: "${lifecycle}"\nlogins: ${JSON.stringify(list)}\nloginsLeave: ["9999.9999"]\nloginsRequest: "00000000"\n`, releaseText: text, expected });
  } catch (e) { return `the chart of ${release.build} does not accept a tenant file with logins, a patch build that does comes first (${e.message.split('\n').at(-1).trim()})`; }
  return null;
}

// Whether one release back still needs the owner. A tenant that arrived or was restored has no file of that release in its
// history here: then every build of it in the evidence has to have its own login.
async function whyOwnerStays(ctx, t, previous, config, live) {
  if (previous === null) return null; // the first release there is
  const back = [...life(ctx, t)].find(({ f }) => f.release.number === previous);
  const builds = back ? [back.f.release.build] : readdirSync(ctx.o.evidence).filter((f) => f.endsWith('.json')).map((f) => f.slice(0, -5)).filter((b) => RELEASE_BUILD.test(b) && numberOf(b) === previous);
  if (!builds.length) return `${previous}, one release back, is neither in its history here nor in the evidence: a person has to look`;
  for (const b of builds) {
    let owner;
    try { const built = await buildOf(ctx, b); owner = worksAsOwner(t, built.tgz, back?.text ?? releaseText(ctx, live, t, built, config, 1)); } catch (e) { return `whether ${b}, one release back, works as the owner cannot be told: ${e.message.split('\n').at(-1).trim()}`; }
    if (owner) return `one release back, ${b} works as the owner: wait for the next release`;
  }
  return null;
}

async function forTenant(ctx, t, config, live) {
  const { o } = ctx; const s = ctx.state(t);
  if (moving(t)) return { why: `it is ${moving(t)}` };
  if (t.lifecycle !== 'active') return { why: `it is ${t.lifecycle}` };
  if (t.tier === 'premium') return { why: 'premium: its server has no login for each release yet' };
  if (!s || s.state !== 'ready') return { why: s ? `it is ${s.state}` : 'the state of the hub does not have it' };
  if (s.loginsWait !== false) return { why: 'a list waits already' };
  if (JSON.stringify(s.logins ?? null) !== JSON.stringify(t.logins ?? null)) return { why: 'the hub shows another list than its file: ask for the state again' };
  const text = ctx.releases.read(fileOf(t)); const file = text === null ? null : parseRelease(fileOf(t), text); const now = file?.generation === t.generation ? file.release : null;
  // Without a file: only for a tenant that never had one. If it was lost the product runs on, perhaps as the owner, and the
  // owner does not come back.
  if (!now) {
    const past = everHad(ctx, t);
    if (past === null) return { why: 'the history of its release file cannot be read: a person has to look' };
    if (past) return { why: 'its release file is missing: run follow first' };
    if (t.arrivalChart) return { why: 'it arrived from another hub and has no release file here yet: run follow first' };
    if (s.product?.placeholder !== true) return { why: 'the hub does not show it without a product' };
  }
  const running = now && await buildOf(ctx, now.build);
  if (running && running.record.previous === undefined) return { why: `the record of ${now.build} does not say which release is before it` };
  let list;
  if (o.ownerLeaves) {
    if (!t.logins?.includes('owner')) return { why: t.logins ? 'its list has no owner any more' : 'it has no login of a release yet' };
    list = t.logins.filter((x) => x !== 'owner'); if (!list.length) return { why: 'its list has nobody but the owner' };
    if (now) {
      if (!shows(s, now.chart)) return { why: `${now.build} is not seen applied` };
      if (worksAsOwner(t, running.tgz, text)) return { why: `${now.build} works as the owner` };
      const why = await whyOwnerStays(ctx, t, running.record.previous, config, live); if (why) return { why };
    }
  } else {
    const built = ctx.built; const next = numberOf(built.record.build);
    if (t.logins?.includes(next)) return { why: `it has the login of ${next}` };
    if (now && now.number === next) return { why: `it has ${now.build}: a patch needs no login` };
    if (now && built.record.previous !== now.number) return { why: `it has ${now.number}, and before ${built.record.build} comes ${built.record.previous ?? 'none that its record names'}: one release at a time` };
    if (worksAsOwner(t, built.tgz, releaseText(ctx, live, t, built, config, 1))) return { why: `${built.record.build} works as the owner: it needs no login` };
    list = wanted({ next, list: t.logins, running: now?.number, previous: running?.record.previous, cameFrom: now && leftBehind(ctx, t) });
  }
  const why = now && reads(t, running.tgz, text, list); return why ? { why } : { list };
}

// PUT /tenants/{id}/logins. The token is read from a file, for each request again: it may be short-lived.
const overHttp = (o) => async (target, id, list) => {
  const [api, token] = [o.api?.[target] ?? stop(`--api is missing for ${target}`), o.token?.[target] ?? stop(`--token is missing for ${target}`)];
  const r = await fetch(new URL(`tenants/${id}/logins`, api.endsWith('/') ? api : `${api}/`), {
    method: 'PUT', redirect: 'error', signal: AbortSignal.timeout(30_000), body: JSON.stringify({ logins: list }),
    headers: { 'content-type': 'application/json', authorization: `Bearer ${readFileSync(token, 'utf8').trim()}` } });
  const body = await r.text(); let detail; try { ({ detail } = JSON.parse(body)); } catch { /* not a problem document */ }
  return { status: r.status, detail: detail ?? body.slice(0, 200) };
};

/** {asked: [{target, id, logins}], passed: [{target, id, why}], refused: [{target, id, why}]} */
export async function logins(o) {
  if (!o.state) stop('--state is missing: which login is there, only the hub knows');
  if (Boolean(o.build) === Boolean(o.ownerLeaves)) stop('either --build or --owner-leaves');
  const ctx = context(o); if (!ctx.releases.trust(o.key, o.emergencyKey).trusted) stop('the release repository has a commit that is not signed by the writer or the emergency key: nothing is asked for');
  const { live } = liveTenants(ctx); const config = configuration(ctx); ctx.built = o.build && await buildOf(ctx, o.build);
  if (o.tenant && !live.some((t) => t.id === o.tenant)) stop(`${o.tenant}: no such tenant in ${o.env}`);
  const result = { asked: [], passed: [], refused: [] }; const ask = o.ask ?? overHttp(o);
  for (const t of live.filter((x) => (!o.tenant || x.id === o.tenant) && (!o.step || stepOf(ctx, x, config.clusters) === o.step))) {
    const at = { target: t.target, id: t.id }; let d;
    // A tenant that needs a person holds up no other one.
    try { d = await forTenant(ctx, t, config, live); } catch (e) { d = { why: e.message }; }
    if (!d.list) { result.passed.push({ ...at, why: d.why }); ctx.log(`  ${t.id}: passed over: ${d.why}`); continue; }
    const answer = await ask(t.target, t.id, d.list);
    if (answer.status === 202) { result.asked.push({ ...at, logins: d.list }); ctx.log(`  ${t.id}: asked for ${d.list.join(', ')}`); } else { const why = `${answer.status}: ${answer.detail ?? ''}`; result.refused.push({ ...at, why }); ctx.log(`  ${t.id}: refused by the service: ${why}`); }
  }
  return result;
}

const USAGE = `logins.mjs logins --build V | --owner-leaves   [--step S | --tenant ID]   --env E --releases DIR --key FPR --emergency-key FPR
  --tenants TARGET=DIR --tenants-key TARGET=FPR --state TARGET=FILE --api TARGET=URL --token TARGET=FILE   (one of each per hub)
  --environments DIR --evidence DIR --charts DIR|URL [--rules FILE]
The keys are public ones, to check the repositories. The token is that of a releaser; for --owner-leaves of an operator.`;
if (process.argv[1] === fileURLToPath(import.meta.url)) {
  try {
    const s = { type: 'string' }; const many = { type: 'string', multiple: true };
    const { values: v, positionals: [name, ...rest] } = parseArgs({ allowPositionals: true, options: { env: s, releases: s, key: s, 'emergency-key': s, tenants: many, 'tenants-key': many, state: many, api: many, token: many, environments: s, evidence: s, charts: s, rules: s, build: s, step: s, tenant: s, 'owner-leaves': { type: 'boolean' } } });
    if (name !== 'logins' || rest.length) stop(USAGE);
    for (const k of ['env', 'releases', 'key', 'emergency-key', 'tenants', 'state', 'api', 'token']) if (!v[k]) stop(`--${k} is missing\n${USAGE}`);
    const pairs = (list) => Object.fromEntries((list ?? []).map((x) => [x.slice(0, x.indexOf('=')), x.slice(x.indexOf('=') + 1)])); const keysOf = pairs(v['tenants-key']);
    const r = await logins({ ...v, emergencyKey: v['emergency-key'], ownerLeaves: v['owner-leaves'], state: pairs(v.state), api: pairs(v.api), token: pairs(v.token), rules: v.rules && JSON.parse(readFileSync(v.rules, 'utf8')),
      tenants: Object.fromEntries(Object.entries(pairs(v.tenants)).map(([t, dir]) => [t, { dir, key: keysOf[t] ?? stop(`no --tenants-key for ${t}`) }])) });
    console.log(`logins: asked for ${r.asked.length}, passed over ${r.passed.length}, refused by the service ${r.refused.length}`);
    // One tenant that was named and not asked for is a failure for whoever named it.
    if (r.refused.length || (v.tenant && r.passed.length)) process.exitCode = 1;
  } catch (e) { console.error(`logins: refused: ${e.message}`); process.exit(1); }
}
