// Which components of this repository does a list of changed files affect? Node only, no packages.
// Every doubt is an error or selects more, never less.
import { existsSync, readdirSync, readFileSync } from 'node:fs';
import { posix, resolve } from 'node:path';

const PACKAGE_FOLDERS = ['components', 'libs'];
const FIELDS = ['dependencies', 'devDependencies', 'optionalDependencies', 'peerDependencies'];
const json = (file) => JSON.parse(readFileSync(file, 'utf8'));

export const dependencies = (folder) =>
  FIELDS.flatMap((field) => Object.entries(json(resolve(folder, 'package.json'))[field] ?? {}));

// The components that components.json places here, and the packages of this repository by name.
export function load(root) {
  const components = json(resolve(root, 'components.json')).components.filter((c) => c.path);
  const packages = new Map();
  for (const parent of PACKAGE_FOLDERS) {
    if (!existsSync(resolve(root, parent))) continue;
    for (const entry of readdirSync(resolve(root, parent), { withFileTypes: true })) {
      if (!entry.isDirectory()) continue;
      const folder = `${parent}/${entry.name}`;
      if (parent === 'components' && !components.some((c) => c.path === folder)) {
        throw new Error(`${folder} is not listed in components.json`);
      }
      packages.set(json(resolve(root, folder, 'package.json')).name, folder);
    }
  }
  for (const c of components) {
    if (![...packages.values()].includes(c.path)) throw new Error(`component ${c.name}: no folder ${c.path}`);
  }
  return { root, components, packages };
}

// A folder and every folder of this repository that it uses, directly or not. A package of this
// repository counts whatever its version says: npm workspaces resolve it to the folder.
export function uses({ root, packages }, folder, seen = new Set()) {
  if (seen.has(folder)) return seen;
  seen.add(folder);
  for (const [name, spec] of dependencies(resolve(root, folder))) {
    if (packages.has(name)) uses({ root, packages }, packages.get(name), seen);
    else if (/^(file|link|workspace):/.test(spec)) throw new Error(`${folder}: ${name} (${spec}) is no package of this repository`);
  }
  return seen;
}

const isDocumentation = (file) => file.endsWith('.md') || file.startsWith('docs/');

export function affected(root, changed) {
  const repo = load(root);
  const used = new Map(repo.components.map((c) => [c, uses(repo, c.path)]));
  if (!changed.length) throw new Error('the list of changed files is empty');
  const selected = new Set();
  for (const file of changed) {
    if (posix.isAbsolute(file) || posix.normalize(file).startsWith('..')) throw new Error(`${file} is not a path of this repository`);
    if (isDocumentation(file)) continue;
    const owner = [...repo.packages.values()].find((folder) => file.startsWith(`${folder}/`));
    for (const c of repo.components) if (!owner || used.get(c).has(owner)) selected.add(c);
  }
  return repo.components.filter((c) => selected.has(c));
}
