// Tests of checks.mjs and of the product repository's gate (M1 to M5). Each test copies repos/ to a
// throwaway folder, plants one fault and expects the assertion that names it; the paired control
// makes a similar change that has to be accepted.
import { after, test } from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import {
  cpSync, mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync, symlinkSync, writeFileSync,
} from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { runChecks } from './checks.mjs';

const REPOS = fileURLToPath(new URL('./repos', import.meta.url));
const tmp = realpathSync(mkdtempSync(join(tmpdir(), 'multirepo-')));
after(() => rmSync(tmp, { recursive: true, force: true }));

let copies = 0;
function sample() {
  const dir = join(tmp, `c${(copies += 1)}`);
  cpSync(REPOS, dir, { recursive: true });
  return {
    dir,
    write(file, text) {
      mkdirSync(dirname(join(dir, file)), { recursive: true });
      writeFileSync(join(dir, file), text);
    },
    // Fails when the text to replace is not there, so a fault is never silently not planted.
    edit(file, from, to) {
      const before = readFileSync(join(dir, file), 'utf8');
      assert.ok(before.includes(from), `${file} does not contain ${from}`);
      writeFileSync(join(dir, file), before.replace(from, to));
    },
    remove: (file) => rmSync(join(dir, file), { recursive: true }),
    link: (target, file) => symlinkSync(target, join(dir, file)),
  };
}

function refused(id, name, problem, plant) {
  test(`${id} refuses ${name}`, () => {
    const s = sample();
    plant(s);
    const found = runChecks(s.dir)[id];
    assert.ok(found.some((p) => problem.test(p)), `expected ${problem} in ${JSON.stringify(found)}`);
  });
}
function accepted(name, plant) {
  test(`control: accepts ${name}`, () => {
    const s = sample();
    plant(s);
    assert.deepEqual(runChecks(s.dir), { M1: [], M2: [], M3: [], M4: [], M5: [] });
  });
}

accepted('the skeleton as it is', () => {});

// --- M1: the manifest of a build --------------------------------------------------------------

const BUILD = 'shop-umbrella/builds/1.4.1.yaml';
for (const range of ['^2.3.1', '~2.3.1', '2.3', '2.x', 'latest', '">=2.3.1"']) {
  refused('M1', `the version ${range}`, /notify: version .* is not exact/, (s) => s.edit(BUILD, 'version: 2.3.1', `version: ${range}`));
}
refused('M1', 'a build without one of the components', /component notify is missing/, (s) =>
  s.edit(BUILD, /  - name: notify[\s\S]*$/.exec(readFileSync(join(REPOS, BUILD), 'utf8'))[0], ''));
refused('M1', 'an unknown repository', /repository shop-mail does not exist/, (s) => s.edit(BUILD, 'repository: shop-notify', 'repository: shop-mail'));
refused('M1', 'an existing repository that does not hold the component', /notify: .* is in shop-notify, not in shop$/, (s) =>
  s.edit(BUILD, 'repository: shop-notify', 'repository: shop'));
refused('M1', 'a branch name in place of a commit', /notify: commit main is not a full commit id/, (s) => {
  s.edit(BUILD, /commit: ([0-9a-f]{40})\n*$/.exec(readFileSync(join(REPOS, BUILD), 'utf8'))[1], 'main');
});
refused('M1', 'a component that the product does not list', /component billing is not a component of shop/, (s) =>
  s.edit(BUILD, 'name: notify', 'name: billing'));
refused('M1', 'a file whose name is not its build', /names build 1\.4\.1/, (s) => {
  s.write('shop-umbrella/builds/1.4.2.yaml', readFileSync(join(REPOS, BUILD), 'utf8'));
});
refused('M1', 'two versions of one internal library in a build', /@example\/contracts: .*3\.0\.0.*3\.1\.0|@example\/contracts: .*3\.1\.0.*3\.0\.0/, (s) =>
  s.edit('shop-notify/package.json', '"@example/contracts": "3.1.0"', '"@example/contracts": "3.0.0"'));
refused('M1', 'a second version that comes in through a product library', /@example\/contracts: .*3\.0\.0/, (s) =>
  s.edit('shop/libs/pricing/package.json', '"private": true', '"private": true,\n  "dependencies": { "@example/contracts": "3.0.0" }'));
