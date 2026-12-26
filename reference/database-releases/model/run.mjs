// node run.mjs quick | full | big | faults | drop | one <scenario> [--off a,b] [--on a,b|none] [--props 1,4]
// At most two processes at a time.
import { spawn } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { createModel, RULES, PROPOSALS, ACTIONS } from './model.mjs';
import { explore, print } from './checker.mjs';
import { VARIANTS, UNNEEDED, QUICK, QUICK_WHERE, SCENARIOS, BIG, CHANGES, ALSO, BLOCKERS, QUICK_FAULTS, ALL_RULES, TAKEN_OUT } from './scenarios.mjs';

const [mode = 'quick', ...rest] = process.argv.slice(2);
const flag = (n, d) => { const i = rest.indexOf(`--${n}`); return i < 0 ? d : rest[i + 1]; };
const ALL = { ...SCENARIOS, ...BIG, ...QUICK };

function child(job) {
  return new Promise((done, fail) => {
    const p = spawn(process.execPath, ['--max-old-space-size=18000', '--single-threaded-gc', fileURLToPath(import.meta.url), 'job', JSON.stringify(job)], { stdio: ['ignore', 'pipe', 'inherit'] });
    let t = ''; p.stdout.on('data', (d) => { t += d; });
    p.on('close', (c) => { if (c !== 0) fail(new Error(`job ended with ${c}: ${JSON.stringify(job)}`)); else done(JSON.parse(t)); });
  });
}
async function pool(jobs, each) { let i = 0; const res = []; await Promise.all([0, 1].map(async () => { while (i < jobs.length) { const k = i++; res[k] = await each(jobs[k]); } })); return res; }

function runJob({ scenario, opts, off = [], on = CHANGES, props = [1, 2, 4], maxMs = 600000, maxStates = 6e7, trace = true }) {
  const m = createModel({ ...ALL[scenario], ...opts, off: [...new Set([...off, ...TAKEN_OUT])], on });
  const r = explore(m, { props, maxMs, maxStates });
  const v = r.violation ? { prop: r.violation.prop, start: r.violation.start, path: r.violation.path }
    : r.dead.P3 ? { prop: 'P3', ...r.dead.P3 } : r.dead.end ? { prop: 'progress', ...r.dead.end } : null;
  return { scenario, states: r.states, transitions: r.transitions, ms: r.ms, depth: r.depth, complete: r.complete, stop: r.stop, used: [...r.used],
    found: v && { prop: v.prop, steps: v.path.length, dead: v.count, text: trace ? print(m, v.start, v.path) : '' } };
}
const line = (r) => `${r.scenario.padEnd(52)} ${String(r.states).padStart(9)} states ${String(r.transitions).padStart(10)} transitions ${(r.ms / 1000).toFixed(1).padStart(6)} s  ${r.found ? `FOUND ${r.found.prop}, ${r.found.steps} steps` : r.complete ? 'complete, nothing found' : `NOT COMPLETE (limit: ${r.stop}), nothing found so far`}`;

// One rule off: the scenarios one after the other, until one shows a violation.
async function fault(rule, { names = ALSO[rule]?.names ?? Object.keys(SCENARIOS), props } = {}) {
  const on = CHANGES.filter((c) => !(ALSO[rule]?.dropChange ?? []).includes(c)); let partial = false;
  for (const scenario of names) { const r = await child({ scenario, off: rule.split('+'), on, props, maxMs: 120000 }); if (r.found) return { rule, ...r }; partial ||= !r.complete; }
  return { rule, found: null, partial };
}

