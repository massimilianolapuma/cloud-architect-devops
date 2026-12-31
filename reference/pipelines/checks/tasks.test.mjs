// C6 (exceptions of the scan) and C8 (evidence bundle) of `task pipelines:check`, and the parts of the
// tasks that need no registry: the gate of the scan and the hand-over between jobs.
import { after, test } from 'node:test';
import assert from 'node:assert/strict';
import { mkdirSync, mkdtempSync, renameSync, rmSync, symlinkSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { root, cleanup } from './testkit.mjs';
import { checkExceptions } from '../product/ci/exceptions.mjs';
import { blocking, resultProblems } from '../product/ci/scan.mjs';
import { checkBundle, writeIndex } from '../product/ci/evidence.mjs';
import { checkHandover, fromCloudBuild } from '../product/ci/handover.mjs';

after(cleanup);
const TODAY = '2027-01-15';

// --- C6 ----------------------------------------------------------------------------------------
const entry = (over = {}) => {
  const e = { id: 'CVE-2021-23337', expired_at: '2027-03-01', statement: 'HIGH SHOP-214: the template function is not called', ...over };
  return `vulnerabilities:\n  - ${Object.entries(e).filter(([, v]) => v !== undefined).map(([k, v]) => `${k}: ${/^expire/.test(k) ? v : JSON.stringify(v)}`).join('\n    ')}\n`;
};
const errors = (text) => checkExceptions(text, TODAY);
test('C6 control: an exception with a date, a reason and a ticket passes, on the last day too', () => {
  assert.deepEqual(errors(entry()), []);
  assert.deepEqual(errors(entry({ expired_at: '2027-04-15' })), [], '90 days for High');
  assert.deepEqual(errors(entry({ expired_at: '2027-02-14', statement: 'CRITICAL SHOP-215: not reachable from outside' })), [], '30 days for Critical');
  assert.deepEqual(errors(entry({ expired_at: '2027-01-16' })), []);
  assert.deepEqual(errors(''), [], 'no exception at all');
});
for (const [what, over, why] of [
  ['without a date', { expired_at: undefined }, /date/],
  ['with a date that does not exist', { expired_at: '2027-02-30' }, /date/],
  ['without a reason', { statement: undefined }, /severity, ticket and reason/],
  ['with a ticket and no reason', { statement: 'HIGH SHOP-214:' }, /severity, ticket and reason/],
  ['without a ticket', { statement: 'HIGH the function is not called' }, /severity, ticket and reason/],
  ['of 91 days for High', { expired_at: '2027-04-16' }, /90 days/],
  ['of 31 days for Critical', { expired_at: '2027-02-15', statement: 'CRITICAL SHOP-215: not reachable from outside' }, /30 days/],
  ['that has expired', { expired_at: '2027-01-14' }, /expired/],
  ['that expires today', { expired_at: TODAY }, /expired/],
  ['with a date in quotes, which Trivy 0.77 cannot read', { expired_at: '"2027-02-01"' }, /without quotes/],
  ['with a key that Trivy would not read', { expires_at: '2027-02-01' }, /unknown key/],
]) test(`C6 refuses an exception ${what}`, () => assert.match(errors(entry(over)).join('\n'), why));
test('C6 refuses exceptions outside the list of vulnerabilities, and a file that is not a map', () => {
  assert.match(errors('secrets:\n  - id: x\n').join(), /secrets/);
  assert.match(errors('- CVE-2021-23337\n').join(), /not a map/);
});

// --- gate of the scan --------------------------------------------------------------------------
const flaw = (over = {}) => ({ VulnerabilityID: 'CVE-1', PkgName: 'p', Severity: 'HIGH', FixedVersion: '2', ...over });
const report = (found, hidden = []) => ({ Results: [{ Vulnerabilities: found, ExperimentalModifiedFindings: hidden.map((f) => ({ Type: 'vulnerability', Status: 'ignored', Finding: f })) }] });
const exception = entry({ id: 'CVE-1' });
test('the gate stops on High and Critical with a fix, and only on those', () => {
  assert.deepEqual(blocking(report([]), ''), []);
  assert.deepEqual(blocking({}, ''), [], 'nothing found: Trivy leaves Results out');
  assert.deepEqual(blocking(report([flaw({ FixedVersion: '' }), flaw({ Severity: 'MEDIUM' })]), ''), []);
  assert.match(blocking(report([flaw()]), '').join(), /CVE-1/);
  assert.match(blocking(report([flaw({ Severity: 'CRITICAL' })]), '').join(), /CRITICAL/);
});
test('the gate refuses an exception that calls a Critical flaw High', () => {
  assert.deepEqual(blocking(report([], [flaw()]), exception), []);
  assert.match(blocking(report([], [flaw({ Severity: 'CRITICAL' })]), exception).join(), /says HIGH/);
});

// --- what Sign takes from Check --------------------------------------------------------------
test('Sign takes the results of a scan only for the image that it signs, and only if the gate passes', () => {
  process.env.REGISTRY = 'eu.example'; process.env.PROJECT = 'shop';
  const a = `sha256:${'a'.repeat(64)}`; const b = `sha256:${'b'.repeat(64)}`;
  const of = (digest, more = {}) => { const ref = `eu.example/shop/orders@${digest}`; const scan = { ArtifactName: ref, ...report([]), ...more }; return { sbom: { name: ref }, scan, vuln: { scanner: { result: scan } } }; };
  const problems = (results, exceptions = '') => resultProblems('orders', a, results, exceptions).join('\n');
  assert.equal(problems(of(a)), '');
  assert.match(problems(of(b)), /SBOM[\s\S]*scan[\s\S]*attestation/);
  assert.match(problems({ ...of(a), sbom: of(b).sbom }), /SBOM/);
  assert.match(problems({ ...of(a), vuln: of(b).vuln }), /attestation/);
  const bad = of(a, report([flaw()]));
  assert.match(problems(bad), /CVE-1/);
  assert.match(problems({ ...of(a), vuln: bad.vuln }), /attestation/, 'a report that was changed after the scan');
});

// --- hand-over ---------------------------------------------------------------------------------
const D = (c) => `sha256:${c.repeat(64)}`;
const COMMIT = 'c'.repeat(40);
const source = { tag: 'v1.6.1', commit: COMMIT, services: ['orders', 'storefront'] };
const handover = { version: '1.6.1', tag: 'v1.6.1', commit: COMMIT, repository: 'example/shop', images: { orders: D('a'), storefront: D('b') } };
test('a hand-over that matches the tag passes; another commit, tag, service or a tag as digest does not', () => {
  checkHandover(handover, source);
  const bad = (over, why) => assert.throws(() => checkHandover({ ...handover, ...over }, source), why);
  bad({ commit: 'd'.repeat(40) }, /commit/);
  bad({ version: '1.6.2' }, /version/);
  bad({ tag: 'v1.6.0' }, /tag/);
  bad({ images: { orders: D('a') } }, /storefront/);
  bad({ images: { ...handover.images, extra: D('c') } }, /extra/);
  bad({ images: { ...handover.images, orders: 'v1.6.1' } }, /digest/);
});
test('the record of a Cloud Build build becomes a hand-over; another trigger, a failed build or a missing image does not', () => {
  const images = ['orders', 'storefront'].map((s, i) => ({ name: `eu.example/p/shop/${s}:v1.6.1`, digest: D('ab'[i]) }));
  const record = { status: 'SUCCESS', buildTriggerId: 't-1', substitutions: { TAG_NAME: 'v1.6.1', COMMIT_SHA: COMMIT, REPO_FULL_NAME: 'example/shop' }, results: { images } };
  const want = { trigger: 't-1', registry: 'eu.example/p', project: 'shop', repository: 'example/shop' };
  assert.deepEqual(fromCloudBuild(record, want), handover);
  assert.throws(() => fromCloudBuild({ ...record, buildTriggerId: undefined }, want), /trigger/);
  assert.throws(() => fromCloudBuild({ ...record, status: 'FAILURE' }, want), /FAILURE/);
  assert.throws(() => fromCloudBuild({ ...record, results: { images: [{ ...images[0], name: 'elsewhere/orders:v1.6.1' }] } }, want), /elsewhere/);
});

// --- C8 ----------------------------------------------------------------------------------------
function bundle() {
  const dir = mkdtempSync(join(root, 'ev-'));
  mkdirSync(join(dir, 'sbom'));
  writeFileSync(join(dir, 'release.json'), '{"version":"1.6.1"}\n');
  writeFileSync(join(dir, 'sbom/orders.json'), '{}\n');
  writeIndex(dir, { version: '1.6.1', commit: COMMIT });
  return dir;
}
test('C8 control: a bundle as it was written passes', () => assert.deepEqual(checkBundle(bundle()), []));
for (const [what, change, why] of [
  ['a changed file', (d) => writeFileSync(join(d, 'sbom/orders.json'), '{ }\n'), /sbom\/orders\.json.*changed/],
  ['a missing file', (d) => rmSync(join(d, 'release.json')), /release\.json.*missing/],
  ['a renamed file', (d) => renameSync(join(d, 'sbom/orders.json'), join(d, 'sbom/other.json')), /other\.json.*not in the index/],
  ['an added file', (d) => writeFileSync(join(d, 'note.txt'), 'x'), /note\.txt.*not in the index/],
  ['a file replaced by a link to the same content', (d) => { renameSync(join(d, 'release.json'), `${d}-moved.json`); symlinkSync(`${d}-moved.json`, join(d, 'release.json')); }, /release\.json/],
  ['a missing index', (d) => rmSync(join(d, 'index.json')), /index\.json/],
]) test(`C8 finds ${what}`, () => { const d = bundle(); change(d); assert.match(checkBundle(d).join('\n'), why); });
test('C8 an index is not written twice, so a record is not replaced', () => assert.throws(() => writeIndex(bundle(), {}), /exists/));