refused('M1', 'a component that is listed twice', /component notify is listed twice/, (s) => {
  const text = readFileSync(join(REPOS, BUILD), 'utf8');
  s.write(BUILD, text + text.slice(text.indexOf('  - name: notify')));
});
refused('M1', 'a build of another release', /not a build of release 1\.5/, (s) => s.edit(BUILD, 'release: "1.4"', 'release: "1.5"'));
refused('M1', 'an umbrella without a build', /no build manifest/, (s) => {
  s.remove('shop-umbrella/builds');
  mkdirSync(join(s.dir, 'shop-umbrella/builds'));
});
refused('M1', 'a manifest that cannot be read', /cannot check/, (s) => s.write(BUILD, 'components: [\n'));
accepted('the same new version of the internal library in every component', (s) => {
  for (const f of ['shop/components/orders/package.json', 'shop-notify/package.json']) {
    s.edit(f, '"@example/contracts": "3.1.0"', '"@example/contracts": "3.2.0"');
  }
});
accepted('two versions of a public package: the rule is for internal libraries', (s) => {
  s.edit('shop-notify/package.json', '"@example/contracts": "3.1.0"', '"@example/contracts": "3.1.0", "left-pad": "1.0.0"');
  s.edit('shop/components/orders/package.json', '"@example/contracts": "3.1.0"', '"@example/contracts": "3.1.0", "left-pad": "1.3.0"');
});

// --- M2: no reference across repositories -----------------------------------------------------

refused('M2', 'a ../ path into another repository', /shop-notify\/build\.sh: .*lib-contracts.* leaves the repository/, (s) =>
  s.write('shop-notify/build.sh', 'cp -R ../lib-contracts/src .\n'));
refused('M2', 'a ..\\ path into another repository', /orders\/orders\.csproj: .* leaves the repository/, (s) =>
  s.write('shop/components/orders/orders.csproj', '<ProjectReference Include="..\\..\\..\\lib-contracts\\c.csproj" />\n'));
refused('M2', 'a ../ path that first goes down and then leaves', /leaves the repository/, (s) =>
  s.write('shop/components/orders/x.sh', '. ./a/../../../../shop-notify/x.sh\n'));
refused('M2', 'a library of another repository taken from its folder', /contracts.*not an exact version/, (s) =>
  s.edit('shop-notify/package.json', '"@example/contracts": "3.1.0"', '"@example/contracts": "file:../lib-contracts"'));
refused('M2', 'a library of another repository by range', /contracts.*not an exact version/, (s) =>
  s.edit('shop-notify/package.json', '"@example/contracts": "3.1.0"', '"@example/contracts": "^3.1.0"'));
refused('M2', 'a .gitmodules', /shop\/\.gitmodules/, (s) => s.write('shop/.gitmodules', '[submodule "x"]\n'));
refused('M2', 'a symbolic link into another repository', /shop\/contracts: .*leaves the repository/, (s) =>
  s.link('../lib-contracts', 'shop/contracts'));
accepted('a ../ path that stays inside the repository', (s) =>
  s.write('shop/components/orders/x.sh', '. ../../libs/pricing/x.sh\ngit diff main..HEAD\n'));

// --- M3: owners -------------------------------------------------------------------------------

const OWNERS = 'shop/.github/CODEOWNERS';
const component = (s, name) => {
  s.write(`shop/components/${name}/package.json`, `{ "name": "@shop/${name}", "private": true }\n`);
  s.edit('shop/components.json', '"components": [', `"components": [\n    { "name": "${name}", "path": "components/${name}" },`);
  s.edit(BUILD, 'components:\n', `components:\n  - name: ${name}\n    repository: shop\n    version: 1.4.1\n    commit: ${'a'.repeat(40)}\n`);
  s.edit('shop-umbrella/builds/1.4.0.yaml', 'components:\n', `components:\n  - name: ${name}\n    repository: shop\n    version: 1.4.0\n    commit: ${'b'.repeat(40)}\n`);
};
refused('M3', 'a component folder without an owner', /components\/billing\/package\.json has no owner/, (s) => component(s, 'billing'));
refused('M3', 'a later line that takes the owner away', /components\/orders\/package\.json has no owner/, (s) =>
  s.write(OWNERS, `${readFileSync(join(REPOS, OWNERS), 'utf8')}/components/orders/\n`));