if (mode === 'job') process.stdout.write(JSON.stringify(runJob(JSON.parse(rest[0]))));
else if (mode === 'one') {
  const on = flag('on') === undefined ? CHANGES : flag('on').split(',').filter((x) => x !== 'none');
  const r = runJob({ scenario: rest[0], off: (flag('off') ?? '').split(',').filter(Boolean), on, props: (flag('props') ?? '1,2,4').split(',').map(Number) });
  console.log(line(r)); if (r.found) console.log(r.found.text);
} else {
  const t0 = performance.now(); let bad = 0; const used = new Set();
  const explorePart = async (names) => { await pool(names, async (scenario) => { const r = await child({ scenario }); r.used.forEach((x) => used.add(x)); console.log(line(r)); if (r.found) { console.log(r.found.text); } if (r.found || !r.complete) bad++; return r; }); };
  const faultPart = async (rules, show, where) => {
    console.log(`\n# One rule switched off at a time (with the proposed changes on)`);
    return pool(rules, async (rule) => {
      const r = await fault(rule, where ? { names: where(rule) } : {}); let loss = '';
      if (r.found?.prop === 'P2' && show) { const q = await fault(rule, { props: [1, 4] }); loss = q.found ? `; and ${q.found.prop} after ${q.found.steps} steps in ${q.scenario}` : '; no loss and no dead end found'; r.only = q.found ? q : null; }
      console.log(`${rule.padEnd(22)} ${r.found ? `${r.found.prop} after ${r.found.steps} steps in ${r.scenario}${loss}` : r.partial ? 'nothing found, some scenario not complete' : 'NO VIOLATION'}`);
      if (show && r.found && rest.includes('--traces')) console.log(`   (${rule.split('+').map((x) => RULES[x]).join(' AND ')})\n${(r.only ?? r).found.text}`);
      return r;
    });
  };
  if (mode === 'quick') {
    console.log('# The rules with the proposed changes'); await explorePart(Object.keys(QUICK));
    const res = await faultPart(QUICK_FAULTS, false, (rule) => [QUICK_WHERE[rule] ?? 'q-tx']); bad += res.filter((r) => !r.found).length;
  } else if (mode === 'full') {
    console.log('# The rules with the proposed changes'); await explorePart(Object.keys(SCENARIOS)); console.log(`actions that never happened: ${ACTIONS.filter((_, i) => !used.has(i)).join(' | ') || 'none'}`);
    const res = await faultPart([...ALL_RULES, 'finalShutsOut+completeChecksRights'], true); bad += res.filter((r) => QUICK_FAULTS.includes(r.rule) && !r.found).length;
    console.log('\n# The blockers of the reviews'); for (const [k, rule] of Object.entries(BLOCKERS)) console.log(`${k}: ${res.find((r) => r.rule === rule).found ? 'comes out' : 'DOES NOT COME OUT'} (rule ${rule} off)`);
  } else if (mode === 'big') { console.log('# The rules with the proposed changes, larger'); await explorePart(Object.keys(BIG)); }
  else if (mode === 'faults') { await faultPart(rest.filter((x) => x.split('+')[0] in RULES).length ? rest.filter((x) => x.split('+')[0] in RULES) : ALL_RULES, true); }
  else if (mode === 'variants') {
    await pool(Object.keys(VARIANTS), async (k) => { const { dropChange = [], off, ...o } = VARIANTS[k]; const r = await child({ scenario: 'q-tx', opts: { ...o, inexact: true, badCopy: true }, off, on: CHANGES.filter((x) => !dropChange.includes(x)) }); console.log(`\n${k}\n   ${line(r)}`); if (r.found) console.log(r.found.text); });
  } else if (mode === 'simplify') { console.log(`# switched off together: ${UNNEEDED.join(', ')}`); await pool(Object.keys(SCENARIOS), async (scenario) => { const r = await child({ scenario, off: UNNEEDED }); console.log(line(r)); if (r.found) { console.log(r.found.text); bad++; } });
  } else if (mode === 'drop') { // each proposed change taken away alone
    await pool(CHANGES, async (c) => { let hit = null; for (const scenario of Object.keys(SCENARIOS)) { const r = await child({ scenario, on: CHANGES.filter((x) => x !== c), maxMs: 120000 }); if (r.found) { hit = r; break; } }
      if (hit?.found.prop === 'P2') { const q = await child({ scenario: hit.scenario, on: CHANGES.filter((x) => x !== c), props: [1, 4], maxMs: 120000 }); hit.found.text += `\n   Without P2 in ${hit.scenario}: ${q.found ? `${q.found.prop} after ${q.found.steps} steps` : 'nothing found'}`; } console.log(`\nwithout "${PROPOSALS[c]}" (${c}): ${hit ? `${hit.found.prop} after ${hit.found.steps} steps in ${hit.scenario}\n${hit.found.text}` : 'no violation'}`); });
  } else throw new Error(`no mode ${mode}`);
  console.log(`\n${mode}: ${((performance.now() - t0) / 1000).toFixed(1)} s, ${bad ? `${bad} unexpected` : 'as expected'}`); process.exitCode = bad ? 1 : 0;
}
