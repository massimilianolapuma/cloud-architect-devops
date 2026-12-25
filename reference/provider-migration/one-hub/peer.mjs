// The other hub of the one-hub proof: the real tenant-manager of stage A as a process on this computer, with a registry in
// memory, a record store in a folder, and a cluster that is only what this file says. Its key and token are its own.
//   peer.mjs <folder> <this hub's name> <the peer's name> <file with the peer's fingerprint and the emergency key's> <ports file>
// Commands come as one JSON a line on standard input, answers go to standard output: { do, ... } -> { ok } or { error }.
import { createInterface } from 'node:readline';
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { generateKeyPairSync, randomBytes } from 'node:crypto';
import { HubProcess, World, sh } from '../stage-a/world.mjs';

const [root, name, peer, keysFile, portsFile] = process.argv.slice(2);
const given = JSON.parse(readFileSync(keysFile, 'utf8')); // { peer, emergency: { fingerprint, publicKey } }
const home = join(root, 'g'); mkdirSync(home, { recursive: true, mode: 0o700 });
sh('gpg', ['--homedir', home, '--batch', '--pinentry-mode', 'loopback', '--passphrase', '', '--quick-gen-key', `${name} <${name}@cad.local>`, 'ed25519', 'sign', 'never']);
const own = sh('gpg', ['--homedir', home, '--batch', '--with-colons', '--list-secret-keys']).stdout.split('\n').find((l) => l.startsWith('fpr:')).split(':')[9];
for (const k of [given.peer, given.emergency]) sh('gpg', ['--homedir', home, '--batch', '--import'], { input: k.publicKey });

const world = Object.assign(Object.create(World.prototype), {
  root, token: { key: randomBytes(32), issuer: 'one-hub-peer', audience: 'tenant-manager' },
  keys: { home: { [name]: home }, of: { [name]: own, [peer]: given.peer.fingerprint, emergency: given.emergency.fingerprint } },
});
sh('dotnet', ['build', join(import.meta.dirname, '..', 'stage-a', 'Hub'), '-v', 'quiet', '-nologo']);
const hub = new HubProcess(world, name, peer);
// The source onboards first, at both hubs. HubProcess says `site-a`, which is the real hub here.
await hub.start();
writeFileSync(portsFile, JSON.stringify({ url: hub.url, fingerprint: own, publicKey: sh('gpg', ['--homedir', home, '--batch', '--armor', '--export', own]).stdout, operator: world.jwt('operator', 'omar-b'), reader: world.jwt('reader', 'rob-b') }), { mode: 0o600 });

const does = {
  /** A real pair. Its private half stays in this process: nothing at this hub ever opens the sealed file. */
  pair: ({ id, generation }) => { const { publicKey } = generateKeyPairSync('rsa', { modulusLength: 4096 }); hub.job(id, generation, 'pair', null, { publicKey: publicKey.export({ type: 'spki', format: 'der' }).toString('base64') }); },
  job: ({ id, generation, mode, number, result }) => hub.job(id, generation, mode, number, result),
  becomes: ({ id, state }) => hub.becomes(id, state),
};
console.log(JSON.stringify({ ok: 'ready' }));
for await (const line of createInterface({ input: process.stdin })) {
  try { const c = JSON.parse(line); await (does[c.do] ?? (() => { throw new Error(`no command ${c.do}`); }))(c); console.log(JSON.stringify({ ok: c.do })); } catch (e) { console.log(JSON.stringify({ error: e.message })); }
}
await hub.kill(); sh('gpgconf', ['--homedir', home, '--kill', 'all'], { quiet: true });
