// Breadth-first search with a visited set: the first violation found has the shortest path.
class Ints { // a growing list of 32-bit numbers
  constructor() { this.parts = []; this.length = 0; }
  push(v) { const p = this.length >>> 20; if (!this.parts[p]) this.parts[p] = new Int32Array(1 << 20); this.parts[p][this.length & 1048575] = v; this.length++; }
  get(i) { return this.parts[i >>> 20][i & 1048575]; }
}
export const PROPS = { 1: 'P1', 2: 'P2', 4: 'P4' };

export function explore(model, { props = [1, 2, 4], maxStates = Infinity, maxMs = Infinity, graph = true } = {}) {
  const t0 = performance.now(), len = model.length;
  const shards = Array.from({ length: 16 }, () => new Map());
  const keys = [], parent = new Ints(), how = new Ints(), depth = new Ints(), from = new Ints(), to = new Ints();
  const used = new Set();
  let cur = -1, violation = null, stop = null, other = 0, transitions = 0;
  const cb = Buffer.alloc(len);
  function add(buf, code, arg, legit, viol) {
    transitions++; used.add(code);
    const key = buf.latin1Slice(0, len);
    let h = 0; for (let i = 0; i < len; i += 3) h = (h * 31 + buf[i]) | 0;
    const m = shards[h & 15];
    let id = m.get(key);
    if (viol && props.includes(viol)) {
      if (!violation) { violation = { prop: PROPS[viol], from: cur, code, arg, key }; }
      return;
    }
    if (viol) other++;
    if (id === undefined) {
      id = keys.length; m.set(key, id); keys.push(key); parent.push(cur); how.push(code * 16 + arg); depth.push(cur < 0 ? 0 : depth.get(cur) + 1);
    }
    if (graph && legit && cur >= 0) { from.push(cur); to.push(id); }
  }
  for (const b of model.inits()) add(b, 0, 0, 1, 0);
  used.clear(); transitions = 0;
  for (cur = 0; cur < keys.length && !violation; cur++) {
    if (keys.length > maxStates) { stop = 'states'; break; }
    if ((cur & 4095) === 0 && performance.now() - t0 > maxMs) { stop = 'time'; break; }
    cb.latin1Write(keys[cur], 0, len); model.expand(cb, add);
  }
  const expanded = cur, load = (i) => Buffer.from(keys[i], 'latin1');
  function pathTo(i, last) {
    const ids = []; for (let k = i; k >= 0; k = parent.get(k)) ids.unshift(k);
    const steps = ids.map((k, x) => ({ text: x ? model.text?.(how.get(k) >> 4, how.get(k) & 15, load(k)) : 'start', state: load(k) }));
    if (last) steps.push({ text: model.text?.(last.code, last.arg, Buffer.from(last.key, 'latin1')), state: Buffer.from(last.key, 'latin1') });
    return steps;
  }
  if (violation) violation.path = pathTo(violation.from, violation).slice(1);
  if (violation) violation.start = pathTo(violation.from)[0].state;
  const res = { states: keys.length, expanded, transitions, depth: keys.length ? depth.get(keys.length - 1) : 0, complete: !violation && !stop, stop, violation, other, used, dead: {} };
  if (res.complete && graph) { // P3, backwards from the serving states, over written actions only
    const N = keys.length, off = new Int32Array(N + 1);
    for (let e = 0; e < to.length; e++) off[to.get(e) + 1]++;
    for (let i = 0; i < N; i++) off[i + 1] += off[i];
    const src = new Int32Array(to.length), pos = off.slice();
    for (let e = 0; e < to.length; e++) src[pos[to.get(e)]++] = from.get(e);
    for (const [name, good] of [['P3', model.serves], ['end', model.done]]) {
      const seen = new Uint8Array(N), q = new Int32Array(N); let a = 0, b = 0;
      for (let i = 0; i < N; i++) { cb.latin1Write(keys[i], 0, len); if (good(cb)) { seen[i] = 1; q[b++] = i; } }
      while (a < b) { const v = q[a++]; for (let e = off[v]; e < off[v + 1]; e++) if (!seen[src[e]]) { seen[src[e]] = 1; q[b++] = src[e]; } }
      if (b < N) { const index = seen.indexOf(0); res.dead[name] = { index, count: N - b, path: pathTo(index).slice(1), start: load(pathStart(index)) }; }
    }
  }
  function pathStart(i) { while (parent.get(i) >= 0) i = parent.get(i); return i; }
  res.ms = Math.round(performance.now() - t0);
  return res;
}

const show = (v) => (Array.isArray(v) ? v.join(', ') || 'none' : String(v));
export function print(model, start, path) {
  let before = model.decode(start);
  const lines = [`   start: file ${before.file}, pair (${before.pair}), rights ${show(before.rights)}, ${before.rows.map((r, i) => `row ${i + 1}: ${r}`).join('; ')}`];
  path.forEach((st, i) => {
    const d = model.decode(st.state), ch = [];
    for (const k of Object.keys(d)) if (JSON.stringify(d[k]) !== JSON.stringify(before[k])) ch.push(`${k}: ${show(before[k])} -> ${show(d[k])}`);
    lines.push(`   ${i + 1}. ${st.text}${ch.length ? `\n        ${ch.join('; ')}` : ''}`); before = d;
  });
  return lines.join('\n');
}
