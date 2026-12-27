// node run.mjs postgres|sqlserver|mongodb [text in the name of a case] [text in the name of a stack]: every case on every stack of one engine.
import { stacks } from './stacks.mjs';
import { World, cases } from './cases.mjs';
import { barrier } from './barrier.mjs';
import { Stack, stopAll } from './harness.mjs';

const [engine, only = '', stackName = ''] = process.argv.slice(2); let failed = 0, passed = 0; const t0 = Date.now();
process.on('SIGINT', () => { stopAll(); process.exit(130); });
for (const stack of stacks(engine).filter((s) => s.name.includes(stackName))) {
  const all = { ...(barrier[engine] && stack.barrier !== false ? barrier[engine] : {}), ...cases };
  for (const [name, run] of Object.entries(all)) {
    if (!name.includes(only)) continue;
    if (run.needs && !stack[run.needs]) { console.log(`NOT RUN ${stack.name} ${name}: this stack has no Pod on the cluster`); continue; }
    const t = Date.now(); const notes = []; const w = new World(run.shared ? new Stack(stack.name, stack.argv, { ...stack.env, DR_SHARED: '1' }, { ...stack, env: { ...stack.env, DR_SHARED: '1' } }) : stack, (n) => notes.push(n));
    try { await run(w); passed += 1; console.log(`PASS ${stack.name} ${name} (${((Date.now() - t) / 1000).toFixed(1)} s)`); } catch (e) { failed += 1; console.log(`FAIL ${stack.name} ${name}\n     ${String(e.message).split('\n').slice(0, 12).join('\n     ')}\n     ${e.stack.split('\n').filter((l) => l.includes('cases.mjs') || l.includes('barrier.mjs')).slice(0, 2).join('\n     ')}`); }
    for (const n of notes) console.log(`     ${n}`);
    await w.close();
  }
}
console.log(`${engine}: ${passed} passed, ${failed} failed, ${((Date.now() - t0) / 1000).toFixed(0)} s`);
stopAll(); process.exit(failed || !passed ? 1 : 0);
