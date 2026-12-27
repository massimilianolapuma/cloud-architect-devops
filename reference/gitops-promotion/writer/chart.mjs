// What the writer checks on a packaged product chart: what it says it is, and what it renders.
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, posix } from 'node:path';
import { parseYaml } from './format.mjs';
import { chartFile } from './oci.mjs';

// No namespace, quota, network policy, database object or volume claim: they belong to the platform,
// and pruning would delete a claim with its data. A StatefulSet is out because it can make claims.
export const KINDS = new Set(['ConfigMap', 'CronJob', 'Deployment', 'HorizontalPodAutoscaler', 'Job', 'PodDisruptionBudget', 'Service', 'ServiceAccount']);
const OFF_WHEN_SUSPENDED = new Set(['CronJob', 'HorizontalPodAutoscaler', 'Job']);

const digest = (x) => createHash('sha256').update(x).digest('hex');
// The same chart with the same files gives the same objects: rendered and read once in a run. A failure is not kept.
const renders = new Map(); const reads = new Map();
// Renders as Argo CD does: tenant file, release file, then the chart's own values, then the parameters.
const renderKey = (tgz, { tenantText, releaseText, expected }) => digest(JSON.stringify([digest(tgz), tenantText, releaseText, expected]));
export function renderChart(chart, { tenantText, releaseText, expected }) {
  const tgz = Buffer.isBuffer(chart) ? chart : readFileSync(chart);
  const key = renderKey(tgz, { tenantText, releaseText, expected });
  if (renders.has(key)) return renders.get(key);
  const dir = mkdtempSync(join(tmpdir(), 'gp-render-'));
  try {
    const file = (name, text) => { writeFileSync(join(dir, name), text); return join(dir, name); };
    const args = ['template', 'product', file('product.tgz', tgz), '-f', file('tenant.yaml', tenantText), '-f', file('release.yaml', releaseText), '-f', file('values.yaml', chartFile(tgz, 'product/values.yaml'))];
    for (const [k, v] of Object.entries(expected)) args.push('--set-string', `${k}=${v}`);
    const rendered = execFileSync('helm', args, { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }); renders.set(key, rendered); return rendered;
  } catch (e) {
    // refused: Helm ran and said no. Without it something is wrong here, and nothing is known about the chart.
    throw Object.assign(new Error(`the chart refuses the files: ${(e.stderr || e.message).trim()}`), { refused: Number.isInteger(e.status) && Boolean(e.stderr) });
  } finally { rmSync(dir, { recursive: true, force: true }); }
}

// Many tenant files for one chart, four at a time. Only what went well is kept: renderChart asks again for the rest, and
// gives the reason.
function renderAhead(tgz, tenantTexts, { releaseText, expected }) {
  const keys = tenantTexts.map((tenantText) => renderKey(tgz, { tenantText, releaseText, expected })); const todo = keys.map((_, i) => i).filter((i) => !renders.has(keys[i]) && keys.indexOf(keys[i]) === i);
  const dir = mkdtempSync(join(tmpdir(), 'gp-render-'));
  try {
    for (const [name, text] of [['product.tgz', tgz], ['release.yaml', releaseText], ['values.yaml', chartFile(tgz, 'product/values.yaml')], ...todo.map((i) => [`tenant-${i}.yaml`, tenantTexts[i]])]) writeFileSync(join(dir, name), text);
    const sets = Object.entries(expected).flatMap(([k, v]) => ['--set-string', `${k}=${v}`]);
    // $0 is the number, the arguments are the parameters. A file $0.ok says that the text in $0.out is whole.
    const one = 'helm template product product.tgz -f "tenant-$0.yaml" -f release.yaml -f values.yaml "$@" > "$0.out" 2>/dev/null && : > "$0.ok"; exit 0';
    execFileSync('xargs', ['-P', '4', '-I', '{}', 'sh', '-c', one, '{}', ...sets], { cwd: dir, input: todo.map((i) => `${i}\n`).join(''), stdio: ['pipe', 'ignore', 'pipe'] });
    for (const i of todo) if (existsSync(join(dir, `${i}.ok`))) renders.set(keys[i], readFileSync(join(dir, `${i}.out`), 'utf8'));
  } finally { rmSync(dir, { recursive: true, force: true }); }
}

