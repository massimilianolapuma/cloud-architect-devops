#!/usr/bin/env node
// Checks the repositories under repos/ (M1, M2, M3, M5, and the part of M4 that needs no change
// list). Usage: checks.mjs <repos folder>. Node and yq, offline.
import { execFileSync } from 'node:child_process';
import { existsSync, readdirSync, readFileSync, realpathSync } from 'node:fs';
import { basename, dirname, extname, join, relative, resolve, sep } from 'node:path';
import { fileURLToPath } from 'node:url';
import { ownersFor, parseCodeowners } from '../../tools/codeowners.mjs';
import { dependencies, load, uses } from './repos/shop/ci/affected.mjs';

const EXACT = /^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$/;
const COMMIT = /^[0-9a-f]{40}$/;
const DATA = ['.yaml', '.yml', '.json'];

const json = (file) => JSON.parse(readFileSync(file, 'utf8'));
const data = (file) => JSON.parse(execFileSync('yq', ['-o=json', '.', file], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] })) ?? {};
const entries = (dir) => readdirSync(dir, { withFileTypes: true }).sort((a, b) => (a.name < b.name ? -1 : 1));
const folders = (dir) => entries(dir).filter((e) => e.isDirectory()).map((e) => e.name);
const walk = (dir) => entries(dir).flatMap((e) => (e.isDirectory() ? walk(join(dir, e.name)) : [join(dir, e.name)]));
const inside = (root, target) => target === root || target.startsWith(root + sep);

// name -> repository, for every package that a repository publishes from its root.
function internalLibraries(repos) {
  const found = new Map();
  for (const repo of folders(repos)) {
    const file = join(repos, repo, 'package.json');
    if (existsSync(file) && !json(file).private) found.set(json(file).name, repo);
  }
  return found;
}

// --- M1 ---------------------------------------------------------------------------------------

function checkBuild(repos, file, libraries) {
  const problems = [];
  const build = data(file);
  if (`${build.build}` !== basename(file, extname(file))) problems.push(`names build ${build.build}`);
  if (!`${build.build}`.startsWith(`${build.release}.`)) problems.push(`build ${build.build} is not a build of release ${build.release}`);

  const productRoot = join(repos, `${build.product}`);
  const expected = new Map(json(join(productRoot, 'components.json')).components.map((c) => [c.name, c]));
  const versions = new Map(); // internal library -> version -> components
  const seen = new Set();
  for (const { name, repository, version, commit } of build.components ?? []) {
    if (seen.has(name)) problems.push(`component ${name} is listed twice`);
    seen.add(name);
    if (!EXACT.test(version)) problems.push(`${name}: version ${version} is not exact`);
    if (!COMMIT.test(commit)) problems.push(`${name}: commit ${commit} is not a full commit id`);
    const known = folders(repos).includes(repository);
    if (!known) problems.push(`${name}: repository ${repository} does not exist`);
    const component = expected.get(name);
    if (!component) {
      problems.push(`component ${name} is not a component of ${build.product}`);
      continue;
    }
    const home = component.path ? build.product : component.repository;
    if (known && repository !== home) problems.push(`${name}: the component is in ${home}, not in ${repository}`);

    const used = component.path
      ? [...uses(load(productRoot), component.path)].map((folder) => join(productRoot, folder))
      : [join(repos, home)];
    for (const [library, spec] of used.flatMap(dependencies)) {
      if (!libraries.has(library)) continue;
      if (!versions.has(library)) versions.set(library, new Map());
      const byVersion = versions.get(library);
      byVersion.set(spec, [...(byVersion.get(spec) ?? []), name]);
    }
  }
  for (const name of expected.keys()) if (!seen.has(name)) problems.push(`component ${name} is missing`);
  for (const [library, byVersion] of versions) {
    if (byVersion.size > 1) {
      problems.push(`${library}: more than one version: ${[...byVersion].map(([v, names]) => `${v} (${names.join(', ')})`).join(', ')}`);
    }
  }
  return problems;
}

function m1(repos) {
  const libraries = internalLibraries(repos);
  const builds = folders(repos).filter((r) => r.endsWith('-umbrella'))
    .flatMap((r) => walk(join(repos, r, 'builds')));
  if (!builds.length) return ['no build manifest found'];
  return builds.flatMap((file) => checkBuild(repos, file, libraries).map((p) => `${relative(repos, file)}: ${p}`));
}

// --- M2 ---------------------------------------------------------------------------------------

// The paths in a text that have a `..` step, read from the folder of the file that holds them.
const upwardPaths = (text) =>
  (text.replaceAll('\\', '/').match(/[\w@./-]+/g) ?? []).filter((p) => p.split('/').includes('..'));

function m2(repos) {
  const problems = [];
  const libraries = internalLibraries(repos);
  for (const repo of folders(repos)) {
    const root = join(repos, repo);
    for (const file of walk(root)) {
      const where = relative(repos, file);
      if (basename(file) === '.gitmodules') problems.push(`${where}: submodules are not used`);
      // A link to nowhere fails here, and m2 then reports the error.
      const real = realpathSync(file);
      if (!inside(root, real)) {
        problems.push(`${where}: the link to ${real} leaves the repository`);
        continue;
      }
      for (const path of upwardPaths(readFileSync(file, 'utf8'))) {
        if (!inside(root, resolve(dirname(file), path.replace(/^\/+/, '')))) problems.push(`${where}: ${path} leaves the repository`);
      }
      if (basename(file) !== 'package.json') continue;
      for (const [name, spec] of dependencies(dirname(file))) {
        if (libraries.has(name) && libraries.get(name) !== repo && !EXACT.test(spec)) {
          problems.push(`${where}: ${name} is "${spec}", not an exact version`);
        }
      }
    }
  }
  return problems;
}

