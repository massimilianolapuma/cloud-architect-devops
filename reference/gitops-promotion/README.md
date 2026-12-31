# gitops-promotion: signed release files, one chart per tenant

The runnable piece of `02-delivery/packaging-gitops` (ADR 0012). A program, the *release writer*, puts the
digest of a packaged chart into one signed file per tenant; Argo CD joins that file with the tenant's own
file and gives each tenant its own chart. Names are invented.

| Folder | Holds |
|---|---|
| `writer/` | The release writer (Node, no packages): `release-writer.mjs` is the command, `logins.mjs` the one that asks `tenant-manager` for the login of a release, `format.mjs` the file formats, `chart.mjs` the checks on a chart, `repo.mjs` Git and the chain of trust, `oci.mjs` charts by digest, `rules.json` the environments and their steps |
| `charts/product/`, `charts/build.mjs` | A small product chart, and the packaging that writes version, commit and image digest into it. With `ownLogin` its workload signs in as its release and not as the owner of the database |
| `charts/placeholder/` | The chart of a tenant without a release file. It renders nothing, and **fails while a release file of this environment and generation is there**, so a release that waits shows as an error and not as `Synced`. Since version `0.0.1`: `0.0.0` never fails, and a hub that holds it needs the new one |
| `charts/tenant/` | **Stand-in** for the platform's tenant chart `reference/charts/tenant`, which has the field `env` and the check on `cluster` since 2026-12-23 but needs OpenBao and the provisioning Job |
| `git-server/releases-pre-receive` | The server-side rule: only release files and `waves.yaml`, only on `main` |
| `manifests/`, `appset.sh` | ApplicationSet, AppProject, notification entries, and the services of the proof |
| `up.sh`, `check.sh`, `down.sh`, `lib.sh` | The proof on the cluster |

## The release writer

| Command | Does | Needs a person |
|---|---|---|
| `promote` | Opens the next step of a build: writes the files of at most ten tenants of that wave and `waves.yaml` in one signed commit. An emergency goes back one release at most, and then for the whole wave, except a tenant that cannot run that release (see below); a second way back waits until the state of the hub shows the first as applied | Yes: an approval record, or `--emergency` with a reason |
| `promote --again <id>` | Raises `attempt` for one tenant whose migration failed, or sends a build again that the tenant had to give back. Build and attempt name one deployment: a build that a tenant had before gets the next attempt too. Refused for a premium tenant, which belongs to no step, and for any tenant once a later build has started in that environment | Yes |
| `follow` | Writes the first file of a tenant, restores a lost one, with `--state` brings every open tenant of an open step forward (see below), moves a premium tenant in an open window, removes a file after a signed `offboard` | No: only what a step already allows |
| `follow`, for a tenant that arrived from another hub | Writes its first file with the chart digest in the tenant file's `arrivalChart`, whatever the step of its ring says, or refuses the run: no record of that digest, or a build refused here. A promotion that would write another first file is refused too | No |
| `snapshot` | Puts a build of `main` in `dev`, for the tenant kept for snapshots | No |
| `return --tenant <id>` | A refused tenant gets the build before back, with the next attempt. Only if the state of the hub shows that it still runs that build, and that the build is not applied, because the hub wants the refused one | No: it never left it |
| `return --tenant <id> --build <build>` | For a tenant that was restored and is still suspended: the build that ran at that moment, whatever came since | Yes |
| `approve` | Records the later approval, or refusal, of an emergency. Not among the modes that the design names: it is how "the writer records it in a signed commit" is done | Yes |
| `seal` | After an untrusted commit: the last trusted content, signed with the emergency key | Two people |
| `adopt` | After the emergency key was used, the writer takes over again | Yes |

`node writer/release-writer.mjs` prints the options. The keys are those of `GNUPGHOME`.

**What a pipeline has to give it**

