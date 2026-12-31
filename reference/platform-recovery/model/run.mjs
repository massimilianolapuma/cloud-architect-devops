// node run.mjs literal|fixed|final [generations] [--short] [--cells]   the design as written | the proposed rules, 7 scenarios
// node run.mjs set <flag> <json> [--short]                      the design as written with one reading changed
// node run.mjs faults|final-faults                                   the proposed rules, one broken at a time
import { model, LITERAL, FIXED, FINAL, SCENARIOS, I, show } from './model.mjs';

// Breadth first over every order of events: the first time a violation is seen, its path is a shortest one.
export function explore(name, o, { gens = 2, max = 12e6 } = {}) {
  const t0 = performance.now(), m = model(name, o, gens);
  const seen = Array.from({ length: 16 }, () => new Map()), keys = [], parent = [], text = [], found = new Map(), texts = new Map(), names = [];
  let cur = -1, trans = 0;
  const add = (n, t) => {
    const key = String.fromCharCode(...n); let h = 0; for (let i = 0; i < key.length; i++) h = (h * 31 + n[i]) | 0;
    const map = seen[h & 15]; if (map.has(key)) return;
    let c = texts.get(t); if (c === undefined) { c = names.length; names.push(t); texts.set(t, c); }
    map.set(key, keys.length); keys.push(key); parent.push(cur); text.push(c);
  };
  const load = (i) => Array.from(keys[i], (c) => c.charCodeAt(0));
  add(m.start(), 'start');
  const cellAt = (i) => { let k = i; let c = i; while (k >= 0) { if (keys[k].charCodeAt(I.ph) >= 3) c = k; k = parent[k]; } return c; };
  for (cur = 0; cur < keys.length && keys.length < max; cur++) {
    m.expand(load(cur), (n, t, bad) => {
      trans++;
      for (const b of bad) {
        const k = b.includes('nobody is told') ? n[I.kK] : b.includes('offboarding not held') ? n[I.kO] : b.includes('not listed') ? n[I.kp] : b.startsWith('P3') || b.includes('never finished') || b.includes('without a conf') || b.startsWith('P5') || b.startsWith('P2 purge before') || b.startsWith('P2 purge while') ? 0 : n[I.kc];
        const id = `${b}|${k}`; let f = found.get(id);
        if (!f) { f = { what: b, k, n: 0, at: cur, last: t, cells: new Map(), end: n }; found.set(id, f); }
        f.n++; const cell = show(load(cellAt(cur))); if (!f.cells.has(cell)) f.cells.set(cell, 0); f.cells.set(cell, f.cells.get(cell) + 1);
      }
      add(n, t);
    });
  }
  const path = (f) => { const p = [f.last]; for (let i = f.at; i > 0; i = parent[i]) { p.unshift(names[text[i]]); if (names[text[i]] === 'registry and Git restored') p[0] += `   [${show(load(i))}]`; } return p; };
  return { name, states: keys.length, trans, complete: cur === keys.length, found, path, ms: Math.round(performance.now() - t0), phases: count(keys) };
}
function count(keys) { const c = new Array(9).fill(0); for (const k of keys) c[k.charCodeAt(0)]++; return c; }
const WHO = ['RULE', 'CLUSTER ONLY', 'LIMIT'];
export function report(r, { traces = true, cells = 0 } = {}) {
  console.log(`\n## ${r.name}: ${r.states} states, ${r.trans} transitions, ${r.complete ? 'complete' : 'NOT COMPLETE'}, ${(r.ms / 1000).toFixed(1)} s, source combinations ${r.phases[2]}`);
  if (!r.found.size) console.log('nothing found');
  for (const f of [...r.found.values()].sort((a, b) => a.k - b.k || a.what.localeCompare(b.what))) {
    const p = r.path(f); console.log(`- ${WHO[f.k]} · ${f.what} · ${p.length} steps · ${f.cells.size} cells`);
    if (traces) p.forEach((x, i) => console.log(`    ${i + 1}. ${x}`));
    if (cells) for (const c of [...f.cells.keys()].slice(0, cells)) console.log(`      ~ ${c}`);
  }
}
const FAULTS = [
  ['registry always wins', { rule: 'registry' }], ['Git always wins', { rule: 'git' }], ['the comparison is left out', { compare: false }],
  ['the last known list is not read', { listUsed: false }], ['a held purge runs at once', { held: false, purgeByName: false }],
  ['purge dates kept, purges switched on for all', { dates: 'kept', purgeByName: false }], ['sync on before the comparison', { order: false }],
  ['the old hub is not shut out', { fence: false }], ['... and the head is not checked', { fence: false, headCheck: false }],
  ['the cluster is not read', { cluster: false }], ['no event for a suspension by the comparison', { evWrite: false }],
  ['a held purge leaves no mark', { heldMark: false }], ['a named opening is not kept', { saveDec: false }],
  ['sync stays on while Git is gone', { gitGoneSyncOff: false }], ['keys of an earlier generation are not listed', { oldGen: false }], ['a held purge can be opened like a suspension', { openHeld: true }], ['the file before the row', { rowFirst: false }],
  ['a request between the comparison and the row is overwritten', { guard: false }], ['the reconciler of today', { reconcilerOpens: true }],
];
const NEW = [
  ['the API stays open while the writers are stopped', { apiRefuses: false, apiOpen: true }], ['... and a changed row is overwritten', { apiRefuses: false, apiOpen: true, guard: false, reject: false }],
  ['closings in the incident file are not read', { ncUsed: false }], ['a named opening beats a held purge', { decHeld: true, openHeld: true }],
  ['a held purge gets the event of a suspension, and the ordinary resume', { heldAsSuspension: true, openHeld: true }],
  ['a held purge cannot be withdrawn', { withdraw: false }], ['a generation only the living cluster knows is opened by it (the first proposal)', { clusterOpens: true }],
  ['the held mark without its generation', { markGen: false }],
  ['a confirmation purges at once', { confirmNow: true }], ['a purge confirmed while its withdrawal is open', { confirmOverOpen: true, openStops: false }],
  ['an open withdrawal does not stop a confirmed purge', { openStops: false }],
  ['an approved offboarding counts as a suspension', { waits: false }],
  ['a tenant of a lost cluster is opened as its copies say', { lostData: false }], ['a restore counts for every generation', { anyRestore: true }], ['a restore is recorded before the row carries the mark', { recordEarly: true }],
  ['an opening by name counts after a recorded restore', { nameAfterRestore: true }],
  ['one confirmation for every generation', { confGen: false }],
  ['a tenant that its living cluster does not have gets no mark', { absentMarked: false }],
];
const [mode, ...rest] = process.argv.slice(2);
if (process.argv[1].endsWith('run.mjs')) {
  const names = Object.keys(SCENARIOS), opts = { traces: !rest.includes('--short'), cells: rest.includes('--cells') ? 40 : 0 };
  if (['literal', 'fixed', 'final'].includes(mode)) for (const n of names) report(explore(n, { literal: LITERAL, fixed: FIXED, final: FINAL }[mode], { gens: Number(rest.find((x) => /^\d$/.test(x)) ?? 2) }), opts);
  if (mode === 'set') { const [flag, val] = rest; for (const n of names) report(explore(n, { ...LITERAL, [flag]: JSON.parse(val) }), opts); }
  if (mode === 'faults' || mode === 'final-faults') for (const [t, f] of mode === 'faults' ? FAULTS : [...FAULTS, ...NEW]) {
    const all = new Map(); let states = 0;
    for (const n of names) { const r = explore(n, { ...(mode === 'faults' ? FIXED : FINAL), ...f }); states += r.states; for (const x of r.found.values()) if (x.k < 2) { const l = r.path(x).length, id = x.what; if (!all.has(id) || all.get(id)[0] > l) all.set(id, [l, n]); } }
    console.log(`${all.size ? 'FOUND  ' : 'nothing'} ${t} (${states} states)`); for (const [w, [l, n]] of all) console.log(`          ${w}: ${l} steps, ${n}`);
  }
}
