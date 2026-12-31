// C2 to C5 of `task pipelines:check`: the wrappers of the three forges as they are (control), then one
// planted fault at a time.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { existsSync, mkdtempSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { azureSchema, cloudBuildSchema, load, problems } from './wrappers.mjs';
import { PRODUCT } from './testkit.mjs';

const GH = '.github/workflows/release.yml';
const GH_PR = '.github/workflows/pull-request.yml';
const AZ = 'azure-pipelines/release.yml';
const CB = (job) => `cloudbuild/${job}.yaml`;
const files = load(PRODUCT);
const edit = (file, from, to) => {
  assert.ok(files[file].includes(from), `${file} does not contain: ${from}`);
  return { ...files, [file]: files[file].replace(from, to) };
};
const refused = (changed, why) => {
  const found = problems(changed);
  assert.ok(found.some((p) => why.test(p)), `expected ${why}, found:\n${found.join('\n') || 'nothing'}`);
};
const sha = /actions\/checkout@[0-9a-f]{40}/.exec(files[GH])[0];
const image = /ghcr\.io\/example\/shop-ci-tools@sha256:[0-9a-f]{64}/.exec(files[GH])[0];
const section = (text, from, to) => text.slice(text.indexOf(from), to ? text.indexOf(to) : undefined);

test('C2 to C5 control: the wrappers as they are have no problem', () => assert.deepEqual(problems(files), []));

for (const [what, file, from, to, why] of [
  ['an action by tag', GH, sha, 'actions/checkout@v7', /by full commit SHA/],
  ['an action by a short SHA', GH, sha, sha.slice(0, -30), /by full commit SHA/],
  ['a job image by tag', GH, image, 'ghcr.io/example/shop-ci-tools:1', /by digest/],
  ['an image by tag on Azure Pipelines', AZ, image, 'ghcr.io/example/shop-ci-tools:1', /by digest/],
  ['a builder by tag on Cloud Build', CB('build'), image, 'ghcr.io/example/shop-ci-tools:1', /by digest/],
  ['an Azure task by major version', AZ, /AzureCLI@[0-9.]+/.exec(files[AZ])[0], 'AzureCLI@2', /full version/],
  ['pull_request_target', GH_PR, 'pull_request:', 'pull_request_target:', /pull_request_target/],
  ['permissions left to the default', GH_PR, 'permissions:\n  contents: read\n', '', /permissions/],
  ['a pull request that may ask for an identity', GH_PR, 'contents: read', 'contents: read\n  id-token: write', /pull request/],
  ['a secret in a pull request', GH_PR, 'run: task product:test', 'run: task product:test\n        env:\n          T: ${{ secrets.T }}', /pull request/],
  ['logic in a wrapper', GH, 'run: task product:test', 'run: npm test', /calls something else than a task/],
  ['an expression in a script', GH, 'run: task product:test', 'run: task product:test ${{ github.ref_name }}', /calls something else than a task/],
]) test(`C2 refuses ${what}`, () => refused(edit(file, from, to), why));

