# pipelines: three thin wrappers, one Taskfile, a signature checked at admission

The runnable piece of `02-delivery/pipelines-supply-chain` (ADR 0013). A small product of two services,
with invented names, is built once from a signed tag, scanned, signed with a key and no outside service,
and started only if Kyverno finds our signature and our provenance.

| Folder | Holds |
|---|---|
| `product/` | The product's repository as a team would have it: `Taskfile.yml`, the services, the chart, `ci/` with the scripts of the tasks |
| `product/.github/workflows/`, `product/azure-pipelines/`, `product/cloudbuild/` | The wrappers of the three forges: trigger, identity, permissions, and calls to tasks |
| `tools/Containerfile` | The image in which every task runs, with all tools by digest |
| `policy/` | The two Kyverno policies of a product, and `render.mjs`, which fills them |
| `checks/` | The offline check, C1 to C8 |
| `proof/` | The proof on the machine `cad`: P0 to P11, and X1 to X4 for failures |

## The three jobs

| Job | Tasks, the same on the three forges | Its identity may |
|---|---|---|
| Build | `tag:verify`, `product:test`, `registry:login`, `product:build`, `product:push` | Push images |
| Check | `handover:verify`, `exceptions:check`, `registry:login`, `check:sbom`, `check:scan` | Read the registry |
| Sign | `tag:verify`, `handover:verify`, `registry:login`, `chart:push`, `sign:release`, `verify:release`, `evidence:store` | Push the chart and signatures, use the key, create evidence |

On Cloud Build the push is the field `images`, because an image pushed by a step gets no provenance, and
`handover:from-cloud-build` reads the digests from the record of the finished build.

Two tasks no wrapper calls: `verify:release -- <chart digest>` is the verification that the release writer
(`reference/gitops-promotion/writer`) needs, **and the writer does not call it yet**; `copy:release` copies
a release to another registry with its signatures and verifies it there.

**The release workflow** is `task release -- <command>`: `cut --release`, `cut --patch-of M.N`, `open`,
`copy`, `close`. Without `--confirm <number>`, `cut` shows the number and writes nothing. It never opens the
fix list and never stops for it. `product/.github/workflows/cut.yml` starts it on GitHub.

## Settings of the tasks

| Variable | Used by | Meaning |
|---|---|---|
| `TAG`, `REPOSITORY`, `REGISTRY` | All | The tag, the name written into the provenance, the registry |
| `REGISTRY_AUTH` | `registry:login` | `acr`, `gcp` or `none` |
| `CUT_KEY_FILE`, `PUBLIC_KEY_FILE` | `tag:verify`, `verify:release` | Public keys, part of the tools image, so that a product cannot change them |
| `SIGNING_KEY` | Sign only | The address of the key: `azurekms://`, `gcpkms://`, `openbao://`; a file in the proof |
| `EVIDENCE_STORE` | `evidence:store` | `az://<account>/<container>`, `gs://<bucket>`, or `file://` in the proof |
| `BUILDER_ID`, `RUN_URL` | `sign:release` | Who built it and in which run, for the provenance |
| `TARGET_REGISTRY` | `copy:release` | Where the copy goes |

## Run it

    task pipelines:check          # C1 to C8; under a minute; no network, no machine
    task ref:pipelines            # P0 to P11
    task ref:pipelines-failures   # X1 to X4, on request

The first needs Node, Git, GnuPG, Helm, yq, actionlint and `pnpm install` (the validator of the schemas
comes with the site's packages).

The other two need the machine `cad` with 450 MiB free, the profile with Kyverno (`task ref:isolation`), and
`act` on the Mac for P11. About 3 minutes and 6 minutes; they stop at 20 and at 45.

Nothing is installed. To spare the machine's disk the proof does not build the whole tools image: it builds
its first stage and mounts the binaries, copied once from the images that `tools/Containerfile` names by
digest, from `~/Library/Caches/cad-pipelines`. Trivy's database, about 2 GB, is there too. Test keys are made
at each run and deleted at its end.

**What they change on the shared cluster**, and put back at the end: the Helm values of Kyverno (the
registry's certificate, and for the failures a memory of 2 minutes), kept meanwhile in the ConfigMap
`cad-pipelines-kyverno-before`; one directory in containerd's configuration on the node.
**`ref:pipelines-failures` stops Kyverno**: until it is back, a new Pod in any namespace that a Kyverno
policy covers is refused, or, in X3 and after the scale to zero in X2, admitted unchecked. Do not run it beside another proof.

After an interruption: `bash reference/pipelines/proof/down.sh`.

## Before copying it

- **Never stop Kyverno by scaling it to zero**: it deletes its webhook configurations on the way out and
  every image is admitted (`RESULTS.md`, X2). Alert on the number of replicas and on the presence of
  `kyverno-resource-validating-webhook-cfg`.
- **The policies cover only namespaces with the label `tenant.cad/env`** and the value given to `--env`. The
  tenant chart of this repository sets it. A namespace without it is not covered and nothing reports it: put
  the label that your namespaces have, and look for namespaces without it.
- The policy does not read the repository in the provenance unless `render.mjs` gets `--repository`. With it,
  an image verified a moment ago is refused as soon as the registry is down (X1).
- In `.trivyignore.yaml` write the date without quotes: Trivy 0.77.0 stops on a quoted one.
- The digest of the tools image in the wrappers is **zeros**: build `tools/Containerfile`, push it to your
  mirror and write its digest. Add `az` or `gcloud`, which `registry:login` and `evidence:store` call.
- The full versions of the Azure tasks are those of Microsoft's repository on 2026-12-23. They have to
  exist in your organization.
- On Cloud Build, Check and Sign are started by a message, so tag and commit do not come by themselves: the
  trigger has to fill `_TAG`, `_BUILD_ID` and `_REPOSITORY` and check out that tag with the history of `main`.
- The settings that no file can hold are in the chapter's checklist: the environments `build-release`,
  `check-release` and `sign-release` limited to tags `v*`; `cut-release` limited to `main`, with the release
  approvers as required reviewers and both keys of the release workflow in it and nowhere else; the platform
  team as required owner of `Taskfile.yml`, `ci/` and the wrappers; the checks on the service connection `shop-sign`, the default token read-only, who may
  create `v*` tags.
- A snapshot build is the same three jobs on `main` with the snapshot key. Its wrapper is not written.
- `product:build` adds files to a base image with `crane append`. Put your own builder there.
- `checks/schemas/` holds copies: Azure Pipelines from `microsoft/azure-pipelines-vscode` at `9e40e814`
  (MIT), Cloud Build from SchemaStore at `655d8399` (Apache-2.0).

Results, and what was not exercised: `RESULTS.md`.