- *Clones* of the release repository, of each hub's tenants repository and of the environments repository, with a remote it may push to.
- *The state of each hub*, `--state <hub>=<file>`: the answer of `tenant-manager`'s `GET /tenants`. A file from an earlier run is enough, if it shows what is asked.
- *Evidence*, `<build>.json`: `build`, `previous` (the release before it, `1.6`, or null for the first), `commit`, `chart` (digest), `images.app` (digest), `checks`, `cutBy`, `authors`, and `passed.<environment>.chart`.
- *An approval record*, JSON: `action`, `env`, `build`, `step`, `startedBy`, `approvedBy`, `url`. The writer trusts it: that a forge hands it over, and that nobody can forge it, is for the pipeline to ensure.
- *Which premium windows are open*: `--open-windows <id>,<id>`. The writer does not know windows.

**What it does not check**: the weekly slot, the waits, holds, the train, a tenant's own approval, public holidays in the deadline of an emergency. `promote` prints the first three at each run. Nor images other than `images.app`: with several images in a build the others are neither compared nor reported. Extend `checkIdentity` in `writer/chart.mjs` and `charts/build.mjs` first.

**A tenant for which nothing is written**, by no command: its file has a `move`, or `productWaits`. It moves to another hub (`departing`, `departed`, `prepared`, `arriving`, `refused`, or a word that the writer does not know), changes its tier (`standard-to-premium`, `standard-to-premium-retire`, also when it is suspended in the middle), or its product waits until the platform's part is seen applied. A promotion passes it over and says so. Nobody brings it forward afterwards: a standard tenant that comes back, or arrives behind the others, keeps its build until the next promotion. A tenant without a release file gets its first one from the next `follow` after the field has gone.

**The second look.** The tenants repositories and the release repository have no commit in common. So `promote`, `follow`, `snapshot` and `return` ask each tenants repository for its head again right before the push. If one has moved on and **the file of a tenant that is written has changed**, the round starts again, five times at most. A commit about another tenant is no reason. From that look on the run has 20 seconds to publish, then it gives up with an error. A push that is cut off can still arrive, because the server may have it all already; the next run starts from what is there. `tenant-manager` waits longer than these 20 seconds before it believes that no release is on its way.

**What a chart could render later.** The writer renders it for each tenant as it is and as suspended, once in a run at every other word of `lifecycle` and `move`, then in the 26 forms of a file with `productWaits` that `tenant-manager` can write and in eight with logins, and refuses templates that use the clock, `lookup`, random values, `tpl` or `.Capabilities`. **This is weak**: a chart can depend on any other value. The first line is the policy at the cluster, `reference/gitops/fence`. A chart from before `productWaits` refuses such a file whole, so nothing of it starts while the field is there. It can still be promoted, and a lost file of it still comes back; the writer renders these forms all the same, and takes a failure only if the chart's `values.schema.json` is closed and without the property, whatever the message says. An archive with a `.helmignore`, a member twice, a member outside `product/`, a link or a name that is not plain is refused: Argo CD, which unpacks it, could read it otherwise. A product chart has no subcharts: anything under `charts/`, and any packed file, is refused, because its templates are not read here.

**One release at a time** (ADR 0014). When a build may be written for a tenant that is open:

| The build is | Asked |
|---|---|
| Of the release that the tenant has (a patch) | Nothing more |
| Of the next release: the record's `previous` is the release that the tenant has | In `--state` the tenant is `ready`, the login of the release is there and no list waits, and its present chart is applied; in an emergency not the last. The tenant file at the head names the login too |
| The tenant's first | The login, in the same way |
| Of a later release | Passed over: one release at a time |
| Of an earlier one | `return`, or `--emergency` for one release back, if the tenant can run it (see below) |

