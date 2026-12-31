// The rules of ./rules.md for one tenant and one change of shape, as a transition system.
// Numbers in comments and in action texts (4d, 9, 14...) are the rules' own numbers.
// A state is a Buffer of small numbers; its latin1 text is the canonical string.

export const RULES = {
  rightsTaken: '4d: take the rights of every login outside the pair',
  sessionsEnded: '4e: end the sessions of every login outside the pair (on a shared server: the barrier)',
  finalSessionsEnded: '9: the final pass ends the sessions of R0 (on a shared server: the barrier)',
  finalShutsOut: '9: the final pass shuts R0 out before it starts',
  everyRunShutsOut: '4: 4d and 4e run at every forward run, whatever the pair says',
  reopenOnReturn: '4c: a return to R0 reopens the backfill at position zero',
  reopenBeforeRights: '4c: ... and before the rights are given',
  shutKept: '4h: a run gives no rights to a release that was shut out',
  exactConversion: '9: a value that does not convert back is kept aside and blocks "complete"',
  copyMade: '4f: something is removed only with a copy',
  copyAfterShutout: '4f: the copy is made after the older release was shut out',
  copyCompared: '4f: the copy is compared before the removal',
  copyOutOfDate: '4c: a return to R2 marks the copy as out of date',
  earlyCopyShuts: '10: the early copy shuts R2 out first',
  twoReleases: '4d: two releases have rights, not three',
  suspendedNotAdvanced: '1: a suspended tenant is not advanced',
  ownerPassword: '17: the password of the owner is changed after the adoption',
  ownerSessions: '17: the Job ends the sessions of the owner before it writes the mark',
  ownerMark: '17, OPEN 10: a backfill asks for the mark "password of the owner changed"',
  tierRerun: '15: the migrator runs again after a change of tier',
  closedByR2: '4d: a release that reads the new shape closes the backfill',
  needsBackfill: '4b: a release that needs the backfill asks that it is complete or closed',
  noSkip: '4b: the last run in the log is of r or of prev(r)',
  started: '4b, OPEN 2: the release before has started',
  listForward: '4b: forward, the list of the database is contained in the build\'s',
  listBack: '4b: back, the migrations of the build are all in the list',
  backInPair: '4b: back, r is in the pair',
  pairNotLog: '4a: direction is judged by the recorded pair, not by the last run that ended well',
  passwordAlways: '2: the provisioning Job always sets the password',
  restoreFile: '14: after a restore the file names the release that the restored log names',
  factsInDatabase: 'State: the state of the backfill is in the tenant\'s database, and is restored with it',
  withdrawnFirstBack: '12, 14: from a withdrawn build first to its previous',
  sliceReadsState: '9: a slice reads the state of the backfill in the transaction of its batch',
  sliceOfLastRelease: '9: a slice works only if the last run in the log is of its release',
  completeChecksRights: '9: "complete" asks that R0 has no rights',
  completeChecksFinal: '9: "complete" asks that the pass is still final',
  oneWayBack: '1: a way back starts from the release that the tenant runs, or from one that failed; not from a way back that has not ended',
  healthyBefore: '1: a release is committed when the step before is healthy',
  narrowValues: 'Table: a value that old cannot hold is accepted from R4 on',
  newTenantAlone: '18, OPEN 11: the pair of a new tenant is its first release alone',
  takeOutNoRights: '3: a login is taken out only when it has no rights',
  bothWritten: 'Table: R2 still writes old',
};
// Changes that this model proposes; off unless asked for.
export const PROPOSALS = {
  returnLastGood: 'the writer puts back the last file whose run ended with 0, not simply the previous file',
  exactInput: 'R1 (and R2) accept only values that both shapes hold exactly',
  finalTakesLock: 'the steps of the final pass take the lock of the migrator',
  markInMigrator: 'the migrator of R1 asks for the owner\'s mark, not only the backfill',
  startedEver: 'a release has started if it has ever started on this tenant; nothing clears the mark',
  returnCountsStart: 'a return to a release that is still running counts as started',
};

const NONE = 7, OWNER = 6;
const PEND = 0, B1 = 1, B2 = 2, B3 = 3, B4 = 4, D1 = 5, D2 = 6, D3 = 7, E = 8, COPY = 9, CMP = 10, MIG = 11, MLIST = 12, H = 13, LOG = 14, OK = 15, REF = 16,
  EC1 = 17, EC2 = 18, EC3 = 19, EC4 = 20, COPY0 = 21, CMP0 = 22;
const bit = (r) => (r === NONE ? 0 : 1 << r);
const M1 = 1, M3 = 2, M4 = 4, MX = 8;
const BK = ['none', 'open', 'final', 'complete', 'closed'];
const A = {}; const TEXT = [];
function act(name, text) { A[name] = TEXT.length; TEXT.push(text); }
const rn = (r, wd) => (r === NONE ? '-' : r === OWNER ? 'L' : r === 5 ? `R${wd}'` : `R${r}`);

