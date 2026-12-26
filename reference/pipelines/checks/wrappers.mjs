// C2 to C5: reads the wrappers of the three forges into one form and checks it.
//   node wrappers.mjs <product folder>     prints the problems; exit code 1 if there is one
import { existsSync, readFileSync, readdirSync } from 'node:fs';
import { createRequire } from 'node:module';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';

// The packages are those of the repository's lockfile: js-yaml of gray-matter, ajv of the site's webpack.
const chain = (from, ...names) => names.reduce((r, n) => createRequire(r.resolve(n)), createRequire(from));
const jsYaml = chain(import.meta.url, 'gray-matter')('js-yaml');
const Ajv = chain(new URL('../../../website/package.json', import.meta.url), '@docusaurus/core/package.json', 'webpack', 'schema-utils')('ajv');
const parse = (text) => jsYaml.safeLoad(text);

const ROLES = ['build', 'check', 'sign'];
const GITHUB = '.github/workflows/release.yml';
const AZURE = 'azure-pipelines/release.yml';
const cloudBuild = (role) => `cloudbuild/${role}.yaml`;
const PULL_REQUESTS = ['.github/workflows/pull-request.yml', 'azure-pipelines/pull-request.yml', 'cloudbuild/pull-request.yaml'];

// Sign may call these and nothing else: none runs the product's code or pushes an image.
const SIGN_TASKS = new Set(['tag:verify', 'handover:verify', 'handover:from-cloud-build', 'registry:login', 'chart:push', 'sign:release', 'verify:release', 'evidence:store']);
const KEY = /SIGNING_KEY|\b(azurekms|gcpkms|awskms|hashivault|openbao|k8s):\/\//;

export function load(dir) {
  const files = { 'Taskfile.yml': readFileSync(join(dir, 'Taskfile.yml'), 'utf8') };
  for (const sub of ['.github/workflows', 'azure-pipelines', 'cloudbuild']) {
    if (existsSync(join(dir, sub))) for (const f of readdirSync(join(dir, sub))) files[`${sub}/${f}`] = readFileSync(join(dir, sub, f), 'utf8');
  }
  return files;
}

// --- the tasks a step calls; anything else is null ------------------------------------------------
const NAME = '[a-z][a-z0-9:-]*';
const scriptTasks = (script) => script.trim().split('\n').map((l) => l.trim()).filter((l) => l !== 'set -e').flatMap((l) => (new RegExp(`^task ${NAME}( ${NAME})*$`).test(l) ? l.split(' ').slice(1) : [null]));

// Steps that are not a call of a task, by name. Whatever is not listed here counts as `null`, that is as
// something else than a task: a step in a form that this file does not know is reported, never left out.
const GITHUB_ACTIONS = new Set(['actions/checkout', 'actions/upload-artifact', 'actions/download-artifact', 'actions/create-github-app-token', 'azure/login', 'google-github-actions/auth']);
const AZURE_TASKS = new Set(['PublishPipelineArtifact', 'DownloadPipelineArtifact']);
const CLOUD_BUILD_STEPS = [ // the builder without its digest, the entrypoint, the arguments, the environment
  /^gcr\.io\/cloud-builders\/docker \["load","--input","build\/[a-z-]+\.tar"\]$/,
  /^gcr\.io\/google\.com\/cloudsdktool\/google-cloud-cli \["gcloud","storage","cp","gs:\/\/shop-build-handover\/\$_TAG\/(build|check)\/\*","out\/"\]$/,
// The record of the build, by an id from the message: it reaches the shell as a variable, never as text.
  `gcr.io/google.com/cloudsdktool/google-cloud-cli bash ${JSON.stringify(['-c', '[[ "$$RECORD_ID" =~ ^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$$ ]] || exit 1; mkdir -p out && gcloud builds describe "$$RECORD_ID" --format=json > out/build-record.json'])} ${JSON.stringify(['RECORD_ID=$_BUILD_ID'])}`,
];
const only = (step, ...keys) => Object.keys(step).every((k) => keys.includes(k));
const githubStep = (s) => {
  if (s.run !== undefined) return s.uses === undefined && s.shell === undefined ? scriptTasks(s.run) : [null];
  return GITHUB_ACTIONS.has(String(s.uses).replace(/@.*$/, '')) ? [] : [null];
};
const azureStep = (s) => {
  if (s.checkout !== undefined) return [];
  if (s.script !== undefined) return scriptTasks(s.script);
  const task = String(s.task).replace(/@.*$/, '');
  if (task === 'AzureCLI') return s.inputs?.scriptLocation === 'inlineScript' && s.inputs.scriptPath === undefined ? scriptTasks(s.inputs.inlineScript ?? '') : [null];
  return AZURE_TASKS.has(task) ? [] : [null];
};
const cloudBuildStep = (s) => {
  if (!only(s, 'name', 'entrypoint', 'args', 'env')) return [null];
  if (s.entrypoint === 'task') return Array.isArray(s.args) && s.env === undefined ? scriptTasks(`task ${s.args.join(' ')}`) : [null];
  const said = [String(s.name).replace(/@.*$/, ''), s.entrypoint, JSON.stringify(s.args), s.env && JSON.stringify(s.env)].filter(Boolean).join(' ');
  return CLOUD_BUILD_STEPS.some((x) => (typeof x === 'string' ? x === said : x.test(said))) ? [] : [null];
};