// A step that is not a call of a task has to be one of the few that wrappers.mjs names. Anything else is
// reported, whatever form the forge gives it.
const AZ_STEP = '      - script: task product:test\n';
const CB_STEP = `  - name: ${image}\n    entrypoint: task\n`;
for (const [what, file, from, to] of [
  ['another action, pinned', GH, '      - run: task product:test\n', `      - uses: someone/action@${'a'.repeat(40)}\n      - run: task product:test\n`],
  ['a local action', GH, '      - run: task product:test\n', '      - uses: ./.github/actions/x\n      - run: task product:test\n'],
  ['an action in an image', GH, '      - run: task product:test\n', `      - uses: docker://${image}\n      - run: task product:test\n`],
  ['a job that is a reusable workflow', GH, '\n  check:\n    needs: build\n', `\n  extra:\n    permissions: {}\n    uses: someone/x/.github/workflows/y.yml@${'a'.repeat(40)}\n  check:\n    needs: build\n`],
  ['a Bash task with its script in the inputs', AZ, AZ_STEP, `      - task: Bash@3.227.0\n        inputs: {targetType: inline, script: npm test}\n${AZ_STEP}`],
  ['an Azure CLI step with a script file', AZ, 'scriptLocation: inlineScript', 'scriptLocation: scriptPath\n          scriptPath: x.sh'],
  ['a step template', AZ, AZ_STEP, `      - template: x.yml\n${AZ_STEP}`],
  ['another task', AZ, AZ_STEP, `      - task: Npm@1.250.0\n        inputs: {command: install}\n${AZ_STEP}`],
  ['a step with a script on Cloud Build', CB('build'), CB_STEP, `  - name: ${image}\n    script: npm test\n${CB_STEP}`],
  ['a step with another entrypoint on Cloud Build', CB('build'), CB_STEP, `  - name: ${image}\n    entrypoint: bash\n    args: [-c, npm test]\n${CB_STEP}`],
  ['a step without an entrypoint on Cloud Build', CB('sign'), CB_STEP, `  - name: ${image}\n    args: [npm, test]\n${CB_STEP}`],
  ['more in an allowed step of Cloud Build', CB('sign'), 'mkdir -p out && gcloud', 'mkdir -p out && npm test && gcloud'],
]) test(`C2 refuses ${what}`, () => refused(edit(file, from, to), /something else than a task/));

// What surrounds a call decides what it runs: the shell, the folder, the variables, the code checked out.
const RUN = '      - run: task chart:push\n';
for (const [what, file, from, to] of [
  ['a shell of its own for every step', GH, '\nenv:\n', '\ndefaults: {run: {shell: "x {0}"}}\nenv:\n'],
  ['a shell of its own for a job', GH, '    environment: sign-release\n', '    environment: sign-release\n    defaults: {run: {working-directory: x}}\n'],
  ['a shell of its own for a step', GH, RUN, `${RUN}        shell: "x {0}"\n`],
  ['another folder', GH, RUN, `${RUN}        working-directory: x\n`],
  ['a variable that changes the interpreter, in a step', GH, RUN, `${RUN}        env: {NODE_OPTIONS: --require=./x.cjs}\n`],
  ['the same for a job', GH, '      SIGNING_KEY: ', '      NODE_OPTIONS: --require=./x.cjs\n      SIGNING_KEY: '],
  ['the same for the workflow', GH, '\nenv:\n', '\nenv:\n  BASH_ENV: x.sh\n'],
  ['the code of another repository', GH, '          persist-credentials: false\n', '          persist-credentials: false\n          repository: someone/x\n'],
  ['another commit', GH, '          persist-credentials: false\n', '          persist-credentials: false\n          ref: main\n'],
  ['an artifact unpacked over the scripts', GH, 'name: check\n          path: out/\n      - run: task tag:verify', 'name: check\n          path: .\n      - run: task tag:verify'],
  ['an artifact of another run', GH, 'name: check\n          path: out/\n      - run: task tag:verify', 'name: check\n          run-id: 1\n          path: out/\n      - run: task tag:verify'],
  ['another option of the sign-in', GH, '          client-id: ${{ vars.AZURE_CLIENT_ID_SIGN }}\n', '          client-id: ${{ vars.AZURE_CLIENT_ID_SIGN }}\n          creds: x\n'],
  ['an artifact unpacked over the scripts on Azure Pipelines', AZ, 'artifactName: check\n          targetPath: out', 'artifactName: check\n          targetPath: .'],
  ['an artifact of another run on Azure Pipelines', AZ, 'artifactName: check\n', 'artifactName: check\n          buildType: specific\n'],
  ['another image for a job, by digest', GH, image, `ghcr.io/example/other@sha256:${'0'.repeat(64)}`],
  ['another image for a job on Azure Pipelines', AZ, image, `ghcr.io/example/other@sha256:${'0'.repeat(64)}`],
  ['another builder for the tasks on Cloud Build', CB('sign'), image, `ghcr.io/example/other@sha256:${'0'.repeat(64)}`],
  ['a job without an image, on what the runner has', GH, `    container: ${image}\n`, ''],
  ['another folder on Azure Pipelines', AZ, AZ_STEP, `${AZ_STEP}        workingDirectory: x\n`],
  ['another folder in an Azure CLI step', AZ, 'scriptType: bash', 'scriptType: bash\n          workingDirectory: x'],
  ['a variable that changes the interpreter, on Azure Pipelines', AZ, '\nvariables:\n', '\nvariables:\n  NODE_OPTIONS: --require=./x.cjs\n'],
  ['the code of another repository on Azure Pipelines', AZ, 'checkout: self', 'checkout: other'],
  ['a variable that changes the interpreter, on Cloud Build', CB('sign'), '\n  env:\n', '\n  env:\n    - NODE_OPTIONS=--require=./x.cjs\n'],
]) test(`C2 refuses ${what}`, () => refused(edit(file, from, to), /changes what a task runs/));