act('start', 'process of $ starts (6)');
act('rollstop', 'the deployment stops the process of $');
act('death', 'the process of $ dies');
act('freeze', 'a process of $ is frozen, or forgotten: no deployment stops it (7)');
act('zexit', 'the frozen $ ends');
act('zconnect', 'the frozen $ connects again (7)');
act('zopen', 'the frozen $ wakes, opens a transaction and writes the row (8)');
act('zcommit', 'the frozen $ commits its transaction (8)');
act('write', 'a user saves a new value through $ (8)');
act('writeix', 'a user saves through $ a value that the other shape cannot hold exactly (8)');
act('delete', 'a user deletes the row through $ (8)');
act('commit', 'commit $ for the tenant (1, 2)');
act('commitx', 'commit $, patch build with a migration of its own (1, 2, 16)');
act('back', 'commit the way back to $ (1, 2)');
act('backx', 'commit the way back to $, its patch build (1, 2)');
act('hand', 'somebody commits $ by hand, against the order');
act('returnfile', 'the writer puts the previous file back: $ (5)');
act('rerun', 'a person raises the attempt: the migrator of $ runs again');
act('check', 'migrator of $: direction and checks (4a, 4b)');
act('b1', 'migrator of $, going back: reopens the backfill if it writes only old (4c)');
act('b2', 'migrator of $, going back: marks the copy as out of date if it writes old (4c)');
act('b3', 'migrator of $, going back: leaves shut, gets its rights (4c)');
act('blog', 'migrator of $, going back: log, exit 0 (4c)');
act('d', 'migrator of $: pair, rights and backfill in one transaction (4d)');
act('dbar', 'migrator of $: pair, rights, backfill and barrier in one transaction (4d, 4e)');
act('dbarno', 'migrator of $: the barrier meets an open transaction, all undone, exit 11 (4e)');
act('dpair', 'migrator of $: records the pair (4d)');
act('drights', 'migrator of $: takes the rights of every login outside the pair (4d)');
act('dbf', 'migrator of $: closes the backfill if it reads new (4d)');
act('e', 'migrator of $: ends the sessions of every login outside the pair (4e)');
act('ebar', 'migrator of $: the barrier is obtained (4e)');
act('ebarno', 'migrator of $: the barrier meets an open transaction, exit 11 (4e)');
act('copy', 'migrator of $: makes the copy (4f)');
act('badcopy', 'migrator of $: makes a copy that lacks a value (4f)');
act('cmp', 'migrator of $: compares the copy (4f)');
act('mig', 'migrator of $: the next migration (4g)');
act('mlist', 'migrator of $: writes the migration in the list (4g)');
act('h', 'migrator of $: gives the rights to the pair (4h)');
act('log', 'migrator of $: log, exit 0 (4h)');
act('crash', 'the migrator of $ crashes');
act('early1', 'early copy: shuts out $ (10)');
act('early2', 'early copy: ends the sessions of $ (10)');
act('early3', 'early copy: copy (10)');
act('early4', 'early copy: compare (10)');
act('takeout', 'a later request takes the login of $ out (3)');
act('slice', 'backfill: one slice (9)');
act('slicer', 'backfill: a slice reads the row and the state (9)');
act('slicew', 'backfill: the slice writes what it computed (9)');
act('f1', 'backfill: R0 is shut out and loses its rights (9)');
act('f2', 'backfill: the sessions of R0 are ended (9)');
act('fbar', 'backfill: R0 loses its rights, the barrier is obtained (9)');
act('f3', 'backfill: the final pass begins (9)');
act('fend', 'backfill: the pass ends: complete, or not (9)');
act('fread', 'backfill: the pass sees no difference (9)');
act('bcrash', 'backfill crashes (9)');
act('settle', 'a person settles the value that did not convert (9)');
act('suspend', 'the tenant is suspended (11)');
act('wave', 'the wave commits $ for the suspended tenant');
act('resume', 'the tenant is resumed on $ (12)');
act('withdraw', '$ is withdrawn (13)');
act('snap', 'a backup point is taken');
act('restore', 'the database is restored to the backup point (14)');
act('jump', 'time passes with any number of actions; then the database is restored to this moment (14)');
act('prepare', 'after the restore: provisioning Job, and the file of $ (14, 2)');
act('tier', 'change of tier: writes frozen, copied without rights, new server (15, 2)');
act('owner', 'the password of the owner is changed (17)');
act('ownermark', 'provisioning Job: the other sessions of the owner end, then the mark is written (17)');
act('busy', 'migrator of $: the login of its own release is not there: is busy, runs again (3)');
act('login', 'provisioning Job: the login of $ is made (2)');

export const ACTIONS = TEXT;