refused('M3', 'a later line that takes the owner of one file away', /components\/orders\/package\.json has no owner/, (s) =>
  s.write(OWNERS, `${readFileSync(join(REPOS, OWNERS), 'utf8')}/components/orders/package.json\n`));
refused('M3', 'a line that GitHub would skip', /CODEOWNERS:\d+: owner "orders-team"/, (s) => s.edit(OWNERS, '@example-org/orders', 'orders-team'));
accepted('a new component folder with an owner', (s) => {
  component(s, 'billing');
  s.write(OWNERS, `${readFileSync(join(REPOS, OWNERS), 'utf8')}/components/billing/ @example-org/billing\n`);
});
accepted('an ownerless line that a later line overrides', (s) =>
  s.write(OWNERS, `/components/orders/\n${readFileSync(join(REPOS, OWNERS), 'utf8')}`));

// --- M4: the selection and the gate -----------------------------------------------------------

// The job writes the component it runs for; "fail" as an argument makes it fail for that component.
const JOB = "const n = JSON.parse(require('fs').readFileSync('package.json')).name; console.log('ran', n); process.exit(n === process.argv[1] ? 1 : 0)";
function gate(s, changed, failing = '') {
  s.write('changed.txt', changed.map((c) => `${c}\n`).join(''));
  const p = spawnSync(process.execPath, [join(s.dir, 'shop/ci/gate.mjs'), join(s.dir, 'changed.txt'), '--', process.execPath, '-e', JOB, failing], { encoding: 'utf8' });
  return { status: p.status, ran: [...p.stdout.matchAll(/^ran @shop\/(.*)$/gm)].map((m) => m[1]), out: p.stdout + p.stderr };
}
function selects(name, changed, ran, plant = () => {}) {
  test(`M4 selects ${name}`, () => {
    const s = sample();
    plant(s);
    const r = gate(s, changed);
    assert.deepEqual(r.ran, ran, r.out);
    assert.equal(r.status, 0, r.out);
  });
}
const onlyOrdersUsesPricing = (s) =>
  s.edit('shop/components/storefront/package.json', '"@shop/pricing": "file:../../libs/pricing"', '"left-pad": "1.3.0"');
selects('only the component that changed', ['components/orders/src/a.mjs'], ['orders']);
selects('every component that uses a changed library', ['libs/pricing/a.mjs'], ['orders', 'storefront']);
selects('no component that does not use the changed library', ['libs/pricing/a.mjs'], ['orders'], onlyOrdersUsesPricing);
selects('a component that uses the library through another library', ['libs/money/a.mjs'], ['orders'], (s) => {
  onlyOrdersUsesPricing(s);
  s.write('shop/libs/money/package.json', '{ "name": "@shop/money", "private": true }\n');
  s.edit('shop/libs/pricing/package.json', '"private": true', '"private": true,\n  "dependencies": { "@shop/money": "file:../money" }');
});
selects('a library that is referenced by version and resolved in the workspace', ['libs/pricing/a.mjs'], ['orders', 'storefront'], (s) =>
  s.edit('shop/components/orders/package.json', '"file:../../libs/pricing"', '"*"'));
selects('nothing for documentation, and reports success', ['README.md', 'docs/how.txt', 'components/orders/README.md'], []);
selects('the component when documentation changed with it', ['README.md', 'components/orders/a.mjs'], ['orders']);
selects('everything for a file that belongs to no component', ['package.json'], ['orders', 'storefront']);
selects('everything for a folder whose name only starts like a component', ['components/orders-old/a.mjs'], ['orders', 'storefront']);

