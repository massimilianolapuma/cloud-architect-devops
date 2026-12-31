import { hash } from 'node:crypto';
// The move of ONE tenant id between hubs that never talk. Rules of design.md, revision 3.4, "The departure record".
// Every request may be sent straight to a service, in any order, by anyone who may send it. A step that was killed is a step whose follower never comes.
//
// Hub: st row state, g generation, c mark of an order in the row (1 suspension, 2 offboarding), t [hub, generation] it departed to, dep once departed,
//   run 2 product up, 1 no Pods but a session still open, 0 closed; seal list made by the Job, or 0; d data [life, version, whole, hub whose key], or 0;
//   old TRUTH: a database of an earlier copy that still has the tenant's name; n number of the stop, rs lists of a rehearsal, ls lists of the stop before, u stop of the `copied` in use, f stop whose files are loaded ('x': false ones, 'r': of a rehearsal);
//   rel build in the row; b backup of the row; r restored; x 1 lost for good, 2 also shut out; o TRUTH: an order that this hub knows or was told of
// Paper `copied`: n the stop that it says, or 'r' for a rehearsal; m TRUTH: the stop in which its lists were made. The target's half of a rehearsal works on a copy of its own and is not here
// Paper: k kind, by, to, g generation left, gt generation at the target, c mark, l list, rel build, em emergency key; s stores that have it (bits); q TRUTH behind c
export const RULES = {
  // at the target
  record: 'the target accepts only with a departure', gen: 'the departure is for the generation in the row', hubs: 'papers count only between the hubs they name',
  list: 'the list in the departure equals the list of the loaded data', keyed: 'encrypted fields are compared by their plaintext', readBack: 'every encrypted field opens with the target\'s key',
  arrivalFirst: '`arrival` is in the target\'s store before anything of the tenant is made',
  build: 'the build in the departure is the one in the row', takenFirst: '`taken` is in the target\'s store before the product starts or a purge runs', deleteFirst: '`refused` only from arriving, never after acceptance',
  answerFirst: 'the answer to one move is in the store before the next move of that tenant begins',
  newIds: 'an id on the source\'s list is refused as new', liveIds: 'no arrival over a living tenant',
  copyGone: 'no `arrival` is signed over a departed tenant before its old copy here is seen gone', endedGone: 'the copy of an ended arrival is deleted and seen gone before the next arrival',
  // at the source
  sealClosed: 'the list is made only with 0 Pods and 0 sessions', sealBound: 'a resume throws the list away', needSeal: 'no departure without a list of this stop',
  arrival: 'no departure without the target\'s signed arrival', above: 'the target\'s generation is above the source\'s', ended: 'no departure to a generation that is not above every move that the source\'s store has seen end', refusal: 'a departed tenant comes back only with `refused`',
  taken: 'the source purges a departed tenant only with `taken`', tombstone: 'a departed id is never onboarded as new', closedList: 'signing the list closes onboarding at the source',
  offb: 'no departure of a tenant that is being offboarded',
  // the record `copied`, which names the files and gives no right
  copStop: '`copied` is signed only with the result of the Job of this stop', copFirst: 'no departure without the `copied` of this stop',
  copUse: 'the target opens only the files that a stored `copied` names', copSame: 'the departure names the `copied` that the target used last', copJob: 'the target\'s Job names the `copied` that it used',
  copKind: 'a `copied` of a rehearsal serves neither a departure nor an acceptance', copMute: 'after a restore a `copied` with nothing after it changes no verdict',
  // the one login of today, until ADR 0014
  pwKept: 'the new password is stored before it is set', pwBack: 'the old password is set back before the product starts or a purge runs', pwLast: 'the stored one is deleted only after that', pwEntry: 'a Job of a stop that is over can store and set no password any more',
  // a cluster declared lost (platform recovery, annex J): its databases come back empty, under the same names
  goneStays: 'no departure of a tenant marked "data gone"', goneShut: 'no resume of a tenant marked "data gone" before a restore is recorded',
  // marks
  markOut: '`departure` carries the mark', markRow: 'the target adds the mark of its own row', markBack: '`refused` carries the mark', markKept: 'the source adds the mark of its own row on a return',
  // stores and recovery
  mark1: 'a recovered hub marks every tenant that was not active as closed',
  storeSign: 'a paper is in the signer\'s store before it leaves', storeAct: 'a paper is in the receiver\'s store before it acts', read: 'a recovered hub reads the papers in its store',
  readAll: '... also those of moves that ended', order: 'a departure without a refusal means elsewhere, whatever numbers other targets gave', witness: 'a stored `departure` marks the id as departed, whatever registry and Git say', stay: 'a recovered hub leaves the tenant suspended until a person resumes it',
  // the target lost for good, or only thought lost
  readRefused: 'the target reads its store before it accepts and before it stores `taken`: a `refused` ends the arrival',
  shut: 'the emergency key signs only after the target is shut out', look: '... and only if the target\'s store has no `taken`', oneGen: '... for one generation', emBoth: '... and that refusal goes into the store of both hubs',
};
export const on = () => Object.fromEntries(Object.keys(RULES).map((k) => [k, true]));
const J = JSON.stringify, LIVE = ['active', 'suspended', 'offboarding'];
const hub = (o) => ({ st: 'none', g: 0, c: 0, t: 0, dep: 0, run: 0, seal: 0, d: 0, rel: 0, b: 0, r: 0, x: 0, o: 0, ...o });
export const start = (S) => ({ h: S.fresh ? [hub(), hub()] : [hub({ st: 'active', g: 1, run: 2, d: [1, 0, 1, 0] }), ...Array.from({ length: (S.hubs ?? 2) - 1 }, () => hub())],
  p: [], top: 0, life: 1, gone: 0, list: 0 });
