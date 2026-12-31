import { explore, on, RULES } from './model.mjs';
export const SCENARIOS = {
  'orders on both sides, resumes, returns': { gens: 3, writes: 1, reuse: false },
  'two writes, a copy killed halfway': { gens: 3, writes: 2, reuse: false, orders: [1], half: 1 },
  'the id used twice, a wrong number typed': { gens: 3, writes: 1, orders: [2], typed: 1 },
  'two targets, answers of the wrong hub': { hubs: 3, gens: 2, writes: 1, reuse: false, orders: [1] },
  'target lost or thought lost, shut out, recovered': { lost: 1, gens: 3, writes: 1, reuse: false, orders: [1] },
  'the same, with an offboarding': { lost: 1, gens: 2, writes: 1, reuse: false, orders: [2] },
  'one login, its password changed at the stop': { pw: 1, gens: 3, writes: 1, reuse: false },
  'one login, no return': { pw: 1, gens: 2, writes: 1, reuse: false },
  'a cluster declared lost at either side': { cluster: 1, gens: 3, writes: 1, reuse: false, orders: [1] },
  'source restored from any earlier backup': { restore: [1, 0], gens: 3, writes: 1, reuse: false, orders: [1] },
  'target restored from any earlier backup': { restore: [0, 1], gens: 3, writes: 1, reuse: false, orders: [1] },
  'both restored': { restore: [1, 1], gens: 2, writes: 1, reuse: false, orders: [1] },
  'the id used twice, source restored': { restore: [1, 0], gens: 3, writes: 0, orders: [] },
  'three hubs, source restored': { hubs: 3, restore: [1, 0, 0], gens: 3, writes: 0, reuse: false, orders: [] },
  'the same, numbers given before the rule': { hubs: 3, restore: [1, 0, 0], gens: 3, writes: 0, reuse: false, orders: [], free: 1 },
  'a new customer during the waves': { fresh: 1, gens: 2, writes: 0 },
  'a release between arrival and stop': { build: 1, gens: 2, writes: 0, reuse: false },
  'files named by a signed record, two stops': { copied: 1, gens: 2, writes: 1, reuse: false, orders: [1] },
  'the same, source restored from any earlier backup': { copied: 1, restore: [1, 0], gens: 2, writes: 1, reuse: false, orders: [] },
};
const show = (n, r) => { console.log(`\n## ${n}: ${r.states} states, ${r.steps} steps, ${r.complete ? 'complete' : 'LIMIT'}${r.accepted ? '' : ', NO TENANT EVER ACCEPTED'}`); if (!r.found.size) console.log('no violation');
  for (const [w, t] of r.found) console.log(`${w} (${t.length}): ${t.join(' > ')}`); if (r.stuck) console.log(`nobody can open it: ${r.stuck.count}${r.stuck.first ? ' e.g. ' + r.stuck.first.join(' > ') : ''}`); if (r.late) console.log(`stated limit, late order (${r.late.length}): ${r.late.join(' > ')}`); };
if (process.argv[1].endsWith('run.mjs')) {
  const [, , what = 'rules', only] = process.argv;
  if (what === 'rules') for (const [n, S] of Object.entries(SCENARIOS)) if (!only || n.includes(only)) show(n, explore(on(), S, { live: true, limit: 14e6 }));
}
if (process.argv[1].endsWith('run.mjs') && process.argv[2] === 'faults') {
  const [part, of] = (process.argv[3] ?? '0/1').split('/').map(Number);
  Object.keys(RULES).forEach((k, n) => { if (process.argv[4] ? process.argv[4] !== k : n % of !== part) return;
    let hit = null, seen = 0, whole = true;
    for (const [name, S] of Object.entries(SCENARIOS)) { if (process.argv[5] && !name.includes(process.argv[5])) continue; const r = explore({ ...on(), [k]: false }, S, { stop: true, limit: S.lost && S.gens > 2 ? 12e6 : 7e6, live: !S.restore && !(S.lost && S.gens > 2) }); seen += r.states;
      if (r.found.size) { hit = [name, r]; break; } if (r.stuck?.count) { hit = [name, { found: new Map([['nobody can open the tenant any more', r.stuck.first]]) }]; break; } if (!r.accepted) { hit = [name, null]; break; } whole &&= r.complete; }
    console.log(hit?.[1] ? `${k} | ${RULES[k]} | ${[...hit[1].found.keys()].join(', ')} | ${hit[0]} | ${[...hit[1].found.values()][0].length}\n    ${[...hit[1].found.values()][0].join(' > ')}` : hit ? `${k} | ${RULES[k]} | no tenant can ever be accepted | ${hit[0]}` : `${k} | ${RULES[k]} | NOTHING NOTICED | all, ${seen} states${whole ? '' : ', some at the limit'}`); });
}
