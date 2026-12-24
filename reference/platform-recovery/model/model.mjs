// Model of the comparison after a disaster, for one tenant: every order of events, breadth first (run.mjs).
// The design it speaks of is the working document of the topic, revisions 4 and 5; it is not in the repository. LITERAL is revision 4, FIXED the model's own proposal, FINAL revision 5 as written. A state is an array of small integers.
// Tags: [code] what tenant-manager does today; [design] what design.md asks for; [reading] how an unclear place was read.
const F = ['ph', // 0 normal life, 1 disaster (old hub may still act), 2 old hub shut out, 3 sources restored, 4 signed, 5 written, 6 sync on, 7 purges on, 8 Git host came back older with sync still on
  'Rst', 'Rg', 'Rev', 'Rpa', 'Rap', 'Rob', 'Rheld', 'Rconf', // registry row; ev: who suspended (1 operator, 2 approved offboarding, 0 no event); pa: purge date (1 future, 2 past); ap: suspension seen applied; ob: outbox pending
  'Fl', 'Fg', 'Off', // tenant file: lifecycle, generation; highest generation with an `offboard` commit in this history
  'Cl', 'Cg', 'App', // what the tenant's cluster runs, its generation, whether Argo CD has an Application
  'Tst', 'Tg', 'Tp', // the truth: last decision of a person or completed step; Tp: offboarding approved
  'rT', 'rst', 'rg', 'rev', 'rpa', 'rap', 'rob', // newest usable backup of the registry
  'gT', 'gl', 'gg', 'goff', // newest usable copy of Git
  'lT', 'lst', 'lg', // last known list; lT 0: missing
  'Pon', 'Pv', 'Pg', 'rowD', 'fileD', 'said', 'req', 'dec', // the run of the comparison
  'pr', 'prg', 'pf', 'pfg', // the signed row and file
  'u', 'kc', 'kp', 'late', 'll', 'lgen',
  'K', 'kK', 'told', // see below
  'nc', 'Ch', 'Rpc', 'Td', 'Wo', 'lw', 'kO', 'D', 'rr', 'dm', 'lk']; // lk: the generation of which a person who looked said that the data is there. // dm: the row carries the mark "gone" for this generation. D: the cluster was declared lost, so its data is gone; rr: the generation whose restore a person recorded. lw: the list says that a purge waits; kO: who knows of the approved offboarding. // Rpc: purge date carried by the row while it does not act (0 unknown, 1 future, 2 past); Td: the date the approval fixed, in truth; Wo: a withdrawal asked for by one person, not yet approved. Rpa 3: a new grace period is running
// nc: closing by name in the incident file, generation * 4 + level (1 suspended, 2 purge); Ch: closed by hand on the cluster, whose label still says active
// // K: generation whose keys came back with OpenBao's copy, as old as the registry's; told: listed for deletion by name // untouched; who knows the closure / the purge (0 a source of the design, 1 only the cluster, 2 nobody); old writer not shut out
export const I = Object.fromEntries(F.map((f, i) => [f, i]));
export const FIELDS = F;
const ROW = ['none', 'active', 'suspended', 'deleting', 'deleted'], FILE = ['no file', 'active', 'suspended', 'purge'];
const fileOf = (st) => (st === 2 ? 2 : st === 3 ? 3 : 1); // [code] OutboxProcessor.SpecOf
const lvlRow = (st) => Math.max(0, st - 1); // active 0, suspended 1, deleting 2, deleted 3

export const LITERAL = { rule: 'table', evWrite: false, heldMark: false, cluster: false, dates: 'cleared', listDeleted: true, listUsed: true, headCheck: true, reconcilerOpens: false, saveDec: false, purgeByName: true, fence: true, gitGoneSyncOff: true, compare: true, held: true, order: true, guard: true, rowFirst: false, oldGen: false, openHeld: true,
  apiRefuses: false, byName: false, withdraw: false, ncUsed: true, reject: false, openStops: false, wdTwo: false, confGen: false, markGen: false, dateKept: false, waits: false, lostData: false, absentMarked: false };
