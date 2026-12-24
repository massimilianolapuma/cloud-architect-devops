// Runs the connection's checks and the cases, one after the other. Exit 0 only when every asked case has passed.
import { platformLogins } from '../platform/provision.mjs';
import { cases } from './cases.mjs';
import { connection } from './connection.mjs';
import { admin, end, stopAll } from './harness.mjs';

const asked = process.argv.slice(2); const began = Date.now(); let bad = 0; const seconds = (t) => ((Date.now() - t) / 1000).toFixed(1);
const run = cases.filter((c) => !asked.length || asked.some((a) => c.name.startsWith(a))); if (!run.length) { console.error('no such case'); process.exit(2); }
process.on('exit', () => stopAll());
console.log(`PASS the connection: ${await connection()} checks (${seconds(began)} s)`);
await platformLogins(admin, { list: process.env.SC_LIST_PASSWORD, job: process.env.SC_JOB_PASSWORD });
for (const c of run) {
  const t = Date.now();
  try { await c.run(); console.log(`PASS ${c.name} (${seconds(t)} s)`); } catch (e) { bad++; console.log(`FAIL ${c.name} (${seconds(t)} s)\n     ${e.stack.split('\n').slice(0, 12).join('\n     ')}`); }
  await stopAll();
}
await end(); console.log(`${run.length - bad} of ${run.length} cases passed in ${seconds(began)} s`); process.exit(bad ? 1 : 0);