// Cloud Build puts a substitution into the text of a step before the shell reads it, and those of Check and
// Sign come from a message. So no script may hold one: the value goes through the step's environment.
test('C2 no script of Cloud Build holds a substitution', () => {
  for (const job of ['build', 'check', 'sign']) {
    const old = files[CB(job)].replace(/    env: \[RECORD_ID=\$_BUILD_ID\]\n/, '').replace(/      - .*builds describe.*\n/, `      - mkdir -p out && gcloud builds describe "$_BUILD_ID" --format=json > out/build-record.json\n`);
    if (old !== files[CB(job)]) refused({ ...files, [CB(job)]: old }, /something else than a task|substitution/);
  }
  const at = '    env: [RECORD_ID=$_BUILD_ID]\n';
  refused(edit(CB('sign'), at, '    env: [RECORD_ID=$_BUILD_ID, NODE_OPTIONS=x]\n'), /something else than a task/);
  refused(edit(CB('sign'), '|| exit 1; ', '; '), /something else than a task/);
});
test('C2 the record of the build is read after the files of the job before, which could hold another one', () => {
  for (const job of ['check', 'sign']) {
    const text = files[CB(job)];
    const steps = text.slice(text.indexOf('steps:\n') + 7).split(/(?=^  - name: )/m).filter((x) => x.startsWith('  - name: '));
    refused({ ...files, [CB(job)]: text.replace(steps[0] + steps[1], steps[1] + steps[0]) }, /record of the build/);
  }
});
// What the shell of that step does with a hostile id: `$$` is Cloud Build's way to write `$`.
test('C2 the step that reads the build record accepts an id and nothing else', () => {
  for (const job of ['check', 'sign']) {
    const script = /- '(\[\[.*builds describe.*)'\n/.exec(files[CB(job)])[1].replaceAll('$$', '$');
    const dir = mkdtempSync(join(tmpdir(), 'cb-'));
    try {
      writeFileSync(join(dir, 'gcloud'), '#!/bin/sh\necho "$3" > called\n', { mode: 0o755 });
      const run = (id) => { rmSync(join(dir, 'called'), { force: true }); const { status } = spawnSync('bash', ['-c', script], { cwd: dir, env: { PATH: `${dir}:${process.env.PATH}`, RECORD_ID: id } }); return [status, existsSync(join(dir, 'called')) ? readFileSync(join(dir, 'called'), 'utf8').trim() : null, readdirSync(dir).includes('owned')]; };
      const id = '0a1b2c3d-1111-2222-3333-444455556666';
      assert.deepEqual(run(id), [0, id, false]);
      for (const bad of ['"; touch owned; "', '$(touch owned)', `${id}; touch owned`, `${id}\ntouch owned`, '--help', '']) assert.deepEqual(run(bad), [1, null, false], bad);
    } finally { rmSync(dir, { recursive: true, force: true }); }
  }
});