const same = (a, b) => ['k', 'by', 'to', 'g', 'gt', 'c', 'l', 'rel', 'em', 'n', 'm'].every((f) => J(a[f]) === J(b[f]));
const put = (s, p) => { if (!s.sep) p.s = 7; const old = s.p.find((q) => same(p, q)); if (old) { old.s |= p.s; old.q |= p.q; } else { s.p.push(p); s.p.sort((a, b) => (J(a) < J(b) ? -1 : 1)); } };
const stateOf = (c) => (c === 2 ? 'offboarding' : c ? 'suspended' : 'active');

export function next(s0, R, S) {
  const out = [], G = S.gens ?? 3, V = S.writes ?? 1;
  const go = (name, i, f) => { const s = structuredClone(s0); f(s.h[i], s); out.push([`${'ABC'[i]}: ${name}`, s]); };
  s0.h.forEach((h, i) => {
    const S_ = h.st, bit = 1 << i;
    // ---- lost for good: nothing runs in that hub any more, but its cluster may
    if (S.lost && i === 1 && h.x < 2 && !h.r) go(h.x ? 'shut out by two people' : 'shut out by two people, only thought lost', i, (h) => { h.x = 2; h.run = 0; }); // lost, or only thought lost
    if (h.x === 2) go('recovered with an empty registry', i, (h, s) => { h.x = 0; h.b = ['none', 0, 0, 0, 0, 0, 0, 0, 0, 0]; recover(h, s, i, R); });
    if (h.x === 2) go('connected again with its registry whole', i, (h) => { h.x = 0; h.r = 1; });
    if (h.x) { if (h.x === 1 && h.run && h.d && h.d[1] < V) go('a write', i, (h, s) => { h.d[1]++; s.top = Math.max(s.top, h.d[1]); }); return; }
    if (S.lost && i === 1 && !h.r) go('LOST FOR GOOD', i, (h) => { h.x = 1; });
    const has = (k, by, to, gt) => s0.p.some((p) => p.k === k && (R.hubs ? p.by === by && p.to === to : true) && p.gt === gt && (!R.storeAct || p.s & bit));
    // ---- the cluster follows the row
    const said = !R.takenFirst || h.g === 1 || h.own || s0.p.some((p) => p.k === 'taken' && p.by === i && p.gt === h.g && p.s & bit);
    const want = S_ === 'active' && said ? 2 : S_ === 'active' ? h.run : 0;
    const opens = !S.pw || !h.pw;
    if (want === 2 && h.run < 2 && (opens || !R.pwBack)) go('product starts', i, (h) => { h.run = 2; delete h.need; });
    if (want < 2 && h.run) go(h.run === 2 ? 'Pods end' : 'last session ends', i, (h) => { h.run--; });
    if (h.run && h.d && h.d[1] < V && h.d[0] === s0.life) go('a write', i, (h, s) => { h.d[1]++; s.top = Math.max(s.top, h.d[1]); });
    // ---- ordinary life; orders are taken in every state
    if (LIVE.slice(0, 2).includes(S_) || ['departing', 'departed', 'arriving', 'refused'].includes(S_)) for (const k of S.orders ?? [1, 2]) if (h.c < k || (S_ === 'active')) go(k === 1 ? 'suspension ordered' : 'offboarding approved', i, (h) => {
      h.c = k; h.o = k; if (S_ === 'active' || S_ === 'suspended') h.st = stateOf(k); if (S_ === 'departing' && k === 2) { h.st = 'offboarding'; h.seal = 0; } });
    if (S_ === 'suspended' && !(h.gone && R.goneShut)) go(h.c ? 'resumed by a person, who sees the order' : 'resumed by a person', i, (h) => { if (h.o && !h.c) h.blind = 1; h.st = 'active'; h.c = 0; h.o = 0; });
    if (S_ === 'offboarding' && !h.run && said && opens) go('purge', i, (h, s) => { h.st = 'deleted'; if (h.d) s.gone = h.d[0]; h.d = 0; h.c = 0; h.o = 0; });
    const born = (h, s) => { s.life++; s.top = 0; h.st = 'active'; h.g++; h.d = [s.life, 0, 1, i]; h.dep = 0; h.c = 0; h.o = 0; h.own = 1; };
    if (S.reuse !== false && s0.life < 2 && h.g < G) {
      const mayHere = i === 0 ? (!s0.list || !R.closedList) : S_ === 'deleted' ? s0.list > 0 : s0.list === 2 || (!R.newIds && s0.list > 0);
      if (S_ === 'deleted' && mayHere && (!h.dep || !R.tombstone)) go('id onboarded again', i, born);
      if (S_ === 'none' && mayHere && !S.fresh && i) go('id onboarded as new', i, born);
    }
    if (S.fresh && S_ === 'none' && (i === 0 ? (!s0.list || !R.closedList) : s0.list === 2 || (!R.newIds && s0.list > 0))) go('new customer onboarded', i, (h) => { h.st = 'active'; h.g = 1; h.own = 1; h.d = [i + 11, 0, 1, i]; });
    if (i === 0 && !s0.list) go('list of ids signed', i, (h, s) => { s.list = h.st === 'none' ? 2 : 1; });
    if (S.build && S_ === 'active' && h.run === 2 && !h.rel) go('released to the next build', i, (h) => { h.rel = 1; });
    if (S.cluster && !h.cl && h.d && S_ !== 'deleted') go('cluster declared lost, database empty again', i, (h) => { h.cl = 1; h.d = [h.d[0], -1, 1, i]; h.gone = 1; h.run = 0; h.c = Math.max(h.c, 1); h.o = Math.max(h.o, 0); if (S_ === 'active') h.st = 'suspended'; });
    if (h.gone && LIVE.includes(S_)) go('restored from the backup, and recorded by name and generation', i, (h, s) => { delete h.gone; h.d = [h.d[0], s.top, 1, i]; });
    // ---- the source
    if ((said || !R.answerFirst) && (S_ === 'active' || S_ === 'suspended' || (S_ === 'offboarding' && !R.offb)) && !(S.copied && h.n > 1)) go('stopped for the move', i, (h) => { h.st = 'departing'; if (S.copied) h.n = (h.n ?? 0) + 1; if (!R.sealBound && h.was_) h.seal = h.was_; });
    if (S_ === 'departing') go('move called off', i, (h) => { if (h.gone) h.c = Math.max(h.c, 1); if (!R.sealBound) h.was_ = h.seal; if (S.copied && h.seal) h.ls = h.seal; h.seal = 0; h.st = stateOf(h.c); });
    const list = (d) => (R.keyed ? d.slice(0, 3) : d);
    const knows = h.kept || h.mem || !h.pw;
    if (S.pw) {
      if (S_ === 'departing' && !h.j) go('the out Job starts', i, (h) => { h.j = 1; });
      if (h.j) go('the out Job ends or is killed', i, (h) => { delete h.j; delete h.mem; });
      const its = h.j && (S_ === 'departing' ? h.run < 2 : !R.pwEntry); // a late Job has looked at the Pods before, and does not look again
      if (its && !h.kept && !h.pw && R.pwKept) go('new password stored', i, (h) => { h.kept = 1; });
      if (its && !h.pw && (h.kept || !R.pwKept)) go('new password set', i, (h) => { h.pw = 1; h.mem = 1; });
      if (h.pw && knows && (['active', 'offboarding', 'arriving'].includes(S_) || (S_ === 'departed' && has('taken', h.t[0], i, h.t[1])))) go('old password set back', i, (h) => { delete h.pw; delete h.mem; });
      if (h.kept && S_ !== 'departing' && S_ !== 'departed' && (!h.pw || !R.pwLast)) go('stored password deleted', i, (h) => { delete h.kept; });
    }
    if (S_ === 'departing' && !h.seal && h.d && (!S.pw || (h.pw && knows && h.j)) && (!h.run || !R.sealClosed)) go('list made by the Job', i, (h) => { h.seal = list(h.d); });
    const sign = (a, l, n, m, what) => go(`signs copied, ${n === 'r' ? 'rehearsal' : `stop ${n}`}${what}`, i, (h, s) => put(s, { k: 'copied', by: i, to: a.by, g: h.g, gt: a.gt, c: h.c, l, rel: 0, em: 0, s: bit, q: 0, n, m }));
    const signed = (gt, n) => s0.p.some((p) => p.k === 'copied' && p.by === i && p.gt === gt && p.n === n);
    if (S.copied && !i && S_ === 'active' && h.run === 2 && !h.n && !h.rs) go('lists of a rehearsal made', i, (h) => { h.rs = list(h.d); });
    if (S.copied && h.d) for (const a of s0.p) if (a.k === 'arrival' && a.to === i && a.gt > h.g) {
      if (S_ === 'active' && h.rs && !signed(a.gt, 'r')) sign(a, h.rs, 'r', 'r', '');
      if (S_ === 'departing' && !signed(a.gt, h.n)) for (const [l, m, what] of [[h.seal, h.n, ''], ...(R.copStop ? [] : [[h.ls, h.n - 1, ' with the lists of the stop before'], [h.rs, 'r', ' with the lists of the rehearsal']])]) if (l) sign(a, l, h.n, m, what);
    }
    const names = (gt) => (!S.copied || !R.copFirst || signed(gt, h.n) ? [h.n] : []).concat(S.copied && !R.copKind && signed(gt, 'r') ? ['r'] : []);
    if (S_ === 'departing' && (h.seal || !R.needSeal) && !(h.gone && R.goneStays)) for (let j = 0; j < s0.h.length; j++) if (j !== i) {
      const gts = R.arrival ? [...new Set(s0.p.filter((p) => p.k === 'arrival' && p.by === j && (p.to === i || !R.hubs)).map((p) => p.gt))] : [2, 3].filter((n) => n <= G);
      const over = Math.max(0, ...s0.p.filter((p) => p.k !== 'arrival' && p.k !== 'copied' && (p.by === i || p.to === i) && p.s & bit).map((p) => p.gt));
      for (const gt of gts) if ((gt > h.g || !R.above) && (gt > over || !R.ended || S.free)) for (const n of names(gt)) go(`departs to ${'ABC'[j]} as ${gt}${n === 'r' ? ', naming the rehearsal' : ''}`, i, (h) => { h.st = 'departed'; if (n === 'r') h.nr = 1; h.t = [j, gt]; h.dep = 1; h.seal = h.seal || list(h.d); });
    }
    const mine = (k, gt) => s0.p.find((p) => p.k === k && p.by === i && p.gt === gt && !p.em);
    if (S_ === 'departed' && h.seal && !s0.p.some((p) => p.k === 'departure' && p.by === i && p.gt === h.t[1] && p.to === h.t[0])) go('hands out departure', i, (h, s) => put(s, { k: 'departure', by: i, to: h.t[0], g: h.g, gt: h.t[1], c: R.markOut ? h.c : 0, l: h.seal, rel: h.rel, em: 0, s: R.storeSign ? bit : 0, q: h.o, ...(S.copied && { n: h.nr ? 'r' : h.n }) }));
    // ---- papers reach the receiver's store; anyone may show any of them at any time
    s0.p.forEach((p, n) => { if (p.k !== 'arrival' && (p.to === i || (!R.hubs && p.by !== i)) && !(p.s & bit)) go(`stores ${p.k} of ${'ABC'[p.by]} (${p.gt})`, i, (h, s) => { s.p[n].s |= bit; }); });
    if (S_ === 'departed') {
      for (const p of s0.p) if (p.k === 'refused' && (R.hubs ? p.by === h.t[0] && p.to === i : p.by !== i) && (p.gt === h.t[1] || (p.em && !R.oneGen)) && (!R.storeAct || p.s & bit))
        go('takes the refusal', i, (h) => { delete h.seen; h.c = Math.max(R.markKept ? h.c : 0, p.c); h.o = Math.max(h.o, p.q); h.st = h.c === 2 ? 'offboarding' : R.stay || !h.r ? 'suspended' : 'active'; h.t = 0; h.dep = 0; h.seal = 0; });
      if (!R.refusal) go('comes back without a refusal', i, (h) => { h.st = 'suspended'; h.t = 0; h.dep = 0; h.seal = 0; });
      if (!R.taken || has('taken', h.t[0], i, h.t[1])) if (h.d && opens) go('purge after the move', i, (h) => { h.st = 'deleted'; h.d = 0; h.c = 0; h.o = 0; });
    }
    // ---- the target
    const ended = R.readRefused && s0.p.some((p) => p.k === 'refused' && p.by === i && p.gt === h.g && p.s & bit);
    const free = ['none', 'deleted'].includes(S_) || (S_ === 'refused' && (!R.answerFirst || mine('refused', h.g) || ended) && (!h.d || !R.endedGone)) || (S_ === 'departed' && has('taken', h.t[0], i, h.t[1])) || (!R.liveIds && S_ === 'active');
    if (free && !h.run) for (let j = 0; j < s0.h.length; j++) if (j !== i && (i === 0 || j === 0) && s0.h[j].st !== 'none') for (const typed of new Set(S.typed ? [s0.h[j].g, 1] : [s0.h[j].g]))
      if (Math.max(h.g, h.hi ?? 0, typed) < G) go(`arrival prepared from ${'ABC'[j]}, typed ${typed}`, i, (h, s) => {
        if (h.d && (S_ === 'departed' || S_ === 'refused')) h.old = h.d; if (S_ === 'departed') h.back = [h.g, h.t, h.c]; /* where it is again if this arrival is refused */ h.st = 'arriving'; delete h.u; delete h.f; h.was = h.g; h.g = Math.max(h.g, h.hi ?? 0, typed) + 1; delete h.hi; h.from = j; delete h.gone; h.c = 0; h.o = 0; h.t = 0; h.seal = 0; h.rel = S.build ? s.h[j].rel : 0; h.own = 0; delete h.said; });
    if (ended && (S_ === 'arriving' || (LIVE.includes(S_) && !h.own && !mine('taken', h.g)))) go('finds a refusal in its store: the arrival ends', i, (h) => { h.st = 'refused'; });
    if (S_ === 'refused' && h.d) go('copy of the ended arrival deleted', i, (h) => { h.d = 0; delete h.old; });
    if (S_ === 'refused' && h.back && !h.d && (mine('refused', h.g) || ended)) go('departed again, its copy here gone', i, (h) => { h.hi = h.g; [h.g, h.t, h.c] = h.back; h.st = 'departed'; h.dep = 1; h.o = 0; delete h.back; });
    if (S_ === 'arriving' && h.back && h.old && !h.said) go('old copy removed', i, (h) => { h.d = 0; delete h.old; });
    if (S_ === 'arriving') {
      const o = s0.h[h.from];
      if (!mine('arrival', h.g) && !(h.back && h.old && R.copyGone)) go('hands out arrival', i, (h, s) => { h.d = 0; h.said = 1; delete h.was; put(s, { k: 'arrival', by: i, to: h.from, g: 0, gt: h.g, c: 0, l: 0, rel: 0, em: 0, s: R.storeSign ? bit : 0, q: 0 }); });
      if (S.copied && h.said) {
        for (const p of s0.p) if (p.k === 'copied' && p.to === i && p.by === h.from && p.gt === h.g && (p.n === 'r' ? !R.copKind && !h.u : h.u === 'r' || p.n > (h.u ?? 0)) && (!R.storeAct || p.s & bit)) go(p.n === 'r' ? 'takes copied of the rehearsal for the move' : `takes copied, stop ${p.n}`, i, (h) => { h.u = p.n; });
        const u = s0.p.find((p) => p.k === 'copied' && p.to === i && p.gt === h.g && p.n === h.u);
        if (u && h.f !== h.u) go(h.u === 'r' ? 'files of the rehearsal loaded' : `files of stop ${h.u} loaded`, i, (h) => { h.d = [...u.l, u.by]; h.f = h.u; });
        if (!R.copUse && !h.d) go('false files loaded, which anybody can make', i, (h) => { h.d = [1, 0, 1, h.from]; h.f = 'x'; });
      }
      if (!S.copied && o.d && (h.said || !R.arrivalFirst)) { if (!h.d && S.half) go('copy killed halfway', i, (h) => { h.d = [...o.d]; h.d[2] = 0; }); if (o.d[2] && J(h.d) !== J(o.d) && !(h.d && h.d[3] === i && h.d[1] === o.d[1] && h.d[0] === o.d[0] && h.d[2])) go('copy loaded', i, (h) => { h.d = [...o.d]; if (!R.arrivalFirst && !h.said) { h.said = 1; delete h.was; } }); }
      if (h.d && h.d[2] && h.d[3] !== i) go('fields encrypted again', i, (h) => { h.d[3] = i; });
      const ok = (p) => (R.hubs ? p.to === i && p.by === h.from : p.by !== i) && (!R.gen || p.gt === h.g) && (!R.list || (h.d && J(p.l) === J(list(h.d)))) && (!R.readBack || (h.d && h.d[3] === i)) && (!R.build || p.rel === h.rel) && (!S.copied || ((!R.copSame || p.n === h.u) && (!R.copJob || h.f === h.u))) && (!R.storeAct || p.s & bit) && !ended;
      const accept = (p) => (h, s) => { h.c = Math.max(p ? p.c : 0, R.markRow ? h.c : 0); h.o = Math.max(h.o, p ? p.q : 0); h.st = stateOf(h.c); h.dep = 0; delete h.back; if (p && S.build) h.need = p.rel; if (p && S.copied && h.f !== p.n) h.other = 1; if (h.f === 'r') h.reh = 1; if (h.old) { h.d = [...h.old.slice(0, 3), i]; delete h.old; } }; // the name is taken: the product opens the old database
      for (const p of s0.p) if (p.k === 'departure' && ok(p)) go('accepts the departure', i, accept(p));
      if (!R.record) go('accepts without a record', i, accept(null));
      go('refuses', i, (h) => { h.st = 'refused'; h.d = 0; delete h.old; });
    }
    if (!R.deleteFirst && LIVE.includes(S_) && h.g > 1 && !h.own && !mine('refused', h.g)) go('hands out a refusal after acceptance', i, (h, s) => put(s, { k: 'refused', by: i, to: h.from ?? 0, g: 0, gt: h.g, c: h.c, l: 0, rel: 0, em: 0, s: bit, q: h.o }));
    if (LIVE.includes(S_) && h.g > 1 && !h.own && !ended && !mine('taken', h.g) && s0.p.some((p) => p.k === 'departure' && p.to === i && p.gt === h.g)) go('hands out taken', i, (h, s) => put(s, { k: 'taken', by: i, to: h.from ?? 0, g: 0, gt: h.g, c: h.c, l: 0, rel: 0, em: 0, s: R.storeSign ? bit : 0, q: h.o }));
    if (S_ === 'refused' && !h.d && !mine('refused', h.g)) go('hands out refused', i, (h, s) => put(s, { k: 'refused', by: i, to: h.from ?? 0, g: 0, gt: h.g, c: R.markBack ? h.c : 0, l: 0, rel: 0, em: 0, s: R.storeSign ? bit : 0, q: h.o }));
    // ---- the target is lost for good: two people, emergency key
    if (S_ === 'departed' && S.lost) { const T = s0.h[h.t[0]], gt = h.t[1], may = T.x === 2 || !R.shut, has_ = s0.p.some((p) => p.k === 'taken' && p.by === h.t[0] && p.gt === gt && p.s & (1 << h.t[0]));
      // reading the store and signing are two steps: without the shutting out, `taken` can be stored between them
      if (R.look && may && !has_ && h.seen !== gt) go('two people read the store of the target: no taken', i, (h) => { h.seen = gt; });
      if (may && (!R.look || h.seen === gt) && !s0.p.some((p) => p.em && p.gt === gt))
        go('they sign a refusal with the emergency key', i, (h, s) => { delete h.seen; put(s, { k: 'refused', by: h.t[0], to: i, g: 0, gt, c: 1, l: 0, rel: 0, em: 1, s: R.emBoth ? bit | (1 << h.t[0]) : bit, q: 0 }); }); }
    // ---- the registry is lost once and comes back from a backup of any earlier moment; the cluster lives
    if (S.restore?.[i] && !h.b && !h.r) go('backup of the registry', i, (h) => { h.b = [h.st, h.g, h.c, h.t, h.dep, h.from ?? 0, h.own ?? 0, h.rel, h.back ?? 0, h.hi ?? 0]; });
    if (h.b && !h.r) go('registry restored from it', i, (h, s) => recover(h, s, i, R));
  });
  return out;
}