function yq(text, ...args) {
  try { return execFileSync('yq', ['-p=yaml', ...args], { input: text, encoding: 'utf8', stdio: ['pipe', 'pipe', 'pipe'], maxBuffer: 1 << 28 }); } catch (e) {
    throw new Error(`the chart renders YAML that cannot be read: ${(e.stderr || e.message).trim()}`);
  }
}
// The rendered objects, read by a full YAML parser: a check on the text misses what is written in
// another form. What readers may take differently is refused before the conversion to JSON: keys given
// twice, anchors, aliases, merge keys, and any key or value outside the plain tags (`...` visits keys too).
const TAGS = ['map', 'seq', 'str', 'int', 'float', 'bool', 'null', 'timestamp'].map((t) => `tag != "!!${t}"`).join(' and ');
const ODD = [
  ['... | select(kind == "alias")', 'an anchor or an alias'], ['... | select(anchor != "")', 'an anchor or an alias'], [`... | select(${TAGS})`, 'a merge key or a tag that is not plain'],
  ['.. | select(tag == "!!map") | keys | .[] | select(tag != "!!str")', 'a key that is not a string'], ['.. | select(tag == "!!map") | keys | select(length != (unique | length))', 'a key twice']];
function readOnce(rendered) {
  // One line for each document: how often each of the five is there.
  const found = yq(rendered, '-o=json', '-I=0', `[${ODD.map(([what]) => `([${what}] | length)`).join(', ')}]`).split('\n').filter(Boolean).map((l) => JSON.parse(l));
  ODD.forEach(([, why], i) => { if (found.some((counts) => counts.length !== ODD.length || counts[i] !== 0)) throw new Error(`the chart renders ${why}`); });
  return yq(rendered, '-o=json', '-I=0', '.');
}
export function objects(rendered) {
  const key = digest(rendered);
  if (!reads.has(key)) reads.set(key, readOnce(rendered));
  // Parsed anew for each who asks: nobody gets an object that somebody else has changed.
  return reads.get(key).split('\n').filter(Boolean).map((l) => JSON.parse(l)).filter((o) => o !== null).map((o) => {
    if (typeof o !== 'object' || Array.isArray(o) || typeof o.kind !== 'string' || o.metadata === null || typeof o.metadata !== 'object') throw new Error(`the chart renders a document that is not an object that can be read: ${JSON.stringify(o).slice(0, 200)}`);
    return o;
  });
}

// The accounts of the platform in a tenant's namespace: that of the product's Application, that of its secrets, and
// that of the tenant's own database server. Whoever makes a Pod can use any account of the namespace.
const PLATFORM_ACCOUNT = /^(product-deployer|tenant-secrets|tenant-.*)$/;
// Whether an object names a Secret, in any place where a Pod can take one: the same text elsewhere counts too.
const names = (o, test) => (typeof o === 'string' ? test(o) : o !== null && typeof o === 'object' && Object.values(o).some((x) => names(x, test)));
const OWNER = 'db-credentials'; // the credential of the database's owner, for the migration (ADR 0014)
const isOwner = (text) => text === OWNER; const isLogin = (text) => /^db-\d+-\d+$/.test(text);
const ownerInWorkload = (all) => all.some(({ kind, spec }) => kind === 'Deployment' && names(spec, isOwner));
const MIGRATION_SECONDS = 1800; // the most that a suspension waits for a migration
export function checkObjects(rendered, { suspended, allowHooks }) {
  const all = objects(rendered);
  for (const { kind, metadata, spec } of all) {
    const job = kind === 'CronJob' ? spec?.jobTemplate : null; // the Jobs that a CronJob makes
    const pod = (kind === 'CronJob' ? job?.spec : spec)?.template;
    // An object that waits for a finalizer nobody removes, or that goes with an owner, is not Argo CD's to delete.
    for (const of of [metadata, job?.metadata, pod?.metadata]) for (const k of ['ownerReferences', 'finalizers']) if (Object.hasOwn(of ?? {}, k)) throw new Error(`the chart gives a ${kind} ${k}`);
    const account = [kind === 'ServiceAccount' ? metadata.name : null, pod?.spec?.serviceAccountName, pod?.spec?.serviceAccount].find((a) => PLATFORM_ACCOUNT.test(a ?? ''));
    if (account) throw new Error(`the chart uses the account ${account} in a ${kind}: it is the platform's`);
    // A Pod with a higher priority pushes others out of a full node: the platform's, or another tenant's.
    if (pod?.spec?.priorityClassName || Object.hasOwn(pod?.spec ?? {}, 'priority')) throw new Error(`the chart gives the Pods of a ${kind} a priority`);
    if (!KINDS.has(kind)) throw new Error(`the chart renders a ${kind}, which a product chart may not hold`);
    if (Object.hasOwn(metadata, 'namespace')) throw new Error(`the chart names a namespace for a ${kind}: objects go to the tenant's namespace`);
    if (!allowHooks && Object.keys(metadata.annotations ?? {}).some((k) => /^(argocd\.argoproj\.io|helm\.sh)\/hook/.test(k))) throw new Error(`the chart renders a ${kind} as a hook: a migration is a plain Job in a wave`);
    // With these Argo CD deletes an object before it makes the new one, whoever's it is.
    const option = Object.keys(metadata.annotations ?? {}).find((k) => k.startsWith('argocd.argoproj.io/') && k !== 'argocd.argoproj.io/sync-wave' && !/^argocd\.argoproj\.io\/hook/.test(k));
    if (option) throw new Error(`the chart gives a ${kind} the annotation ${option}: of Argo CD's own a product has the wave only`);
    if (kind === 'Service' && ((spec?.type ?? 'ClusterIP') !== 'ClusterIP' || ['externalIPs', 'externalName', 'loadBalancerIP'].some((k) => Object.hasOwn(spec ?? {}, k)))) throw new Error('the chart renders a Service that is reached from outside the cluster');
    if (suspended && (OFF_WHEN_SUSPENDED.has(kind) || (kind === 'Deployment' && spec?.replicas !== 0))) throw new Error(`the chart leaves a ${kind} on when the tenant is suspended`);
    // The API server counts it from the start of the Job. Without it a migration that waits would hold up every later file.
    const limit = kind === 'Job' ? spec?.activeDeadlineSeconds : kind === 'CronJob' ? job?.spec?.activeDeadlineSeconds : 1;
    if (!Number.isInteger(limit) || limit < 1 || limit > MIGRATION_SECONDS) throw new Error(`the chart gives a ${kind} no activeDeadlineSeconds between 1 and ${MIGRATION_SECONDS}`);
  }
  // Once the workload has a login of its release, the owner's would give it every right again, and no engine would refuse it.
  if (ownerInWorkload(all) && all.some(({ kind, spec }) => ['Deployment', 'Job', 'CronJob'].includes(kind) && names(spec, isLogin))) throw new Error(`the chart gives a Deployment the credential of the owner, ${OWNER}, beside a login of the release`);
}
/**
 * Whether the release works as the owner of the database: its workload has the owner's credential. Asked of the chart as it
 * is for a tenant that is open, whatever the file says now: some states render no workload.
 */
