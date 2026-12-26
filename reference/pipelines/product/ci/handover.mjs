// What passes from job to job: version, commit and digests, as data. Each job checks them again.
//   handover.mjs verify             against the tag
//   handover.mjs from-cloud-build   makes it from the record of a finished Cloud Build build
import { DIGEST, OUT, env, git, main, readJson, refuse, services, writeJson } from './lib.mjs';

export function checkHandover(h, { tag, commit, services: names }) {
  if (h.tag !== tag) refuse(`the hand-over is of the tag ${h.tag}, not of ${tag}`);
  if (`v${h.version}` !== tag) refuse(`the hand-over is of version ${h.version}, the tag is ${tag}`);
  if (h.commit !== commit) refuse(`the hand-over is of commit ${h.commit}, the tag is on ${commit}`);
  for (const s of names) if (!h.images?.[s]) refuse(`no image of ${s} in the hand-over`);
  for (const [s, digest] of Object.entries(h.images)) {
    if (!names.includes(s)) refuse(`${s} is not a service of this product`);
    if (!DIGEST.test(digest)) refuse(`${s} has no digest: ${digest}`);
  }
}

// The message that starts this build is only a signal: trigger and commit are read from the record.
export function fromCloudBuild(record, { trigger, registry, project, repository }) {
  if (record.buildTriggerId !== trigger) refuse(`the build was not started by the trigger ${trigger}`);
  if (record.status !== 'SUCCESS') refuse(`the build ended with ${record.status}`);
  const { TAG_NAME: tag, COMMIT_SHA: commit } = record.substitutions;
  const images = {};
  for (const { name, digest } of record.results?.images ?? []) {
    const [, service] = new RegExp(`^${RegExp.escape(`${registry}/${project}/`)}([a-z0-9-]+):${RegExp.escape(tag)}$`).exec(name) ?? refuse(`${name} is not an image of this tag`);
    images[service] = digest;
  }
  return { version: tag.slice(1), tag, commit, repository, images };
}

await main(import.meta.url, ([command]) => {
  const file = `${OUT}/handover.json`;
  if (command === 'from-cloud-build') {
    writeJson(file, fromCloudBuild(readJson(`${OUT}/build-record.json`), { trigger: env('BUILD_TRIGGER'), registry: env('REGISTRY'), project: env('PROJECT'), repository: env('REPOSITORY') }));
  }
  const tag = env('TAG');
  checkHandover(readJson(file), { tag, commit: git('rev-parse', '--verify', `refs/tags/${tag}^{commit}`), services: services() });
  console.log(`hand-over: matches ${tag}`);
});