function recover(h, s, i, R) {
  const bit = 1 << i, [st, g, c, t, dep, from, own, rel, back, hi] = h.b, cluster = { g: h.st === 'arriving' && !h.said ? h.was : h.g, closed: h.run < 2 }; // namespace: generation, and whether it was closed
  delete h.was; delete h.back; delete h.hi; delete h.old; if (back) h.back = back; if (hi) h.hi = hi; Object.assign(h, { b: 0, r: 1, st, g, c, t, dep, from, own, rel, seal: 0 });
  let P = R.read ? s.p.filter((p) => p.s & bit) : [];
  if (!R.readAll) { const ended = (p) => s.p.some((q) => (q.k === 'taken' || q.k === 'refused') && q.gt === p.gt && q.s & bit); P = P.filter((p) => !ended(p)); }
  P = R.copMute ? P.filter((p) => p.k !== 'copied') : P.map((p) => (p.k === 'copied' ? { ...p, k: 'departure' } : p));
  const own_ = (p) => (p.k === 'departure' && p.by === i ? p.g : p.by === i || p.k === 'departure' ? p.gt : 0);
  const top = Math.max(0, ...P.map(own_));
  const set = (o) => { Object.assign(h, { t: 0, c: 0 }, o); if (LIVE.includes(h.st) && !h.d) { h.st = 'deleted'; h.c = 0; h.o = 0; } }; // a finished purge is known from the `offboard` commit: rule of platform recovery
  if (top >= Math.max(g, cluster.g) && top > 0) {
    const open = (d) => (P.some((p) => p.k === 'refused' && p.by === d.to && p.gt === d.gt) ? 0 : 1); // of all departures from one life at most one has no refusal, and that one counts
    const at = P.filter((p) => own_(p) === top), left = at.filter((p) => p.k === 'departure' && p.by === i).sort((a, b) => (R.order && open(a) - open(b)) || a.gt - b.gt).at(-1), inn = at.find((p) => p.k === 'departure' && p.to === i);
    if (left) { const back = P.some((p) => p.k === 'refused' && p.by === left.to && p.gt === left.gt);
      if (!back && !h.d) return Object.assign(h, { st: 'deleted', g: top, t: 0, c: 0, o: 0, dep: R.witness ? 1 : dep }); // its copy here was purged: known from the `offboard` commit
      return set(back ? { st: 'suspended', g: top, c: 1, dep: 0 } : { st: 'departed', g: top, t: [left.to, left.gt], dep: 1, c: Math.max(left.c, c, R.mark1 ? 1 : 0), rel: left.rel, seal: left.l }); }
    if (at.some((p) => p.k === 'taken')) { if (g === top && LIVE.includes(st)) return closer(h, cluster, R); return set({ st: 'suspended', g: top, c: 1, own: 0, dep: 0, from: inn?.by ?? from, rel: inn?.rel ?? rel }); }
    // it had departed before this arrival, and nothing says that it came back: a refused arrival leaves it departed
    const gone = P.filter((p) => p.k === 'departure' && p.by === i && open(p)).sort((a, b) => a.g - b.g).at(-1);
    if (at.some((p) => p.k === 'refused') && gone) { delete h.back; h.hi = top; return Object.assign(h, { st: 'departed', g: gone.g, t: [gone.to, gone.gt], dep: 1, c: Math.max(gone.c, R.mark1 ? 1 : 0), rel: gone.rel, seal: gone.l }); }
    if (gone) h.back = [gone.g, [gone.to, gone.gt], Math.max(gone.c, 1)];
    if (at.some((p) => p.k === 'refused')) return set({ st: 'refused', g: top, from: at.find((p) => p.k === 'refused').to, c: 1 });
    return set({ st: 'arriving', g: top, from: inn?.by ?? at.find((p) => p.k === 'arrival')?.to ?? from, c: Math.max(g === top ? c : 0, R.mark1 ? 1 : 0), dep: 0, own: 0, said: 1 });
  }
  if (cluster.g > g) { delete h.said; set({ st: 'suspended', g: cluster.g, c: 1, own: 1 }); if (!h.d) h.st = 'deleted'; return; }
  closer(h, cluster, R);
}
function closer(h, cluster, R) { if (['suspended', 'departing', 'departed', 'arriving', 'refused'].includes(h.st) && R.mark1) h.c = Math.max(h.c, 1); if (h.st === 'active' && !cluster.closed) h.o = 0; /* limit 1 of platform recovery */ if (h.st === 'active' && cluster.closed) { h.st = 'suspended'; h.c = 1; } if (!h.d && LIVE.includes(h.st)) h.st = 'deleted'; }