// What surrounds a call decides what it runs: a shell, a folder, a variable of the interpreter, the code
// that is checked out. So every key around a step and every variable has to be one of these.
const VARIABLES = new Set(['TAG', 'REPOSITORY', 'REGISTRY', 'REGISTRY_AUTH', 'SIGNING_KEY', 'PUBLIC_KEY_FILE', 'EVIDENCE_STORE', 'BUILDER_ID', 'BUILD_TRIGGER', 'RUN_URL',
  'COMMAND', 'CUT_KEY', 'GH_TOKEN', 'FORGE', 'STARTED_BY']); // the last five: the release workflow
// The only image in which tasks run. It is named by digest too, which another check asks for.
const TOOLS = 'ghcr.io/example/shop-ci-tools';
const toolsImage = (i) => (String(i).replace(/@.*$/, '') === TOOLS ? [] : [`image ${i ?? 'none'}`]);
// The inputs of the actions and tasks that are allowed. Artifacts go to out/ only: unpacked elsewhere they
// could replace the Taskfile and the scripts that Sign runs next to the key.
const INPUTS = {
  'actions/checkout': { 'fetch-depth': null, 'persist-credentials': null, ref: null, token: null },
  'actions/upload-artifact': { name: null, path: 'out/' },
  'actions/download-artifact': { name: null, path: 'out/' },
  'actions/create-github-app-token': { 'app-id': null, 'private-key': null, 'permission-contents': null, 'permission-pull-requests': null, 'permission-checks': null },
  'azure/login': { 'client-id': null, 'tenant-id': null, 'subscription-id': null },
  'google-github-actions/auth': { workload_identity_provider: null, service_account: null },
  PublishPipelineArtifact: { targetPath: 'out', artifact: null },
  DownloadPipelineArtifact: { targetPath: 'out', artifactName: null },
  AzureCLI: { azureSubscription: null, scriptType: 'bash', scriptLocation: null, inlineScript: null },
};
function inputs(name, given) {
  const want = INPUTS[name];
  if (!want) return []; // the step itself is reported already
  return [...others(given, ...Object.keys(want)), ...Object.entries(want).filter(([k, v]) => v !== null && given?.[k] !== v).map(([k]) => k)].map((k) => `${name} ${k}`);
}
const others = (o, ...keys) => Object.keys(o ?? {}).filter((k) => !keys.includes(k));
const variables = (o) => (Array.isArray(o) ? o.map((v) => (typeof v === 'string' ? v.split('=')[0] : v.name ?? Object.keys(v)[0])) : Object.keys(o ?? {})).filter((k) => !VARIABLES.has(k));
function githubSurroundings(text) {
  const w = parse(text);
  const found = [...others(w, 'name', 'on', 'true', 'permissions', 'concurrency', 'env', 'jobs'), ...variables(w.env)];
  for (const j of Object.values(w.jobs ?? {})) {
    found.push(...others(j, 'runs-on', 'needs', 'timeout-minutes', 'container', 'permissions', 'environment', 'env', 'steps', 'uses'), ...variables(j.env));
    if (typeof j.container === 'object') found.push(...others(j.container, 'image').map((k) => `container.${k}`));
    if (j.uses === undefined) found.push(...toolsImage(typeof j.container === 'object' ? j.container?.image : j.container));
    for (const s of j.steps ?? []) {
      found.push(...inputs(String(s.uses).replace(/@.*$/, ''), s.with));
      found.push(...(s.run !== undefined ? others(s, 'run', 'name', 'env') : others(s, 'uses', 'name', 'id', 'with')), ...variables(s.env));
      if (/^actions\/checkout@/.test(s.uses ?? '')) {
        // Only the release workflow, which starts by hand, names a commit: the head of main.
        if (s.with?.ref !== undefined && !(s.with.ref === 'main' && j.environment === 'cut-release')) found.push('checkout ref');
      }
    }
  }
  return found;
}
function azureSurroundings(text) {
  const p = parse(text);
  const found = [...others(p, 'name', 'trigger', 'pr', 'variables', 'jobs'), ...variables(p.variables)];
  for (const j of p.jobs ?? []) {
    found.push(...others(j, 'job', 'dependsOn', 'variables', 'timeoutInMinutes', 'pool', 'container', 'steps'), ...variables(j.variables));
    if (typeof j.container === 'object') found.push(...others(j.container, 'image').map((k) => `container.${k}`));
    found.push(...toolsImage(typeof j.container === 'object' ? j.container?.image : j.container));
    for (const s of j.steps ?? []) {
      found.push(...inputs(String(s.task).replace(/@.*$/, ''), s.inputs));
      found.push(...others(s, ...(s.checkout !== undefined ? ['checkout', 'fetchDepth', 'fetchTags', 'persistCredentials'] : s.script !== undefined ? ['script', 'displayName', 'env'] : ['task', 'displayName', 'inputs'])), ...variables(s.env));
      if (s.checkout !== undefined && s.checkout !== 'self') found.push(`checkout ${s.checkout}`);
    }
  }
  return found;
}
function cloudBuildSurroundings(text) {
  const b = parse(text);
  const steps = (b.steps ?? []).map((s) => JSON.stringify(s.args ?? ''));
  const record = steps.findIndex((s) => s.includes('builds describe'));
  const early = record >= 0 && steps.some((s, i) => i > record && s.includes('"storage","cp"'));
  return [...(early ? ['a copy of files after the record of the build'] : []), ...others(b.options, 'logging', 'requestedVerifyOption', 'env').map((k) => `options.${k}`), ...variables(b.options?.env),
    ...(b.steps ?? []).filter((s) => s.entrypoint === 'task').flatMap((s) => toolsImage(s.name))];
}

