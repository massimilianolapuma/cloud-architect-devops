// The sample's releases. One tree holds the files of every release and releases.json says which major versions a release
// sends and accepts for the events of an order. In a real repository each release tag holds its own files.
import { readFileSync, readdirSync } from 'node:fs';
import { fileURLToPath } from 'node:url';

const root = fileURLToPath(new URL('..', import.meta.url));
export const MANIFEST = JSON.parse(readFileSync(`${root}/releases.json`, 'utf8'));
const all = new Map(readdirSync(`${root}/components`, { recursive: true, withFileTypes: true }).filter((e) => e.isFile() && !e.name.startsWith('.'))
  .map((e) => [`${e.parentPath}/${e.name}`.slice(`${root}/`.replace('//', '/').length), readFileSync(`${e.parentPath}/${e.name}`, 'utf8')]).toSorted(([a], [b]) => (a < b ? -1 : 1)));

export function tree(build) {
  const { sends, accepts } = MANIFEST[build];
  return new Map([...all].filter(([path]) => { const m = /\/(sends|accepts)\/(?:orders\.)?order-.*\.v(\d+)\.json$/.exec(path); return !m || (m[1] === 'sends' ? sends === Number(m[2]) : accepts.includes(Number(m[2]))); }));
}