- A chart that works as the owner of the database (`ownLogin` off: its workload has `db-credentials`) needs no login; the rest holds for it too. **Once the owner has left a tenant** (`logins` without `owner`) **no command writes such a build for it, with no emergency and no key**: it would come up with the owner's present password.
- A tenant that does not pass is passed over and named. If nobody at the step can take the build, nothing is written: a step that nobody took would let the next one go on.
- `follow --state` brings ten tenants forward in a run, each by one release, to the newest build of the nearest one ahead. A step waits while a tenant with its newest build is not seen applied, and stands when more than one in ten had to give that build back.
- **What an emergency has taken back, `follow` gives to nobody**, at any step and to no premium tenant: a build with an older one after it in `waves.yaml`. It has to be promoted again, or a newer build has to come. `follow` names each build that it withholds from an open tenant, and why: taken back, refused, overdue, or, for a premium tenant in its window, still without an approval.
- **An older build than the newest one in place is no ordinary promotion**, not even when nobody at the first step has the newer one: it would take that one back for everybody. So a patch of the release before, once the next one is in rollout or complete, is an emergency, and it takes the newer one back at its step.
- **An emergency does not reach every tenant.** A tenant stays on the release that is taken back when its file does not name the login of the one before; when that build works as the owner and the owner has left, or the tenant never had that release (one that arrived from another hub counts as one that had it); or when the older chart refuses its file, for example because it does not know the lists of logins. What is wrong with the build itself still stops the command for everybody. The command prints `STAYS ON <build>, a person has to act` with the reason, the commit names it (`Stays-behind:`), and the others go back. If nobody can go back, nothing is written.
- **`return` cannot tell every old state.** It refuses one that shows the build before as applied. The state carries no time and no revision, so one that was saved while the build before was itself not applied yet is accepted. Ask for the state right before.
- **A release file that is missing is not a tenant without a release.** Every command then goes on from the last file in the history; `logins.mjs` asks for nothing until `follow` has put the file back. A shallow clone is refused, and so is a file that is there and cannot be read.
- **It never writes a build that the tenant had and no longer has.** The signed history of the release file says so, read back to the newest `restore`.

**The logins of a release.** `node writer/logins.mjs logins --build <build>` asks `tenant-manager`, when a release is cut, for the login of that release: for each tenant the list that it needs, which is the new one, the release that runs, the one before, after a way back the one that was left, and `owner` while it is there. It has no signing key; its token has the role `releaser`. `logins --owner-leaves` takes the owner out, with the token of an operator. **There is no way back from that.** It refuses while the running release, or the one before it, works as the owner. If the tenant's history here does not have the one before, as after an arrival or a restore, every build of that release in the evidence is looked at; without any, a person has to look. Before it asks, it renders the chart that the tenant runs with `logins`, `loginsLeave` and `loginsRequest`, the number that `tenant-manager` gives each request and that the writer never writes: a chart that does not know one of them would refuse the file, also one that closes the tenant, so a patch build that accepts them comes first. It does not ask the same of the chart of one release back: no tenant that begins with logins would ever get its first list. If that chart refuses the file, an emergency leaves the tenant where it is and names it. The service that answers is `tenant-manager` (`PUT /tenants/{id}/logins`, `reference/control-plane/README.md`), with its setting `logins.enabled` on. The tests here use a stand-in for it.

**What a chart may not do** is in `checkObjects`: besides other kinds, hooks and accounts of the platform, a `Deployment` with `db-credentials` beside a login of a release, and a Job without `activeDeadlineSeconds` or with more than 1,800.

**What it does not show**: `promote` has no preview. It needs the approval record to run and lists the files it writes only afterwards, so the pipeline has to show the approver the difference and the evidence itself.

**Names in the tenant file.** The writer reads the ring from a field `ring`. `tenant-manager` keeps it in its registry and writes it since 2026-12-23 (`reference/control-plane/README.md`, "Release ring"); `reference/gitops/tenant-file.test.mjs` promotes to production on its files. In an environment with several steps `promote` refuses to work while a tenant without a ring exists. The ring `snapshot`, which `snapshot` looks for in `dev`, is this writer's own: `tenant-manager` does not know it.

## Run it

    task release-files:check      # F1 to F12; Git, GnuPG, Helm, yq, Node; no network, no cluster; about a minute and a half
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