export function createModel(opts = {}) {
  const o = {
    engine: 'tx', // tx | mongo | shared | mongo-shared
    off: [], on: [], rows: 1, zombies: 0, start: 'R0', newAt: 1,
    inexact: false, inexactWrites: false, deletes: false, patches: false, tier: false, hand: false, broken: [], early: false, badCopy: false,
    contained: false, takeout: true, loginLate: false, startedSince: 'change', barrier: 'all', mongoOrder: ['pair', 'rights', 'bf'],
    // loginLate: a commit does not wait for the login of its release
    restoreJump: false, // restore without a snapshot in the state: see jump()
    withdrawals: 0, restores: 0, suspensions: 0, returns: Infinity, crashes: Infinity, writes: Infinity, commits: Infinity,
    ...opts,
  };
  for (const r of o.off) if (!(r in RULES)) throw new Error(`no rule ${r}`);
  for (const r of o.on) if (!(r in PROPOSALS)) throw new Error(`no proposal ${r}`);
  const R = Object.fromEntries(Object.keys(RULES).map((k) => [k, !o.off.includes(k)]));
  const P = Object.fromEntries(Object.keys(PROPOSALS).map((k) => [k, o.on.includes(k)]));
  const shared = o.engine === 'shared' || o.engine === 'mongo-shared', mongo = o.engine.startsWith('mongo');
  const NR = o.rows;

  // layout
  let L = 0; const f = () => L++;
  const fr = f(), fp = f(), pf = f(), pfp = f(), js = f(), actv = f(), wl = f(), up = f(), ex = f(), pw = f();
  const z = L; L += 7;
  const bp = f(), bq = f(), wd = f(), high = f(), own = f(), rst = f();
  const cW = f(), cC = f(), cB = f(), cR = f(), cS = f(), cN = f(), wp = f();
  const DB = L;
  const pN = f(), pP = f(), np = f(), ri = f(), sh = f(), ls = f(), la = f(), lp = f(), st = f(), bk = f(), bpos = f(), bd = f(),
    cp = f(), nw = f(), mk = f(), gap = f(), co = f(), cn = f(), lgN = f();
  const row = L; const T = 0, OLD = 1, NEW = 2, CPY = 3, UNS = 4, RW = 5; L += RW * NR;
  const DBL = L - DB;
  const hasSnap = f(); const SN = L; if (o.restores > 0) L += DBL;
  const LEN = L;

  let s, n; const scratch = Buffer.alloc(LEN); let emitFn;
  const role = (r) => (r === 5 ? s[wd] : r === OWNER ? 0 : r);
  const prev = (r) => (r === NONE || r === 0 || r === OWNER ? NONE : r === 5 ? s[wd] - 1 : r - 1 === s[wd] && s[wd] > 0 ? 5 : r - 1);
  const next = (r) => { if (r === s[wd] && s[wd] > 0) return NONE; const k = role(r) + 1; return k > 4 ? NONE : k === s[wd] ? 5 : k; };
  const ord = (r) => role(r) * 2 + (r === 5 ? 1 : 0);
  const listOf = (r, p) => { const k = role(r); return (k >= 1 ? M1 : 0) | (k >= 3 ? M3 : 0) | (k >= 4 ? M4 : 0) | (p ? MX : 0); };
  const go = () => { n = scratch; s.copy(n, 0, 0, LEN); return n; };
  const out = (code, arg, legit = 1, viol = 0) => emitFn(n, code, arg, legit, viol || invariant(n));
  const spend = (c, max) => { if (max === Infinity) return true; if (s[c] >= max) return false; n[c]++; return true; };
  const mid = (j) => j !== PEND && j !== OK && j !== REF;

  // Values. code = label*4 + 2 if the other shape cannot hold it exactly + 1 if it is the converted form. 0 = absent.
  const conv = (v) => (v & 2 ? v | 1 : v);
  function canonRow(b, base) {
    const map = [0, 0, 0, 0, 0, 0, 0, 0, 0]; let k = 0;
    for (const c of [T, OLD, NEW, CPY]) { const v = b[base + c]; if (!v) continue; const l = v >> 2; if (!map[l]) map[l] = ++k; b[base + c] = map[l] * 4 + (v & 3); }
  }
  const canon = () => { for (let i = 0; i < NR; i++) canonRow(n, row + i * RW); };
  function put(i, r, v) { // what each release writes (table)
    const b = row + i * RW, k = role(r); n[b + T] = v;
    if (k === 0) n[b + OLD] = v;
    else if (k === 1) { n[b + OLD] = v; n[b + NEW] = conv(v); }
    else if (k === 2) { n[b + NEW] = v; if (R.bothWritten) n[b + OLD] = conv(v); }
    else n[b + NEW] = v;
    canon();
  }
  const FRESH = 8 * 4;
  const fits = (b, r) => { const k = role(r); return (k > 2 || b[co]) && (k < 1 || b[cn]); };

  // Who can still write: rights, or a transaction that can commit.
  const writers = (b) => { let m = b[ri]; for (let i = 0; i < 6; i++) if (b[z + i] === 3 || b[z + i] === 4) m |= 1 << i; return m; };
  const ownerLives = (b) => b[z + OWNER] > 0;
  const outside = (b) => writers(b) & ~(bit(b[pN]) | bit(b[pP]));
  function invariant(b) {
    // P1: what the serving release reads is the last committed value.
    for (let r = 0; r < 6; r++) if ((b[up] >> r) & 1 && (b[ri] >> r) & 1 && b[actv] && fits(b, r)) {
      const c = (r === 5 ? b[wd] : r) >= 2 ? NEW : OLD;
      for (let i = 0; i < NR; i++) if (b[row + i * RW + c] !== b[row + i * RW + T]) return 1;
    }
    if (!b[gap] && outside(b)) return 2;
    return 0;
  }

  function txnOn(i) { for (let r = 0; r < 7; r++) if (s[z + r] === 3 + i) return true; return false; }
  function anyTxn(mask = 127) { for (let r = 0; r < 7; r++) if (s[z + r] >= 3 && (mask >> r) & 1) return true; return false; }
  const endSessions = (mask) => { for (let r = 0; r < 7; r++) if ((mask >> r) & 1 && n[z + r] > 1) n[z + r] = 1; };
  const pairMask = (b) => bit(b[pN]) | bit(b[pP]);

  function setFile(r, p, keepPrev) {
    if (!keepPrev && !(P.returnLastGood && s[js] !== OK)) { n[pf] = s[fr]; n[pfp] = s[fp]; }
    n[fr] = r; n[fp] = p; n[js] = PEND;
    // Rule 1: the logins of the pair in the database and of the new pair; a login without rights leaves with this commit (3).
    const want = bit(r) | bit(prev(r)) | pairMask(s);
    n[ex] = want | (s[ex] & s[ri]); if (o.loginLate && !(s[ex] & bit(r))) n[ex] &= ~bit(r);
    n[pw] = n[pw] | want;
    if (o.withdrawals && role(r) > n[high]) n[high] = role(r);
  }

  function takeRights(r) { // outside the pair that this run records, also when it is recorded in a later step
    if (!R.rightsTaken) return;
    const p2 = s[pN] === r ? s[pP] : s[nw] && R.newTenantAlone ? NONE : prev(r);
    n[ri] &= bit(r) | bit(p2) | (R.twoReleases ? 0 : bit(prev(p2)));
  }

  function migrator() {
    const r = s[fr], p = s[fp], j = s[js];
    if (mid(j)) { go(); if (spend(cC, o.crashes)) { n[js] = j >= EC1 && j <= EC4 ? OK : PEND; out(A.crash, r, 0); } }
    if (!s[actv]) return;
    const step = (code, to, viol = 0) => { n[js] = to; out(code, r, 1, viol); };
    switch (j) {
      case PEND: {
        go(); const mine = listOf(r, p); let ok = true, back = false;
        if (s[pN] !== NONE) {
          back = R.pairNotLog ? ord(r) * 2 + p < ord(s[pN]) * 2 + s[np] : ord(r) < s[lgN];
          if (back) ok = (!R.backInPair || (pairMask(s) & bit(r)) !== 0) && (!R.listBack || (mine & ~s[ls]) === 0);
          else if (!s[nw]) {
            ok = !R.listForward || (s[ls] & ~mine) === 0;
            if (R.noSkip && s[la] !== r && s[la] !== prev(r)) ok = false;
            if (R.started && s[la] !== r && !(P.startedEver ? s[st] & bit(s[la]) : s[st])) ok = false;
            if (R.needsBackfill && role(r) >= 2 && s[bk] < 3) ok = false;
            if (P.markInMigrator && role(r) >= 1 && !s[mk]) ok = false;
          }
        }
        if (!ok) return step(A.check, REF);
        if (back) return step(A.check, B1);
        const skip = !R.everyRunShutsOut && s[pN] === r && !s[nw];
        return step(A.check, !R.copyAfterShutout && role(r) >= 4 && s[co] && !s[nw] ? COPY0 : skip ? afterE(r) : D1);
      }
      case B1:
        go(); if (R.reopenBeforeRights) reopen(r); else { n[sh] &= ~bit(r); n[ri] |= bit(r) & n[ex]; }
        return step(A.b1, B2);
      case B2: go(); if (R.copyOutOfDate && role(r) <= 2 && n[cp] === 1) dropCopy(); return step(A.b2, B3);
      case B3: go(); if (!R.reopenBeforeRights) reopen(r); else { n[sh] &= ~bit(r); n[ri] |= bit(r) & n[ex]; } return step(A.b3, B4);
      case B4: go(); logRun(r, p); return step(A.blog, OK);
      case COPY0: go(); makeCopy(); return step(A.copy, CMP0);
      case CMP0: go(); return step(A.cmp, copyOk() ? D1 : REF);
      case D1:
        if (shared && !mongo) {
          if (R.sessionsEnded && covered(r, p) && anyTxn()) { go(); return step(A.dbarno, REF); }
          go(); d1(r, p); takeRights(r); closeBf(r); n[gap] = 0; return step(A.dbar, afterE(r));
        }
        if (!mongo) { go(); d1(r, p); takeRights(r); closeBf(r); n[gap] = 1; return step(A.d, E); }
        return dStep(0, r, p, step);
      case D2: return dStep(1, r, p, step);
      case D3: return dStep(2, r, p, step);
      case E:
        if (shared) {
          if (R.sessionsEnded && covered(r, p) && anyTxn()) { go(); return step(A.ebarno, REF); }
          go(); n[gap] = 0; return step(A.ebar, afterE(r));
        }
        go(); if (R.sessionsEnded) endSessions(63 & ~pairMask(s)); n[gap] = 0; return step(A.e, afterE(r));
      case COPY:
        if (o.badCopy && s[cp] !== 1) { go(); n[cp] = 1; n[js] = CMP; out(A.badcopy, r, 0); }
        go(); if (s[cp] !== 1) makeCopy(); return step(A.copy, CMP);
      case CMP: { go(); const good = !R.copyCompared || copyOk(); if (!good) dropCopy(); return step(A.cmp, good ? MIG : REF); } // a copy that fails is not recorded
      case MIG: {
        const todo = listOf(r, p) & ~s[ls]; if (!todo) return hStep(r, step);
        if (anyTxn()) return; // waits for the open transaction; a crash is the limit
        go(); const m = todo & -todo; let viol = 0;
        if (outside(s) || ownerLives(s)) viol = 2;
        if (m === M1 && !s[cn]) { n[cn] = 1; for (let i = 0; i < NR; i++) n[row + i * RW + NEW] = 0; if (n[bk] === 0) { n[bk] = 1; n[bpos] = 0; n[bd] = 0; } }
        if (m === M4 && s[co]) {
          if (!s[nw]) for (let i = 0; i < NR; i++) { const b = row + i * RW; if (s[b + OLD] && (s[cp] !== 1 || s[b + CPY] !== s[b + OLD])) viol = 4; }
          n[co] = 0; for (let i = 0; i < NR; i++) n[row + i * RW + OLD] = 0; canon();
        }
        if (mongo) return step(A.mig, MLIST, viol);
        n[ls] |= m; return step(A.mig, MIG, viol);
      }
      case MLIST: { go(); const todo = listOf(r, p) & ~s[ls]; n[ls] |= todo & -todo; return step(A.mlist, MIG); }
      case LOG: go(); logRun(r, p);
        if (s[nw]) { n[nw] = 0; n[bk] = role(r) >= 2 ? 4 : role(r) === 1 ? 3 : 0; n[bpos] = 0; n[bd] = 0; }
        return step(A.log, OK);
      case EC1: go(); n[sh] |= bit(s[pP]); if (R.earlyCopyShuts) n[ri] &= ~bit(s[pP]);
        if (shared) { if (anyTxn()) return; return emitEarly(A.early1, EC3); } return emitEarly(A.early1, EC2);
      case EC2: go(); if (R.earlyCopyShuts) endSessions(bit(s[pP])); return emitEarly(A.early2, EC3);
      case EC3: go(); makeCopy(); return emitEarly(A.early3, EC4);
      case EC4: go(); if (!copyOk()) dropCopy(); return emitEarly(A.early4, OK);
    }
  }
  const emitEarly = (code, to) => { n[js] = to; out(code, s[pP], 1); };
  function hStep(r, step) {
    go(); if (!(s[ex] & bit(r))) return step(A.busy, PEND); // without its login the application would be left without rights
    let give = pairMask(s) & s[ex]; if (R.shutKept) give &= ~s[sh];
    if (!R.newTenantAlone && s[nw]) give |= bit(prev(r)) & s[ex];
    n[ri] |= give; return step(A.h, LOG);
  }
  const afterE = (r) => (role(r) >= 4 && s[co] && !s[nw] && R.copyMade && R.copyAfterShutout ? COPY : MIG);
  function d1(r, p) {
    if (n[pN] !== r) { n[pN] = r; n[pP] = s[nw] && R.newTenantAlone ? NONE : prev(r); }
    n[np] = p;
  }
  // OPEN 4: every table of the tenant, or only those that a migration or the closing of a backfill touches.
  const covered = (r, p) => o.barrier === 'all' || (listOf(r, p) & ~s[ls]) !== 0 || (role(r) >= 2 && s[bk] !== 4);
  function closeBf(r) { if (role(r) >= 2 && R.closedByR2 && !s[nw]) { n[bk] = 4; n[bpos] = 0; n[bd] = 0; } }
  function dStep(i, r, p, step) {
    go(); const what = o.mongoOrder[i]; n[gap] = 1;
    if (what === 'pair') d1(r, p); else if (what === 'rights') takeRights(r); else closeBf(r);
    return step({ pair: A.dpair, rights: A.drights, bf: A.dbf }[what], [D2, D3, E][i]);
  }
  function reopen(r) { if (R.reopenOnReturn && role(r) === 0 && n[bk] !== 4 && n[bk] !== 0) { n[bk] = 1; n[bpos] = 0; n[bd] = 0; } }
  function logRun(r, p) {
    if (!P.startedEver && (s[la] !== r || o.startedSince === 'run')) n[st] = P.returnCountsStart && (s[up] & bit(r)) && s[wl] !== NONE ? 1 : 0;
    n[la] = r; n[lp] = p; n[wl] = r; n[wp] = p; n[pf] = r; n[pfp] = p;
    if (!R.pairNotLog && ord(r) > n[lgN]) n[lgN] = ord(r);
  }
  function makeCopy() { n[cp] = 1; for (let i = 0; i < NR; i++) n[row + i * RW + CPY] = n[row + i * RW + OLD]; canon(); }
  function dropCopy() { n[cp] = 0; for (let i = 0; i < NR; i++) n[row + i * RW + CPY] = 0; canon(); }
  function copyOk() { if (s[cp] !== 1) return false; for (let i = 0; i < NR; i++) { const b = row + i * RW; if (s[b + OLD] && s[b + CPY] !== s[b + OLD]) return false; } return true; }

  function backfill() {
    const ours = R.sliceOfLastRelease ? role(s[la]) === 1 && s[la] !== OWNER : true;
    const locked = P.finalTakesLock && mid(s[js]);
    if (s[bp] > 0) {
      go(); n[bp] = 0; n[bq] = 0; out(A.bcrash, 0, 0);
      if (s[bp] === 1) { go(); if (R.finalSessionsEnded) endSessions(1); n[bp] = 2; out(A.f2, 0); }
      if (s[bp] === 2 && s[bk] === 1 && ours && !locked) { go(); n[bk] = 2; n[bpos] = 0; n[bd] = 0; n[bp] = 0; out(A.f3, 0); }
      if (s[bp] === 3) { go(); n[row + s[bpos] * RW + NEW] = s[bq]; n[bp] = 0; n[bq] = 0; if (s[bpos] < NR) n[bpos]++; canon(); out(A.slicew, 0); }
      if (s[bp] === 4) { go(); n[bp] = 0; if (!(s[ri] & 1)) { n[bk] = 3; n[bpos] = 0; n[bd] = 0; } out(A.fend, 0); }
      return;
    }
    const chart = (s[wl] !== NONE && role(s[wl]) === 1) || (s[up] & (2 | (s[wd] === 1 ? 32 : 0))) !== 0; // the CronJob of R1 goes with its workload
    if (!s[actv] || !chart || !ours || (s[bk] !== 1 && s[bk] !== 2)) return;
    if (R.ownerMark && !s[mk]) return;
    if (s[bpos] < NR) {
      const i = s[bpos], b = row + i * RW;
      if (txnOn(i) && (s[b + OLD] || s[b + NEW])) return; // waits for the lock of the row; an inserted row is not seen
      const v = s[b + OLD], want = conv(v);
      if (!R.sliceReadsState) { go(); n[bp] = 3; n[bq] = want; out(A.slicer, 0); return; }
      go(); if (s[b + NEW] !== want) { n[b + NEW] = want; n[bd] = 1; }
      if (R.exactConversion && (v & 2) && !(v & 1)) n[b + UNS] = 1;
      n[bpos]++; canon(); out(A.slice, 0); return;
    }
    if (s[bk] === 1) {
      if (locked) return;
      if (!R.finalShutsOut) { go(); n[bk] = 2; n[bpos] = 0; n[bd] = 0; out(A.f3, 0); return; }
      if (shared) { if (R.finalSessionsEnded && anyTxn()) return; go(); n[sh] |= 1; n[ri] &= ~1; n[bp] = 2; out(A.fbar, 0); return; }
      go(); n[sh] |= 1; n[ri] &= ~1; n[bp] = 1; out(A.f1, 0); return;
    }
    go(); let uns = 0; for (let i = 0; i < NR; i++) uns |= s[row + i * RW + UNS];
    let viol = 0;
    if (!R.completeChecksFinal && !s[bd] && !uns) { n[bp] = 4; out(A.fread, 0); return; }
    if (!s[bd] && !uns && (!R.completeChecksRights || !(s[ri] & 1))) { n[bk] = 3; n[bpos] = 0; n[bd] = 0; if (outside(s) || ownerLives(s)) viol = 2; }
    else { n[bk] = 1; n[bpos] = 0; n[bd] = 0; }
    out(A.fend, 0, 1, viol);
  }

  function processes() {
    const w = s[wl];
    if (s[actv] && w !== NONE && !o.broken.includes(role(w)) && !(s[up] & bit(w)) && s[ex] & bit(w) && s[pw] & bit(w)) { go(); n[up] |= bit(w); if (s[la] === w) n[st] = P.startedEver ? s[st] | bit(w) : 1; out(A.start, w); }
    let zs = 0; for (let r = 0; r < 7; r++) if (s[z + r]) zs++;
    for (let r = 0; r < 6; r++) {
      if (!(s[up] & bit(r))) continue;
      go(); n[up] &= ~bit(r); if (r === w) out(A.death, r, 0); else out(A.rollstop, r, 1);
      if (zs < o.zombies && !s[z + r]) { go(); n[z + r] = 2; out(A.freeze, r, 0); }
      if (s[ri] & bit(r) && fits(s, r)) for (let i = 0; i < NR; i++) if (!txnOn(i)) writes(r, i);
    }
    for (let r = 0; r < 7; r++) {
      const q = s[z + r]; if (!q) continue;
      go(); n[z + r] = 0; out(A.zexit, r, 0);
      const canWrite = r === OWNER ? true : (s[ri] & bit(r)) !== 0;
      if (q === 1 && s[actv] && (r === OWNER ? !s[own] || !R.ownerPassword : (s[ex] & bit(r)) !== 0)) { go(); n[z + r] = 2; out(A.zconnect, r, 0); }
      if (q === 2 && canWrite && fits(s, r)) for (let i = 0; i < NR; i++) if (!txnOn(i)) { go(); n[z + r] = 3 + i; out(A.zopen, r, 0); }
      if (q >= 3) { go(); if (spend(cW, o.writes)) { n[z + r] = 2; put(q - 3, r, FRESH); out(A.zcommit, r, 1); } }
    }
  }
  function writes(r, i) {
    const k = role(r);
    go(); if (!spend(cW, o.writes)) return;
    put(i, r, FRESH); out(A.write, r, 0);
    if (o.inexactWrites && k <= 1 && !(P.exactInput && k === 1)) { go(); spend(cW, o.writes); put(i, r, FRESH + 2); out(A.writeix, r, 0); }
    if (!R.narrowValues && k >= 2) { go(); spend(cW, o.writes); put(i, r, FRESH + 2); out(A.writeix, r, 0); }
    if (o.deletes && s[row + i * RW + T]) { go(); spend(cW, o.writes); put(i, r, 0); out(A.delete, r, 0); }
  }

  function people() {
    const r = s[fr], j = s[js];
    const healthy = s[actv] && j === OK && s[wl] === r && (s[up] & bit(r)) && (s[ri] & bit(r)) && fits(s, r) && (!s[wp] || s[ls] & MX);
    const quiet = !mid(j);
    if (s[actv]) {
      const t = next(r);
      if (t !== NONE && (healthy || (!R.healthyBefore && quiet))) {
        for (let p = o.patches && !(s[fp]) ? 0 : s[fp]; p <= (o.patches ? 1 : 0); p++) { go(); if (spend(cN, o.commits)) { setFile(t, p); out(p ? A.commitx : A.commit, t); } }
        if (o.patches && s[fp]) { go(); if (spend(cN, o.commits)) { setFile(t, 0); out(A.commit, t); } }
      }
      if (o.patches && !s[fp] && healthy && r !== s[wd]) { go(); setFile(r, 1); out(A.commitx, r); }
      if (o.hand && j === OK) for (let t2 = 0; t2 < 6; t2++) {
        if (t2 === r || (t2 === t && healthy) || t2 === prev(r) || (t2 === 5 && !s[wd]) || (t2 === s[wd] && t2 > 0)) continue;
        go(); setFile(t2, 0); out(A.hand, t2, 0);
      }
      const b = prev(r);
      if (b !== NONE && quiet && (!R.oneWayBack || j === OK || ord(r) > ord(s[pf]))) for (let p = 0; p <= (o.patches ? 1 : 0); p++) { go(); if (spend(cB, o.returns)) { setFile(b, p); out(p ? A.backx : A.back, b); } }
      if (j === REF) { go(); setFile(s[pf], s[pfp], true); out(A.returnfile, s[pf]); }
      if (j === OK) { go(); n[js] = PEND; out(A.rerun, r, 0); }
      if (o.early && healthy && role(r) === 3 && s[pN] === r && s[pP] !== NONE && s[co] && s[cp] !== 1) { go(); n[js] = EC1; emitEarlyNoStep(); }
      if (o.tier && healthy) { go(); n[ri] = 0; endSessions(127); n[up] = 0; n[bp] = 0; n[bq] = 0; if (R.tierRerun) { n[js] = PEND; n[wl] = NONE; n[wp] = 0; } out(A.tier, 0, 0); }
      if (o.takeout && healthy) for (let l = 0; l < 6; l++) {
        const free = (R.takeOutNoRights ? !(s[ri] & bit(l)) : true) && !(pairMask(s) & bit(l) && R.takeOutNoRights);
        if (s[ex] & bit(l) && free && l !== r && (l !== prev(r) || !R.takeOutNoRights)) { go(); n[ex] &= ~bit(l); n[ri] &= ~bit(l); out(A.takeout, l, 0); }
      }
      if (s[z + OWNER] || !s[own]) if (healthy && !s[own]) { go(); n[own] = 1; if (R.ownerPassword && n[z + OWNER] === 1) n[z + OWNER] = 0; out(A.owner, 0); } // without a session it cannot come back
      if (s[own] && !s[mk]) { go(); n[mk] = 1; if (R.ownerSessions) { if (R.ownerPassword) n[z + OWNER] = 0; else endSessions(bit(OWNER)); } out(A.ownermark, 0); }
      if (!(s[ex] & bit(r))) { go(); n[ex] |= bit(r); n[pw] |= bit(r); out(A.login, r); }
      if (o.suspensions && quiet) { go(); if (spend(cS, o.suspensions)) { down(); out(A.suspend, 0, 0); } }
    } else {
      if (s[rst]) {
        go(); let t = s[la] === NONE ? s[fr] : s[la], p = s[lp];
        if (R.withdrawnFirstBack && s[wd] && t === s[wd]) { t = prev(t); p = 0; }
        if (R.restoreFile) { n[fr] = t; n[fp] = p; n[pf] = t; n[pfp] = p; } else t = s[fr];
        const want = bit(n[fr]) | bit(prev(n[fr])) | pairMask(s);
        n[pw] = R.passwordAlways ? n[pw] | want : n[pw] | (o.contained ? 0 : want & ~s[ex]); n[ex] |= want; n[mk] = n[own]; n[rst] = 0;
        if (s[own] && R.ownerPassword && R.ownerSessions) n[z + OWNER] = 0; // the same Job, in the same order
        out(A.prepare, t);
      } else {
        go(); let t = r; n[actv] = 1; n[js] = PEND;
        if (R.withdrawnFirstBack && s[wd] && r === s[wd]) { t = prev(r); n[pf] = t; n[pfp] = 0; n[fr] = t; n[fp] = 0; const want = bit(t) | bit(prev(t)) | pairMask(s); n[ex] |= want; n[pw] |= want; }
        out(A.resume, t);
        if (!R.suspendedNotAdvanced) { const t2 = next(r); if (t2 !== NONE) { go(); setFile(t2, 0); out(A.wave, t2, 0); } }
      }
    }
    if (o.withdrawals && !s[wd] && s[high] >= 1 && s[rst] === 0) { go(); n[wd] = s[high]; out(A.withdraw, s[high], 0); }
    for (let i = 0; i < NR; i++) {
      const b = row + i * RW; if (!s[b + UNS] || txnOn(i)) continue;
      go(); n[b + UNS] = 0; if ((s[b + OLD] & 3) === 2) { n[b + T] = n[b + OLD] = n[b + NEW] = FRESH; canon(); } out(A.settle, 0);
    }
    if (o.restoreJump) jump();
    if (o.restores && s[cR] < o.restores && !s[rst]) {
      if (!s[hasSnap] && !s[nw]) { go(); s.copy(n, SN, DB, DB + DBL); n[hasSnap] = 1; out(A.snap, 0, 0); }
      if (s[hasSnap] && quiet) {
        go(); down(); n[cR]++; n[rst] = 1; const keep = [s[bk], s[bpos], s[bd]];
        s.copy(n, DB, SN, SN + DBL); n.fill(0, SN, SN + DBL); n[hasSnap] = 0;
        if (!R.factsInDatabase) { n[bk] = keep[0]; n[bpos] = keep[1]; n[bd] = keep[2]; }
        endSessions(127); if (o.contained) n[pw] = 0;
        out(A.restore, 0, 0);
      }
    }
  }
  // A restore seen from its backup point: the database is as it is now, and the server and the outside
  // are as any later history may have left them. This allows more than what can happen, never less
  // (for one frozen process and one withdrawal), and needs no second database in the state.
  function jump() {
    if (s[rst] || s[nw]) return;
    const hs = o.withdrawals ? [s[high], 1, 2, 3, 4].filter((h, i) => i === 0 || h > s[high]) : [0];
    const zs = o.zombies ? [NONE, 0, 1, 2, 3, 4, ...(s[wd] || o.withdrawals ? [5] : [])] : [NONE];
    for (const h of hs) for (const w of o.withdrawals && !s[wd] && h >= 1 ? [0, h] : [s[wd]]) for (const zz of zs) {
      if (zz === 5 && !w) continue;
      for (const later of R.factsInDatabase ? [-1] : [3, 4]) for (const lateOwn of s[own] ? [1] : [0, 1]) {
        for (const lf of R.restoreFile ? [s[fr]] : [1, 2, 3, 4]) {
        go(); down(); n[rst] = 1; n[fr] = n[pf] = lf; n[high] = h; n[wd] = w; n[own] = lateOwn;
        for (let r = 0; r < 6; r++) n[z + r] = 0;
        if (zz !== NONE) n[z + zz] = 1;
        n[z + OWNER] = s[z + OWNER] && (!lateOwn || !R.ownerPassword) ? 1 : 0;
        if (later > 0) { n[bk] = later; n[bpos] = 0; n[bd] = 0; }
        n[ex] = 0; n[pw] = o.contained ? 0 : 127; // logins may have been taken out meanwhile; the Job makes them again
        out(A.jump, 0, 0);
        }
      }
    }
  }
  function emitEarlyNoStep() { out(A.early1, s[pP], 0); }
  function down() { n[actv] = 0; n[up] = 0; n[wl] = NONE; n[wp] = 0; n[js] = PEND; n[bp] = 0; n[bq] = 0; }

  function expand(buf, emit) { s = buf; emitFn = emit; migrator(); backfill(); processes(); people(); }

  function inits() {
    const list = [];
    const kinds = o.start === 'new' ? ['none'] : ['exact', ...(o.inexact ? ['inexact'] : []), 'absent'];
    for (const kind of kinds) {
      const b = Buffer.alloc(LEN); n = b;
      b[actv] = 1; b[own] = 1; b[mk] = 1; b[co] = 1;
      if (o.start === 'new') {
        s = b; b[fr] = b[pf] = o.newAt; b[wl] = NONE; b[ex] = bit(o.newAt) | bit(prev(o.newAt)); b[pw] = b[ex];
        b[pN] = b[pP] = b[la] = NONE; b[nw] = 1; b[js] = PEND; if (o.withdrawals) b[high] = o.newAt;
      } else {
        b[js] = OK; b[wl] = 0; b[up] = 1; b[ex] = 1; b[pw] = 1; b[pN] = 0; b[pP] = NONE; b[ri] = 1; b[la] = 0; b[st] = 1;
        if (o.start === 'adoption') { b[own] = 0; b[mk] = 0; b[z + OWNER] = 2; }
        for (let i = 0; i < NR; i++) if (kind !== 'absent' || i > 0) b[row + i * RW + T] = b[row + i * RW + OLD] = kind === 'inexact' && i === 0 ? 6 : 4;
      }
      list.push(b);
    }
    return list;
  }

  const serves = (b) => { const w = b[wl]; s = b; return b[actv] === 1 && w !== NONE && (b[up] & bit(w)) !== 0 && (b[ri] & bit(w)) !== 0 && !!fits(b, w) && (!b[wp] || (b[ls] & MX) !== 0); };
  const done = (b) => serves(b) && o.broken.length > 0 || serves(b) && (b[wl] === 5 ? b[wd] : b[wl]) === 4 && b[js] === OK;
  const text = (code, arg, w) => TEXT[code].replace('$', rn(arg, w));
  const JOB = { [PEND]: 'to run', [OK]: 'exit 0', [REF]: 'refused' };
  function decode(b) {
    const w = b[wd], names = (m) => [0, 1, 2, 3, 4, 5].filter((r) => (m >> r) & 1).map((r) => rn(r, w));
    const val = (v) => (v === 0 ? '-' : `v${v >> 2}${v & 1 ? '(converted)' : v & 2 ? '(not exact)' : ''}`);
    const d = {
      file: rn(b[fr], w) + (b[fp] ? '+patch' : ''), job: JOB[b[js]] ?? 'running', tenant: b[actv] ? 'active' : 'suspended', deployed: rn(b[wl], w),
      processes: names(b[up]), logins: names(b[ex]), pair: [rn(b[pN], w), rn(b[pP], w)], rights: names(b[ri]), shut: names(b[sh]),
      log: rn(b[la], w), started: !!b[st], bf: b[bk] === 1 || b[bk] === 2 ? `${BK[b[bk]]}(${b[bpos]})` : BK[b[bk]],
      copy: b[cp] ? 'made' : 'none', old: b[co] ? 'present' : 'removed',
      zombies: [0, 1, 2, 3, 4, 5, 6].filter((r) => b[z + r]).map((r) => `${rn(r, w)}:${['', 'no session', 'session', 'transaction', 'transaction'][b[z + r]]}`),
      owner: b[own] ? 'password changed' : 'old password', mark: !!b[mk], passwords: names(b[pw]),
      rows: Array.from({ length: NR }, (_, i) => { const q = row + i * RW; return `meant ${val(b[q])}, old ${val(b[q + 1])}, new ${val(b[q + 2])}, copy ${val(b[q + 3])}${b[q + 4] ? ', unsettled' : ''}`; }),
    };
    return d;
  }
  function successors(buf) {
    const list = []; const src = Buffer.from(buf);
    expand(src, (b, code, arg, legit, viol) => list.push({ text: text(code, arg, b[wd]), state: Buffer.from(b.subarray(0, LEN)), legit, viol }));
    return list;
  }
  return { options: o, length: LEN, inits, expand, serves, done, text: (code, arg, buf) => text(code, arg, buf[wd]), decode, successors, invariant };
}