function githubJobs(text) {
  const w = parse(text);
  return Object.entries(w.jobs ?? {}).map(([name, j]) => {
    const steps = j.steps ?? [];
    const logins = steps.filter((s) => /^(azure\/login|google-github-actions\/auth)@/.test(s.uses ?? '')).map((s) => s.with['client-id'] ?? s.with.service_account);
    const environment = typeof j.environment === 'object' ? j.environment.name : j.environment;
    return {
      name, environment,
      identities: [...logins, ...(environment ? [`environment ${environment}`] : [])],
      logins,
      tasks: j.uses !== undefined ? [null] : steps.flatMap(githubStep),
      hasKey: KEY.test(JSON.stringify([w.env, j])),
      permissions: j.permissions ?? w.permissions,
      images: [typeof j.container === 'object' ? j.container.image : j.container, ...Object.values(j.services ?? {}).map((s) => s.image), ...steps.map((s) => s.uses).filter((u) => u?.startsWith('docker://'))].filter(Boolean),
      actions: [j.uses, ...steps.map((s) => s.uses)].filter((u) => u && !u.startsWith('docker://') && !u.startsWith('./')),
    };
  });
}

function azureJobs(text) {
  const p = parse(text);
  const jobs = p.jobs ?? (p.stages ?? []).flatMap((s) => s.jobs);
  return jobs.map((j) => {
    const steps = j.steps ?? [];
    const logins = steps.map((s) => s.inputs?.azureSubscription ?? s.inputs?.connectedServiceName).filter(Boolean);
    return {
      name: j.job, logins, identities: logins,
      tasks: j.template !== undefined ? [null] : steps.flatMap(azureStep),
      hasKey: KEY.test(JSON.stringify([p.variables, j])),
      images: [typeof j.container === 'object' ? j.container.image : j.container].filter(Boolean),
      azureTasks: steps.map((s) => s.task).filter(Boolean),
    };
  });
}