export function usesOwner(tgz, { tenantText, releaseText, expected }) {
  const open = `${tenantText.replace(/^(lifecycle|move|productWaits|oldCopy):.*\n/gm, '')}lifecycle: "active"\n`;
  return ownerInWorkload(objects(renderChart(tgz, { tenantText: open, releaseText, expected })));
}

// Version, commit and image digests against the pipeline's record of the build.
export function checkIdentity(tgz, record) {
  const meta = parseYaml(chartFile(tgz, 'product/Chart.yaml'));
  const values = parseYaml(chartFile(tgz, 'product/values.yaml'));
  if (meta.name !== 'product' || meta.version !== record.build || meta.appVersion !== record.build) throw new Error(`the chart's version is ${meta.version} (application ${meta.appVersion}), the record says ${record.build}`);
  if (meta.annotations?.['shop.example/commit'] !== record.commit) throw new Error(`the chart's commit is ${meta.annotations?.['shop.example/commit']}, the record says ${record.commit}`);
  if (values.product.image.digest !== record.images?.app) throw new Error(`the chart's image digest is ${values.product.image.digest}, the record says ${record.images?.app}`);
}

// Functions whose answer is another one when Argo CD renders the chart: the clock, chance, the cluster, the
// machine. `tpl` could put any of them together from text.
const UNSTABLE = new Set(['now', 'ago', 'date', 'dateInZone', 'dateModify', 'mustDateModify', 'date_in_zone', 'date_modify', 'must_date_modify', 'htmlDate', 'htmlDateInZone', 'lookup', 'tpl', 'env', 'expandenv', 'getHostByName',
  'randAlpha', 'randAlphaNum', 'randAscii', 'randBytes', 'randInt', 'randNumeric', 'shuffle', 'uuidv4', 'bcrypt', 'htpasswd', 'genCA', 'genCAWithKey', 'genPrivateKey', 'genSelfSignedCert', 'genSelfSignedCertWithKey', 'genSignedCert', 'genSignedCertWithKey', 'encryptAES']);