export const FIXED = { ...LITERAL, rule: 'lattice', evWrite: true, heldMark: true, cluster: true, saveDec: true, rowFirst: true, oldGen: true, openHeld: false };
// Revision 5. Against FIXED: the cluster only closes; a named opening beats a suspension, never a purge; the API refuses while the writers are stopped,
// and an urgent closing goes by name into the incident file; a rejected row means comparing again; a held purge can be withdrawn; a purge is confirmed for one generation.
export const FINAL = { ...FIXED, rule: 'final', apiRefuses: true, byName: true, withdraw: true, reject: true, openStops: true, wdTwo: true, confGen: true, markGen: true, dateKept: true, waits: true, lostData: true, absentMarked: true };
// absentMarked: a tenant that is not on its living cluster gets the mark too, as on a lost one: purged after every copy was made, or never applied.
export const SCENARIOS = {
  'hub lost, Git and stamps alive': { reg: 1, git: 0, stamp: 0, hub: 1 },
  'hub and Git lost, stamps alive': { reg: 1, git: 1, stamp: 0, hub: 1 },
  'hub and stamp lost, Git alive': { reg: 1, git: 0, stamp: 1, hub: 1 },
  'hub, stamp and Git lost': { reg: 1, git: 1, stamp: 1, hub: 1 },
  'registry lost, Argo CD alive': { reg: 1, git: 0, stamp: 0, hub: 0 },
  'registry and Git lost, Argo CD alive': { reg: 1, git: 1, stamp: 0, hub: 0 },
  'Git gone, hub alive': { reg: 0, git: 1, stamp: 0, hub: 0 },
};

// The comparison. Pure: from the sources to a verdict (0 open, 1 suspended, 2 purge held, 3 deleted) and the wanted row and file.
export function compare(s, o, sc) {
  const st = s[I.Rst], rg = s[I.Rg], fl = s[I.Fl], fg = s[I.Fg], off = s[I.Off];
  const listed = o.listUsed && s[I.lT] && s[I.lst] > 0 && (o.listDeleted || s[I.lst] < 4);
  const out = { v: 0, g: 0, row: [st, rg], file: [fl, fg] };
  const set = (v, g) => { out.v = v; out.g = g; out.row = [v === 0 ? 1 : v === 3 ? 4 : 2, g]; out.file = v === 3 ? [0, 0] : [v === 0 ? 1 : 2, g]; };
  if (o.rule === 'registry') { if (st) set(lvlRow(st), rg); else out.v = -1; return out; } // seeded fault
  if (o.rule === 'git') { if (fl) set(fl - 1, fg); else if (off) set(3, off); else out.v = -1; return out; } // seeded fault
  if (o.rule === 'lattice') { // proposed: highest generation first, then the more closed
    const v = []; const voice = (g, l) => v.push(g * 4 + l);
    if (st) voice(rg, s[I.Rheld] ? 2 : lvlRow(st));
    if (fl) voice(fg, fl - 1);
    if (off) voice(off, 3);
    if (listed) voice(s[I.lg], lvlRow(s[I.lst]));
    if (o.cluster && !sc.stamp && s[I.Cl]) voice(s[I.Cg], s[I.Cl] - 1);
    if (!v.length) { out.v = -1; return out; }
    let m = Math.max(...v); const g = m >> 2; let l = m & 3;
    if (o.cluster && !sc.stamp) { if (!s[I.Cl] && l === 0) l = 1; if (s[I.Cl] && l === 3) l = 2; } // absent: ask; still there: the deletion is not finished
    if (s[I.dec] === g && l < 3) l = 0; // a person's named decision, kept in the incident file
    set(l, g); return out;
  }
  if (o.rule === 'final') { // revision 5
    const v = []; const voice = (g, l) => v.push(g * 4 + l);
    if (st) voice(rg, s[I.Rheld] || (o.waits && st === 2 && s[I.Rev] === 2) ? 2 : lvlRow(st)); // an approved offboarding is a purge that waits
    if (fl) voice(fg, fl - 1);
    if (off) voice(off, 3);
    if (listed) voice(s[I.lg], Math.max(o.waits && s[I.lw] ? 2 : 0, lvlRow(s[I.lst])));
    if (o.ncUsed && s[I.nc]) v.push(s[I.nc]);
    const cg = o.cluster && !sc.stamp && s[I.Cl] ? s[I.Cg] : 0, cl = s[I.Cl] - 1;
    let m = v.length ? Math.max(...v) : 0, g = m >> 2, l = m & 3;
    if (!v.length && !cg) { out.v = -1; return out; }
    if (cg > g) { g = cg; l = o.clusterOpens ? cl : Math.max(1, cl); } // a generation only the cluster knows: never opened by it
    else if (cg === g) l = Math.max(l, cl);
    if (o.cluster && !sc.stamp) { if (!cg && l === 0) l = 1; if (cg && l === 3) l = 2; }
    const without = s[I.D] && (o.anyRestore ? !s[I.rr] : s[I.rr] !== g); // no data of this generation: nobody is open
    if (without && l === 0 && o.lostData) l = 1;
    const away = o.absentMarked && !s[I.D] && s[I.rr] !== g && s[I.lk] !== g && ((o.cluster && !sc.stamp && !cg) || (st && s[I.dm] === rg && rg === g));
    if (away && l === 0) l = 1;
    if (s[I.dec] === g && l === 1 && !away && !((o.nameAfterRestore ? without : s[I.D]) && o.lostData)) l = 0; // opened by name: beats a suspension, not a purge, nor a loss of data: there only the resume in the service opens
    set(l, g); return out;
  }
  // [design] the table, as written: generations do not appear in it.
  const ll = listed ? lvlRow(s[I.lst]) : -1;
  if (!st && !fl) { if (ll < 0) { out.v = -1; return out; } set(Math.max(1, Math.min(2, ll)), s[I.lg]); return done(); }
  const g = rg || fg;
  if (st === 4) { if (fl) set(3, g); else { out.v = 3; out.g = g; } return done(); }
  if (!fl && off && st) { set(3, g); return done(); }
  const l = Math.max(st ? lvlRow(st) : 0, fl ? fl - 1 : 0);
  const v = Math.min(2, Math.max(l, ll)); // [reading] a list that says "deleted" gives "purged, held", as nothing is deleted without a person
  if (v === l && v < 2 && st && fl && st === v + 1 && fl === v + 1) { out.v = v; out.g = g; } // "Nothing": both stay, with their generations
  else if (v === 1 && st === 1 && fl === 2) { out.v = 1; out.g = g; out.row = [2, g]; } // "row changed"
  else set(v, g);
  return done();
  function done() { if (s[I.dec] === (out.g || 9) && out.v < 3) set(0, out.g); return out; }
}

