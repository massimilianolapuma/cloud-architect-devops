#!/usr/bin/env node
// A stand-in for kubectl, for move.sh in stage A: the Pods are folders in $KUBE_ROOT/<context>/pods, the rights files
// beside them. `exec` as a person works only while the right for that one Pod is there. Commands run on this computer
// with /move turned into the Pod's folder.
import { spawn } from 'node:child_process';
import { createHash } from 'node:crypto';
import { createReadStream, existsSync, mkdirSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';

const die = (text) => { console.error(text); process.exit(1); };
const argv = process.argv.slice(2);
const take = (flag) => { const i = argv.indexOf(flag); if (i < 0) return null; const [, v] = argv.splice(i, 2); return v; };
const end = argv.indexOf('--');
const command = end < 0 ? [] : argv.splice(end).slice(1);
const context = take('--context'); const as = take('--as'); const space = take('-n'); take('-c'); const label = take('-l'); take('-o');
const root = join(process.env.KUBE_ROOT ?? die('no KUBE_ROOT'), context ?? die('no --context'));
const [pods, rights] = ['pods', 'rights'].map((d) => join(root, d));
mkdirSync(rights, { recursive: true });
const verb = argv.shift();

if (verb === 'wait') {
  const pod = argv.find((a) => a.startsWith('pod/')).slice(4);
  const until = Date.now() + 1000 * Number(/--timeout=(\d+)s/.exec(argv.join(' '))[1]);
  while (!existsSync(join(pods, pod))) { if (Date.now() > until) die(`Error from server (NotFound): pods "${pod}" not found`); await new Promise((r) => { setTimeout(r, 100); }); }
} else if (verb === 'apply') {
  for (const o of JSON.parse(readFileSync(0, 'utf8')).items) {
    if (!['Role', 'RoleBinding'].includes(o.kind)) die(`not expected: ${o.kind}`);
    writeFileSync(join(rights, `${o.kind}.${o.metadata.name}`), JSON.stringify(o));
  }
} else if (verb === 'delete' && label) {
  for (const f of readdirSync(rights)) {
    const o = JSON.parse(readFileSync(join(rights, f), 'utf8'));
    if (label.split(',').every((l) => { const [k, v] = l.split('='); return o.metadata.labels[k] === v; })) { rmSync(join(rights, f)); console.log(f.replace('.', '/')); }
  }
} else if (verb === 'delete') {
  for (const a of argv.filter((x) => x.includes('/'))) { const [kind, name] = a.split('/'); rmSync(join(rights, `${kind.startsWith('rolebinding') ? 'RoleBinding' : 'Role'}.${name}`), { force: true }); }
} else if (verb === 'get') {
  // What the stand-in of the Jobs and the test have put there: { "<resource>": [objects] }
  const file = join(root, 'objects.json');
  const all = existsSync(file) ? JSON.parse(readFileSync(file, 'utf8')) : {};
  const items = (all[argv[0]] ?? []).filter((o) => (argv.includes('-A') || o.metadata.namespace === space) && (!label || label.split(',').every((l) => { const [k, v] = l.split('='); return o.metadata.labels?.[k] === v; })));
  console.log(JSON.stringify({ kind: 'List', items }));
} else if (verb === 'exec') {
  const stdin = argv[0] === '-i' && argv.shift();
  const pod = argv.shift();
  const read = (kind) => { const f = join(rights, `${kind}.move-exec-${pod.replace(/^carry-/, '')}`); return existsSync(f) ? JSON.parse(readFileSync(f, 'utf8')) : null; };
  const [role, binding] = [read('Role'), read('RoleBinding')];
  const may = as === null || (role?.rules.some((r) => r.resources.includes('pods/exec') && r.resourceNames.length === 1 && r.resourceNames[0] === pod && r.verbs.includes('create')) && binding?.subjects.some((s) => s.kind === 'User' && s.name === as));
  if (!may) die(`Error from server (Forbidden): pods "${pod}" is forbidden: User "${as}" cannot create resource "pods/exec"`);
  const folder = join(pods, pod);
  if (!existsSync(folder)) die(`Error from server (NotFound): pods "${pod}" not found`);
  const [program, ...rest] = command.map((c) => c.replace(/^\/move\//, `${folder}/`));
  if (program === 'sha256sum') {
    if (!existsSync(rest[0])) die(`sha256sum: ${command[1]}: No such file or directory`);
    const h = createHash('sha256');
    for await (const c of createReadStream(rest[0])) h.update(c);
    console.log(`${h.digest('hex')}  ${command[1]}`);
  } else {
    if (!['cat', 'sh', 'mv', 'rm', 'test'].includes(program)) die(`the base image is not known to have ${program}`);
    process.exitCode = await new Promise((r) => { spawn(program, rest, { stdio: [stdin ? 'inherit' : 'ignore', 'inherit', 'inherit'] }).on('close', r); });
  }
} else die(`not expected: ${verb}`);