export function broken(a, b) {
  const bad = [];
  if (b.h.filter((h) => h.run).length > 1) bad.push('P1 up in two hubs');
  b.h.forEach((h, i) => {
    const w = a.h[i];
    if (h.run === 2 && w.run < 2) {
      if (h.o) bad.push('P2 a tenant ordered closed was opened');
      if (!h.d || !h.d[2]) bad.push('P4 opened without whole data');
      else { if (h.d[0] !== b.life && !b.fresh || b.gone === h.d[0]) bad.push('P3 data of an earlier or purged tenant opened');
        else if (h.d[1] < b.top) bad.push('P5 an accepted write was lost');
        if (h.d[3] !== i) bad.push('P7 opened with fields under the other hub\'s key'); }
      if (h.pw) bad.push('P10 started with a password that opens nothing');
      if (w.need !== undefined && w.need !== h.rel) bad.push('P8 opened with another build');
    }
    if (h.pw && !w.pw && h.run === 2) bad.push('P10 the password changed under a product that is up');
    if (h.f === 'x' && w.f !== 'x') bad.push('P11 files opened that no signed record names');
    if (h.other && !w.other) bad.push('P12 accepted on other files than the departure names');
    if (h.n && h.st === 'departed' && w.st === 'departing' && h.r === w.r /* signed now, not brought back by a restore */ && !b.p.some((p) => p.k === 'copied' && p.by === i && p.gt === h.t[1] && p.n === (h.nr ? 'r' : h.n))) bad.push('P15 departed with files that the target may not open');
    if (h.reh && !w.reh) bad.push('P14 accepted on the files of a rehearsal');
    if (h.blind && !w.blind) bad.push('P9 a person resumed without being shown the order');
  });
  const false_ = (s) => s.p.some((p) => p.k === 'copied' && p.m !== p.n);
  if (false_(b) && !false_(a)) bad.push('P13 `copied` names lists that were not made in its stop');
  const none = (s) => !s.h.some((h) => h.d && h.d[2] && h.d[0] === s.life && h.d[1] >= s.top);
  if (!b.backups && none(b) && !none(a) && b.gone !== b.life && a.life === b.life) bad.push('P6 the last whole copy deleted');
  return bad;
}

