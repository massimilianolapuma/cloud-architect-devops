import { RULES, PROPOSALS } from './model.mjs';
// Revision 5 of the rules. The changes that it took over; `returnCountsStart` was replaced by the simpler `startedEver`.
export const CHANGES = Object.keys(PROPOSALS).filter((x) => x !== 'returnCountsStart');
// Rules of revision 4.1 that revision 5 took out: off in every run. The early copy as an action is out of the scenarios too.
export const TAKEN_OUT = ['closedByR2', 'copyOutOfDate', 'earlyCopyShuts'];
const values = { inexact: true, inexactWrites: true, deletes: true };
// Unless a number is given here, commits, writes, crashes, returns, second runs and changes of tier are not limited:
// values are compared, not counted, so the graph is finite without a limit.
export const SCENARIOS = {
  'tx': { ...values, zombies: 1, hand: true, badCopy: true },
  'tx-life': { ...values, suspensions: 1, withdrawals: 1, tier: true, restoreJump: true, contained: true },
  'tx-patches': { inexactWrites: true, patches: true, hand: true, suspensions: 1 },
  'tx-adoption': { ...values, zombies: 1, start: 'adoption' },
  'tx-new1': { ...values, zombies: 1, start: 'new', newAt: 1 },
  'tx-new3': { ...values, zombies: 1, start: 'new', newAt: 3 },
  'mongo': { ...values, zombies: 1, badCopy: true, engine: 'mongo' },
  'shared': { ...values, zombies: 1, badCopy: true, engine: 'shared' },
  'mongo-shared': { ...values, zombies: 1, badCopy: true, engine: 'mongo-shared' },
  // R2 and R3 never start; here only P3 is asked, not that R4 is reached
  'tx-broken': { inexactWrites: true, hand: true, broken: [2, 3], suspensions: 1 },
  'tx-restore-frozen': { inexactWrites: true, zombies: 1, restoreJump: true, tier: true },
};
const life = { suspensions: 1, withdrawals: 1, tier: true, restoreJump: true, contained: true };
export const BIG = {
  'BIG tx, everything about life, one frozen': { ...life, inexactWrites: true, zombies: 1 },
  'BIG shared, everything about life, one frozen': { ...life, inexactWrites: true, zombies: 1, engine: 'shared' },
  'BIG mongo, everything about life, one frozen': { ...life, inexactWrites: true, zombies: 1, engine: 'mongo' },
  'BIG tx, two frozen processes': { inexactWrites: true, zombies: 2 },
  'BIG tx, two rows, one frozen': { ...values, rows: 2, zombies: 1 },
  'BIG tx, patches, by hand, suspended, one frozen': { inexactWrites: true, patches: true, hand: true, suspensions: 1, zombies: 1 },
  'BIG tx, adoption with restore': { inexactWrites: true, zombies: 1, start: 'adoption', restoreJump: true, tier: true, suspensions: 1 },
  'BIG tx, restore with a real snapshot, 1 return, 1 crash': { restores: 1, returns: 1, crashes: 1 },
};
// Faults: one rule switched off. `also` switches off what covers for it, so that the old text is really back.
export const ALSO = { ownerMark: { dropChange: ['markInMigrator'] }, suspendedNotAdvanced: { dropChange: ['returnLastGood'], names: ['q-life'] } };
// The blockers of the reviews, by the rule that answers them.
export const BLOCKERS = {
  'review.md R1, a second run gives R0 its rights back': 'shutKept',
  'review.md R2, the release before the adoption is the owner': 'ownerMark',
  'review.md R3, no rights after a change of tier': 'tierRerun',
  'review.v2 R1, a suspended tenant moved two builds': 'suspendedNotAdvanced',
  'review.v2 R2, two single steps back': 'backInPair',
  'review.v2 R3, a fact outside the database at a restore': 'factsInDatabase',
  'review.v2 R4, a value that the release before cannot read': 'narrowValues',
};
// Quick mode: small scenarios, and for each fault the one that shows it.
export const QUICK = {
  'q-tx': { inexactWrites: true, zombies: 1 },
  'q-mongo': { inexactWrites: true, engine: 'mongo', badCopy: true },
  'q-shared': { inexactWrites: true, engine: 'shared', zombies: 1 },
  'q-life': { suspensions: 1, tier: true, restoreJump: true, contained: true },
  'q-withdrawn': { suspensions: 1, withdrawals: 1 },
  'q-hand': { hand: true, inexact: true, inexactWrites: true, badCopy: true },
  'q-adoption': { zombies: 1, start: 'adoption' },
  'q-late': { loginLate: true, inexactWrites: true },
  'q-new': { zombies: 1, start: 'new', newAt: 3 },
};
export const QUICK_WHERE = { shutKept: 'q-tx', ownerMark: 'q-adoption', tierRerun: 'q-life', suspendedNotAdvanced: 'q-life', backInPair: 'q-hand', factsInDatabase: 'q-life', narrowValues: 'q-hand',
  ownerPassword: 'q-adoption', ownerSessions: 'q-adoption', exactConversion: 'q-hand' };
export const QUICK_FAULTS = ['shutKept', 'ownerMark', 'tierRerun', 'suspendedNotAdvanced', 'backInPair', 'factsInDatabase', 'narrowValues', 'rightsTaken',
  'sessionsEnded', 'reopenOnReturn', 'exactConversion', 'copyMade', 'copyAfterShutout', 'twoReleases', 'ownerPassword', 'ownerSessions'];
// The other answer to an OPEN point, each alone.
export const VARIANTS = {
  'OPEN 2, "since the last run" instead of "since the last change of release"': { startedSince: 'run', dropChange: ['startedEver'] },
  'OPEN 2, "since the last change of release", and a return to a running release does not count': { dropChange: ['startedEver'] },
  'OPEN 3, MongoDB: rights before the pair': { engine: 'mongo', mongoOrder: ['rights', 'pair', 'bf'] },
  'OPEN 4, the barrier only on the affected tables': { engine: 'shared', barrier: 'affected' },
  'OPEN 4, the same on a shared MongoDB': { engine: 'mongo-shared', barrier: 'affected' },
  'OPEN 10, the mark is asked only by the backfill': { start: 'adoption', dropChange: ['markInMigrator'] },
  'OPEN 11, a new tenant (R1) gives rights to the release before': { start: 'new', newAt: 1, off: ['newTenantAlone'] },
  'OPEN 11, a new tenant (R3) gives rights to the release before': { start: 'new', newAt: 3, off: ['newTenantAlone'] },
};
export const UNNEEDED = ['oneWayBack']; // kept, because without it the largest scenarios pass the limit of states
export const ALL_RULES = Object.keys(RULES).filter((x) => !TAKEN_OUT.includes(x));
