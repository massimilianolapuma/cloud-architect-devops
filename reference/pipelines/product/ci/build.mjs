// Build: one image per service from its files and the pinned base image, then the push.
//   build.mjs images | push
// `crane append` needs no daemon and no root. A real product uses its own builder here.
import { cpSync, mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { DIGEST, OUT, env, git, imageRef, main, refuse, run, services, writeJson } from './lib.mjs';

const TAR = (service) => `build/${service}.tar`;

await main(import.meta.url, ([command]) => {
  const tag = env('TAG');
  if (command === 'images') {
    mkdirSync('build', { recursive: true });
    for (const service of services()) {
      const dir = mkdtempSync(join(tmpdir(), 'image-'));
      cpSync(`services/${service}/www`, join(dir, 'www'), { recursive: true });
      writeFileSync(join(dir, 'www/version.txt'), `${tag.slice(1)}\n`);
      run('tar', ['--sort=name', '--mtime=@0', '--owner=0', '--group=0', '--mode=a+rX', '-cf', join(dir, 'layer.tar'), '-C', dir, 'www']);
      run('crane', ['append', '--platform', env('PLATFORM'), '--base', env('BASE_IMAGE'), '--new_layer', join(dir, 'layer.tar'), '--new_tag', `${imageRef(service)}:${tag}`, '--output', TAR(service)]);
      rmSync(dir, { recursive: true });
      console.log(`built ${service} ${tag}`);
    }
    return;
  }
  const images = {};
  for (const service of services()) {
    const pushed = run('crane', ['push', TAR(service), `${imageRef(service)}:${tag}`]).out.split('@').at(-1);
    if (!DIGEST.test(pushed)) refuse(`no digest from the push of ${service}`);
    images[service] = pushed;
    console.log(`pushed ${imageRef(service, pushed)}`);
  }
  writeJson(`${OUT}/handover.json`, { version: tag.slice(1), tag, commit: git('rev-parse', 'HEAD'), repository: env('REPOSITORY'), images });
});
