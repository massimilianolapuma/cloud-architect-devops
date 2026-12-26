# gitops-promotion: signed release files, one chart per tenant

The runnable piece of `02-delivery/packaging-gitops` (ADR 0012). A program, the *release writer*, puts the
digest of a packaged chart into one signed file per tenant; Argo CD joins that file with the tenant's own
file and gives each tenant its own chart. Names are invented.

| Folder | Holds |
|---|---|
| `writer/` | The release writer (Node, no packages): `release-writer.mjs` is the command, `format.mjs` the file formats, `chart.mjs` the checks on a chart, `repo.mjs` Git and the chain of trust, `oci.mjs` charts by digest, `rules.json` the environments and their steps |
| `charts/product/`, `charts/build.mjs` | A small product chart, and the packaging that writes version, commit and image digest into it |
| `charts/placeholder/` | The chart of a tenant without a release file. It renders nothing, and **fails while a release file of this environment and generation is there**, so a release that waits shows as an error and not as `Synced`. Since version `0.0.1`: `0.0.0` never fails, and a hub that holds it needs the new one |
| `charts/tenant/` | **Stand-in** for the platform's tenant chart `reference/charts/tenant`, which has the field `env` and the check on `cluster` since 2026-12-23 but needs OpenBao and the provisioning Job |
| `git-server/releases-pre-receive` | The server-side rule: only release files and `waves.yaml`, only on `main` |
| `manifests/`, `appset.sh` | ApplicationSet, AppProject, notification entries, and the services of the proof |
| `up.sh`, `check.sh`, `down.sh`, `lib.sh` | The proof on the cluster |

## The release writer

| Command | Does | Needs a person |
|---|---|---|
| `promote` | Opens the next step of a build: writes the files of that wave and `waves.yaml` in one signed commit | Yes: an approval record, or `--emergency` with a reason |
| `promote --again <id>` | Raises `attempt` for one tenant whose migration failed. Build and attempt name one deployment: a build that a tenant had before gets the next attempt too. Refused for a premium tenant, which belongs to no step, and for any tenant once a later build has started in that environment | Yes |
| `follow` | Writes the first file of a tenant, restores a lost one, moves a premium tenant in an open window, removes a file after a signed `offboard` | No: only what a step already allows |
| `follow`, for a tenant that arrived from another hub | Writes its first file with the chart digest in the tenant file's `arrivalChart`, whatever the step of its ring says, or refuses the run: no record of that digest, or a build refused here. A promotion that would write another first file is refused too | No |
| `snapshot` | Puts a build of `main` in `dev`, for the tenant kept for snapshots | No |
| `approve` | Records the later approval, or refusal, of an emergency. Not among the modes that the design names: it is how "the writer records it in a signed commit" is done | Yes |
| `seal` | After an untrusted commit: the last trusted content, signed with the emergency key | Two people |
| `adopt` | After the emergency key was used, the writer takes over again | Yes |

`node writer/release-writer.mjs` prints the options. The keys are those of `GNUPGHOME`.

**What a pipeline has to give it**

- *Clones* of the release repository, of each hub's tenants repository and of the environments repository, with a remote it may push to.
- *Evidence*, `<build>.json`: `build`, `commit`, `chart` (digest), `images.app` (digest), `checks`, `cutBy`, `authors`, and `passed.<environment>.chart`.
- *An approval record*, JSON: `action`, `env`, `build`, `step`, `startedBy`, `approvedBy`, `url`. The writer trusts it: that a forge hands it over, and that nobody can forge it, is for the pipeline to ensure.
- *Which premium windows are open*: `--open-windows <id>,<id>`. The writer does not know windows.

**What it does not check**: the weekly slot, the waits, the gate on the state of the hub, holds, the train, a tenant's own approval, public holidays in the deadline of an emergency. `promote` prints the first four at each run. Nor images other than `images.app`: with several images in a build the others are neither compared nor reported. Extend `checkIdentity` in `writer/chart.mjs` and `charts/build.mjs` first.

**A tenant for which nothing is written**, by no command: its file has a `move`, or `productWaits`. It moves to another hub (`departing`, `departed`, `prepared`, `arriving`, `refused`, or a word that the writer does not know), changes its tier (`standard-to-premium`, `standard-to-premium-retire`, also when it is suspended in the middle), or its product waits until the platform's part is seen applied. A promotion passes it over and says so. Nobody brings it forward afterwards: a standard tenant that comes back, or arrives behind the others, keeps its build until the next promotion. A tenant without a release file gets its first one from the next `follow` after the field has gone.