export function explore(R, S = {}, { limit = 5e6, live = false, stop = false } = {}) {
  const fix = (s) => { if (S.fresh) s.fresh = 1; if (S.cluster) s.backups = 1; /* the last copy may then be a backup */ if (S.restore || S.lost) s.sep = 1; return s; }; // stores matter only when a registry is lost
  const id = (k) => hash('md5', k, 'latin1'); // 128 bits instead of the whole state: a clash is not a real risk here, and memory is
  const k0 = J(fix(start(S))), ids = new Map([[id(k0), 0]]), from = [[-1, '']], q = [k0], found = new Map(), good = [];
  let ea = new Int32Array(1 << 20), eb = new Int32Array(1 << 20), en = 0, steps = 0, complete = true, late = null, accepted = false;
  const trace = (n) => { const t = []; for (; n > 0; n = from[n][0]) t.unshift(from[n][1]); return t; };
  for (let n = 0; n < q.length; n++) {
    const s = JSON.parse(q[n]); q[n] = 0;
    // good: up with a password that opens, purged or being offboarded, or a lost target that is to be recovered. An order or a new accident is never the way out.
    if (live && (s.gone || s.h.some((h) => (h.run === 2 && !h.pw) || h.c === 2 || h.st === 'offboarding') || (s.h[1].x && s.p.some((p) => p.k === 'taken' && p.by === 1)))) good.push(n);
    for (const [name, t] of next(s, R, S)) {
      steps++; const bad = broken(s, t);
      if (name.includes('accepts the')) accepted = true;
      if (!late && name.endsWith('product starts')) { const i = 'ABC'.indexOf(name[0]); if (t.h.some((h, j) => j !== i && h.o && h.st === 'departed')) late = [...trace(n), name]; }
      for (const b of bad) if (!found.has(b)) found.set(b, [...trace(n), name]);
      if (bad.length) { if (stop) return { states: ids.size, steps, complete: false, found, late, accepted }; continue; }
      const k = J(t), kk = id(k); let m = ids.get(kk);
      if (m === undefined) { if (ids.size >= limit) { complete = false; continue; } m = ids.size; ids.set(kk, m); q.push(k); from.push([n, name]); }
      if (live && !/ordered$|approved$|LOST|only thought lost$|killed$|declared lost|registry restored/.test(name)) { if (en === ea.length) { const a = new Int32Array(en * 2), b = new Int32Array(en * 2); a.set(ea); b.set(eb); ea = a; eb = b; } ea[en] = n; eb[en++] = m; }
    }
  }
  let stuck = null;
  if (live && complete) { const N = q.length, head = new Int32Array(N).fill(-1), nx = new Int32Array(en), ok = new Uint8Array(N), w = [...good];
    for (let e = 0; e < nx.length; e++) { nx[e] = head[eb[e]]; head[eb[e]] = e; }
    for (const x of good) ok[x] = 1; while (w.length) for (let e = head[w.pop()]; e >= 0; e = nx[e]) { const p = ea[e]; if (!ok[p]) { ok[p] = 1; w.push(p); } }
    const no = []; for (let n = 0; n < N; n++) if (!ok[n]) no.push(n); stuck = { count: no.length, first: no.length ? trace(no[0]) : null }; }
  return { states: ids.size, steps, complete, found, late, accepted, stuck };
}