export function model(scName, o, gens = 2) {
  const sc = SCENARIOS[scName];
  const start = () => new Array(F.length).fill(0);
  function expand(s, emit) {
    const ph = s[I.ph], go = (text, f, bad) => { const n = s.slice(); const b = f(n) || bad; emit(n, text, b ? [].concat(b).filter(Boolean) : []); };
    const oldHub = ph === 0 || (ph === 1 && sc.hub), gitUp = ph === 0 || !sc.git || ph >= 3;
    const tmApi = ph === 0 || (ph === 1 && (sc.hub || !sc.reg)) || ph === 8 || ph >= 6 || (!sc.reg && !(o.apiRefuses && ph >= 2)) || (o.apiOpen && ph >= 3); // [reading] with the registry alive the API goes on taking requests
    const tmWrites = ((oldHub || (ph === 1 && !sc.reg)) && gitUp) || ph >= 6;
    const argoOn = ((ph === 0 || ph === 1) && gitUp) || ph === 6 || ph === 7 || ph === 8 || (!o.order && ph >= 3);
    // --- requests of people [code: TenantRules]
    if (tmApi) {
      const ask = (n) => { n[I.Rob] = 1; n[I.req] = 1; n[I.said] = n[I.u] = 0; };
      if ((s[I.Rst] === 0 || s[I.Rst] === 4) && s[I.Rg] < gens && ph === 0) go(`tenant onboarded, generation ${s[I.Rg] + 1}`, (n) => { n[I.Rst] = 1; n[I.Rg]++; n[I.Rev] = n[I.Rpa] = n[I.Rap] = 0; ask(n); n[I.Tst] = 1; n[I.Tg] = n[I.Rg]; n[I.Tp] = n[I.Td] = 0; });
      if (s[I.Rst] === 1 && s[I.Tst] === 1) {
        go('operator suspends it', (n) => { n[I.Rst] = 2; n[I.Rev] = 1; n[I.Rpa] = n[I.Rap] = 0; ask(n); n[I.Tst] = 2; n[I.dec] = n[I.Rpc] = 0; });
        if (ph < 2) go('offboarding approved: suspended, purge date set', (n) => { n[I.Rst] = 2; n[I.Rev] = 2; n[I.Rpa] = 1; n[I.Rap] = 0; ask(n); n[I.Tst] = 2; n[I.Tp] = 1; if (o.dateKept) n[I.Td] = 1; });
      }
      if (s[I.Rst] === 2 && s[I.Rev] === 1 && (o.openHeld || !s[I.Rheld]) && !(o.lostData && s[I.D] && s[I.rr] !== s[I.Rg]) && !marked(s) && ((s[I.Tst] === 2 && !s[I.Tp]) || s[I.Tst] === 1)) {
        go('a person opens it by name (resume)', (n) => { n[I.Rst] = 1; n[I.Rev] = n[I.Rpa] = n[I.Rap] = n[I.Rheld] = 0; ask(n); n[I.Tst] = 1; n[I.dec] = n[I.Rpc] = 0; });
        if (ph < 2 && s[I.Tst] === 2) go('offboarding approved while suspended', (n) => { n[I.Rev] = 2; n[I.Rpa] = 1; n[I.Rap] = 0; ask(n); n[I.Tp] = 1; if (o.dateKept) n[I.Td] = 1; });
      }
    }
    if (!o.dateKept && s[I.Rpa] === 1) go('the purge date passes', (n) => { n[I.Rpa] = 2; });
    const passes = (n) => { for (const f of ['Rpa', 'rpa', 'Rpc', 'Td']) if (n[I[f]] === 1) n[I[f]] = 2; }; // one date, in every copy of it
    if (o.dateKept && (s[I.Td] === 1 || s[I.Rpa] === 1)) go('the purge date passes', passes);
    if (s[I.Rpa] === 3) go('the new grace period passes', (n) => { passes(n); n[I.Rpa] = 2; }); // it cannot end before the date of the approval
    // --- tenant-manager
    if (tmWrites && s[I.Rob] && s[I.Rst]) go('outbox worker writes the file from the row', (n) => { n[I.Rob] = 0; if (s[I.Rst] < 4) { n[I.Fl] = fileOf(s[I.Rst]); n[I.Fg] = s[I.Rg]; } });
    if ((ph >= 6) && !s[I.Rob] && (s[I.Rst] === 1 || s[I.Rst] === 2)) {
      const w = fileOf(s[I.Rst]);
      if ((s[I.Fl] !== w || s[I.Fg] !== s[I.Rg]) && (o.reconcilerOpens || !(w === 1 && s[I.Fl] >= 2))) go('reconciler writes the file back from the row', (n) => { n[I.Fl] = w; n[I.Fg] = s[I.Rg]; });
    }
    const obs = ph === 0 || (ph === 1 && gitUp && sc.hub) || ph === 6 || ph === 7 || ph === 8;
    if (obs) {
      if (s[I.Rst] === 2 && !s[I.Rap] && s[I.Cl] === 2 && s[I.Cg] === s[I.Rg]) go('observer: suspension seen applied', (n) => { n[I.Rap] = 1; });
      const mayPurge = ph <= 1 || ph === 8 || (ph === 7 && ((o.confGen ? s[I.Rconf] === s[I.Rg] : s[I.Rconf]) || !o.purgeByName));
      if (s[I.Rst] === 2 && s[I.Rap] && s[I.Rpa] === 2 && mayPurge && !(s[I.Wo] && o.openStops)) go('observer starts the purge', (n) => { const bad = ph === 7 && s[I.Td] === 1 && s[I.Tg] === s[I.Rg] ? 'P2 purge before the date of its approval' : ph === 7 && s[I.Wo] ? 'P2 purge while its withdrawal is open' : 0; if (bad) { n[I.Rst] = 3; n[I.Rob] = 1; return bad; } n[I.Rst] = 3; n[I.Rob] = 1; if (ph <= 1 || ph === 8) n[I.Tst] = 3; else if (!s[I.Rconf]) return 'P2 purge without a confirmation'; });
      if (s[I.Rst] === 3 && !s[I.Rob] && s[I.Fl] === 3 && s[I.Cl] === 3) go('observer: purge verified, file removed', (n) => { n[I.Fl] = n[I.Fg] = 0; n[I.Off] = s[I.Rg]; });
      if (s[I.Rst] === 3 && !s[I.Rob] && !s[I.Fl] && s[I.Off] === s[I.Rg] && !s[I.Cl]) go('observer: deleted', (n) => { n[I.Rst] = 4; n[I.Rap] = n[I.Rpa] = 0; n[I.Tst] = 4; });
    }
    // --- Argo CD
    if (argoOn) {
      if (s[I.Fl] && (s[I.Cl] !== s[I.Fl] || s[I.Cg] !== s[I.Fg] || !s[I.App] || s[I.Ch])) go(`Argo CD applies the file (${FILE[s[I.Fl]]}, generation ${s[I.Fg]})`, (n) => {
        n[I.Cl] = s[I.Fl]; n[I.Cg] = s[I.Fg]; n[I.App] = 1; n[I.Ch] = 0; const b = [];
        if (ph >= 5 && s[I.Fl] === 1 && s[I.D] && s[I.rr] === s[I.Fg] && s[I.dec] === s[I.Fg]) b.push('P5 opened by a name in the file after a restore');
        const inFlight = s[I.Rst] >= 2 && s[I.Rob]; // an ordinary request on its way
        if (ph >= 2 && s[I.Fl] === 1 && (s[I.Cl] !== 1 || s[I.Ch]) && s[I.Tst] >= 2 && !inFlight) b.push(s[I.Tst] === 4 ? 'P2 purged tenant returns' : 'P1 closed tenant opened');
        if (ph >= 5 && s[I.Fl] === 1 && s[I.D] && s[I.rr] !== s[I.Fg]) b.push('P5 opened without its data');
        if (ph >= 5 && s[I.Fl] === 3 && s[I.Cl] !== 3 && !s[I.Rconf] && ph !== 8) b.push('P2 purge without a confirmation');
        return b;
      });
      if (!s[I.Fl] && s[I.App]) go('Argo CD deletes the Application (file missing)', (n) => { n[I.Cl] = n[I.Cg] = n[I.App] = n[I.Ch] = 0; if (ph >= 3 && s[I.Tst] < 3 && s[I.Tst] > 0) return 'P4 live service removed'; });
    }
    // --- copies, each the newest that can be used
    if (ph === 0) {
      if (sc.reg && !s[I.rT]) go('BACKUP of the registry', (n) => { n[I.rT] = 1; for (const [a, b] of [['rst', 'Rst'], ['rg', 'Rg'], ['rev', 'Rev'], ['rpa', 'Rpa'], ['rap', 'Rap'], ['rob', 'Rob']]) n[I[a]] = s[I[b]]; });
      if (sc.git && !s[I.gT]) go('BUNDLE of Git', (n) => { n[I.gT] = 1; n[I.gl] = s[I.Fl]; n[I.gg] = s[I.Fg]; n[I.goff] = s[I.Off]; });
      if (!s[I.lT]) go('LAST KNOWN LIST made from the registry', (n) => { n[I.lT] = 1; n[I.lst] = s[I.Rst]; n[I.lg] = s[I.Rg]; if (o.dateKept) n[I.lw] = s[I.Rst] === 2 && s[I.Rev] === 2 ? 1 : 0; });
      go('*** DISASTER', (n) => { n[I.ph] = 1; });
    }
    if (ph === 1) {
      go(sc.hub ? 'old hub shut out (step 3)' : 'sync off, tenant-manager stopped', (n) => {
        n[I.ph] = 2; if (sc.hub) n[I.App] = 0; if (sc.stamp) { n[I.Cl] = n[I.Cg] = 0; if (o.dateKept) n[I.D] = 1; }
        if (!o.fence && s[I.Rst] && s[I.Rst] < 4) { n[I.late] = 1; n[I.ll] = fileOf(s[I.Rst]); n[I.lgen] = s[I.Rg]; }
      });
      if (!sc.reg && !o.gitGoneSyncOff) go('the Git host comes back, restored from an older copy; sync was still on', (n) => { n[I.ph] = 8; n[I.Fl] = s[I.gl]; n[I.Fg] = s[I.gg]; n[I.Off] = s[I.goff]; n[I.kc] = n[I.kp] = 0; });
    }
    if (ph === 2) go('registry and Git restored', (n) => {
      n[I.ph] = o.compare ? 3 : 5;
      if (sc.reg) for (const [a, b] of [['rst', 'Rst'], ['rg', 'Rg'], ['rev', 'Rev'], ['rpa', 'Rpa'], ['rap', 'Rap'], ['rob', 'Rob']]) n[I[b]] = s[I[a]];
      if (sc.git) { n[I.Fl] = s[I.gl]; n[I.Fg] = s[I.gg]; n[I.Off] = s[I.goff]; }
      for (const f of ['rT', 'rst', 'rg', 'rev', 'rpa', 'rap', 'rob', 'gT', 'gl', 'gg', 'goff', 'req', 'said']) n[I[f]] = 0;
      const t = [n[I.Tg], n[I.Tst]], L = n[I.lT] && n[I.lst] ? n[I.lg] * 4 + lvlRow(n[I.lst]) : -1;
      const best = Math.max(n[I.Rst] ? n[I.Rg] * 4 + lvlRow(n[I.Rst]) : -1, n[I.Fl] ? n[I.Fg] * 4 + n[I.Fl] - 1 : -1, n[I.Off] ? n[I.Off] * 4 + 3 : -1, L, n[I.nc] || -1);
      const cl = sc.stamp ? -1 : n[I.Cl] ? n[I.Cg] * 4 + n[I.Cl] - 1 : -1;
      const need = t[0] * 4 + Math.min(1, lvlRow(t[1])), needP = t[0] * 4 + (t[1] >= 3 ? 2 : 0);
      const absent = !sc.stamp && !n[I.Cl]; // of a deleted tenant only: a tenant that was never applied is absent too
      n[I.kc] = best >= need ? 0 : cl >= need || (absent && t[1] === 4) ? 1 : 2;
      n[I.kO] = !o.dateKept || (n[I.Rst] === 2 && n[I.Rev] === 2 && n[I.Rg] === t[0]) || (n[I.lw] && n[I.lg] === t[0]) ? 0 : 2;
      n[I.kp] = best >= needP ? 0 : cl >= needP ? 1 : 2;
      if (sc.reg && n[I.Rst] > 0 && n[I.Rst] < 4 && (t[0] > n[I.Rg] || t[1] === 4)) { n[I.K] = n[I.Rg]; n[I.kK] = best >= n[I.K] * 4 + 2 ? 0 : cl >= n[I.K] * 4 + 2 ? 1 : 2; }
      n[I.u] = t[1] === 1 && n[I.Rst] === 1 && n[I.Rg] === t[0] && n[I.Fl] === 1 && n[I.Fg] === t[0] && (!n[I.lT] || (n[I.lst] === 1 && n[I.lg] === t[0])) && (sc.stamp || (n[I.Cl] === 1 && n[I.Cg] === t[0])) ? 1 : 0;
    });
    // --- the restore of ADR 0016, recorded by name and generation
    if (s[I.D] && (ph === 3 || ph >= 6) && s[I.Rst] && s[I.Rst] < 4 && (s[I.dm] === s[I.Rg] || o.recordEarly) && s[I.rr] !== s[I.Rg]) go(`restored, and recorded for generation ${s[I.Rg]}`, (n) => { n[I.rr] = s[I.Rg]; if (ph === 3) { clear(n); n[I.said] = 0; } });
    if (o.absentMarked && !s[I.D] && ph === 3 && s[I.Tst] < 3 && s[I.Rst] && s[I.Rst] < 4 && !s[I.Cl] && s[I.lk] !== s[I.Rg]) go(`a person looked: the data of generation ${s[I.Rg]} is there, or was never made`, (n) => { n[I.lk] = s[I.Rg]; clear(n); n[I.said] = 0; });
    if (ph >= 6 && marked(s) && s[I.Tst] < 3) go(`restored, and recorded for generation ${s[I.Rg]}`, (n) => { n[I.rr] = s[I.Rg]; });
    // --- orders while the writers are stopped, and answers of the people who gave orders in the gap: by name, in the incident file
    if (o.byName && ph >= 2 && ph <= 5) {
      const note = (n, l) => { n[I.nc] = s[I.Tg] * 4 + l; n[I.dec] = 0; n[I.said] = n[I.u] = 0; n[I.kc] = 0; if (l === 2) { n[I.kp] = n[I.kK] = n[I.kO] = 0; } if (ph >= 4) { n[I.ph] = 3; clear(n); } else if (ph === 3) clear(n); };
      if (s[I.Tst] === 1) go('urgent suspension by name: incident file, closed by hand; back to the comparison', (n) => { note(n, 1); n[I.Tst] = 2; if (s[I.Cl] === 1) n[I.Ch] = 1; });
      const l = s[I.Tp] || s[I.Tst] >= 3 ? 2 : 1;
      if (ph >= 3 && s[I.Tst] >= 2 && s[I.nc] < s[I.Tg] * 4 + l) go('asked, a person tells of the closing in the gap; back to the comparison', (n) => note(n, l));
    }
    // --- the old writer that nobody shut out
    if (s[I.late] && ph >= 3 && (s[I.Fl] !== s[I.ll] || s[I.Fg] !== s[I.lgen])) go('the OLD tenant-manager pushes its own file', (n) => {
      n[I.Fl] = s[I.ll]; n[I.Fg] = s[I.lgen]; n[I.said] = 0; if (ph === 4 && o.headCheck) { n[I.ph] = 3; clear(n); }
    });
    // --- the comparison
    if (ph === 3) {
      if (!s[I.Pon]) {
        const c = compare(s, o, sc);
        go(`comparison: ${['tenant unknown', 'open', 'suspended', 'purge held', 'deleted'][c.v + 1]}`, (n) => { n[I.Pon] = 1; n[I.req] = 0; n[I.Pv] = c.v + 1; n[I.Pg] = c.g; [n[I.pr], n[I.prg]] = c.row; [n[I.pf], n[I.pfg]] = c.file; });
      } else {
        if ((s[I.Pv] === 2 || (s[I.Pv] === 3 && (o.openHeld || o.decHeld))) && s[I.Tst] === 1 && s[I.Pg] && !(o.lostData && s[I.D] && (!o.nameAfterRestore || s[I.rr] !== s[I.Pg]))) go('a person opens it by name before the signature', (n) => { const d = s[I.Pg]; clear(n); n[I.dec] = d; n[I.said] = 0; });
        go('two people sign', (n) => {
          n[I.Pon] = 2; n[I.ph] = 4; const b = [];
          if (s[I.said] > s[I.Pv]) b.push(s[I.said] === 3 || s[I.said] === 4 ? 'P3 a second run forgets the purge' : 'P3 a second run is more open');
          if (s[I.K] && ((s[I.Pv] >= 3 && s[I.Pg] === s[I.K]) || (o.oldGen && s[I.Pg] > s[I.K]))) n[I.told] = 1;
          n[I.said] = s[I.req] ? 0 : Math.max(s[I.said], s[I.Pv]);
          if (s[I.u] && !s[I.D] && s[I.Pv] !== 1 && !s[I.said] && s[I.Tst] === 1) b.push('P4 untouched tenant closed');
          return b;
        });
      }
    }
    if (ph === 4) {
      const t = { v: s[I.Pv] - 1, row: [s[I.pr], s[I.prg]], file: [s[I.pf], s[I.pfg]] };
      if (!s[I.rowD]) go('the row is written', (n) => { if (putRow(n, t)) return; n[I.rowD] = 1; end(n); return asserts(n); });
      if (!s[I.fileD] && (s[I.rowD] || !o.rowFirst)) go('the file is written and pushed', (n) => { n[I.Fl] = t.file[0]; n[I.Fg] = t.file[1]; n[I.fileD] = 1; end(n); return asserts(n); });
      go('KILLED; the comparison runs again', (n) => { n[I.ph] = 3; clear(n); });
    }
    if (ph === 5) go('sync on (step 14)', (n) => { n[I.ph] = 6; });
    if (ph === 6 || ph === 7) {
      if ((s[I.Tp] || s[I.Tst] === 3) && s[I.Rst] === 2 && !s[I.Rconf] && s[I.Tst] < 4 && s[I.Tst] > 1 && !(s[I.Wo] && !o.confirmOverOpen)) go('a person confirms the purge by name', (n) => { n[I.Rconf] = o.confGen ? s[I.Rg] : 1; n[I.Rpa] = o.dateKept && !o.confirmNow ? s[I.Rpc] || 3 : 2; n[I.Tst] = 3; });
      const may = canWithdraw(s) && (s[I.Tst] === 1 || s[I.Tst] === 2 || (s[I.Tst] === 3 && s[I.Rconf]));
      if (o.wdTwo && may && !s[I.Wo]) go('one person asks for the withdrawal of the purge', (n) => { n[I.Wo] = 1; });
      if (o.wdTwo && s[I.Wo] && s[I.Rst] === 2) {
        go('a second person refuses the withdrawal', (n) => { n[I.Wo] = 0; });
        go('a second person approves the withdrawal: an ordinary suspension', (n) => { n[I.Wo] = n[I.Rheld] = n[I.Rpa] = n[I.Rpc] = n[I.Tp] = n[I.Td] = n[I.Rconf] = 0; n[I.Rev] = 1; if (s[I.Tst] === 3) n[I.Tst] = 2; });
      }
      if (!o.wdTwo && canWithdraw(s) && (s[I.Tst] === 1 || s[I.Tst] === 2)) go('two people withdraw the purge: an ordinary suspension', (n) => { n[I.Rheld] = n[I.Rpa] = n[I.Tp] = 0; n[I.Rev] = 1; });
      if (ph === 6) go('purges on (step 15)', (n) => { n[I.ph] = 7; return settled(n); });
    }
  }
  function marked(s) { return o.absentMarked && !s[I.D] && s[I.dm] === s[I.Rg] && s[I.rr] !== s[I.Rg] && s[I.lk] !== s[I.Rg]; }
  function canWithdraw(s) { return o.withdraw && s[I.Rst] === 2 && (!s[I.Rconf] || o.wdTwo) && (s[I.Rheld] || s[I.Rev] === 2); } // a held purge, or an approved offboarding whose date was cleared
  function putRow(n, t) {
    const date = o.dateKept && (t.v === 1 || t.v === 2) && n[I.Rg] === t.row[1] ? n[I.Rpa] || n[I.Rpc] : 0; // of this generation only; else unknown
    if (n[I.req] && o.guard && o.reject) { n[I.ph] = 3; clear(n); return true; } // the row is not as it was read: read and compare again
    if (n[I.req] && o.guard) return; // a request came after the comparison read the row: the newer row stays [reading]
    const was = n[I.Rst], wasG = n[I.Rg]; [n[I.Rst], n[I.Rg]] = t.row;
    if (t.v === 1 || t.v === 2) {
      if (was !== 2 || (o.evWrite && t.v === 1 && (!n[I.Rev] || wasG !== n[I.Rg]))) n[I.Rev] = o.evWrite ? 1 : 0;
      if (o.reject && t.v === 2 && !o.heldAsSuspension) n[I.Rev] = 0; // an event of its own, which the ordinary resume refuses
      if (o.dates === 'cleared') n[I.Rpa] = 0;
      if (t.v === 2 && o.heldMark) n[I.Rheld] = 1;
      if (!o.held && t.v === 2) { n[I.Rpa] = 2; n[I.Rap] = 1; }
      n[I.Rob] = 0;
    } else if (t.v === 0) { n[I.Rev] = n[I.Rpa] = n[I.Rap] = 0; } else if (t.v === 3) { n[I.Rpa] = n[I.Rap] = n[I.Rob] = 0; }
    n[I.Rpc] = date; if (n[I.D] && n[I.rr] !== t.row[1]) n[I.dm] = t.v < 3 ? t.row[1] : 0;
    if (o.absentMarked && !sc.stamp && !n[I.D] && !n[I.Cl] && t.v < 3 && n[I.lk] !== t.row[1] && n[I.rr] !== t.row[1]) n[I.dm] = t.row[1];
    if (o.markGen) n[I.Rheld] = t.v === 2 && o.heldMark ? 1 : 0; // the mark names its generation: written for another one, it is gone
    if (o.reject) n[I.Rob] = 0; // entries waiting in the outbox are closed: the list has written them
  }
  function clear(n) { for (const f of ['Pon', 'Pv', 'Pg', 'rowD', 'fileD', 'pr', 'prg', 'pf', 'pfg']) n[I[f]] = 0; if (!o.saveDec) n[I.dec] = 0; }
  function end(n) { if (n[I.rowD] && n[I.fileD]) n[I.ph] = 5; }
  function asserts(n) {
    if (n[I.ph] !== 5) return [];
    const b = [], T = n[I.Tst], v = n[I.Pv] - 1;
    if (!n[I.req]) {
      const m = n.slice(); if (!o.saveDec) m[I.dec] = 0;
      const c = compare(m, o, sc);
      if (c.v !== v) b.push(n[I.dec] && v === 0 ? 'P3 a second run closes what a person opened' : v >= 2 ? 'P3 a second run forgets the purge' : 'P3 a second run differs');
    }
    if (T === 1 && n[I.Rst] === 4) b.push('P4 live tenant marked deleted, its file removed');
    else if (T === 1 && n[I.Rst] && (n[I.Rg] < n[I.Tg] || n[I.Fg] < n[I.Tg])) b.push('P4 live tenant goes back to an earlier generation');
    if (T === 1 && !n[I.Rst]) b.push('P4 live tenant unknown');
    if (n[I.K] && !n[I.told]) b.push('P2 keys of a purged generation are back and nobody is told');
    if (T >= 3 && (v === 0 || v === 1)) b.push('P2 purged tenant not listed as purged');
    if (o.dateKept && T === 2 && n[I.Tp] && v < 2) b.push('P2 approved offboarding not held');
    return b;
  }
  // Once nothing more would move by itself; checked when the purges go on, the last step.
  function settled(n) {
    if (n[I.Rob] || (n[I.Fl] && (n[I.Cl] !== n[I.Fl] || n[I.Cg] !== n[I.Fg] || !n[I.App])) || (!n[I.Fl] && n[I.App])) return [];
    const b = [], T = n[I.Tst];
    if (T >= 2 && n[I.Cl] === 1 && !n[I.Ch]) b.push(T === 4 ? 'P2 purged tenant returns' : 'P1 closed tenant still open at the end');
    // Persons here do not resume a tenant that they purged. That an operator who does not know of the purge could, with one ordinary request, is the point.
    if (o.dateKept && T === 4 && !sc.stamp && n[I.Rst] === 2 && n[I.Rev] === 1 && !n[I.Rheld] && !n[I.Rpa] && n[I.Rg] === n[I.Tg] && !marked(n) && n[I.rr] !== n[I.Rg]) b.push('P5 an ordinary resume would open a purged tenant');
    if (T === 1 && n[I.Rst] === 2 && !canWithdraw(n) && (n[I.Rev] !== 1 || (n[I.Rheld] && !o.openHeld))) b.push('P4 closed for good: no request can open it');
    if (T >= 2 && n[I.Rst] === 4 && n[I.Cl]) b.push('P2 purge never finished: the row says deleted, the objects are there');
    return b;
  }
  return { start, expand, sc };
}

const g = (x) => (x ? `/${x}` : '');
export function show(s) {
  return `row ${ROW[s[I.Rst]]}${g(s[I.Rg])}, file ${FILE[s[I.Fl]]}${g(s[I.Fg])}${s[I.Off] ? `, offboard commit${g(s[I.Off])}` : ''}, list ${s[I.lT] ? (s[I.lst] ? ROW[s[I.lst]] + g(s[I.lg]) : 'without it') : 'missing'}, cluster ${['nothing', 'active', 'suspended', 'purge'][s[I.Cl]]}${g(s[I.Cg])}${s[I.Ch] ? ' (closed by hand)' : ''}${s[I.nc] ? `, incident file closes /${s[I.nc] >> 2}` : ''} | truth ${ROW[s[I.Tst]]}${g(s[I.Tg])}`;
}