**The second look.** The tenants repositories and the release repository have no commit in common. So `promote`, `follow` and `snapshot` ask each tenants repository for its head again right before the push. If one has moved on, the round starts again, five times at most. From that look on the run has 20 seconds to publish, then it gives up with an error. A push that is cut off can still arrive, because the server may have it all already; the next run starts from what is there. `tenant-manager` waits longer than these 20 seconds before it believes that no release is on its way.

**What a chart could render later.** The writer renders it for each tenant as it is and as suspended, once in a run at every other word of `lifecycle` and `move`, then in the 26 forms of a file with `productWaits` that `tenant-manager` can write, and refuses templates that use the clock, `lookup`, random values, `tpl` or `.Capabilities`. **This is weak**: a chart can depend on any other value. The first line is the policy at the cluster, `reference/gitops/fence`. A chart from before `productWaits` refuses such a file whole, so nothing of it starts while the field is there. It can still be promoted, and a lost file of it still comes back; the writer renders these forms all the same, and takes a failure only if the chart's `values.schema.json` is closed and without the property, whatever the message says. An archive with a `.helmignore`, a member twice, a member outside `product/`, a link or a name that is not plain is refused: Argo CD, which unpacks it, could read it otherwise. A product chart has no subcharts: anything under `charts/`, and any packed file, is refused, because its templates are not read here.

**What it does not show**: `promote` has no preview. It needs the approval record to run and lists the files it writes only afterwards, so the pipeline has to show the approver the difference and the evidence itself.

**Names in the tenant file.** The writer reads the ring from a field `ring`. `tenant-manager` keeps it in its registry and writes it since 2026-12-23 (`reference/control-plane/README.md`, "Release ring"); `reference/gitops/tenant-file.test.mjs` promotes to production on its files. In an environment with several steps `promote` refuses to work while a tenant without a ring exists. The ring `snapshot`, which `snapshot` looks for in `dev`, is this writer's own: `tenant-manager` does not know it.

## Run it

    task release-files:check      # F1 to F10; Git, GnuPG, Helm, yq, Node; no network, no cluster; about four minutes
    task ref:gitops-promotion     # G1 to G11 on minikube profile cad; a little over an hour
    task ref:gitops-promotion-failures   # on request: the slow cases of G5, mostly waiting for the retries of Argo CD

The last two need the Podman machine `cad` and the bootstrap (`task ref:gitops-bootstrap`: Argo CD, the shared
PostgreSQL, External Secrets, the Git server image). It removes what it creates; it changes four shared things
and puts them back: keys in `argocd-gpg-keys-cm`, entries `gp-*` in `argocd-notifications-cm`, objects
`tenant-gp-*` in the namespace `data`, and `proofs` in `argocd/tenant-fence`, so that the fence around tenants'
Applications lets this piece's own tenant chart through (`down.sh` closes it, also when it stops halfway). Test keys and clones are in `$TMPDIR/cad-gitops-promotion` until `down.sh`.

To look at a stage, run `up.sh` and `check.sh` by hand and leave out `down.sh`.

## What to copy

`writer/` with its tests, `git-server/releases-pre-receive`, and from `manifests/applicationset.yaml` the Merge
generator, the order of the value files and the two sources with a `path`. Before using them:

- One Argo CD stands here for two hubs, so each ApplicationSet has a selector on `env`. A hub with a tenants repository of its own needs none.
- `proof-rules.json` has two environments and allows a hook, for the comparison of G5. `writer/rules.json` is the real one: a migration as a hook is refused.
- The tables `proof_slow` and `proof_blocked`, read by the migration of the product chart, exist for the proof only.
- `retry.refresh` is `true`: `appset.sh` sets it unless `RETRY_REFRESH=false` is given, as the slow cases of G5 do for the comparison. Argo CD's own default is `false`. With `true` a suspension committed during the retries of a failed sync was applied after 100 s instead of 1089 s (`RESULTS.md`).
- The registry has no TLS and no credentials. The address in the OCI source ends with a dot, like those of Git: without it a search domain of the network answered for the name (`RESULTS.md`).
- The platform's own chart is unsigned and outside the rings, as the design says.

The bootstrap (`reference/gitops/bootstrap`) uses this piece's writer, sample chart, placeholder and Git rule, with its own ApplicationSets (`retry.refresh: true`), for the tenants of `tenant-manager`.

Results, and what was not exercised: `RESULTS.md`.