// --- M3 and M4 --------------------------------------------------------------------------------

const products = (repos) => folders(repos).filter((r) => existsSync(join(repos, r, 'components.json')));

function m3(repos) {
  return products(repos).flatMap((product) => {
    const root = join(repos, product);
    const { rules, problems } = parseCodeowners(readFileSync(join(root, '.github/CODEOWNERS'), 'utf8'));
    for (const file of walk(join(root, 'components')).map((f) => relative(root, f))) {
      if (!ownersFor(rules, file)?.length) problems.push(`${file} has no owner`);
    }
    return problems.map((p) => `${product}: ${p}`);
  });
}

// The graph of every product can be read. What a change selects is tested in checks.test.mjs.
function m4(repos) {
  for (const product of products(repos)) {
    const repo = load(join(repos, product));
    for (const c of repo.components) uses(repo, c.path);
  }
  return [];
}

// --- M5 ---------------------------------------------------------------------------------------

const VERSION_KEY = /(version|release|build|revision|tag|digest|image)$/i;

// The keys that state a version for everybody: those not below a `tenant: <id>`.
function versionKeys(node, path = []) {
  if (node === null || typeof node !== 'object') return [];
  if (typeof node.tenant === 'string' && /^[a-z0-9][a-z0-9-]*$/.test(node.tenant)) return [];
  return Object.entries(node).flatMap(([key, value]) => {
    const here = [...path, key];
    const scalar = value === null || typeof value !== 'object';
    if (scalar) return VERSION_KEY.test(key) && key !== 'apiVersion' ? [here.join('.')] : [];
    return versionKeys(value, here);
  });
}

function checkEnvironment(dir, applications) {
  const { tenants } = data(join(dir, 'environment.yaml'));
  if (typeof tenants !== 'boolean') return ['environment.yaml does not say if tenants run here'];
  const problems = [];
  for (const file of walk(dir)) {
    const where = relative(dir, file);
    if (where === 'environment.yaml' || extname(file) === '.md') continue;
    if (!DATA.includes(extname(file))) {
      problems.push(`${where}: this check does not read this kind of file`);
      continue;
    }
    const content = data(file);
    const application = applications[content.application];
    if (!application) problems.push(`${where}: application ${content.application} is not declared`);
    else if (tenants && application.tenants !== false) {
      for (const key of versionKeys(content)) {
        problems.push(`${where}: ${key} is one version for the whole environment, and tenants run ${content.application}`);
      }
    }
  }
  return problems;
}

function m5(repos) {
  const problems = [];
  for (const repo of folders(repos).filter((r) => r.endsWith('-environments'))) {
    const root = join(repos, repo, 'environments');
    const applications = data(join(repos, repo, 'applications.yaml'));
    if (!folders(root).length) problems.push(`${repo}: no environment found`);
    for (const e of entries(root)) {
      const where = `${repo}/environments/${e.name}`;
      if (!e.isDirectory()) problems.push(`${where} is not a folder`);
      else if (!existsSync(join(root, e.name, 'environment.yaml'))) problems.push(`${where}: no environment.yaml`);
      else problems.push(...checkEnvironment(join(root, e.name), applications).map((p) => `${where}/${p}`));
    }
  }
  for (const file of walk(join(repos, 'tenants')).map((f) => relative(repos, f))) {
    if (file !== 'tenants/README.md') problems.push(`${file}: only tenant-manager writes tenant files`);
  }
  return problems;
}

// ----------------------------------------------------------------------------------------------

const CHECKS = {
  M1: ['every build names its components exactly, with one version of each internal library', m1],
  M2: ['no repository refers to a path outside itself or has submodules', m2],
  M3: ['every file of a component has an owner', m3],
  M4: ['the graph of components and libraries can be read', m4],
  M5: ['environments are folders, no version for all tenants, no tenant file', m5],
};

// A check that cannot read its input reports that as a problem; it never passes.
export function runChecks(repos) {
  const root = realpathSync(repos);
  return Object.fromEntries(Object.entries(CHECKS).map(([id, [, check]]) => {
    try {
      return [id, check(root)];
    } catch (e) {
      return [id, [`cannot check: ${e.message}`]];
    }
  }));
}

if (process.argv[1] === fileURLToPath(import.meta.url)) {
  if (process.argv.length !== 3) {
    console.error('usage: checks.mjs <repos folder>');
    process.exit(2);
  }
  for (const [id, problems] of Object.entries(runChecks(process.argv[2]))) {
    console.log(`${problems.length ? 'FAIL' : 'ok  '} ${id} ${CHECKS[id][0]}`);
    for (const p of problems) console.log(`       ${p}`);
    if (problems.length) process.exitCode = 1;
  }
}