const readable = new Set(); // archives that passed, by digest
export function checkTemplates(tgz) {
  if (readable.has(digest(tgz))) return;
  const lines = (options) => execFileSync('tar', [options, '-'], { input: tgz, encoding: 'utf8' }).split('\n').filter(Boolean);
  const members = lines('-tzf');
  const odd = lines('-tvzf').find((l) => !/^[-d]/.test(l));
  if (odd) throw new Error(`the chart's archive has a member that is neither a file nor a folder: ${odd}`);
  // Argo CD renders the unpacked folder, the writer the archive. These are what Helm would read otherwise there.
  for (const n of members) {
    if (!/^[A-Za-z0-9._/-]+$/.test(n)) throw new Error(`the chart's archive has the name ${n}, which is not plain`);
    if (!n.startsWith('product/') || posix.normalize(n) !== n) throw new Error(`the chart's archive has ${n}, outside product/`);
    if (n.endsWith('/.helmignore')) throw new Error(`the chart's archive has ${n}: it hides files from Argo CD that are checked here`);
    if (posix.basename(n).startsWith('.argocd-source')) throw new Error(`the chart's archive has ${n}: Argo CD reads overrides of the values from it, which are not seen here`);
    if (n.startsWith('product/charts/') || /\.(tgz|tar|gz)$/i.test(n)) throw new Error(`the chart's archive has ${n}, a subchart or another archive: its templates are not read here`);
    if (members.indexOf(n) !== members.lastIndexOf(n)) throw new Error(`the chart's archive has ${n} twice`);
  }
  for (const name of members.filter((n) => n.includes('/templates/') && !n.endsWith('/'))) for (const [action] of chartFile(tgz, name).matchAll(/\{\{[\s\S]*?\}\}/g)) {
    if (/^\{\{-?\s*\/\*/.test(action)) continue;
    const code = action.replace(/"(?:[^"\\]|\\.)*"|`[^`]*`/g, '""');
    const bad = [...code.matchAll(/(?<![.$\w])[A-Za-z_]\w*/g)].map(([w]) => w).find((w) => UNSTABLE.has(w)) ?? (/\.Capabilities\b/.test(code) ? '.Capabilities' : null);
    if (bad) throw new Error(`${name} uses ${bad}: Argo CD would render something else than what is checked here`);
  }
  readable.add(digest(tgz));
}

// The words that a tenant file can have, and which of them close the tenant. Argo CD renders the chart again at
// each of them, so each is rendered here, the present one for every tenant. A chart can still depend on another value: this is the second line, the
// policy at the cluster (reference/gitops/fence) is the first.
const LIFECYCLES = { active: false, suspended: true, purge: true };
const MOVES = { '': false, 'standard-to-premium': false, 'standard-to-premium-retire': false, departing: true, departed: true, prepared: true, arriving: true, refused: true };
// The files with productWaits that tenant-manager can write (reference/control-plane/tenant-manager, SpecOf and Render).
// All are active: a file that closes the tenant (suspended, purge) never has the field. `move` is empty or one of the two
// words of a tier change: the words of a move to another hub close the tenant, and its acceptance is a file without one.
//  - Tier standard: no word. The first step of a tier change (phase `close`) is this file too.
//  - Tier premium: no word, or one of the two; row and file get the tier together with the first word.
//  - What a move leaves in the file for good: `stop`, `arrivalChart`, and `copied`, which needs `arrivalChart`.
//  - `accepting` needs `copied` and has no word; until its Job has succeeded the tenant changes no tier: standard only.
//  - Never here: `arrival`, `encryptedColumns` (a stop or a rehearsal), `rehearsal` (a tenant that is ready), `oldCopy`
//    (prepared, refused).
// 26 files. Only the values of these fields, and id, class and the like, are free; a chart can depend on them, see above.
const LEFT = { stop: 'stop: 1\n', arrivalChart: `arrivalChart: "sha256:${'a'.repeat(64)}"\n`, copied: `copied: {"result": "${'b'.repeat(64)}", "generation": 1, "stop": 1}\n`, accepting: 'accepting: true\n' };
const REMAINS = [[], ['stop'], ['arrivalChart'], ['stop', 'arrivalChart'], ['arrivalChart', 'copied'], ['stop', 'arrivalChart', 'copied']];
const WAITING = [
  ...[...REMAINS, ...REMAINS.slice(4).map((r) => [...r, 'accepting'])].map((left) => ({ tier: 'standard', move: '', left })),
  ...['', 'standard-to-premium', 'standard-to-premium-retire'].flatMap((move) => REMAINS.map((left) => ({ tier: 'premium', move, left }))),
];
// A chart from before the field refuses such a file whole: nothing is rendered, so nothing starts, and it can still be
// promoted or come back. So a render with the field may fail if the schema says so; what a failure says does not count,
// because a chart can say anything. The render is made in any case, and what comes out is checked like any other.
function refusesTheField(tgz, field) {
  let schema;
  try { schema = JSON.parse(chartFile(tgz, 'product/values.schema.json')); } catch { return false; }
  // `$ref` makes the rest of a schema void (draft 7), and a pattern lets a name through that is not listed.
  return schema?.additionalProperties === false && !Object.hasOwn(schema.properties ?? {}, field) && !Object.hasOwn(schema, 'patternProperties') && !Object.hasOwn(schema, '$ref');
}
const swept = new Set();
export function checkRender(tgz, { tenantText, releaseText, expected, allowHooks = false }) {
  const without = (fields) => tenantText.replace(new RegExp(`^(${fields.join('|')}):.*\n`, 'gm'), '');
  const now = (field, none) => new RegExp(`^${field}: *"?([a-z-]+)"?`, 'm').exec(tenantText)?.[1] ?? none;
  const checked = new Set(); // most states render the same
  let ownFile = true; // the tenant's own file, open and closed; the sweep below asks about the chart
  let look = (what, text, suspended, mayFail = false) => {
    try {
      let rendered;
      try { rendered = renderChart(tgz, { tenantText: text, releaseText, expected }); } catch (e) { if (mayFail) return; throw e; }
      if (checked.has(`${suspended} ${rendered}`)) return;
      checkObjects(rendered, { suspended, allowHooks });
      checked.add(`${suspended} ${rendered}`);
    } catch (e) { throw Object.assign(new Error(`with ${what}: ${e.message}`), { refused: ownFile && e.refused === true }); }
  };
  const check = (lifecycle, move) => look(`lifecycle ${lifecycle}${move ? ` and move ${move}` : ''}`,
    `${without(['lifecycle', 'move', 'productWaits'])}lifecycle: "${lifecycle}"\n${move ? `move: "${move}"\n` : ''}`,
    // A word that is not known here has to close the tenant.
    (LIFECYCLES[lifecycle] ?? true) || (MOVES[move] ?? true));
  const closed = refusesTheField(tgz, 'productWaits');
  // The file as it is. The writer writes nothing for a tenant that waits, but `adopt` checks what is there already.
  if (!/^productWaits:/m.test(tenantText)) check(now('lifecycle', 'active'), now('move', ''));
  else look('productWaits', tenantText, true, closed);
  check('suspended', '');
  // The other words once for each chart in a run, with the first tenant: so many renders for each would be minutes.
  const chart = digest(tgz);
  if (swept.has(chart)) return;
  ownFile = false; const all = []; const later = look; look = (...one) => all.push(one);
  for (const move of Object.keys(MOVES)) check('active', move);
  check('purge', '');
  const rest = without(['lifecycle', 'move', 'productWaits', 'tier', 'ring', 'oldCopy', 'arrival', 'rehearsal', 'encryptedColumns', ...Object.keys(LEFT)]);
  const ring = now('tier') === 'standard' ? now('ring', 'standard') : 'standard';
  for (const { tier, move, left } of WAITING) look(`productWaits, tier ${tier}${move && `, move ${move}`}${left.length ? `, ${left.join(', ')}` : ''}`,
    `${rest}tier: "${tier}"\nring: "${tier === 'premium' ? 'premium' : ring}"\nlifecycle: "active"\n${move && `move: "${move}"\n`}productWaits: true\n${left.map((f) => LEFT[f]).join('')}`, true, closed);
  // The logins of the releases can be in any file but those of a tier change. The writer renders the tenant's own file above;
  // these are for the tenant that gets its first list later. A chart from before the fields may refuse them, see logins.mjs.
  // `loginsRequest` comes with a list, but a file with a list and without it is valid too: a restored tenant can have one.
  const bare = without(['lifecycle', 'move', 'productWaits', 'logins', 'loginsLeave', 'loginsRequest']); const unread = refusesTheField(tgz, 'logins'); const unasked = refusesTheField(tgz, 'loginsRequest');
  for (const [what, words, suspended] of [['active', 'lifecycle: "active"\n', false], ['suspended', 'lifecycle: "suspended"\n', true], ['purge', 'lifecycle: "purge"\n', true], ['productWaits', 'lifecycle: "active"\nproductWaits: true\n', true]])
    for (const leave of ['', 'loginsLeave: ["9999.9998"]\n']) for (const request of ['loginsRequest: "00000000"\n', '']) look(`logins, ${what}${leave && ', loginsLeave'}${request ? '' : ', no loginsRequest'}`, `${bare}${words}logins: ["9999.9999", "owner"]\n${leave}${request}`,
      suspended, unread || (request !== '' && unasked) || (what === 'productWaits' && closed));
  renderAhead(tgz, all.map(([, text]) => text), { releaseText, expected });
  for (const one of all) later(...one);
  swept.add(chart);
}