function cloudBuildJob(role, text) {
  const b = parse(text);
  const steps = b.steps ?? [];
  const logins = b.serviceAccount ? [b.serviceAccount] : [];
  return {
    name: role, logins, identities: logins,
    tasks: steps.flatMap(cloudBuildStep),
    hasKey: KEY.test(text.replace(/^\s*#.*$/gm, '')),
    images: steps.map((s) => s.name),
    pushes: b.images ?? [],
  };
}

// --- schemas ---------------------------------------------------------------------------------------
const schema = (name) => JSON.parse(readFileSync(new URL(`./schemas/${name}.json`, import.meta.url), 'utf8'));
const compiled = {};
function validate(key, make, value) {
  compiled[key] ??= new Ajv({ strict: false, allErrors: false, logger: false, validateFormats: false, unicodeRegExp: false }).compile(make());
  if (compiled[key](value)) return [];
  // An alternative that does not fit gives one error for each task of the schema: the deepest ones are
  // the useful ones, and the patterns of the task names are left out if something else is wrong.
  const errors = compiled[key].errors;
  const named = errors.filter((e) => e.keyword === 'additionalProperties' && e.params.additionalProperty !== 'task');
  const deepest = (list) => { const max = Math.max(...list.map((e) => e.instancePath.length)); return list.filter((e) => e.instancePath.length === max); };
  return [...new Set(deepest(named.length ? named : errors).map((e) => `${e.instancePath || '/'} ${e.message}${e.params.additionalProperty ? `: ${e.params.additionalProperty}` : ''}`))].slice(0, 5);
}

// Every scalar is read as text, as Azure Pipelines does. The schema knows a task by its major version
// only, so the rest of the full version is cut off for this check; that the version exists, it cannot say.
export function azureSchema(text) {
  const value = jsYaml.load(text, { schema: jsYaml.FAILSAFE_SCHEMA });
  const major = (v) => {
    if (Array.isArray(v)) return v.map(major);
    if (typeof v !== 'object' || v === null) return v;
    return Object.fromEntries(Object.entries(v).map(([k, x]) => [k, k === 'task' && typeof x === 'string' ? x.replace(/^(\w+@\d+)\.\d+\.\d+$/, '$1') : major(x)]));
  };
  return validate('azure', () => schema('azure-pipelines'), major(value));
}

// The public schema lets an unknown key pass. `strict` closes every object that lists its properties.
export function cloudBuildSchema(text, { strict = false } = {}) {
  const close = (s) => {
    if (Array.isArray(s)) return s.map(close);
    if (typeof s !== 'object' || s === null) return s;
    const c = Object.fromEntries(Object.entries(s).map(([k, v]) => [k, close(v)]));
    if (typeof s.properties === 'object' && !Array.isArray(s.properties) && s.additionalProperties === undefined && !s.patternProperties) c.additionalProperties = false;
    return c;
  };
  return validate(strict ? 'cloudBuildStrict' : 'cloudBuild', () => (strict ? close(schema('cloudbuild')) : schema('cloudbuild')), parse(text));
}

// --- the check -------------------------------------------------------------------------------------
export function problems(files) {
  const found = [];
  const say = (where, what) => found.push(`${where}: ${what}`);
  const taskfile = parse(files['Taskfile.yml']).tasks;
  const reach = (name, seen = new Set()) => { // a task and those it calls
    if (seen.has(name)) return seen;
    seen.add(name);
    const t = taskfile[name] ?? {};
    for (const c of [...(t.deps ?? []), ...(t.cmds ?? [])]) { const next = c?.task ?? (t.deps?.includes(c) ? c : null); if (next) reach(next, seen); }
    return seen;
  };

  const forges = {};
  const jobsOf = {};
  for (const [file, text] of Object.entries(files)) {
    if (file === 'Taskfile.yml') continue;
    const forge = file.startsWith('.github/') ? 'GitHub' : file.startsWith('azure') ? 'Azure Pipelines' : 'Cloud Build';
    let jobs;
    if (forge === 'GitHub') {
      jobs = githubJobs(text);
      if (/pull_request_target/.test(text.replace(/#.*$/gm, ''))) say(file, 'uses pull_request_target');
      for (const j of jobs) {
        if (j.permissions === undefined) say(file, `job ${j.name}: the permissions are not stated`);
        for (const a of j.actions) if (!/@[0-9a-f]{40}$/.test(a)) say(file, `${a} is not pinned by full commit SHA`);
      }
    } else if (forge === 'Azure Pipelines') {
      for (const e of azureSchema(text)) say(file, `schema: ${e}`);
      jobs = azureJobs(text);
      for (const t of jobs.flatMap((j) => j.azureTasks)) if (!/@\d+\.\d+\.\d+$/.test(t)) say(file, `${t} is not a full version`);
    } else {
      for (const e of cloudBuildSchema(text, { strict: true })) say(file, `schema: ${e}`);
      jobs = [cloudBuildJob(file.replace(/^.*\/|\.yaml$/g, ''), text)];
    }
    const around = { GitHub: githubSurroundings, 'Azure Pipelines': azureSurroundings, 'Cloud Build': cloudBuildSurroundings }[forge](text);
    for (const k of new Set(around)) say(file, `${k} is not expected here: it changes what a task runs`);
    for (const j of jobs) {
      for (const i of j.images) if (!/@sha256:[0-9a-f]{64}$/.test(i)) say(file, `${i} is not named by digest`);
      if (j.tasks.includes(null)) say(file, `job ${j.name} calls something else than a task`);
      for (const t of j.tasks) if (t && !taskfile[t]) say(file, `${t} is not in the Taskfile`);
    }
    jobsOf[file] = jobs;
    if ([GITHUB, AZURE].includes(file) || ROLES.some((r) => file === cloudBuild(r))) (forges[forge] ??= []).push(...jobs);
  }

  for (const file of PULL_REQUESTS) {
    const text = files[file];
    for (const j of jobsOf[file]) {
      // On Cloud Build a build always has an account: the wrapper names one of its own.
      const account = file.startsWith('cloudbuild') ? Object.values(forges['Cloud Build']).some((o) => o.logins[0] === j.logins[0]) || !j.logins.length : j.identities.length > 0;
      const rights = j.permissions && JSON.stringify(j.permissions) !== '{"contents":"read"}' && JSON.stringify(j.permissions) !== '{}';
      if (account || rights || j.hasKey || j.pushes?.length || /secrets[.[]|secretEnv|availableSecrets|\bgroup:/.test(text) || j.tasks.some((t) => /push|sign|store|login/.test(t))) say(file, 'a pull request may have no identity, secret or right to push');
    }
  }

  for (const [forge, jobs] of Object.entries(forges)) {
    const by = Object.fromEntries(jobs.map((j) => [j.name, j]));
    if (jobs.length !== ROLES.length || ROLES.some((r) => !by[r])) { say(forge, `the jobs are ${jobs.map((j) => j.name)}, not ${ROLES}`); continue; }
    for (const j of jobs) {
      if (!j.logins.length) say(forge, `${j.name} has no identity of its own`);
      if (j.name !== 'sign' && j.hasKey) say(forge, `the address of the key is outside Sign, in ${j.name}`);
      for (const o of jobs) if (o.name > j.name) for (const i of j.identities) if (o.identities.includes(i)) say(forge, `${j.name} and ${o.name} have the same identity, ${i}`);
    }
    if (!by.sign.hasKey) say(forge, 'Sign has no address of the key');
    if (forge === 'GitHub') for (const j of jobs) if (!j.environment) say(forge, `${j.name} has no environment, so its token looks like that of every other job without one`);
    for (const t of by.sign.tasks.filter(Boolean)) for (const r of reach(t)) if (!SIGN_TASKS.has(r)) say(forge, `Sign calls ${t}${r === t ? '' : `, which calls ${r}`}: not one of its tasks`);
  }

  // The same tasks in the same order. On Cloud Build the push is the field `images`, and the hand-over
  // comes from the record of the build.
  const services = parse(files['Taskfile.yml']).env.SERVICES.split(' ');
  const sequence = (forge, role) => forges[forge]?.find((j) => j.name === role)?.tasks ?? [];
  for (const role of ROLES) {
    const want = sequence('GitHub', role).join(' ');
    for (const forge of ['Azure Pipelines', 'Cloud Build']) {
      let tasks = sequence(forge, role);
      if (forge === 'Cloud Build') {
        tasks = tasks.map((t) => (t === 'handover:from-cloud-build' ? 'handover:verify' : t));
        if (role === 'build') {
          const pushes = forges[forge].find((j) => j.name === role)?.pushes ?? [];
          if (services.every((s) => pushes.some((p) => p.endsWith(`/shop/${s}:$TAG_NAME`))) && pushes.length === services.length) tasks = [...tasks, 'product:push'];
          else say(forge, `Build does not list the images of ${services.join(' and ')} under images`);
        }
      }
      if (tasks.join(' ') !== want) say(forge, `${role[0].toUpperCase()}${role.slice(1)} does not call the same tasks in the same order as GitHub: ${tasks.join(' ')} / ${want}`);
    }
  }
  return found;
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  const found = problems(load(process.argv[2]));
  for (const p of found) console.error(p);
  if (found.length) process.exitCode = 1;
  else console.log('wrappers: pins, identities, schemas and order of the tasks are right');
}
