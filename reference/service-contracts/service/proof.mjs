// For the proof only: a rule switched off (SC_BREAK, a list) and a point where the process stops itself once (SC_PAUSE).
// Both are empty in a real service, which has neither variable.
const off = new Set((process.env.SC_BREAK ?? '').split(',').filter(Boolean)); let pause = process.env.SC_PAUSE;
export const broken = (rule) => off.has(rule);
export function point(name) { if (pause !== name) return; pause = undefined; say({ paused: name }); process.kill(process.pid, 'SIGSTOP'); }
export const say = (o) => process.stdout.write(`${JSON.stringify(o)}\n`);
/** An alert names identifiers, never a content or a password. */
export const alert = (what, o = {}) => say({ alert: what, ...o });