test('C2 control: Build holds an identity of its own towards the registry', () => {
  for (const f of [GH, AZ, CB('build')]) assert.match(files[f], /build/i);
  assert.match(section(files[GH], '\n  build:', '\n  check:'), /client-id: .*BUILD/);
});
for (const [what, file, from, to, why] of [
  ["Build with Sign's identity, on GitHub", GH, 'AZURE_CLIENT_ID_BUILD', 'AZURE_CLIENT_ID_SIGN', /same identity/],
  ["Build in Sign's environment, on GitHub", GH, 'environment: build-release', 'environment: sign-release', /same identity/],
  ['Build without an environment, on GitHub', GH, '    environment: build-release\n', '', /build has no environment/],
  ['Check without an environment, on GitHub', GH, '    environment: check-release\n', '', /check has no environment/],
  ["Build with Sign's service connection, on Azure Pipelines", AZ, 'azureSubscription: shop-build', 'azureSubscription: shop-sign', /same identity/],
  ["Build with Sign's service account, on Cloud Build", CB('build'), 'shop-build@', 'shop-sign@', /same identity/],
  ['no service account, so the default one, on Cloud Build', CB('check'), /serviceAccount: .*\n/.exec(files[CB('check')])[0], '', /no identity/],
  ['Sign without an environment, on GitHub', GH, '    environment: sign-release\n', '', /environment/],
  ["the key's address in Build", GH, 'run: task product:build', 'run: task product:build\n        env:\n          SIGNING_KEY: ${{ vars.SIGNING_KEY }}', /key.*outside Sign/],
  ["the key's address for every job", GH, '\nenv:\n', '\nenv:\n  SIGNING_KEY: azurekms://shop.vault.azure.net/release\n', /key.*outside Sign/],
  ["the key's address in Check, on Cloud Build", CB('check'), 'ONLY\n  env:\n', 'ONLY\n  env:\n    - K=gcpkms://projects/x\n', /key.*outside Sign/],
  ['tests in Sign', GH, 'run: task chart:push', 'run: task product:test', /Sign.*product:test/],
  ['an image pushed by Sign', AZ, 'task chart:push', 'task product:push', /Sign.*product:push/],
]) test(`C2 refuses ${what}`, () => refused(edit(file, from, to), why));

test('C2 refuses a task of Sign that calls a task of the product', () => {
  const at = '  chart:push:\n';
  refused(edit('Taskfile.yml', at, `${at}    deps: [product:build]\n`), /Sign.*chart:push.*product:build/);
});

test('C3 the Azure Pipelines files pass the generic schema; a wrong key does not', () => {
  assert.deepEqual(azureSchema(files[AZ]), []);
  assert.notDeepEqual(azureSchema(files[AZ].replace('dependsOn:', 'dependOn:')), []);
  assert.notDeepEqual(azureSchema(files[AZ].replace(/AzureCLI@[0-9.]+/, 'AzureCLl@2.0.0')), []);
  refused(edit(AZ, 'dependsOn:', 'dependOn:'), /azure-pipelines\/release\.yml.*schema/);
});

test('C4 a misspelt key passes the public schema of Cloud Build and is found by the check on unknown keys', () => {
  const bad = files[CB('sign')].replace('serviceAccount:', 'serviceAcount:');
  assert.deepEqual(cloudBuildSchema(bad), []);
  assert.notDeepEqual(cloudBuildSchema(bad, { strict: true }), []);
  refused({ ...files, [CB('sign')]: bad }, /serviceAcount/);
  assert.notDeepEqual(cloudBuildSchema(files[CB('sign')].replace('steps:', 'stages:')), []);
  refused(edit(CB('sign'), 'entrypoint:', 'entripoint:'), /entripoint/);
});

test('C5 refuses wrappers that do not call the same tasks in the same order', () => {
  refused(edit(GH, 'run: task check:scan', 'run: task check:sbom'), /Check.*same tasks/);
  refused(edit(AZ, 'task tag:verify', 'task handover:verify'), /same tasks/);
  refused(edit(CB('check'), '- check:scan\n', ''), /Check.*same tasks/);
  const swapped = files[GH].replace('task check:sbom', 'task X').replace('task check:scan', 'task check:sbom').replace('task X', 'task check:scan');
  refused({ ...files, [GH]: swapped }, /same tasks/);
});
test('C5 the push may be missing on Cloud Build only, and only if the wrapper lists the images', () => {
  refused(edit(CB('build'), /images:\n(  - .*\n)+/.exec(files[CB('build')])[0], ''), /images/);
  refused(edit(GH, 'run: task product:push', 'run: task product:build'), /same tasks/);
});
test('refuses a wrapper that calls a task that does not exist', () => refused(edit('Taskfile.yml', '  check:scan:\n', '  check:scam:\n'), /check:scan.*not in the Taskfile/));