test('M4: a failing component fails the gate, and the others still run', () => {
  const r = gate(sample(), ['libs/pricing/a.mjs'], '@shop/orders');
  assert.equal(r.status, 1, r.out);
  assert.deepEqual(r.ran, ['orders', 'storefront']);
});
function detectionFails(name, plant, changed = ['README.md']) {
  test(`M4: the gate fails when the detection fails: ${name}`, () => {
    const s = sample();
    plant(s);
    const r = gate(s, changed);
    assert.equal(r.status, 2, r.out);
    assert.match(r.out, /detection failed/);
    assert.deepEqual(r.ran, []);
  });
}
detectionFails('an empty list of changes', () => {}, []);
detectionFails('a path outside the repository', () => {}, ['../shop-notify/a.mjs']);
detectionFails('an absolute path', () => {}, ['/shop/components/orders/a.mjs']);
detectionFails('an unreadable components file', (s) => s.write('shop/components.json', '{'));
detectionFails('a component without its folder', (s) => s.remove('shop/components/orders'));
detectionFails('a component folder that is not listed', (s) => s.write('shop/components/billing/package.json', '{ "name": "@shop/billing" }'));
detectionFails('a dependency on a folder that is no known package', (s) =>
  s.edit('shop/components/orders/package.json', '"@shop/pricing": "file:../../libs/pricing"', '"@shop/other": "file:../../libs/other"'));
test('M4: the gate fails when there is no list of changes', () => {
  const s = sample();
  const p = spawnSync(process.execPath, [join(s.dir, 'shop/ci/gate.mjs'), join(s.dir, 'none.txt'), '--', 'true'], { encoding: 'utf8' });
  assert.equal(p.status, 2, p.stderr);
});
test('M4: the gate fails when the job cannot start', () => {
  const s = sample();
  s.write('changed.txt', 'components/orders/a.mjs\n');
  const p = spawnSync(process.execPath, [join(s.dir, 'shop/ci/gate.mjs'), join(s.dir, 'changed.txt'), '--', 'no-such-command-here'], { encoding: 'utf8' });
  assert.equal(p.status, 1, p.stderr);
  assert.match(p.stderr, /orders failed: the job cannot start/);
});
refused('M4', 'a component folder that the components file does not list', /components\/billing/, (s) =>
  s.write('shop/components/billing/package.json', '{ "name": "@shop/billing" }'));

// --- M5: the environments and the tenants -----------------------------------------------------

const PROD = 'shop-environments/environments/prod';
refused('M5', 'one version for an environment where tenants run the application', /prod\/shop\.yaml: .*version/, (s) =>
  s.edit(`${PROD}/shop.yaml`, 'application: shop\n', 'application: shop\nversion: 1.4.1\n'));
refused('M5', 'the same as a nested image tag', /prod\/shop\.yaml: .*configuration\.image\.tag/, (s) =>
  s.edit(`${PROD}/shop.yaml`, 'configuration:\n', 'configuration:\n  image:\n    tag: 1.4.1\n'));
refused('M5', 'an environment that is a file', /environments\/staging\.yaml is not a folder/, (s) =>
  s.write('shop-environments/environments/staging.yaml', 'tenants: true\n'));
refused('M5', 'an environment that does not say if tenants run in it', /environments\/staging: /, (s) =>
  s.write('shop-environments/environments/staging/shop.yaml', 'application: shop\n'));
refused('M5', 'a file for an application that is not declared', /application billing is not declared/, (s) =>
  s.write(`${PROD}/billing.yaml`, 'application: billing\nversion: 1.0.0\n'));
refused('M5', 'a tenant file', /tenants\/acme\.yaml/, (s) => s.write('tenants/acme.yaml', 'id: acme\n'));
refused('M5', 'a pattern in place of one tenant', /prod\/all\.yaml: version/, (s) =>
  s.write(`${PROD}/all.yaml`, 'application: shop\ntenant: "*"\nversion: 1.4.1\n'));
refused('M5', 'a file of a kind that the check does not read', /shop\.toml: this check does not read/, (s) =>
  s.write(`${PROD}/shop.toml`, 'version = "1.4.1"\n'));
accepted('a list with one release for each tenant', (s) =>
  s.write(`${PROD}/releases.yaml`, 'application: shop\nreleases:\n  - tenant: acme\n    version: 1.4.1\n  - tenant: globex\n    version: 1.4.0\n'));
accepted("a file that names one tenant's release", (s) =>
  s.write(`${PROD}/releases/acme.yaml`, 'application: shop\ntenant: acme\nversion: 1.4.1\n'));
accepted('a version for an application that no tenant file governs', (s) =>
  s.edit(`${PROD}/mail-relay.yaml`, 'version: 5.0.2', 'version: 5.0.3'));
